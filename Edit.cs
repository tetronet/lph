using Microsoft.VisualBasic;
using ModemAPI;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LPH_Edit_Viewer
{
    public partial class Edit : Form
    {
        // LPH stuff
        private DiskStringBuilder outputExpression = new($"./temp/editor-{Guid.NewGuid()}.tmp");
        // graphics
        //private object _renderQueueLock = new object();
        //private List<RenderObject> renderQueue = new List<RenderObject>();
        private PolylineAssembler polylineAsm = new();
        // misc
        private object _renderLock = new();
        private bool hostSaved = false;
        private bool polylineDrawing = false;
        private int drawnPolylinesCount = 0;
        private int receivedPolylinesCount = 0;
        // drawing
        private ZoomPanController zoom;
        private CancellationTokenSource redrawCancellation = new();
        private readonly object _redrawLock = new();
        // title without the zoom part
        private string baseTitle = "LPH Editor";
        // "Fill with Lines": lines per pixel row of the current view, so the fill doesn't fall apart when zoomed in
        private const int FILL_LINES_PER_PIXEL = 5;
        private Graphics graphics;
        private Graphics tempGraphics;
        private Graphics overlayGraphics;
        private Bitmap pictureOnScreen;
        // pictureOnScreen and tempGraphics belong to it; the fast loader writes its pixels directly
        private PixelCanvas canvas;
        private Bitmap overlayBitmap;
        private SelectedInstrument instrument = SelectedInstrument.None;
        private Guid currentPolylineUuid = Guid.Empty;
        private ulong currentPolylinePLDSeq = 0;
        // net
        private bool TransmitPictureToSerialPort = false;
        private bool IsConnectionActive = false;
        private bool isDownloadingBuffer = false;
        private int downloadProgess = 0;
        private bool usingTetronet = false;
        private IModem? Modem;
        private SRTPClient? ReliableTetronetClient;
        private int CHUNK_SIZE = 8000;
        private const uint LPH_CONNECTION_ID = 125000000;
        private const string LPH_QUERY_TYPE = "lphrp";
        private Stopwatch? keepaliveStopWatch = null;
        //private UdpClient serialPort = new UdpClient();
        private object transmissionLock = new object();
        private IPEndPoint? communicatingWith;
        // more misc
        private Color currentColor = Color.Blue;
        private ViewersCursor[] cursors = new ViewersCursor[256];
        // Stopwatch timestamp of the ping that was actually sent, 0 while it's still queued
        private long pingSentTimestamp = 0;
        private bool pingOutstanding = false;
        private readonly object _pingLock = new();
        private const int PING_TIMEOUT_MS = 10000;
        private bool alive = true;
        private bool renderingOverlay = true;
        // encryption
        private string login = "";
        private string password = "";
        private bool encryption = false;
        private bool actuallyEncrypting = false;
        private RandomNumberGenerator rng = RandomNumberGenerator.Create();
        // session key, derived from the password and the salt the viewer sends in "encryption_ok"
        private byte[] AesKey = new byte[Aes256Helper.KEY_SIZE];
        // homemade tcp
        private const int TIMEOUT_MS = 2000;
        private int pps = 500;
        /*private ulong CurrentPacketNo = 0;
        private ulong CurrentPacketNoReceived = 0;
        private ulong ExpectedSeqReorderingBuffer = 0;
        private ulong LastPacketNoReceived = 0;
        private ConcurrentDictionary<ulong, long> PendingForAcknowledgement = new ConcurrentDictionary<ulong, long>();
        private HashSet<ulong> AlreadyReceived = new HashSet<ulong>();
        private ConcurrentDictionary<ulong, byte[]> ReorderingBuffer = new ConcurrentDictionary<ulong, byte[]>();
        private ConcurrentDictionary<ulong, byte[]> PendingForAcknowledgementData = new ConcurrentDictionary<ulong, byte[]>();*/
        private TcpClient? serialPort = null;
        private Address? UnameResolver = null;
        private readonly PacketReceiveBuffer receiveBuffer = new(64 * 1024 * 1024)
        {
            OnInvalidLength = length => DebugWriter.WriteDebug($"editor - invalid packet length {length}, dropping buffered data"),
            OnOversizedPacket = length => DebugWriter.WriteDebug($"editor - packet of {length} bytes is too long, skipped")
        };
        private bool packetProcessorStarted = false;
        public Edit(string filename, bool whatIsCarried)
        {
            InitializeComponent();
            graphics = panel1.CreateGraphics();
            canvas = new PixelCanvas(panel1.Width, panel1.Height);
            pictureOnScreen = canvas.Bitmap;
            overlayBitmap = new Bitmap(panel1.Width, panel1.Height);
            overlayGraphics = Graphics.FromImage(overlayBitmap);
            tempGraphics = canvas.Graphics;
            baseTitle = Text;
            zoom = new ZoomPanController(panel1, this)
            {
                // a brush stroke or a two-click tool keeps screen pixels of the current view: don't change it in the middle
                CanChangeView = () => !polylineDrawing && !isSecondClick
            };
            zoom.ViewChanged += delegate ()
            {
                ShowTitle();
                RequestRedraw();
            };
            if (whatIsCarried)
            {
                if (filename != "")
                {
                    if (!outputExpression.Init(filename))
                    {
                        Interaction.MsgBox("Failed to open this file", MsgBoxStyle.Critical, "Tsu-k Interruptive Window");
                        // continue with an empty drawing instead of an uninitialized buffer
                        outputExpression.Init();
                    }
                }
                else
                {
                    outputExpression.Init();
                }
            }
            else
            {
                if (!outputExpression.Init())
                {
                    Interaction.MsgBox("Failed to open this file", MsgBoxStyle.Critical, "Tsu-k Interruptive Window");
                }
                else
                {
                    outputExpression.Append(filename);
                }
            }
            // an opened file or an empty drawing has nothing to lose yet, data carried from the Viewer was never saved
            hostSaved = whatIsCarried;
            outputExpression.AttachGenericModificationEvent(() => hostSaved = false);
            Task.Run(async delegate ()
            {
                while (alive)
                {
                    try
                    {
                        if (polylineAsm.TryTakePolyline(out PolylineObject polyline))
                        {
                            receivedPolylinesCount++;
                            DebugWriter.WriteDebug("drawn polylines: " + receivedPolylinesCount);
                            lock (_renderLock)
                            {
                                //renderQueue.Add(polylineAsm.AvailablePolyline);
                                polyline.Draw(tempGraphics, panel1.Width, panel1.Height, zoom.View);
                            }
                        }
                        else
                        {
                            await Task.Delay(100);
                        }
                    }
                    catch (Exception e)
                    {
                        DebugWriter.ReceiveException("editor - polyline render loop", e);
                    }
                }
            });
            // render queue parser
            /*Task.Run(async delegate ()
            {
                while (true)
                {
                    if (renderQueue.Count != 0)
                    {
                        try
                        {
                            RenderObject[] renderQueueDump = new RenderObject[renderQueue.Count];
                            renderQueue.Take(renderQueueDump.Length).ToList().CopyTo(renderQueueDump);
                            foreach (RenderObject objectForDisplaying in renderQueueDump)
                            {
                                if (objectForDisplaying == null)
                                {
                                    continue;
                                }
                                objectForDisplaying.Draw(tempGraphics, new(new(), panel1.Size));
                            }
                            lock (_renderQueueLock)
                            {
                                renderQueue = [.. renderQueue.Skip(renderQueueDump.Length)];
                            }
                        }
                        catch (Exception e)
                        {
                            DebugWriter.WriteDebug($"editor - error while working with renderQueue: {e}");
                        }
                    }
                    else
                    {
                        await Task.Delay(100);
                    }
                }
            });*/
            _ = Task.Run(delegate ()
            {
                while (true)
                {
                    Helpers.MeasureSystemObjects(out uint gdi, out uint user);
                    Debug.WriteLine($"SYSTEM OBJECTS IN LPH: GDI={gdi} USER={user}");
                    Thread.Sleep(1000);
                }
            });
        }

        /// <summary>
        /// Redraws the whole drawing in the background for the current zoom; a newer request (e.g. the next mouse wheel step) cancels the one still running.
        /// </summary>
        /// <param name="clear">Clear the canvas first (not needed for the very first draw)</param>
        private void RequestRedraw(bool clear = true)
        {
            CancellationTokenSource cancellation = new();
            Interlocked.Exchange(ref redrawCancellation, cancellation).Cancel();
            Task.Run(delegate ()
            {
                try
                {
                    // only one redraw at a time, otherwise one redraw clears the picture in the middle of another
                    lock (_redrawLock)
                    {
                        // a newer redraw is already waiting: this one would be drawn just to be cleared
                        if (cancellation.IsCancellationRequested)
                        {
                            return;
                        }
                        if (clear)
                        {
                            lock (_renderLock)
                            {
                                graphics.Clear(Color.White);
                                tempGraphics.Clear(Color.White);
                            }
                        }
                        using Stream snapshot = outputExpression.OpenSnapshotReader(out long length);
                        FastLphLoader.Render(snapshot, length, canvas, _renderLock, defaultColorWhenMissing: false, null, zoom.View, cancellation.Token);
                    }
                }
                catch (Exception ex)
                {
                    Interaction.MsgBox($"Error happened while rendering this buffer: {ex}", MsgBoxStyle.Critical, "Tsu-k Interruptive Window");
                }
            });
        }

        /// <summary>
        /// LPH coordinates of a screen pixel in the current view.
        /// </summary>
        private string WX(int pixelX) => Helpers.PixelToLph(pixelX, panel1.Width, zoom.View, false);
        private string WY(int pixelY) => Helpers.PixelToLph(pixelY, panel1.Height, zoom.View, true);

        private void ShowTitle()
        {
            Text = zoom.View.IsIdentity ? baseTitle : $"{baseTitle} [zoom {zoom.View}, Home = 1x]";
        }

        private void Edit_Load(object sender, EventArgs e)
        {
            panel1.Paint += new PaintEventHandler(panel1_Paint);
            panel1.Refresh();
        }

        /*private byte[] ConvertLPHtToLPHb(string lph)
        {
            List<byte> output = new List<byte>();
            string[] objects = lph.Split(',');
            foreach (string shape in objects)
            {
                switch (shape)
                {
                    case "":
                        break;
                    case "point":

                        break;
                }
            }
            return output.ToArray();
        }*/

        private void panel1_Paint(object sender, PaintEventArgs e)
        {

            //ParseOutputExpression();
        }

        private void button2_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.Line;
        }

        private void button3_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.Point;
        }

        private void button4_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.Rectangle;
        }

        private void button6_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.Brush;
        }

        private bool isSecondClick = false;
        private Point clickPos = new Point();
        private void panel1_MouseClick(object sender, MouseEventArgs e)
        {
            if (ZoomPanController.IsPanButton(e))
            {
                // the middle button drags the picture, it doesn't draw
                return;
            }
            try
            {
                switch (instrument)
                {
                    case SelectedInstrument.None:
                        break;
                    case SelectedInstrument.Line:
                        if (!isSecondClick)
                        {
                            clickPos = new Point(e.X, e.Y);
                            isSecondClick = true;
                        }
                        else
                        {
                            lock (_renderLock)
                            {
                                tempGraphics.DrawLine(new Pen(currentColor), clickPos, new Point(e.X, e.Y));
                            }
                            isSecondClick = false;
                            string toRender1 = $"line {WX(clickPos.X)} {WY(clickPos.Y)} {WX(e.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n";
                            outputExpression.Append(toRender1);
                            if (TransmitPictureToSerialPort)
                                Task.Run(() => Write(toRender1.Replace("\n", "\r\n")));
                            clickPos = new Point();
                        }
                        break;
                    case SelectedInstrument.LinePoint:
                        if (!isSecondClick)
                        {
                            clickPos = new Point(e.X, e.Y);
                            isSecondClick = true;
                        }
                        else
                        {
                            lock (_renderLock)
                            {
                                tempGraphics.DrawLine(new Pen(currentColor), clickPos, new Point(e.X, e.Y));
                                tempGraphics.FillEllipse(new SolidBrush(currentColor), e.X - 2, e.Y - 2, 4, 4);
                                tempGraphics.FillEllipse(new SolidBrush(currentColor), clickPos.X - 2, clickPos.Y - 2, 4, 4);
                            }
                            isSecondClick = false;
                            string toRender2 = $"line {WX(clickPos.X)} {WY(clickPos.Y)} {WX(e.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n" +
                                $"point {WX(e.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n" +
                                $"point {WX(clickPos.X)} {WY(clickPos.Y)} {Helpers.ColorToLph(currentColor)}\n";
                            outputExpression.Append(toRender2);
                            if (TransmitPictureToSerialPort)
                                Task.Run(() => Write(toRender2.Replace("\n", "\r\n")));
                            clickPos = new Point();
                        }
                        break;
                    case SelectedInstrument.Point:
                        lock (_renderLock)
                        {
                            tempGraphics.FillEllipse(new Pen(currentColor).Brush, e.X - 2, e.Y - 2, 4, 4);
                        }
                        string toRender3 = $"point {WX(e.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n";
                        outputExpression.Append(toRender3);
                        if (TransmitPictureToSerialPort)
                            Task.Run(() => Write(toRender3.Replace("\n", "\r\n")));
                        DebugWriter.WriteDebug($"{e.X}:{e.Y}");
                        break;
                    case SelectedInstrument.Rectangle:
                        if (!isSecondClick)
                        {
                            isSecondClick = true;
                            clickPos = new Point(e.X, e.Y);
                        }
                        else
                        {
                            lock (_renderLock)
                            {
                                tempGraphics.DrawRectangle(new Pen(currentColor), new Rectangle(clickPos, new Size(e.X - clickPos.X, e.Y - clickPos.Y)));
                            }
                            isSecondClick = false;
                            string toRender4 = $"line {WX(clickPos.X)} {WY(clickPos.Y)} {WX(e.X)} {WY(clickPos.Y)} {Helpers.ColorToLph(currentColor)}\n" +
                                $"line {WX(clickPos.X)} {WY(clickPos.Y)} {WX(clickPos.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n" +
                                $"line {WX(e.X)} {WY(clickPos.Y)} {WX(e.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n" +
                                $"line {WX(clickPos.X)} {WY(e.Y)} {WX(e.X)} {WY(e.Y)} {Helpers.ColorToLph(currentColor)}\n";
                            outputExpression.Append(toRender4);
                            if (TransmitPictureToSerialPort)
                                Task.Run(() => Write(toRender4.Replace("\n", "\r\n")));
                            clickPos = new Point();
                        }
                        break;
                    case SelectedInstrument.FillRectangeLines:
                        if (!isSecondClick)
                        {
                            isSecondClick = true;
                            clickPos = new Point(e.X, e.Y);
                        }
                        else
                        {
                            Task.Run(delegate ()
                            {
                                Point clickPosCopy = new(clickPos.X, Math.Min(clickPos.Y, e.Y));
                                Point eCopy = new Point(e.X, Math.Max(clickPos.Y, e.Y));
                                clickPos = new Point();
                                //MessageBox.Show("it worked for {(float)clickPos.Y / panel1.Height * 100} to {(float)e.Y / panel1.Height * 100}");
                                // several lines per pixel row, so the fill stays solid when zoomed in later
                                string fillX1 = WX(clickPosCopy.X);
                                string fillX2 = WX(eCopy.X);
                                string fillColor = Helpers.ColorToLph(currentColor);
                                for (int row = clickPosCopy.Y; row < eCopy.Y; row++)
                                {
                                    lock (_renderLock)
                                    {
                                        tempGraphics.DrawLine(new Pen(currentColor), clickPosCopy.X, row, eCopy.X, row);
                                    }
                                    StringBuilder rowLines = new();
                                    for (int sub = 0; sub < FILL_LINES_PER_PIXEL; sub++)
                                    {
                                        // middle of the sub-row on a canvas FILL_LINES_PER_PIXEL times higher: precise enough for it, still inside this row
                                        string y = Helpers.PixelToLph(row * FILL_LINES_PER_PIXEL + sub, panel1.Height * FILL_LINES_PER_PIXEL, zoom.View, true);
                                        rowLines.Append($"line {fillX1} {y} {fillX2} {y} {fillColor}\n");
                                    }
                                    // the lines of one row go in one packet, so the packet count doesn't grow
                                    string lineObjectForAddingAndTransmittingFill = rowLines.ToString();
                                    outputExpression.Append(lineObjectForAddingAndTransmittingFill);
                                    if (TransmitPictureToSerialPort)
                                    {
                                        Write(lineObjectForAddingAndTransmittingFill);
                                    }
                                }
                            });
                            isSecondClick = false;
                        }
                        break;
                    case SelectedInstrument.Ruler:
                        if (!isSecondClick)
                        {
                            clickPos = new Point(e.X, e.Y);
                            DebugWriter.WriteDebug("ruler not second clk");
                            isSecondClick = true;
                        }
                        else
                        {
                            Stopwatch sw = Stopwatch.StartNew();
                            // in world units, so the distance doesn't depend on the zoom
                            double x1 = (double)zoom.View.ToWorld(clickPos.X, panel1.Width, false);
                            double y1 = (double)zoom.View.ToWorld(clickPos.Y, panel1.Height, true);
                            double x2 = (double)zoom.View.ToWorld(e.X, panel1.Width, false);
                            double y2 = (double)zoom.View.ToWorld(e.Y, panel1.Height, true);
                            DebugWriter.WriteDebug($"rulering from {x1}:{y1} to {x2}:{y2}");
                            double distance = Math.Sqrt(Math.Pow(x1 - x2, 2) + Math.Pow(y1 - y2, 2));
                            lock (_renderLock)
                            {
                                tempGraphics.DrawLine(new Pen(Color.Black, 3), clickPos, e.Location);
                            }
                            Task.Run(() =>
                            {
                                Interaction.MsgBox($"Selected point are {distance} meters apart and calculating it took {sw.ElapsedTicks * 100}ns", MsgBoxStyle.Information, "Tsu-k Interruptive Window");
                                RequestRedraw();
                            });
                            clickPos = new Point();
                            isSecondClick = false;
                        }
                        break;
                    case SelectedInstrument.Triangle:
                        if (!isSecondClick)
                        {
                            clickPos = new Point(e.X, e.Y);
                            isSecondClick = true;
                        }
                        else
                        {
                            int topPointX = (clickPos.X + e.X) / 2;
                            string topPointXpercent = WX(topPointX);
                            lock (_renderLock)
                            {
                                tempGraphics.DrawLines(new Pen(currentColor), new Point[] {
                                    new(topPointX, clickPos.Y),
                                    e.Location,
                                    new(clickPos.X, e.Y),
                                    new(topPointX, clickPos.Y)
                                });
                            }
                            Guid trianglePolylineGuid = Guid.NewGuid();
                            string triangleData = $"polyline {Helpers.ColorToLph(currentColor)} {trianglePolylineGuid}\n" +
                                $"pld {trianglePolylineGuid} 0 notLast {topPointXpercent} {WY(clickPos.Y)}\n" +
                                $"pld {trianglePolylineGuid} 1 notLast {WX(e.X)} {WY(e.Y)}\n" +
                                $"pld {trianglePolylineGuid} 2 notLast {WX(clickPos.X)} {WY(e.Y)}\n" +
                                $"pld {trianglePolylineGuid} 3 last {topPointXpercent} {WY(clickPos.Y)}\n";
                            outputExpression.Append(triangleData);
                            if (TransmitPictureToSerialPort)
                            {
                                Write(triangleData);
                            }
                            clickPos = new Point();
                            isSecondClick = false;
                        }
                        break;
                }
                /*graphics.Clear(Color.White);
                ParseOutputExpression();*/
            }
            catch (Exception ex)
            {
                DebugWriter.WriteDebug(ex.ToString());
            }
        }

        private void button7_Click(object? sender, EventArgs? e)
        {
            SaveDrawing();
        }

        /// <returns>true if the drawing was saved, false if the user cancelled or saving failed</returns>
        private bool SaveDrawing()
        {
            if (saveFileDialog1.ShowDialog() != DialogResult.OK)
            {
                return false;
            }
            try
            {
                outputExpression.Flush(saveFileDialog1.FileName);
                hostSaved = true;
                File.AppendAllText("Recent.text", saveFileDialog1.FileName + "\n");
            }
            catch (Exception ex)
            {
                if (!hostSaved)
                {
                    MessageBox.Show("Failed to save the file: " + ex.Message, "Tsu-k Executive", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return false;
                }
                // the drawing itself was saved, only the recent files list failed
                DebugWriter.ReceiveException("editor - updating Recent.text", ex);
            }
            Task.Run(delegate () { MessageBox.Show("Successfuly saved file!"); });
            return true;
        }

        private void button8_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.LinePoint;
        }

        StringBuilder polylineTempContainer = new StringBuilder();

        private void panel1_MouseDown(object sender, MouseEventArgs e)
        {
            if (ZoomPanController.IsPanButton(e))
            {
                return;
            }
            if (instrument == SelectedInstrument.Brush && !polylineDrawing)
            {
                DebugWriter.WriteDebug("panel1_MouseDown/instrumentBrush");
                polylineDrawing = true;
                Guid id = Guid.NewGuid();
                currentPolylineUuid = id;
                string polylineHeader = $"polyline {Helpers.ColorToLph(currentColor)} {id}\n";
                string polylineFirstSegment = $"pld {currentPolylineUuid} {currentPolylinePLDSeq} notLast {WX(e.X)} {WY(e.Y)}\n";
                currentPolylinePLDSeq++;
                polylineTempContainer.Append(polylineHeader).Append(polylineFirstSegment);
                BrushTimer.Start();
                lastCursorPosition = e.Location;
                if (TransmitPictureToSerialPort)
                {
                    Write(polylineHeader);
                    Write(polylineFirstSegment);
                }
            }
        }

        private void panel1_MouseUp(object sender, MouseEventArgs e)
        {
            if (ZoomPanController.IsPanButton(e))
            {
                return;
            }
            if (instrument == SelectedInstrument.Brush && polylineDrawing)
            {
                drawnPolylinesCount++;
                DebugWriter.WriteDebug($"panel1_MouseUp/instrumentBrush, polyline {drawnPolylinesCount} was drawn");
                polylineDrawing = false;
                BrushTimer.Stop();
                string brushElementData = $"pld {currentPolylineUuid} {currentPolylinePLDSeq} last {WX(e.X)} {WY(e.Y)}\n";
                polylineTempContainer.Append(brushElementData);
                outputExpression.Append(polylineTempContainer.ToString());
                currentPolylinePLDSeq = 0;
                Write(brushElementData);
                /*if (serialPort != null && TransmitPictureToSerialPort)
                {
                    try
                    {
                        Task.Run(delegate ()
                        {
                            foreach (string part in polylineTempContainer.ToString().Split('\n'))
                            {
                                Write(part);
                            }
                            polylineTempContainer.Clear();
                        });
                    }
                    catch
                    {
                        Console.WriteLine("err: Edit.cs, port");
                    }
                }
                else
                {
                    polylineTempContainer.Clear();
                }*/
                polylineTempContainer.Clear();
                lastCursorPosition = new Point();
            }
        }

        private Point lastCursorPosition = new Point();
        private void BrushTimer_Tick(object sender, EventArgs e)
        {
            if (polylineDrawing)
            {
                DebugWriter.WriteDebug($"drawing a polyline, total: {drawnPolylinesCount}, buffer: {polylineTempContainer.Length} bytes");
            }
            Point cursorPosition = panel1.PointToClient(Cursor.Position);
            if (!lastCursorPosition.Equals(cursorPosition))
            {
                lock (_renderLock)
                {
                    tempGraphics.DrawLine(new Pen(currentColor), lastCursorPosition, cursorPosition);
                }
                string brushElementData = $"pld {currentPolylineUuid} {currentPolylinePLDSeq} notLast {WX(cursorPosition.X)} {WY(cursorPosition.Y)}\n";
                currentPolylinePLDSeq++;
                Write(brushElementData);
                polylineTempContainer.Append(brushElementData);
                lastCursorPosition = cursorPosition;
            }
        }

        private void button5_Click_1(object sender, EventArgs e)
        {
            try
            {
                outputExpression.RemoveLastObject();
                if (TransmitPictureToSerialPort)
                    Task.Run(() => Write("cnc_lst"));    // cnc_lst = cancel last
                RequestRedraw();
            }
            catch
            {
                DebugWriter.WriteDebug("error when working with button5");
            }
        }

        private void button9_Click(object sender, EventArgs e)
        {
            RequestRedraw();
        }

        private void button1_Click(object sender, EventArgs e)
        {
            if (Interaction.MsgBox("Delete this drawing without any ability to recover?", MsgBoxStyle.YesNo, "Tsu-k Interruptive Window") == MsgBoxResult.Yes)
            {
                outputExpression.Clear();
                lock (_renderLock)
                {
                    graphics.Clear(Color.White);
                    tempGraphics.Clear(Color.White);
                }
                try
                {
                    if (TransmitPictureToSerialPort)
                        Task.Run(() => Write("clr"));
                }
                catch
                {
                    DebugWriter.WriteDebug("clear packet was unsent");
                }
            }
        }

        private void button10_Click(object sender, EventArgs e)
        {
            SerialPortOptions serialPortOptions = new SerialPortOptions();
            serialPortOptions.Show();
            serialPortOptions.OnSubmit(async delegate (SerialPortOptions options)
            {
                if (options.UseNetwork)
                {
                    try
                    {
                        Address destLphConnection = new();
                        if (options.TetronetAddress)
                        {
                            //await Task.Run(delegate ()
                            {
                                SetupTNet();
                                if (Modem == null)
                                {
                                    return;
                                }
                                destLphConnection = new(options.SerialPortName);
                                if (!Address.Validate(destLphConnection) && UnameResolver != null)
                                {
                                    UNNRPClient client = new(Modem);
                                    try
                                    {
                                        destLphConnection = client.ResolveName(UnameResolver, options.SerialPortName, 30000)[0];
                                    }
                                    catch (TimeoutException)
                                    {
                                        MessageBox.Show($"It seems like the UNAME request timed out! This may mean that the packet was lost or the UNAME mapping server has problems. You were trying to use {UnameResolver} for resolving the UNAME.", "Tsu-k Interruptive Window", MessageBoxButtons.OK, MessageBoxIcon.Error);
                                    }
                                }
                                ReliableTetronetClient = new(Modem, destLphConnection, LPH_QUERY_TYPE, LPH_CONNECTION_ID, TIMEOUT_MS * 10000);
                                ReliableTetronetClient.TicksPacketDelay = (int)(10000000d / options.DataBitrate);
                                usingTetronet = true;
                                keepaliveStopWatch = Stopwatch.StartNew();
                                _ = Task.Run(async delegate ()
                                {
                                    while (true)
                                    {
                                        //Debug.WriteLine($"Currently there are {ReliableTetronetClient.CountReorderingPackets()} packets in the reordeing buffer");
                                        //Debug.WriteLineIf(ReliableTetronetClient.AreAllPacketsFromReorderingBufferIncludedInAlreadyReceived(), "All packets in the ReordBuf were received at some point");
                                        if (!IsConnectionActive)
                                        {
                                            continue;
                                        }
                                        if (keepaliveStopWatch.ElapsedMilliseconds > 30000)
                                        {
                                            MessageBox.Show("It seems like the remote side is not working, since there was no keep-alives in 10s. Normally, each keep-alive is sent in 5s interval, so if there's no keep-alives, this can mean that you drawing wasn't properly transmitted to the remote side. Very recommended to save it locally to prevent data loss.", "Tsu-k Interruptive Window", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                            await Task.Delay(30000);
                                        }
                                        await Task.Delay(100);
                                    }
                                });
                            }//);
                        }
                        else
                        {
                            communicatingWith = new IPEndPoint(IPAddress.Parse(options.SerialPortName.Split(':')[0]), int.Parse(options.SerialPortName.Split(':')[1]));
                            //serialPort.Client.Bind(communicatingWith);
                            serialPort = new TcpClient();
                            serialPort.Connect(communicatingWith);
                        }
                        DebugWriter.WriteDebug("serial open");
                        if (!options.OpenNetworkPortWithoutConnecting)
                        {
                            _ = Task.Run(() => MessageBox.Show($"Connecting to network {options.SerialPortName}... Please wait", "Tsu-k Executive"));
                            /*if (options.AuthReqired)
                            {
                                Task.Run(() => Write($"l:{options.Login}"));     // l = login
                                Thread.Sleep(250);
                                Task.Run(() => Write($"k:{options.Password}"));  // k = key
                            }*/
                            login = options.Login;
                            DebugWriter.WriteDebug("login: " + options.Login);
                            password = options.Password;
                            DebugWriter.WriteDebug("password was not printed out to the standart I/O stream for security reasons");
                            encryption = options.UsingEncryption;
                            DebugWriter.WriteDebug("encrypt: " + options.UsingEncryption);
                            pps = options.DataBitrate;
                            DebugWriter.WriteDebug("pps: " + options.DataBitrate);
                            StartWaitingForPackets();
                            Thread.Sleep(1000);
                            if (!usingTetronet)
                            {
                                _ = Task.Run(() => Write("cnt"));    // cnt = connect
                            }
                            else
                            {
                                Modem?.Transmit("cnt", destLphConnection, "lphrp", 125000000);
                            }
                            //Thread.Sleep(1000);
                            
                            TransmitPictureToSerialPort = true;
                        }
                        else
                        {
                            MessageBox.Show("Port was opened, but you didn't connect to the drawing network. Drawings will not be transmitted. You can forcefully transmit data to the interface by using \"Send Data To The Port\" button.", "Tsu-k Executive");
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Error: " + ex, "Tsu-k Executive");
                    }
                }
                else
                {
                    MessageBox.Show("This client is not going to transmit your drawing to the network or port", "Tsu-k Executive");
                }
            });
        }
        public void UpdateTitle(string title)
        {
            baseTitle = title;
            ShowTitle();
        }

        private void StartWaitingForPackets()
        {
            // reordered packets parsing
            /*Task.Run(delegate ()
            {
                while (alive)
                {
                    if (ReorderingBuffer.Count == 0)
                    {
                        Thread.Sleep(1);
                    }
                    else
                    {
                        bool packetsReordered = true;
                        ulong min = ReorderingBuffer.Keys.Min();
                        ulong max = ReorderingBuffer.Keys.Max();
                        for (ulong i = min; i <= max; i++)
                        {
                            if (!ReorderingBuffer.ContainsKey(i))
                            {
                                packetsReordered = false;
                                break;
                            }
                        }
                        if (packetsReordered)
                        {
                            Dictionary<ulong, byte[]> reordBufferCopy = new Dictionary<ulong, byte[]>(ReorderingBuffer);
                            for (ulong i = min; i <= max; i++)
                            {
                                byte[] data = reordBufferCopy[i];
                                // parse reordered server data grams
                                ParseServerDatagrams(Encoding.UTF8.GetString(data));
                                ReorderingBuffer.TryRemove(i, out _);
                            }
                        }
                    }
                }
            });*/
            // ack timeout watchdog
            /*Task.Run(delegate ()
            {
                while (alive)
                {
                    try
                    {
                        Dictionary<ulong, long> pendingForAckCopy = new Dictionary<ulong, long>(PendingForAcknowledgement);
                        foreach (KeyValuePair<ulong, long> packNoAndTime in pendingForAckCopy)
                        {
                            // check for timeouted packets
                            if (DateTime.Now.Ticks - packNoAndTime.Value > TIMEOUT_MS * 10000)
                            {
                                //Console.WriteLine($"!!! TIMEOUT FOR PACKET: {packNoAndTime.Key} !!!");
                                // prepare new array for retransmitted packet
                                if (!PendingForAcknowledgementData.ContainsKey(packNoAndTime.Key))
                                {
                                    Console.WriteLine("edit.cs: this packet id unexists in Pending For Ack Data dict");
                                    if (PendingForAcknowledgement.TryRemove(packNoAndTime.Key, out _))
                                    {
                                        Console.WriteLine("viewer.cs: deleting unexisting key success");
                                    }
                                    else
                                    {
                                        Console.WriteLine("viewer.cs: deleting unexisting key faild");
                                    }
                                    continue;
                                }
                                byte[] toSend = new byte[PendingForAcknowledgementData[packNoAndTime.Key].Length + 8];
                                // convert ulong packet seq number to byte[]
                                Span<byte> packNo = new byte[8];
                                BinaryPrimitives.WriteUInt64BigEndian(packNo, packNoAndTime.Key);
                                // copy bytes from arrays to array for sending
                                Array.Copy(packNo.ToArray(), toSend, 8);
                                Array.Copy(PendingForAcknowledgementData[packNoAndTime.Key], 0, toSend, 8, PendingForAcknowledgementData[packNoAndTime.Key].Length);
                                // transmit datagram
                                try
                                {
                                    serialPort.Send(toSend, toSend.Length, communicatingWith);
                                }
                                catch
                                {
                                    
                                }
                                // change time to now to prevent sending 41544465454545156 packets per second
                                PendingForAcknowledgement[packNoAndTime.Key] = DateTime.Now.Ticks;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine($"editor - error while handling timeouts: {e}");
                    }
                }
            });*/
            // packet receiver
            void OnMessageReceived(byte[] onWire)
            {
                try
                {
                    string dataReceived = "";
                    try
                    {
                        if (!actuallyEncrypting)
                        {
                            // read payload for this lph datagram
                            dataReceived = Encoding.UTF8.GetString([.. onWire]);
                        }
                        else
                        {
                            // read payload for this lph datagram
                            byte[] receivedEncrypted = onWire;
                            dataReceived = Aes256Helper.Decrypt(receivedEncrypted, AesKey);
                        }

                    }
                    catch (Exception e)
                    {
                        DebugWriter.WriteDebug($"error editor recv: {e}");
                    }
                    DebugWriter.WriteDebug("editor recv: " + dataReceived);
                    ParseServerDatagrams(dataReceived);
                }
                catch (Exception e)
                {
                    DebugWriter.WriteDebug($"(probably reading datagram from server, this is editor) exception = {e}");
                }
            }
            // новое соединение: недочитанный хвост старого не должен склеиться с новыми данными
            receiveBuffer.Reset();
            // ======= ПОТОК ЧТЕНИЯ (только читаем) =======
            Task.Run(async delegate ()
            {
                if (!usingTetronet)
                {
                    // запоминаем именно это соединение: при переподключении serialPort заменится на новый объект
                    TcpClient? client = serialPort;
                    if (client == null)
                    {
                        throw new NullReferenceException("serialPort was null.");
                    }
                    var stream = client.GetStream(); // предполагаю, что это NetworkStream
                    byte[] buffer = new byte[8192]; // буфер для чтения

                    while (alive)
                    {
                        try
                        {
                            if (!client.Connected)
                            {
                                break; // сокет закрыт
                            }
                            // Читаем БЛОКОМ, а не по Available
                            int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);
                            if (bytesRead == 0) break; // сокет закрыт удалённой стороной

                            // если обработка не успевает, Write подождёт, и TCP сам притормозит отправителя
                            receiveBuffer.Write(buffer.AsSpan(0, bytesRead));
                        }
                        catch (Exception e)
                        {
                            // ошибка чтения TCP-потока не лечится повтором: соединение уже мертво
                            DebugWriter.ReceiveException("Read thread", e);
                            break;
                        }
                    }
                }
                else
                {
                    if (ReliableTetronetClient == null)
                    {
                        throw new NullReferenceException("ReliableTetronetClient was null.");
                    }
                    ReliableTetronetClient.OnMessageReceived += delegate (SRTPClient sender, byte[] data)
                    {
                        // если обработка не успевает, Write подождёт: SRTP перестанет подтверждать пакеты и отправитель притормозит
                        receiveBuffer.Write(data);
                        DebugWriter.WriteDebug($"editor SRTP received {data.Length} bytes of data");
                    };
                }
            });

            // ======= ПОТОК ОБРАБОТКИ (разбираем пакеты) =======
            // один на всё окно: два обработчика разбирали бы один и тот же буфер вперемешку
            if (packetProcessorStarted)
            {
                return;
            }
            packetProcessorStarted = true;
            Task.Run(delegate ()
            {
                while (alive)
                {
                    try
                    {
                        // ждём пакет (без опроса раз в 1 мс); таймаут нужен, чтобы заметить закрытие окна
                        if (receiveBuffer.TryTake(out byte[] onWire, 100))
                        {
                            OnMessageReceived(onWire);
                        }
                    }
                    catch (Exception e)
                    {
                        DebugWriter.ReceiveException("Viewer, network buffer read", e);
                    }
                }
            });
        }
        private void button11_Click(object sender, EventArgs e)
        {
            try
            {
                BrushTimer.Interval = 1000 / int.Parse(Interaction.InputBox("Enter Line Sample Rate (default: 50): ", "Tsu-k Executive"));
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error: " + ex.GetType() + ": " + ex.Message);
            }
        }

        private void button12_Click(object sender, EventArgs e)
        {
            try
            {
                if (serialPort == null)
                {
                    throw new NullReferenceException("data port is not configured properply");
                }
                Task.Run(() => Write($"{Interaction.InputBox("Enter message to be sent to the serial: ", "Tsu-k Executive")}\r\n"));
            }
            catch (Exception ex)
            {
                Interaction.MsgBox("Error: " + ex.GetType() + ": " + ex.Message, MsgBoxStyle.Critical, "Network error");
            }
        }

        private void button13_Click(object sender, EventArgs e)
        {
            MessageBox.Show("You don't need to enter following criteria: \"Network Port\", \"Output Data Rate\".");
            SerialPortOptions serialPortOptions = new SerialPortOptions();
            serialPortOptions.Show();
            serialPortOptions.OnSubmit(delegate (SerialPortOptions options)
            {
                if (options.UseNetwork)
                {
                    TransmitPictureToSerialPort = true;
                    try
                    {
                        DebugWriter.WriteDebug("serial open");
                        Task.Run(() => Write("cnt"));    // cnt = connect
                        Thread.Sleep(250);
                        Task.Run(() => Write("binit"));  // binit = buffer initialize
                        /*if (options.AuthReqired)
                        {
                            Task.Run(() => Write($"l:{options.Login}"));     // l = login
                            Thread.Sleep(250);
                            Task.Run(() => Write($"k:{options.Password}"));  // k = key
                        }*/
                        login = options.Login;
                        password = options.Password;
                        encryption = options.UsingEncryption;
                        StartWaitingForPackets();
                        MessageBox.Show("Connected to network " + options.SerialPortName, "Tsu-k Executive");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Error: " + ex, "Tsu-k Executive");
                    }
                }
                else
                {
                    MessageBox.Show("This client is not going to transmit your drawing to the network or port", "Tsu-k Executive");
                }
            });
        }

        private void button14_Click(object sender, EventArgs e)
        {
            if (colorDialog1.ShowDialog() == DialogResult.OK)
            {
                currentColor = colorDialog1.Color;
            }
        }

        private void button15_Click(object sender, EventArgs e)
        {
            serialPort?.Close();
            Close();
        }
        private void CursorUpdater_Tick(object sender, EventArgs e)
        {
            /*try
            {
                foreach (ViewersCursor cursor in cursors)
                {
                    if (cursor != null)
                    {
                        if (!lastVCursorpos.Equals(new Point(cursor.MouseX, cursor.MouseY)))
                        {
                            lock (_renderLock)
                            {
                                overlayGraphics.FillRectangle(Brushes.White, new Rectangle(lastVCursorpos, new Size(30, 30)));
                            }
                        }
                        lastVCursorpos = new Point(cursor.MouseX - 15, cursor.MouseY - 15);
                        lock (_renderLock)
                        {
                            overlayGraphics.DrawEllipse(new Pen(cursor.CursorColor), new Rectangle(cursor.MouseX - 10, cursor.MouseY - 10, 20, 20));
                        }
                    }
                }
            }
            catch
            {
                DebugWriter.WriteDebug("Cursor update failed");
            }*/
        }

        private void ServerPingTimer_Tick(object sender, EventArgs e)
        {
            if (TransmitPictureToSerialPort)
            {
                Task.Run(() => Write("ping\r\n"));
            }
        }


        private void button16_Click(object sender, EventArgs e)
        {
            if (TransmitPictureToSerialPort)
            {
                lock (_pingLock)
                {
                    // pong has no id: with two pings in flight a pong can't be matched to its ping
                    if (pingOutstanding)
                    {
                        MessageBox.Show("The previous ping is still waiting for a response.", "Tsu-k Executive");
                        return;
                    }
                    pingOutstanding = true;
                    pingSentTimestamp = 0;
                }
                MessageBox.Show($"Server response must took less than {PING_TIMEOUT_MS}ms");
                Task.Run(delegate ()
                {
                    long sentAt = 0;
                    // the time is taken right before the packet goes to the network, not when it's queued
                    Write("ping\r\n", () => sentAt = pingSentTimestamp = Stopwatch.GetTimestamp());
                    Thread.Sleep(PING_TIMEOUT_MS);
                    lock (_pingLock)
                    {
                        if (!pingOutstanding || pingSentTimestamp != sentAt)
                        {
                            return;
                        }
                        // a pong arriving after this is ignored (see "pong")
                        pingOutstanding = false;
                    }
                    MessageBox.Show($"No response from the remote side in {PING_TIMEOUT_MS}ms.", "Tsu-k Interruptive Window");
                });
            }
            else
            {
                Interaction.MsgBox("Error: port error", MsgBoxStyle.Critical, "Network error");
            }

        }

        private void Edit_Shown(object sender, EventArgs e)
        {
            RequestRedraw(clear: false);
        }

        private void button17_Click(object sender, EventArgs e)
        {
            if (!TransmitPictureToSerialPort)
            {
                Interaction.MsgBox("You're not connected to any drawing network which is required for this operation.", MsgBoxStyle.Critical, "Tsu-k Interruptive Window");
                return;
            }
            if (Interaction.MsgBox("This operation could potentially delete your drawing if the server is dead. Proceed?", MsgBoxStyle.YesNo, "Tsu-k Interruptive Window") == MsgBoxResult.Yes)
            {
                try
                {
                    lock (_renderLock)
                    {
                        graphics.Clear(Color.White);
                        tempGraphics.Clear(Color.White);
                    }
                    outputExpression.Clear();
                    Task.Run(() => Write("bufget"));
                }
                catch (Exception ex)
                {
                    Interaction.MsgBox($"Error happened while fetching remote buffer: {ex}", MsgBoxStyle.Critical, "Tsu-k Interruptive Window");
                }
            }
            else
            {
                MessageBox.Show("Operation was terminated by the user.", "Tsu-k Executive");
            }
        }

        /*private void FDrawPolyline(string data)
        {
            if (!data.StartsWith("polyline"))
            {
                throw new Exception("not a polyline figure");
            }
            List<PointM> path = new List<PointM>();
            string[] posdata = data.Split(' ').Skip(4).ToArray();
            for (int i = 0; i < posdata.Length - 2; i += 2)
            {
                path.Add(PointM.FromStrings(posdata[i], posdata[i + 1]));
            }
            List<Point> pathInt = new List<Point>();
            for (int i = 0; i < path.Count; i++)
            {
                pathInt.Add(path[i].ToPoint(panel1.Width, panel1.Height));
            }
            Color polylineColor = Color.FromArgb((int)(Helpers.ParseDecimal(data.Split(' ')[1]) * 255), (int)(Helpers.ParseDecimal(data.Split(' ')[2]) * 255), (int)(Helpers.ParseDecimal(data.Split(' ')[3]) * 255));
            tempGraphics.DrawLines(new Pen(polylineColor), pathInt.ToArray());
        }*/

        private void button18_Click(object sender, EventArgs e)
        {
            if (Interaction.MsgBox("This operation is for debugging purposes only. It will show full buffer value (as text). Can potentially crash this program if buffer is really big", MsgBoxStyle.YesNo, "Tsu-k Interruptive Window") == MsgBoxResult.Yes)
            {
                new TsukTerminal(outputExpression.ToString()).Show();
            }
            else
            {
                MessageBox.Show("Operation was terminated by the user.", "Tsu-k Executive");
            }
        }
        long lastpkttx = 0;
        /// <param name="beforeSend">Gets called right before the data goes to the network (after the packet rate wait)</param>
        private void Write(string data, Action? beforeSend = null)
        {
            lock (transmissionLock)
            {
                try
                {
                    while (DateTime.Now.Ticks - lastpkttx < 10000000 / pps) { }
                    if (!actuallyEncrypting)
                    {
                        byte[] dataBytes = Encoding.UTF8.GetBytes(data);
                        byte[] dataToSend = new byte[dataBytes.Length + 4];
                        dataBytes.CopyTo(dataToSend, 4);
                        BinaryPrimitives.WriteInt32BigEndian(dataToSend, dataBytes.Length);
                        beforeSend?.Invoke();
                        UnivWrite(dataToSend);
                    }
                    else
                    {
                        byte[] encrypted = Aes256Helper.Encrypt(data, AesKey);
                        byte[] dataToSend = new byte[4 + encrypted.Length];
                        encrypted.CopyTo(dataToSend, 4);
                        BinaryPrimitives.WriteInt32BigEndian(dataToSend, encrypted.Length);
                        beforeSend?.Invoke();
                        UnivWrite(dataToSend);
                    }
                    lastpkttx = DateTime.Now.Ticks;
                }
                catch (Exception e)
                {
                    Interaction.MsgBox($"VIEWER: Error while transmitting datagram: {e}", MsgBoxStyle.Critical, "Tsu-k Interruptive Window");
                }
            }
        }
        private void UnivWrite(byte[] data)
        {
            if (usingTetronet)
            {
                if (ReliableTetronetClient == null) return;

                if (data.Length <= CHUNK_SIZE)
                {
                    ReliableTetronetClient.Transmit(data);
                }
                else
                {
                    for (int offset = 0; offset < data.Length; offset += CHUNK_SIZE)
                    {
                        int remaining = data.Length - offset;
                        int chunkSize = Math.Min(CHUNK_SIZE, remaining);
                        var chunk = data.AsSpan(offset, chunkSize).ToArray();
                        ReliableTetronetClient.Transmit(chunk);
                    }
                }
            }
            else
            {
                if (serialPort == null)
                {
                    return;
                }
                if (!serialPort.Connected)
                {
                    return;
                }
                serialPort.GetStream().Write(data, 0, data.Length);
            }
        }

        private void Edit_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!hostSaved)
            {
                MsgBoxResult userResponse = Interaction.MsgBox("Closing the Editor while image is modified and not saved will result in data loss. Save?", MsgBoxStyle.YesNoCancel, "Tsu-k Interruptive Window");
                if (userResponse == MsgBoxResult.Yes)
                {
                    if (!SaveDrawing())
                    {
                        // the user closed the save dialog (or saving failed): don't lose the drawing
                        e.Cancel = true;
                        return;
                    }
                }
                else if (userResponse == MsgBoxResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
            }
            alive = false;
            receiveBuffer.Close(); // отпускаем поток приёма, если он ждёт места в буфере
            try
            {
                if (serialPort != null)
                {
                    try
                    {
                        if (IsConnectionActive)
                        {
                            Write("session_reset");
                            Thread.Sleep(100);
                            serialPort.Close();
                            //serialPort.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        Task.Run(() => Interaction.MsgBox("Failed to disconnect!", MsgBoxStyle.Critical, "Tsu-k Interruptive Window"));
                        DebugWriter.WriteDebug($"editor failed to disconnect: {ex}");
                    }
                }
                if (Modem?.IsModemConnected == true)
                {
                    try
                    {
                        Modem.Drop(true);
                    }
                    catch (VirtualModemsCannotDisconnectCarefullyException)
                    {
                        
                    }
                }
                outputExpression.Dispose();
            }
            catch
            {

            }
        }

        private void button19_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.FillRectangeLines;
        }

        private void ScreenUpdater_Tick(object sender, EventArgs e)
        {
            try
            {
                using (Bitmap b = new(panel1.Width, panel1.Height))
                {
                    using (Graphics g = Graphics.FromImage(b))
                    {
                        // pictureOnScreen and overlayBitmap are drawn on by background threads
                        lock (_renderLock)
                        {
                            g.DrawImageUnscaled(pictureOnScreen, 0, 0);
                            if (renderingOverlay)
                            {
                                g.DrawImageUnscaled(overlayBitmap, 0, 0);
                            }
                        }
                        if (TransmitPictureToSerialPort)
                        {
                            using (Bitmap cursorsOverlay = Helpers.GetDrawnCursors(cursors, panel1.Width, panel1.Height))
                            {
                                g.DrawImageUnscaled(cursorsOverlay, 0, 0);
                            }
                        }
                    }
                    lock (_renderLock)
                    {
                        graphics.DrawImageUnscaled(b, 0, 0);
                    }
                }
            }
            catch (Exception ex)
            {
                DebugWriter.ReceiveException("ScreenUpdater", ex);
            }
        }

        private void button20_Click(object sender, EventArgs e)
        {
            try
            {
                if (IsConnectionActive)
                {
                    Task.Run(() => Write("session_reset"));
                }
            }
            catch (Exception ex)
            {
                Task.Run(() => Interaction.MsgBox("Failed to disconnect!", MsgBoxStyle.Critical, "Tsu-k Interruptive Window"));
                DebugWriter.WriteDebug($"editor failed to disconnect: {ex}");
            }
        }

        private void button21_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.Ruler;
        }

        private void button22_Click(object sender, EventArgs e)
        {
            renderingOverlay = !renderingOverlay;
            if (renderingOverlay)
            {
                button22.Text = "Show overlay: True";
            }
            else
            {
                button22.Text = "Show overlay: False";
            }
        }

        private void button23_Click(object sender, EventArgs e)
        {
            Task.Run(async delegate ()
            {
                lock (_renderLock)
                {
                    overlayGraphics.Clear(Color.Transparent);
                    overlayGraphics.DrawString($"=== DEBUG INFO ABOUT LPH ===\nBufferSize: {(double)outputExpression.GetTotalLength() / 1048576}M", new Font("Times New Roman", 20), new SolidBrush(Color.Red), 10, 10);
                }
                await Task.Delay(1000);
                lock (_renderLock)
                {
                    overlayGraphics.Clear(Color.Transparent);
                }
            });
        }

        private void ParseServerDatagrams(string dataReceived)
        {
            string[] receivedCommands = dataReceived.Replace("\r", "").Split('\n');
            foreach (string command in receivedCommands)
            {
                string[] dataReceivedParts = command.Split(' ');
                switch (dataReceivedParts[0].Trim())
                {
                    case "":
                        break;
                    case "bufend":
                        isDownloadingBuffer = false;
                        break;
                    case "bufsize":
                        Console.WriteLine($"Receiving {dataReceivedParts[1]} objects from the remote server");
                        break;
                    case "pong":
                        {
                            // measured here, not inside Task.Run, so thread pool delays don't get into the result
                            long receivedAt = Stopwatch.GetTimestamp();
                            lock (_pingLock)
                            {
                                if (!pingOutstanding || pingSentTimestamp == 0)
                                {
                                    // nobody asked (or the ping already timed out): don't show a meaningless number
                                    DebugWriter.WriteDebug("editor - unexpected pong ignored");
                                    break;
                                }
                                pingOutstanding = false;
                            }
                            double rttMs = Stopwatch.GetElapsedTime(pingSentTimestamp, receivedAt).TotalMilliseconds;
                            Task.Run(() => MessageBox.Show($"The server response took {rttMs:F1}ms", "Tsu-k Interruptive Window"));
                        }
                        break;
                    case "session_reset_acknowledged":
                        Task.Run(() => MessageBox.Show("Disconnected successfully! Now you can draw locally without sending data to a remote server.", "Tsu-k Interruptive Window"));
                        TransmitPictureToSerialPort = false;
                        ReliableTetronetClient?.Close();
                        serialPort?.Close();
                        break;
                    case "curpos":
                        // curpos = cursor position `curpos <x> <y> <r> <g> <b> <cursor_id> <mouse_button>`
                        DebugWriter.WriteDebug("received cursor");
                        ViewersCursor cursor = new();
                        try
                        {
                            cursor.MouseX = zoom.View.ToScreen(Helpers.ParseDecimal(dataReceivedParts[1]), panel1.Width, false);
                            cursor.MouseY = zoom.View.ToScreen(Helpers.ParseDecimal(dataReceivedParts[2]), panel1.Height, true);
                            cursor.CursorColor = Color.FromArgb(
                                (int)(Helpers.ParseDecimal(dataReceivedParts[3]) * 255),
                                (int)(Helpers.ParseDecimal(dataReceivedParts[4]) * 255),
                                (int)(Helpers.ParseDecimal(dataReceivedParts[5]) * 255)
                            );
                            cursor.CursorID = int.Parse(dataReceivedParts[6]);
                            cursor.MouseButton = int.Parse(dataReceivedParts[7]);
                        }
                        catch
                        {
                            DebugWriter.WriteDebug("error while decoding remote cursor position");
                        }
                        cursors[cursor.CursorID] = cursor;
                        break;
                    case "epoint":
                        try
                        {
                            decimal x_percent_point = Helpers.ParseDecimal(dataReceivedParts[1]);
                            decimal y_percent_point = Helpers.ParseDecimal(dataReceivedParts[2]);
                            int x_point = zoom.View.ToScreen(x_percent_point, panel1.Width, false);
                            int y_point = zoom.View.ToScreen(y_percent_point, panel1.Height, true);
                            Color shapeColor = Color.FromArgb((int)(Helpers.ParseDecimal(dataReceivedParts[3] ?? "0") * 255), (int)(Helpers.ParseDecimal(dataReceivedParts[4] ?? "0") * 255), (int)(Helpers.ParseDecimal(dataReceivedParts[5] ?? "0") * 255));
                            lock (_renderLock)
                            {
                                tempGraphics.FillEllipse(new SolidBrush(shapeColor), x_point - 2, y_point - 2, 4, 4);
                            }
                            outputExpression.Append($"point {x_percent_point} {y_percent_point} {Helpers.ColorToLph(shapeColor)}\n");
                            /*lock (_renderQueueLock)
                            {
                                renderQueue.Add(new RenderObject(
                                    false,
                                    false,
                                    x_point,
                                    0,
                                    y_point,
                                    0,
                                    shapeColor,
                                    x_percent_point,
                                    0,
                                    y_percent_point,
                                    0,
                                    Helpers.ParseDecimal(dataReceivedParts[3] ?? "0"),
                                    Helpers.ParseDecimal(dataReceivedParts[4] ?? "0"),
                                    Helpers.ParseDecimal(dataReceivedParts[5] ?? "0")
                                ));
                            }*/
                            DebugWriter.WriteDebug("draw point");
                        }
                        catch
                        {
                            DebugWriter.WriteDebug("error when decoding point");
                        }
                        break;
                    case "eline":
                        try
                        {
                            decimal x_percent_line = Helpers.ParseDecimal(dataReceivedParts[1]);
                            decimal y_percent_line = Helpers.ParseDecimal(dataReceivedParts[2]);
                            decimal x_end_percent_line = Helpers.ParseDecimal(dataReceivedParts[3]);
                            decimal y_end_percent_line = Helpers.ParseDecimal(dataReceivedParts[4]);
                            decimal red_color_line = Helpers.ParseDecimal(dataReceivedParts[5] ?? "0");
                            decimal green_color_line = Helpers.ParseDecimal(dataReceivedParts[6] ?? "0");
                            decimal blue_color_line = Helpers.ParseDecimal(dataReceivedParts[7] ?? "1");
                            int red_line = (int)(red_color_line * 255);
                            int green_line = (int)(green_color_line * 255);
                            int blue_line = (int)(blue_color_line * 255);
                            // checked even if the line isn't visible in this view: an invalid color must not get into the buffer
                            Color lineColor = Color.FromArgb(red_line, green_line, blue_line);
                            if (zoom.View.LineToScreen(x_percent_line, y_percent_line, x_end_percent_line, y_end_percent_line, panel1.Width, panel1.Height, out Point lineStart, out Point lineEnd))
                            {
                                lock (_renderLock)
                                {
                                    tempGraphics.DrawLine(new Pen(lineColor), lineStart, lineEnd);
                                }
                            }
                            outputExpression.Append($"line {x_percent_line} {y_percent_line} {x_end_percent_line} {y_end_percent_line} {Helpers.ColorChannelToLph(red_line)} {Helpers.ColorChannelToLph(green_line)} {Helpers.ColorChannelToLph(blue_line)}\n");
                            /*lock (_renderQueueLock)
                            {
                                renderQueue.Add(new RenderObject(
                                    true,
                                    false,
                                    x_line,
                                    x_end_line,
                                    y_line,
                                    y_end_line,
                                    Color.FromArgb(red_line, green_line, blue_line),
                                    x_percent_line,
                                    x_end_percent_line,
                                    y_percent_line,
                                    y_end_percent_line,
                                    red_color_line,
                                    green_color_line,
                                    blue_color_line
                                ));
                            }*/
                            DebugWriter.WriteDebug("draw line");
                        }
                        catch
                        {
                            DebugWriter.WriteDebug("error when decoding line");
                        }
                        break;
                    case "epolyline":
                        outputExpression.Append(command[1..] + '\n');
                        try
                        {
                            polylineAsm.ReceiveData(command[1..]);
                        }
                        catch
                        {
                            DebugWriter.WriteDebug("EDITOR: not a valid polyline (epolyline single-packet)");
                        }
                        break;
                    case "epld":
                        outputExpression.Append(command[1..] + '\n');
                        try
                        {
                            polylineAsm.ReceiveData(command[1..]);
                        }
                        catch
                        {
                            DebugWriter.WriteDebug("EDITOR: not a valid polyline (epolyline single-packet)");
                        }
                        break;
                    case "ans":
                        if (!IsConnectionActive)
                        {
                            Task.Run(() => MessageBox.Show($"Connection established", "Tsu-k Executive"));
                            IsConnectionActive = true;
                            _ = Task.Run(() =>
                            {
                                DebugWriter.WriteDebug("SENT BIINT!!");
                                Write("binit");
                            });  // binit = buffer initialize
                            if (login.Length != 0)
                            {
                                Task.Run(() => Write("l:" + login));
                            }
                            if (encryption)
                            {
                                Thread.Sleep(250);
                                Task.Run(() => Write("encryption"));
                            }
                            Thread.Sleep(250);
                            if (!encryption && password.Length != 0)
                            {
                                Task.Run(() => Write("k:" + password));
                            }
                        }
                        break;
                    case "encryption_ok":
                        // encryption_ok <base64 salt>: the session key is derived from the password and this salt
                        byte[] salt;
                        try
                        {
                            salt = Convert.FromBase64String(dataReceivedParts.Length >= 2 ? dataReceivedParts[1].Trim() : "");
                        }
                        catch (FormatException)
                        {
                            salt = [];
                        }
                        if (salt.Length != Aes256Helper.SALT_SIZE)
                        {
                            actuallyEncrypting = false;
                            Task.Run(() => Interaction.MsgBox("Remote side uses an old LPH version with an incompatible encryption. This session will be NOT encrypted, update LPH on the remote side!", MsgBoxStyle.Exclamation, "Tsu-k Interruptive Window"));
                            break;
                        }
                        AesKey = Aes256Helper.DeriveKey(password, salt);
                        actuallyEncrypting = true;
                        Task.Run(() => Interaction.MsgBox("Remote side accepted encryption. This means, that nobody could see this session's payload.", MsgBoxStyle.Information, "Tsu-k Interruptive Window"));
                        Task.Run(() => Write("k:" + password));
                        break;
                    case "encryption_error":
                        actuallyEncrypting = false;
                        Task.Run(() => Interaction.MsgBox("Remote side refused to use encryption. This session will be NOT encrypted and anybody could possibly see your drawing process!", MsgBoxStyle.Exclamation, "Tsu-k Interruptive Window"));
                        break;
                    case "auth_error_password":
                        Task.Run(() => Interaction.MsgBox("Failed to connect due to incorrect password", MsgBoxStyle.Critical, "Tsu-k Interruptive Window"));
                        break;
                    case "auth_error_login_unknown":
                        Task.Run(() => Interaction.MsgBox("Failed to connect due to unknown login", MsgBoxStyle.Critical, "Tsu-k Interruptive Window"));
                        break;
                    case "keep_alive_remote_copybook_drawing":
                        Debug.WriteLine("Received a remote keep alive (from the Viewer)");
                        keepaliveStopWatch?.Restart();
                        break;
                    default:
                        Debug.WriteLine("Unknown packet name: " + dataReceivedParts[0].Trim());
                        break;
                }
            }
        }
        public void SetupTNet()
        {
            // measure time because whyn't?
            Stopwatch stopwatch = Stopwatch.StartNew();
            string[] config = File.ReadAllLines("tetronet.txt");
            // check config header
            if (config[0] != "tetronet")
            {
                TetronetCorruptedConfigMessage();
                return;
            }
            // parse modem setup data
            if (config[1] == "virtual")
            {
                DebugWriter.WriteDebug("Switching modes: tetronet will be using Virtual Modem to connect");
                Modem = TetronetConnection.CreateVirtualModem(config[2], rawWs: config[3] == "websocket");
                CHUNK_SIZE = 8000;
            }
            else if (config[1] == "ciocil")
            {
                DebugWriter.WriteDebug("Switching modes: tetronet will be using Low Latency Physical Modem to connect");
                if (config[3] == "udp")
                {
                    Modem = new LowLatencyPhysicalModem(config[2], 0, L1Types.L1_INET_UDP, false);
                }
                else
                {
                    Modem = new LowLatencyPhysicalModem(config[2].Split(' ')[0], int.Parse(config[2].Split(' ')[1]), config[3] == "serport" ? L1Types.L1_SERIAL : L1Types.L1_INET_TCP, true);
                }
                CHUNK_SIZE = 1024;
            }
            else
            {
                TetronetCorruptedConfigMessage();
                return;
            }
            UnameResolver = new(config[4]);
            // connect the modem to the tetronet
            Modem.Dial();
            Stopwatch stopwatchConnection = Stopwatch.StartNew();
            while (!Modem.IsModemConnected || Modem.LocalModemAddress == null) { }
            File.WriteAllText("ci_address_editor.txt", Modem.LocalModemAddress.ToString());
            DebugWriter.WriteDebug($"Setup tetronet took {stopwatch.ElapsedMilliseconds}ms to complete and handshake took {(double)stopwatchConnection.ElapsedTicks / stopwatch.ElapsedTicks * 100}% of that time");
        }
        private static void TetronetCorruptedConfigMessage()
        {
            MessageBox.Show("Failed to connect to the Tetronet: tetronet.txt configuration file is invalid or damaged.", "Tsu-k Interruptive Window", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void button24_Click(object sender, EventArgs e)
        {
            instrument = SelectedInstrument.Triangle;
        }
    }
}

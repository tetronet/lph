using ModemAPI;

namespace LPH_Edit_Viewer;

internal static class TetronetConnection
{
    public static VirtualModem CreateVirtualModem(string endpoint, bool rawWs)
    {
        if (!rawWs) return new VirtualModem(endpoint, new());

        string[] credentials;
        try
        {
            credentials = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "auth.txt"));
        }
        catch (FileNotFoundException)
        {
            return new VirtualModem(endpoint, new(), rawWs: true);
        }

        if (credentials is not [ { Length: > 0 } login, { Length: > 0 } password ])
            throw new InvalidDataException("auth.txt must contain two nonempty lines: login and password.");

        return new VirtualModem(endpoint, new(), rawWs: true, login: login, password: password);
    }
}

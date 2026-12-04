namespace Ssh.App;

/// <summary>What a file tab should do about its connection (PLAN.md 7.1).</summary>
public enum FilesState
{
    Connected,
    Waiting,
    Reopen,
    Gone,
}

public static class FilesConnection
{
    public static FilesState Next(bool filesOpen, bool terminalClosed, bool terminalConnected, bool sameServer)
    {
        if (filesOpen)
        {
            return FilesState.Connected;
        }

        if (terminalClosed)
        {
            return FilesState.Gone;
        }

        if (!terminalConnected)
        {
            return FilesState.Waiting;
        }

        return sameServer ? FilesState.Reopen : FilesState.Gone;
    }
}

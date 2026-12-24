using System.IO;

namespace Ssh.App;

public enum PathKind
{
    Local,
    Relative,
    Network,
    Device,
}

/// <summary>Classifies a key or font path before anything opens it.</summary>
public static class PathKinds
{
    public static PathKind Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string value = path.Trim();

        // Windows reads '/' and '\' alike here: "/\server\share" is a share
        // and "//?/C:/x" a device path, so every position of the prefix
        // accepts either separator. "\??\C:\x" is a device path as well.
        if (value.Length >= 2 && IsSeparator(value[0]) && IsSeparator(value[1]))
        {
            return value.Length >= 4 && value[2] is '?' or '.' && IsSeparator(value[3])
                ? PathKind.Device
                : PathKind.Network;
        }

        if (value.Length >= 4 && IsSeparator(value[0]) && value[1] == '?' && value[2] == '?' && IsSeparator(value[3]))
        {
            return PathKind.Device;
        }

        if (value.StartsWith('~') || Path.IsPathRooted(value))
        {
            return PathKind.Local;
        }

        return PathKind.Relative;
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';
}

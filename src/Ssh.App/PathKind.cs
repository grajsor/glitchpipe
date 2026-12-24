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

        if (NamesDevice(value))
        {
            return PathKind.Device;
        }

        if (value.StartsWith('~') || Path.IsPathRooted(value))
        {
            return PathKind.Local;
        }

        return PathKind.Relative;
    }

    /// <summary>
    /// Whether the file's name is a device's (<c>COM1</c>, <c>NUL:</c>), by this
    /// Windows' own rule: Windows 11 has <c>COM1</c> only without a folder,
    /// <c>NUL</c> in every folder, and <c>con.pem</c> is a file. The name is
    /// asked about in place of the path, and without a "~", for which
    /// GetFullPath would ask the disk.
    /// </summary>
    private static bool NamesDevice(string value)
    {
        string name = Path.GetFileName(value);
        if (name.Length is 0 or > 255 || name.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        string asked = name.Replace('~', '_');
        return Path.GetFullPath(name.Length == value.Length ? asked : @"C:\" + asked).StartsWith(@"\\.\", StringComparison.Ordinal);
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';
}

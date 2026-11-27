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
        if (value.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            value.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return PathKind.Device;
        }

        if (value.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.StartsWith("//", StringComparison.Ordinal))
        {
            return PathKind.Network;
        }

        if (value.StartsWith('~') || Path.IsPathRooted(value))
        {
            return PathKind.Local;
        }

        return PathKind.Relative;
    }
}

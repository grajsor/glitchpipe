using System.Buffers;

namespace Ssh.App;

/// <summary>The names Windows cannot hold (PLAN.md 7.1). The reason, or null when the name is fine.</summary>
public static class FileNames
{
    private static readonly SearchValues<char> Forbidden = SearchValues.Create("\\/:*?\"<>|");

    /// <summary>Windows drops a dot or a space at the end of a path, so such a name would open its neighbour without it.</summary>
    internal static string? LeadsToNeighbour(string name) =>
        name.EndsWith('.') || name.EndsWith(' ') ? "the name ends with a dot or a space" : null;

    public static string? WindowsProblem(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "the name is empty";
        }

        if (name is "." or "..")
        {
            return "the name is a folder";
        }

        if (name.AsSpan().IndexOfAny(Forbidden) >= 0)
        {
            return "the name has a character Windows cannot hold";
        }

        foreach (char character in name)
        {
            if (char.IsControl(character))
            {
                return "the name has a control character";
            }
        }

        if (LeadsToNeighbour(name) is { } neighbour)
        {
            return neighbour;
        }

        if (IsReserved(name))
        {
            return "the name is reserved by Windows";
        }

        return null;
    }

    private static bool IsReserved(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        stem = stem.Replace('¹', '1')
            .Replace('²', '2')
            .Replace('³', '3');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }
}

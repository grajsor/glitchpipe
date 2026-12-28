using System.Collections.Concurrent;

namespace Ssh.App;

/// <summary>
/// The keys accepted for servers that had another one, kept until the app ends (PLAN.md 2.1). Nothing secret goes to
/// such a server by itself until the user has let something go there. Each is a <see cref="Session.HostKeyId"/>, so a
/// yes for one server does not count for another with the same key.
/// </summary>
internal static class NewHostKeys
{
    private static readonly ConcurrentDictionary<string, bool> Held = new(StringComparer.Ordinal);

    /// <summary>A key the user already trusted stays trusted, as without a file to save it in it is accepted at every connect.</summary>
    public static void Note(string key) => _ = Held.TryAdd(key, true);

    public static bool Holds(string key) => Held.TryGetValue(key, out bool held) && held;

    /// <summary>Does nothing for a key that is not held.</summary>
    public static void Trust(string key) => _ = Held.TryUpdate(key, false, true);
}

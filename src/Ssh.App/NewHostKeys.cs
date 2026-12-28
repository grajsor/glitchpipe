using System.Collections.Concurrent;

namespace Ssh.App;

/// <summary>
/// The keys accepted for servers that had another one, until the app ends (PLAN.md 2.1). One is held until the user has
/// let something go to it: until then nothing secret goes there by itself. Each is a <see cref="Session.HostKeyId"/>,
/// so a yes for one server is none for another that shows the same key.
/// </summary>
internal static class NewHostKeys
{
    private static readonly ConcurrentDictionary<string, bool> Held = new(StringComparer.Ordinal);

    /// <summary>Accepted just now. One that the user has trusted already stays trusted: without a file to save it in it is accepted at every connect.</summary>
    public static void Note(string key) => _ = Held.TryAdd(key, true);

    public static bool Holds(string key) => Held.TryGetValue(key, out bool held) && held;

    /// <summary>The user let something go to it. Says nothing about a key that is not held.</summary>
    public static void Trust(string key) => _ = Held.TryUpdate(key, false, true);
}

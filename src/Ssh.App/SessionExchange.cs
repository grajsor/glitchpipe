using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Ssh.App;

/// <summary>The parts a profile export can hold, in the order they are written.</summary>
public enum ProfilePart
{
    Sessions,
    Passwords,
    Settings,
    Keys,
    Commands,
    Layouts,
}

/// <summary>Everything one profile export holds, before it is sealed.</summary>
public sealed record ProfileExport(
    IReadOnlySet<ProfilePart> Parts,
    IReadOnlyList<SavedSession> Sessions,
    IReadOnlyDictionary<string, string> FolderColours,
    IReadOnlyDictionary<string, string>? Passwords,
    AppSettings Settings,
    IReadOnlyList<SavedLayout> Layouts);

/// <summary>
/// What one try of a passphrase costs. With memory it is Argon2id (RFC 9106, one
/// lane), which a graphics card cannot try many of at once; without, PBKDF2-SHA256,
/// as files up to version 3 have it.
/// </summary>
public readonly record struct KeyCost(int Iterations, int MemoryKib);

/// <summary>
/// What an export file holds encrypted: AES-256-GCM under a key
/// derived from the export passphrase (<see cref="KeyCost"/>). <see cref="Decrypt"/>
/// throws <see cref="CryptographicException"/> for a wrong passphrase or a
/// damaged file; the two cannot be told apart, by design of GCM.
/// </summary>
public sealed class SessionSecrets
{
    internal SessionSecrets(int version, KeyCost cost, byte[] salt, byte[] nonce, byte[] tag, byte[] data)
    {
        Version = version;
        Cost = cost;
        Salt = salt;
        Nonce = nonce;
        Tag = tag;
        Data = data;
    }

    internal int Version { get; }

    internal KeyCost Cost { get; }

    internal byte[] Salt { get; }

    internal byte[] Nonce { get; }

    internal byte[] Tag { get; }

    internal byte[] Data { get; }

    /// <summary>Credential targets (<c>user@host[:port]</c>, <c>proxy:user@host:port</c>) to passwords.</summary>
    public IReadOnlyDictionary<string, string> Decrypt(string passphrase)
    {
        byte[] plainBytes = DecryptBytes(passphrase);
        try
        {
            PasswordsJson? passwords;
            try
            {
                passwords = JsonSerializer.Deserialize<PasswordsJson>(plainBytes, SavedSessionStore.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new CryptographicException("the passwords in the file are damaged", ex);
            }

            return passwords?.Passwords is { } map
                ? Clean(map)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    /// <summary>The decrypted bytes of whatever this block seals; the caller zeroes them.</summary>
    internal byte[] DecryptBytes(string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        byte[] key = SessionExchange.DeriveKey(passphrase, Salt, Cost);
        byte[] plain = new byte[Data.Length];
        try
        {
            using var aes = new AesGcm(key, SessionExchange.TagSize);
            aes.Decrypt(Nonce, Data, Tag, plain, SessionExchange.AssociatedDataFor(Version));
            return plain;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plain);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// The map as the app keeps it: one entry per target whatever the case,
    /// the last one winning, and no null value. A crafted file must not turn
    /// into an exception the import does not catch (vetting H-3).
    /// </summary>
    private static Dictionary<string, string> Clean(Dictionary<string, string> map)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string target, string? password) in map)
        {
            if (password is { Length: > 0 })
            {
                result[target] = password;
            }
        }

        return result;
    }

    internal sealed class PasswordsJson
    {
        public Dictionary<string, string>? Passwords { get; init; }
    }
}

/// <summary>An export file as read: its sessions and, when it has any, its encrypted passwords.</summary>
public sealed record SessionExchangeFile(IReadOnlyList<ImportCandidate> Candidates, SessionSecrets? Secrets, DateTimeOffset? Exported)
{
    public int Version { get; init; }

    public SessionSecrets? Sealed { get; init; }

    public IReadOnlySet<ProfilePart> Parts { get; init; } = new HashSet<ProfilePart>();

    public IReadOnlyDictionary<string, string> FolderColours { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string>? Passwords { get; init; }

    public JsonObject? Settings { get; init; }

    public IReadOnlyList<SavedLayout> Layouts { get; init; } = [];
}

/// <summary>
/// The file Export writes and Import reads (PLAN.md 4.3): sealed whole, version 4,
/// <c>{"format":"shh-sessions","version":4,"exported":…,"sealed":{…}}</c>.
/// Version 3, sealed under PBKDF2, and version 2, whose passwords alone are
/// encrypted (<c>secrets</c>), are still read.
/// </summary>
public static class SessionExchange
{
    public const string Format = "shh-sessions";
    public const int ProfileVersion = 4;

    /// <summary>The oldest version read, which <see cref="Write"/> makes for the tests; an export is a <see cref="ProfileVersion"/>.</summary>
    public const int Version = 2;
    private const int Pbkdf2ProfileVersion = 3;

    /// <summary>What <see cref="Write"/> takes when a test names no other count.</summary>
    public const int Iterations = 600_000;
    public const int MinPassphrase = 8;

    /// <summary>True when any part of a profile (not only sessions and their passwords) is ticked.</summary>
    public static bool IsProfile(IReadOnlySet<ProfilePart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return parts.Any(part => part is not (ProfilePart.Sessions or ProfilePart.Passwords));
    }

    /// <summary>What an export costs to open: 64 MiB, three passes, about 0.4 s.</summary>
    public static KeyCost ProfileCost { get; } = new(Iterations: 3, MemoryKib: 64 * 1024);

    /// <summary>Writes a whole profile as a sealed file; the tests seal it at the least cost.</summary>
    public static string WriteProfile(ProfileExport export, string passphrase, DateTimeOffset exported, KeyCost? cost = null)
    {
        ArgumentNullException.ThrowIfNull(export);
        if (export.Parts.Count == 0)
        {
            throw new ArgumentException("a profile export holds at least one part", nameof(export));
        }

        if (export.Parts.Contains(ProfilePart.Passwords) && !export.Parts.Contains(ProfilePart.Sessions))
        {
            throw new ArgumentException("saved passwords need the sessions part", nameof(export));
        }

        if (passphrase is null || passphrase.Length < MinPassphrase)
        {
            throw new ArgumentException($"the passphrase must be at least {MinPassphrase} characters", nameof(passphrase));
        }

        return Seal(InnerText(export), passphrase, exported, cost ?? ProfileCost);
    }

    /// <summary>Decrypts a sealed file and reads its inner object.</summary>
    public static SessionExchangeFile Open(SessionExchangeFile file, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(passphrase);
        if (file.Sealed is null)
        {
            throw new ArgumentException("the export file is not sealed", nameof(file));
        }

        byte[] plain = file.Sealed.DecryptBytes(passphrase);
        string inner;
        try
        {
            inner = Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        return ParseInner(inner, file.Exported) with { Version = file.Version };
    }

    /// <summary>The inner JSON object a profile export seals.</summary>
    internal static string InnerText(ProfileExport export)
    {
        ArgumentNullException.ThrowIfNull(export);
        var parts = new JsonArray();
        foreach (ProfilePart part in Enum.GetValues<ProfilePart>())
        {
            if (export.Parts.Contains(part))
            {
                parts.Add(PartName(part));
            }
        }

        var root = new JsonObject { ["parts"] = parts };
        if (export.Parts.Contains(ProfilePart.Sessions))
        {
            var sessions = new JsonArray();
            var colours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (SavedSession session in export.Sessions)
            {
                SavedSession normalized = session.Normalized();
                sessions.Add(JsonSerializer.SerializeToNode(SavedSessionStore.ToSessionJson(normalized), SavedSessionStore.JsonOptions));
                if (normalized.Folder.Length > 0 &&
                    export.FolderColours.TryGetValue(normalized.Folder, out string? colour) &&
                    colour is { Length: > 0 } &&
                    SessionColours.IsValid(colour))
                {
                    colours[normalized.Folder] = colour;
                }
            }

            root["sessions"] = sessions;
            if (colours.Count > 0)
            {
                root["folderColours"] = JsonSerializer.SerializeToNode(colours, SavedSessionStore.JsonOptions);
            }
        }

        if (export.Parts.Contains(ProfilePart.Passwords))
        {
            var passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (export.Passwords is not null)
            {
                foreach ((string target, string password) in export.Passwords)
                {
                    if (password is { Length: > 0 })
                    {
                        passwords[target] = password;
                    }
                }
            }

            root["passwords"] = JsonSerializer.SerializeToNode(passwords, SavedSessionStore.JsonOptions);
        }

        if (export.Parts.Contains(ProfilePart.Settings) ||
            export.Parts.Contains(ProfilePart.Keys) ||
            export.Parts.Contains(ProfilePart.Commands))
        {
            HashSet<string> allowed = new(StringComparer.Ordinal);
            foreach (ProfilePart part in export.Parts)
            {
                allowed.UnionWith(AppSettings.NamesOf(part));
            }

            var settings = new JsonObject();
            foreach ((string name, JsonNode? value) in export.Settings.ToJsonObject())
            {
                if (allowed.Contains(name) && !AppSettings.IsEmptyList(name, value))
                {
                    settings[name] = value?.DeepClone();
                }
            }

            root["settings"] = settings;
        }

        if (export.Parts.Contains(ProfilePart.Layouts))
        {
            JsonObject layouts = JsonNode.Parse(SavedLayouts.ToText(export.Layouts))!.AsObject();
            root["layouts"] = layouts["layouts"]?.DeepClone() ?? new JsonArray();
        }

        return root.ToJsonString(SavedSessionStore.JsonOptions);
    }

    /// <summary>Seals inner JSON in an envelope.</summary>
    internal static string Seal(string inner, string passphrase, DateTimeOffset exported, KeyCost cost)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(passphrase);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] plain = Encoding.UTF8.GetBytes(inner);
        byte[] key = DeriveKey(passphrase, salt, cost);
        byte[] data = new byte[plain.Length];
        byte[] tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, data, tag, AssociatedDataFor(ProfileVersion));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }

        var envelope = new ExchangeJson
        {
            Format = Format,
            Version = ProfileVersion,
            Exported = exported,
            Sealed = new SecretsJson
            {
                Kdf = Argon2id,
                MemoryKib = cost.MemoryKib,
                Iterations = cost.Iterations,
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
                Tag = Convert.ToBase64String(tag),
                Data = Convert.ToBase64String(data),
            },
        };
        return JsonSerializer.Serialize(envelope, SavedSessionStore.JsonOptions);
    }

    /// <summary>Reads a decrypted inner object and checks every rule before anything is used.</summary>
    internal static SessionExchangeFile ParseInner(string inner, DateTimeOffset? exported)
    {
        ArgumentNullException.ThrowIfNull(inner);
        const string mismatch = "the export file's parts do not match what it holds";
        const string tooLarge = "the export file's settings are larger than settings.json can be";
        JsonObject root;
        try
        {
            // A repeated name is refused here, not by the first read of it,
            // which threw outside every catch (review F067).
            root = JsonNode.Parse(inner, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new InvalidDataException(mismatch);

            // Half a character, written as \ud83d alone: JSON takes it and .NET
            // does not. Every text is read once here, so that none throws below;
            // a session's by CandidateOf, which refuses that session alone.
            foreach ((string name, JsonNode? node) in root)
            {
                if (name != "sessions")
                {
                    _ = node?.ToJsonString();
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException(mismatch, ex);
        }

        if (root["parts"] is not JsonArray partsArray || partsArray.Count == 0)
        {
            throw new InvalidDataException(mismatch);
        }

        HashSet<ProfilePart> parts = [];
        foreach (JsonNode? node in partsArray)
        {
            if (node is not JsonValue value ||
                !value.TryGetValue<string>(out string? name) ||
                !TryPart(name, out ProfilePart part) ||
                !parts.Add(part))
            {
                throw new InvalidDataException(mismatch);
            }
        }

        bool hasSessions = root.ContainsKey("sessions");
        bool hasPasswords = root.ContainsKey("passwords");
        bool hasSettings = root.ContainsKey("settings");
        bool hasLayouts = root.ContainsKey("layouts");
        bool anySettingsPart =
            parts.Contains(ProfilePart.Settings) ||
            parts.Contains(ProfilePart.Keys) ||
            parts.Contains(ProfilePart.Commands);
        if (hasSessions != parts.Contains(ProfilePart.Sessions) ||
            (root.ContainsKey("folderColours") && !parts.Contains(ProfilePart.Sessions)) ||
            hasPasswords != parts.Contains(ProfilePart.Passwords) ||
            hasSettings != anySettingsPart ||
            hasLayouts != parts.Contains(ProfilePart.Layouts) ||
            (parts.Contains(ProfilePart.Passwords) && !parts.Contains(ProfilePart.Sessions)))
        {
            throw new InvalidDataException(mismatch);
        }

        JsonObject? filteredSettings = null;
        if (hasSettings)
        {
            if (root["settings"] is not JsonObject settings)
            {
                throw new InvalidDataException(mismatch);
            }

            if (Encoding.UTF8.GetByteCount(settings.ToJsonString()) > AppSettings.MaxFileBytes)
            {
                throw new InvalidDataException(tooLarge);
            }

            HashSet<string> allowed = new(StringComparer.Ordinal);
            foreach (ProfilePart part in parts)
            {
                allowed.UnionWith(AppSettings.NamesOf(part));
            }

            filteredSettings = new JsonObject();
            foreach ((string name, JsonNode? value) in settings)
            {
                if (allowed.Contains(name))
                {
                    filteredSettings[name] = value?.DeepClone();
                }
            }
        }

        IReadOnlyList<SavedLayout> layouts = [];
        if (hasLayouts)
        {
            if (root["layouts"] is not JsonArray layoutsArray)
            {
                throw new InvalidDataException(mismatch);
            }

            if (layoutsArray.Count > SavedLayouts.MaxLayouts)
            {
                throw new InvalidDataException($"the export file has more than {SavedLayouts.MaxLayouts} layouts");
            }

            var wrapped = new JsonObject
            {
                ["version"] = 1,
                ["layouts"] = layoutsArray.DeepClone(),
            };
            List<SavedLayout> parsed = SavedLayouts.Parse(wrapped.ToJsonString(SavedSessionStore.JsonOptions))
                ?? throw new InvalidDataException(mismatch);
            List<SavedLayout> kept = [];
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (SavedLayout layout in parsed)
            {
                string name = layout.Name.Trim();
                if (SavedLayouts.NameError(name) is not null || !names.Add(name))
                {
                    continue;
                }

                kept.Add(layout with { Name = name });
            }

            layouts = kept;
        }

        List<ImportCandidate> candidates = [];
        if (hasSessions)
        {
            if (root["sessions"] is not JsonArray sessionsArray)
            {
                throw new InvalidDataException(mismatch);
            }

            if (sessionsArray.Count > SavedSessionStore.MaxSessions)
            {
                throw new InvalidDataException($"the export file has more than {SavedSessionStore.MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} sessions");
            }

            candidates.AddRange(sessionsArray.Select(CandidateOf));
        }

        var folderColours = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root["folderColours"] is { } coloursNode)
        {
            if (coloursNode is not JsonObject colours)
            {
                throw new InvalidDataException(mismatch);
            }

            if (colours.Count > SavedSessionStore.MaxSessions)
            {
                throw new InvalidDataException($"the export file has more than {SavedSessionStore.MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} folder colours");
            }

            foreach ((string folder, JsonNode? node) in colours)
            {
                if (node is JsonValue value &&
                    value.TryGetValue<string>(out string? colour) &&
                    colour is { Length: > 0 } &&
                    SessionColours.IsValid(colour))
                {
                    folderColours[folder] = colour;
                }
            }
        }

        Dictionary<string, string>? passwords = null;
        if (hasPasswords)
        {
            if (root["passwords"] is not JsonObject passwordObject)
            {
                throw new InvalidDataException(mismatch);
            }

            passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string target, JsonNode? node) in passwordObject)
            {
                if (node is JsonValue value &&
                    value.TryGetValue<string>(out string? password) &&
                    password is { Length: > 0 })
                {
                    passwords[target] = password;
                }
            }
        }

        return new SessionExchangeFile(candidates, null, exported)
        {
            Version = ProfileVersion,
            Parts = parts,
            FolderColours = folderColours,
            Passwords = passwords,
            Settings = filteredSettings,
            Layouts = layouts,
        };
    }

    /// <summary>One session of a file, read by itself: one that cannot be read is a refused row, with its place and name (PLAN.md 4.3).</summary>
    private static ImportCandidate CandidateOf(JsonNode? node, int index)
    {
        string? reason;
        try
        {
            if (node?.Deserialize<SavedSessionStore.SessionJson>(SavedSessionStore.JsonOptions) is { } json)
            {
                return new ImportCandidate(SavedSessionStore.SessionOf(json).WithUnknownOf(null), []) { Whole = true };
            }

            reason = "not a session";
        }
        catch (JsonException ex)
        {
            reason = ex.Path is { Length: > 2 } path
                ? $"{SessionImport.Shown(path[2..])} is not a value this version reads"
                : "not a session";
        }
        catch (InvalidOperationException)
        {
            reason = "it has a text with half a character"; // \ud83d alone: JSON takes it, .NET does not
        }

        string name = string.Empty;
        try
        {
            if (node?.Deserialize<NameJson>(SavedSessionStore.JsonOptions)?.Name is { ValueKind: JsonValueKind.String } text)
            {
                name = text.GetString()!.Trim();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // It has no name to show; its place says which one it is.
        }

        return new ImportCandidate(
            new SavedSession { Name = name }, [], SavedSessionStore.SessionPlace(index + 1, SessionImport.Shown(name)) + reason);
    }

    private sealed class NameJson
    {
        public JsonElement? Name { get; init; }
    }

    private static string PartName(ProfilePart part) => part switch
    {
        ProfilePart.Sessions => "sessions",
        ProfilePart.Passwords => "passwords",
        ProfilePart.Settings => "settings",
        ProfilePart.Keys => "keys",
        ProfilePart.Commands => "commands",
        ProfilePart.Layouts => "layouts",
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    private static bool TryPart(string? name, out ProfilePart part)
    {
        switch (name)
        {
            case "sessions": part = ProfilePart.Sessions; return true;
            case "passwords": part = ProfilePart.Passwords; return true;
            case "settings": part = ProfilePart.Settings; return true;
            case "keys": part = ProfilePart.Keys; return true;
            case "commands": part = ProfilePart.Commands; return true;
            case "layouts": part = ProfilePart.Layouts; return true;
            default: part = default; return false;
        }
    }

    /// <summary>Bounds for a file's iteration count: below is too weak to trust, above is a stall.</summary>
    public const int MinIterations = 100_000;
    public const int MaxIterations = 1_000_000;

    /// <summary>The same for Argon2id: the least that is still advised, and what takes a second or two and 128 MiB.</summary>
    public static KeyCost MinCost { get; } = new(Iterations: 2, MemoryKib: 19 * 1024);
    public static KeyCost MaxCost { get; } = new(Iterations: 4, MemoryKib: 128 * 1024);

    /// <summary>An export file larger than this is not read.</summary>
    public const long MaxFileBytes = 4 * 1024 * 1024;

    internal const int TagSize = 16;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int KeySize = 32;
    private const string Pbkdf2 = "pbkdf2-sha256";
    private const string Argon2id = "argon2id";

    /// <summary>A version 2 file's, for <see cref="Write"/>'s <see cref="Encrypt"/> and the tests.</summary>
    internal static byte[] AssociatedData { get; } = AssociatedDataFor(Version);

    /// <summary>Each file version has its own AAD; an older file's secrets keep decrypting.</summary>
    internal static byte[] AssociatedDataFor(int version) => Encoding.UTF8.GetBytes($"{Format}/{version}");

    /// <summary>
    /// A version 2 file's text. The app writes none any more: this makes the older files the tests read.
    /// With <paramref name="passwords"/> (credential target to
    /// password) and a <paramref name="passphrase"/>, the passwords go in
    /// <c>secrets</c>, encrypted.
    /// </summary>
    public static string Write(
        IReadOnlyList<SavedSession> sessions,
        IReadOnlyDictionary<string, string>? passwords,
        string? passphrase,
        DateTimeOffset exported,
        int iterations = Iterations)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        SecretsJson? secrets = null;
        if (passwords is not null)
        {
            if (passphrase is null || passphrase.Length < MinPassphrase)
            {
                throw new ArgumentException($"the passphrase must be at least {MinPassphrase} characters", nameof(passphrase));
            }

            secrets = Encrypt(passwords, passphrase, iterations);
        }

        var file = new ExchangeJson
        {
            Format = Format,
            Version = Version,
            Exported = exported,
            Sessions = new JsonArray([.. sessions.Select(session =>
                JsonSerializer.SerializeToNode(SavedSessionStore.ToSessionJson(session.Normalized()), SavedSessionStore.JsonOptions))]),
            Secrets = secrets,
        };
        return JsonSerializer.Serialize(file, SavedSessionStore.JsonOptions);
    }

    /// <summary>Writes through a unique temporary file, so a failed write leaves no half file.</summary>
    public static void WriteFile(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(text);

        // ReadFile's own limit: never a file Import then refuses (review F069).
        if (Encoding.UTF8.GetByteCount(text) > MaxFileBytes)
        {
            throw new InvalidDataException("the export would be larger than an export file can be · leave some parts out");
        }

        SafeFile.WriteAllText(path, text);
    }

    public static SessionExchangeFile ReadFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
        {
            throw new InvalidDataException($"{info.Name} is larger than an export file can be");
        }

        return Read(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>Throws <see cref="InvalidDataException"/> when the text is not an export file this version reads.</summary>
    public static SessionExchangeFile Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ExchangeJson? file;
        try
        {
            file = JsonSerializer.Deserialize<ExchangeJson>(text, SavedSessionStore.JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("not an shh export file (it is not valid JSON)", ex);
        }

        if (file is null || !string.Equals(file.Format, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException("not an shh export file");
        }

        if (file.Version == 1)
        {
            throw new InvalidDataException($"the export file is from a version before the first release; this app reads versions {Version} to {ProfileVersion}");
        }

        if (file.Version is < Version or > ProfileVersion)
        {
            throw new InvalidDataException($"the export file is version {file.Version}; this app reads versions {Version} to {ProfileVersion}");
        }

        if (file.Version >= Pbkdf2ProfileVersion)
        {
            if (file.Sealed is null)
            {
                throw new InvalidDataException("the export file is damaged");
            }

            return new SessionExchangeFile([], null, file.Exported)
            {
                Version = file.Version,
                Sealed = ParseSecrets(file.Sealed, file.Version, "the export file is damaged"),
            };
        }

        if (file.Sessions is null)
        {
            throw new InvalidDataException("the export file has no sessions");
        }

        if (file.Sessions.Count > SavedSessionStore.MaxSessions)
        {
            throw new InvalidDataException($"the export file has more than {SavedSessionStore.MaxSessions.ToString("N0", CultureInfo.InvariantCulture)} sessions");
        }

        return new SessionExchangeFile([.. file.Sessions.Select(CandidateOf)], file.Secrets is null ? null : ParseSecrets(file.Secrets, file.Version, "the passwords in the export file are damaged"), file.Exported)
        {
            Version = file.Version,
            Parts = file.Secrets is null
                ? new HashSet<ProfilePart> { ProfilePart.Sessions }
                : new HashSet<ProfilePart> { ProfilePart.Sessions, ProfilePart.Passwords },
        };
    }

    internal static byte[] DeriveKey(string passphrase, byte[] salt, int iterations) =>
        DeriveKey(passphrase, salt, new KeyCost(iterations, MemoryKib: 0));

    internal static byte[] DeriveKey(string passphrase, byte[] salt, KeyCost cost)
    {
        byte[] secret = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            if (cost.MemoryKib == 0)
            {
                return Rfc2898DeriveBytes.Pbkdf2(secret, salt, cost.Iterations, HashAlgorithmName.SHA256, KeySize);
            }

            var argon2 = new Argon2BytesGenerator();
            argon2.Init(new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Parameters.Version13)
                .WithMemoryAsKB(cost.MemoryKib)
                .WithIterations(cost.Iterations)
                .WithParallelism(1)
                .WithSalt(salt)
                .Build());
            byte[] key = new byte[KeySize];
            _ = argon2.GenerateBytes(secret, key);
            return key;
        }
        catch (OutOfMemoryException ex)
        {
            throw new InvalidDataException($"not enough memory: the passphrase needs {cost.MemoryKib / 1024} MB for a moment", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>A version 2 file's passwords, for <see cref="Write"/> alone.</summary>
    private static SecretsJson Encrypt(IReadOnlyDictionary<string, string> passwords, string passphrase, int iterations, int version = Version)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
            new SessionSecrets.PasswordsJson { Passwords = new Dictionary<string, string>(passwords) },
            SavedSessionStore.JsonOptions);
        byte[] key = DeriveKey(passphrase, salt, iterations);
        byte[] data = new byte[plain.Length];
        byte[] tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, data, tag, AssociatedDataFor(version));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }

        return new SecretsJson
        {
            Kdf = Pbkdf2,
            Iterations = iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(data),
        };
    }

    private static SessionSecrets ParseSecrets(SecretsJson json, int version, string damaged)
    {
        bool argon2 = version > Pbkdf2ProfileVersion;
        var cost = new KeyCost(json.Iterations, argon2 ? json.MemoryKib : 0);
        bool supported = argon2
            ? cost.Iterations >= MinCost.Iterations && cost.Iterations <= MaxCost.Iterations &&
              cost.MemoryKib >= MinCost.MemoryKib && cost.MemoryKib <= MaxCost.MemoryKib
            : cost.Iterations is >= MinIterations and <= MaxIterations;
        if (!supported || !string.Equals(json.Kdf, argon2 ? Argon2id : Pbkdf2, StringComparison.Ordinal))
        {
            throw new InvalidDataException(damaged);
        }

        try
        {
            byte[] salt = Convert.FromBase64String(json.Salt ?? string.Empty);
            byte[] nonce = Convert.FromBase64String(json.Nonce ?? string.Empty);
            byte[] tag = Convert.FromBase64String(json.Tag ?? string.Empty);
            byte[] data = Convert.FromBase64String(json.Data ?? string.Empty);
            if (salt.Length != SaltSize || nonce.Length != NonceSize || tag.Length != TagSize)
            {
                throw new InvalidDataException(damaged);
            }

            return new SessionSecrets(version, cost, salt, nonce, tag, data);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException(damaged, ex);
        }
    }

    private sealed class ExchangeJson
    {
        public string? Format { get; init; }

        public int Version { get; init; }

        public DateTimeOffset? Exported { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonArray? Sessions { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SecretsJson? Secrets { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SecretsJson? Sealed { get; init; }
    }

    private sealed class SecretsJson
    {
        public string? Kdf { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int MemoryKib { get; init; }

        public int Iterations { get; init; }

        public string? Salt { get; init; }

        public string? Nonce { get; init; }

        public string? Tag { get; init; }

        public string? Data { get; init; }
    }
}

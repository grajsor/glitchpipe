using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ssh.App;

/// <summary>How often the app checks for an update while it runs (PLAN.md Updates).</summary>
public enum CheckEvery
{
    Hour,
    HalfDay,
    Day,
    Week,
    Never,
}

public enum NotOfferedKind
{
    UpToDate,
    NotSigned,
    BadSignature,
    DevBuild,
    NoKey,
    NoRelease,

    /// <summary>A newer signed release is out and was not downloaded: the user is asked first (PLAN.md Updates).</summary>
    Available,
    Other,
}

public enum VersionNoteKind
{
    Plain,
    UpToDate,
    Link,
    Warning,
}

/// <summary>What the latest release is and whether it is offered (PLAN.md Updates).</summary>
public sealed record UpdateOffer(
    string? Tag,
    string? ExeUrl,
    string? SigUrl,
    string? PageUrl,
    string Reason,
    NotOfferedKind Kind = NotOfferedKind.Other,
    string? Latest = null);

/// <summary>The result of one update check (PLAN.md Updates).</summary>
public abstract record UpdateResult
{
    /// <summary>A signed newer release is downloaded and verified at <see cref="ExePath"/> with <see cref="Signature"/>.</summary>
    public sealed record Ready(string Tag, string ExePath, string? PageUrl, string Signature) : UpdateResult;

    /// <summary>Nothing is offered, and <see cref="Reason"/> says why.</summary>
    public sealed record NotOffered(string Reason, NotOfferedKind Kind = NotOfferedKind.Other, string? Tag = null) : UpdateResult;

    /// <summary>The check itself failed (network, disk), or the download the user clicked for; <see cref="Message"/> says how.</summary>
    public sealed record Failed(string Message, bool Download = false) : UpdateResult;
}

/// <summary>Finds, downloads and verifies a release (PLAN.md Updates).</summary>
public static class UpdateCheck
{
    private const string ForgejoBase = "https://scm.safehex.se/api/v1/repos/bmr/shh";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>For a server on this PC: a proxy set in the environment would send even that to another machine.</summary>
    private static readonly HttpClient Direct = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(10) };

    private static HttpClient For(string url) => IsOnThisPc(url) ? Direct : Http;

    /// <summary>A release exe is about 80 MB; a larger answer is refused as it streams.</summary>
    private const long MaxDownload = 512L * 1024 * 1024;

    /// <summary>The release JSON and the .sig are a few KB; a larger answer is refused as it streams.</summary>
    private const int MaxMetadata = 1024 * 1024;

    /// <summary>
    /// Picks the release in <paramref name="latestJson"/> when it is a
    /// <c>YYMMDD.N</c> tag newer than <paramref name="current"/> (date, then
    /// number) with both <c>GlitchPipe-&lt;tag&gt;.exe</c> and its <c>.sig</c>, or
    /// else both under the name before, <c>Ssh.App-&lt;tag&gt;.exe</c>.
    /// </summary>
    public static UpdateOffer Choose(string latestJson, string current)
    {
        UpdateOffer noRelease = new(null, null, null, null, "no release", NotOfferedKind.NoRelease);
        try
        {
            using JsonDocument document = JsonDocument.Parse(latestJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("tag_name", out JsonElement tagElement) ||
                tagElement.ValueKind != JsonValueKind.String)
            {
                return noRelease;
            }

            string? tag = tagElement.GetString();
            if (!TryParseTag(tag, out int date, out int number))
            {
                return noRelease;
            }

            if (!TryParseTag(current, out int currentDate, out int currentNumber))
            {
                currentDate = 0;
                currentNumber = 0;
            }

            if (date < currentDate || (date == currentDate && number <= currentNumber))
            {
                return new UpdateOffer(null, null, null, null, "up to date", NotOfferedKind.UpToDate, tag);
            }

            string? pageUrl = null;
            if (root.TryGetProperty("html_url", out JsonElement pageElement) &&
                pageElement.ValueKind == JsonValueKind.String)
            {
                pageUrl = pageElement.GetString();
            }

            var urls = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object ||
                        !asset.TryGetProperty("name", out JsonElement nameElement) ||
                        nameElement.ValueKind != JsonValueKind.String ||
                        !asset.TryGetProperty("browser_download_url", out JsonElement urlElement) ||
                        urlElement.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    urls[nameElement.GetString()!] = urlElement.GetString();
                }
            }

            foreach (string exeName in new[] { $"GlitchPipe-{tag}.exe", $"Ssh.App-{tag}.exe" })
            {
                if (urls.TryGetValue(exeName, out string? exeUrl) && urls.TryGetValue(exeName + ".sig", out string? sigUrl))
                {
                    return new UpdateOffer(tag, exeUrl, sigUrl, pageUrl, "update available");
                }
            }

            return new UpdateOffer(tag, null, null, null, $"{tag} is not signed", NotOfferedKind.NotSigned);
        }
        catch (JsonException)
        {
            return noRelease;
        }
    }

    /// <summary>The note after the version on About's version row (PLAN.md Updates).</summary>
    public static (string Text, VersionNoteKind Kind, string? Detail) VersionNote(UpdateResult? result, bool checking, string? downloading = null)
    {
        if (checking)
        {
            return (downloading is null ? "(checking…)" : $"(downloading {downloading}…)", VersionNoteKind.Plain, null);
        }

        return result switch
        {
            UpdateResult.Ready => ("click to update", VersionNoteKind.Link, null),
            UpdateResult.NotOffered { Kind: NotOfferedKind.Available, Tag: { } tag } =>
                ($"click to download {tag}", VersionNoteKind.Link, null),
            UpdateResult.NotOffered { Kind: NotOfferedKind.UpToDate } => ("(up to date)", VersionNoteKind.UpToDate, null),
            UpdateResult.NotOffered { Kind: NotOfferedKind.NotSigned, Tag: { } tag } =>
                ($"(update {tag} not signed yet)", VersionNoteKind.Plain, null),
            UpdateResult.NotOffered { Kind: NotOfferedKind.BadSignature } refused =>
                ($"(update {refused.Tag} refused: bad signature)", VersionNoteKind.Warning, refused.Reason),
            UpdateResult.Failed failed =>
                (failed.Download ? "(download failed)" : "(couldn't check for updates)", VersionNoteKind.Plain, failed.Message),
            _ => ("", VersionNoteKind.Plain, null),
        };
    }

    /// <summary>A check and its download end by then: a body read that stalls has no other limit (review F037).</summary>
    private static readonly TimeSpan OverallLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Checks the latest release, downloads a newer signed one into
    /// <see cref="UpdatesFolder"/> and verifies it (PLAN.md Updates). With
    /// <paramref name="download"/> off it only says that there is one.
    /// </summary>
    public static async Task<UpdateResult> RunAsync(bool download = true, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(OverallLimit);
        try
        {
            return await RunCoreAsync(download, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UpdateResult.Failed("could not check for updates: it took too long");
        }
    }

    private static async Task<UpdateResult> RunCoreAsync(bool download, CancellationToken cancellationToken)
    {
        string? overrideUrl = ServerSwitch();
        string buildTag = ReleaseTag();
        if (buildTag.Length == 0 && overrideUrl is null)
        {
            return new UpdateResult.NotOffered("dev build: no updates", NotOfferedKind.DevBuild);
        }

        IReadOnlyList<string> keys = PublicKeys();
        if (keys.All(string.IsNullOrWhiteSpace))
        {
            return new UpdateResult.NotOffered("checks are off", NotOfferedKind.NoKey);
        }

        string current = VersionSwitch() ?? buildTag;
        string baseUrl = overrideUrl ?? ForgejoBase;
        string updatesDir = UpdatesFolder();
        try
        {
            using HttpResponseMessage latest = await For(baseUrl)
                .GetAsync($"{baseUrl.TrimEnd('/')}/releases/latest", HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            latest.EnsureSuccessStatusCode();
            string latestJson = await ReadMetadataAsync(latest.Content, cancellationToken).ConfigureAwait(false);
            UpdateOffer offer = Choose(latestJson, current);
            if (offer.Tag is null || offer.ExeUrl is null || offer.SigUrl is null)
            {
                if (offer.Kind == NotOfferedKind.UpToDate && offer.Latest is { } latestTag)
                {
                    // The latest release's download stays: another build sharing updates\ may be about to install it.
                    PruneUpdates(updatesDir, Path.Combine(updatesDir, $"Ssh.App-{latestTag}.exe"));
                }

                return new UpdateResult.NotOffered(offer.Reason, offer.Kind, offer.Tag);
            }

            string tag = offer.Tag;
            if (!download)
            {
                return new UpdateResult.NotOffered($"{tag} is out", NotOfferedKind.Available, tag);
            }

            string signature;
            using (HttpResponseMessage sigResponse = await For(offer.SigUrl)
                .GetAsync(offer.SigUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false))
            {
                sigResponse.EnsureSuccessStatusCode();
                signature = await ReadMetadataAsync(sigResponse.Content, cancellationToken).ConfigureAwait(false);
            }

            Directory.CreateDirectory(updatesDir);
            // One name here, whatever the release calls it: copies of every version share this folder (PLAN.md Updates).
            string target = Path.Combine(updatesDir, $"Ssh.App-{tag}.exe");
            string part = target + ".part";
            if (File.Exists(target))
            {
                if (UpdateSignature.Verify(target, signature, keys) && IsTag(target, tag))
                {
                    PruneUpdates(updatesDir, target);
                    return new UpdateResult.Ready(tag, target, offer.PageUrl, signature);
                }

                File.Delete(target);
            }

            try
            {
                using (HttpResponseMessage exeResponse = await For(offer.ExeUrl)
                    .GetAsync(offer.ExeUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false))
                {
                    exeResponse.EnsureSuccessStatusCode();
                    if (exeResponse.Content.Headers.ContentLength is > MaxDownload)
                    {
                        throw new IOException($"the download is larger than {MaxDownload / (1024 * 1024)} MB");
                    }

                    await using FileStream file = new(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await using Stream body = await exeResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    byte[] buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxDownload)
                        {
                            throw new IOException($"the download is larger than {MaxDownload / (1024 * 1024)} MB");
                        }

                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!UpdateSignature.Verify(part, signature, keys))
                {
                    TryDelete(part);
                    return new UpdateResult.NotOffered($"{tag} not offered: its signature does not verify", NotOfferedKind.BadSignature, tag);
                }

                if (!IsTag(part, tag))
                {
                    TryDelete(part);
                    return new UpdateResult.NotOffered($"{tag} not offered: the signed file is another version", NotOfferedKind.BadSignature, tag);
                }

                File.Move(part, target, overwrite: true);
                PruneUpdates(updatesDir, target);
                return new UpdateResult.Ready(tag, target, offer.PageUrl, signature);
            }
            catch
            {
                TryDelete(part);
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException
            or IOException
            or UnauthorizedAccessException
            or TaskCanceledException
            or NotSupportedException)
        {
            return new UpdateResult.Failed($"could not check for updates: {ex.Message}");
        }
    }

    /// <summary>
    /// Deletes the <c>Ssh.App-*.exe</c> and <c>Ssh.App-*.exe.part</c> files in
    /// <paramref name="folder"/> except <paramref name="keep"/>'s and its <c>.part</c>
    /// (another build may be between closing that part and verifying it); never throws
    /// (a missing folder or a file in use is left for the next check).
    /// </summary>
    internal static void PruneUpdates(string folder, string? keep)
    {
        string? kept = keep is null ? null : Path.GetFileName(keep);
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string name = Path.GetFileName(file);
                if (!name.StartsWith("Ssh.App-", StringComparison.OrdinalIgnoreCase) ||
                    !(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe.part", StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(name, kept, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, kept + ".part", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use (another build installing it): the next check deletes it.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No updates folder yet, or it cannot be listed: nothing to prune.
        }
    }

    /// <summary>
    /// The signature covers the exe, not the release's tag: an old signed
    /// release served under a new tag says its own version inside the signed
    /// bytes (review F017). A test key (<c>SSH_UPDATE_KEY</c>) signs dev builds,
    /// which carry no release version; whoever sets it picks the key anyway.
    /// </summary>
    internal static bool IsTag(string path, string tag) =>
        KeySwitch() is not null ||
        string.Equals(System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion, tag, StringComparison.Ordinal);

    /// <summary>The keys a release may be signed with: the tests' own (<see cref="KeySwitch"/>), else the built-in ones.</summary>
    internal static IReadOnlyList<string> PublicKeys() =>
        KeySwitch() is { } key ? [key] : UpdateKey.PublicKeys;

    /// <summary><c>SSH_UPDATE_URL</c>, when it is a server on this PC or the built-in one; any other address does not count (PLAN.md Updates).</summary>
    internal static string? ServerSwitch() =>
        Switch("SSH_UPDATE_URL") is { } url && (IsOnThisPc(url) || string.Equals(url.TrimEnd('/'), ForgejoBase, StringComparison.Ordinal))
            ? url
            : null;

    /// <summary>
    /// <c>SSH_UPDATE_VERSION</c>, the version taken as the running one; only with a
    /// server on this PC, or in a development build with the built-in one.
    /// </summary>
    internal static string? VersionSwitch() =>
        ServerSwitch() is { } url && (IsOnThisPc(url) || ReleaseTag().Length == 0) ? Switch("SSH_UPDATE_VERSION") : null;

    /// <summary><c>SSH_UPDATE_KEY</c>, the key a test signs with; only with a server on this PC.</summary>
    private static string? KeySwitch() => ServerSwitch() is { } url && IsOnThisPc(url) ? Switch("SSH_UPDATE_KEY") : null;

    private static string? Switch(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } value ? value : null;

    private static bool IsOnThisPc(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? address) &&
        (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps) &&
        address.IsLoopback;

    /// <summary>Reads a release JSON or .sig answer; over <see cref="MaxMetadata"/> throws <see cref="HttpRequestException"/>.</summary>
    internal static async Task<string> ReadMetadataAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await content.LoadIntoBufferAsync(MaxMetadata, cancellationToken).ConfigureAwait(false);
        return await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where downloads go: <c>%LOCALAPPDATA%\ssh\updates</c>, not the roaming
    /// settings folder (an 80 MB exe must not travel with a roaming profile);
    /// a test's <c>SSH_SETTINGS</c> folder keeps its own.
    /// </summary>
    private static string UpdatesFolder() =>
        Environment.GetEnvironmentVariable("SSH_SETTINGS") is { Length: > 0 } settings &&
        Path.GetDirectoryName(settings) is { Length: > 0 } folder
            ? Path.Combine(folder, "updates")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssh", "updates");

    /// <summary>The running release's tag (without the header's <c>v</c>), or empty for a dev build.</summary>
    private static string ReleaseTag()
    {
        string label = AppVersion.Current();
        return label.StartsWith('v') ? label[1..] : string.Empty;
    }

    private static bool TryParseTag(string? tag, out int date, out int number)
    {
        date = 0;
        number = 0;
        if (tag is null || tag.Length < 8 || tag[6] != '.')
        {
            return false;
        }

        for (int i = 0; i < 6; i++)
        {
            if (!char.IsAsciiDigit(tag[i]))
            {
                return false;
            }
        }

        for (int i = 7; i < tag.Length; i++)
        {
            if (!char.IsAsciiDigit(tag[i]))
            {
                return false;
            }
        }

        return int.TryParse(tag.AsSpan(0, 6), NumberStyles.None, CultureInfo.InvariantCulture, out date) &&
            int.TryParse(tag.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            number > 0;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover .part is never used: the next check downloads it again.
        }
    }
}

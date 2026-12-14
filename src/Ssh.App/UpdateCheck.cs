using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ssh.App;

/// <summary>What the latest release is and whether it is offered (PLAN.md Updates).</summary>
public sealed record UpdateOffer(
    string? Tag,
    string? ExeUrl,
    string? SigUrl,
    string? PageUrl,
    string Reason);

/// <summary>The result of one update check (PLAN.md Updates).</summary>
public abstract record UpdateResult
{
    /// <summary>A signed newer release is downloaded and verified at <see cref="ExePath"/>.</summary>
    public sealed record Ready(string Tag, string ExePath, string? PageUrl) : UpdateResult;

    /// <summary>Nothing is offered, and <see cref="Reason"/> says why.</summary>
    public sealed record NotOffered(string Reason) : UpdateResult;

    /// <summary>The check itself failed (network, disk); <see cref="Message"/> says how.</summary>
    public sealed record Failed(string Message) : UpdateResult;
}

/// <summary>Finds, downloads and verifies a release (PLAN.md Updates).</summary>
public static class UpdateCheck
{
    private const string ForgejoBase = "https://scm.safehex.se/api/v1/repos/bmr/shh";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// Picks the release in <paramref name="latestJson"/> when it is a
    /// <c>YYMMDD.N</c> tag newer than <paramref name="current"/> (date, then
    /// number) with both <c>Ssh.App-&lt;tag&gt;.exe</c> and its <c>.sig</c>.
    /// </summary>
    public static UpdateOffer Choose(string latestJson, string current)
    {
        UpdateOffer noRelease = new(null, null, null, null, "no release");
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
                return new UpdateOffer(null, null, null, null, "up to date");
            }

            string? exeName = $"Ssh.App-{tag}.exe";
            string? sigName = $"Ssh.App-{tag}.exe.sig";
            string? exeUrl = null;
            string? sigUrl = null;
            string? pageUrl = null;
            if (root.TryGetProperty("html_url", out JsonElement pageElement) &&
                pageElement.ValueKind == JsonValueKind.String)
            {
                pageUrl = pageElement.GetString();
            }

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

                    string? name = nameElement.GetString();
                    string? url = urlElement.GetString();
                    if (name == exeName)
                    {
                        exeUrl = url;
                    }
                    else if (name == sigName)
                    {
                        sigUrl = url;
                    }
                }
            }

            if (exeUrl is null || sigUrl is null)
            {
                return new UpdateOffer(null, null, null, null, $"{tag} is not signed");
            }

            return new UpdateOffer(tag, exeUrl, sigUrl, pageUrl, "update available");
        }
        catch (JsonException)
        {
            return noRelease;
        }
    }

    /// <summary>
    /// Checks the latest release, downloads a newer signed one into the
    /// settings folder's <c>updates\</c> and verifies it (PLAN.md Updates).
    /// </summary>
    public static async Task<UpdateResult> RunAsync(CancellationToken cancellationToken = default)
    {
        if (!AppSettings.Current.CheckForUpdates)
        {
            return new UpdateResult.NotOffered("checks are off");
        }

        string? overrideUrl = Environment.GetEnvironmentVariable("SSH_UPDATE_URL") is { Length: > 0 } url
            ? url.Trim()
            : null;
        string buildTag = ReleaseTag();
        if (buildTag.Length == 0 && overrideUrl is null)
        {
            return new UpdateResult.NotOffered("dev build: no updates");
        }

        string key = Environment.GetEnvironmentVariable("SSH_UPDATE_KEY") is { Length: > 0 } keyOverride
            ? keyOverride.Trim()
            : UpdateKey.PublicKey;
        if (key.Length == 0)
        {
            return new UpdateResult.NotOffered("checks are off");
        }

        string current = Environment.GetEnvironmentVariable("SSH_UPDATE_VERSION") is { Length: > 0 } versionOverride
            ? versionOverride.Trim()
            : buildTag;
        string baseUrl = overrideUrl ?? ForgejoBase;
        string updatesDir = Path.Combine(
            Path.GetDirectoryName(AppSettings.FilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "updates");
        try
        {
            using HttpResponseMessage latest = await Http
                .GetAsync($"{baseUrl.TrimEnd('/')}/releases/latest", cancellationToken)
                .ConfigureAwait(false);
            latest.EnsureSuccessStatusCode();
            string latestJson = await latest.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            UpdateOffer offer = Choose(latestJson, current);
            if (offer.Tag is null || offer.ExeUrl is null || offer.SigUrl is null)
            {
                return new UpdateResult.NotOffered(offer.Reason);
            }

            string tag = offer.Tag;
            string signature;
            using (HttpResponseMessage sigResponse = await Http
                .GetAsync(offer.SigUrl, cancellationToken)
                .ConfigureAwait(false))
            {
                sigResponse.EnsureSuccessStatusCode();
                signature = await sigResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            Directory.CreateDirectory(updatesDir);
            string target = Path.Combine(updatesDir, $"Ssh.App-{tag}.exe");
            string part = target + ".part";
            if (File.Exists(target))
            {
                if (UpdateSignature.Verify(target, signature, key))
                {
                    return new UpdateResult.Ready(tag, target, offer.PageUrl);
                }

                File.Delete(target);
            }

            try
            {
                using (HttpResponseMessage exeResponse = await Http
                    .GetAsync(offer.ExeUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false))
                {
                    exeResponse.EnsureSuccessStatusCode();
                    await using FileStream file = new(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await exeResponse.Content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                }

                if (!UpdateSignature.Verify(part, signature, key))
                {
                    TryDelete(part);
                    return new UpdateResult.NotOffered($"{tag} not offered: its signature does not verify");
                }

                File.Move(part, target, overwrite: true);
                return new UpdateResult.Ready(tag, target, offer.PageUrl);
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

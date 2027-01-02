using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class UpdateTests
{
    private const string TestPassphrase = "update test passphrase";

    [TestMethod]
    public void A_release_signed_by_the_scripts_verifies_and_a_changed_byte_does_not()
    {
        string folder = Path.Combine(Path.GetTempPath(), "shh-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string exe = Path.Combine(folder, "GlitchPipe.exe");
            File.Copy(typeof(UpdateKey).Assembly.Location, exe);
            Assert.AreEqual(0, RunScript("new-update-key.ps1", folder, TestPassphrase), "new-update-key.ps1 exits 0");
            Assert.AreEqual(
                0,
                RunScript("sign-release.ps1", folder, TestPassphrase, "-Tag", "261299.1", "-File", exe, "-NoUpload"),
                "sign-release.ps1 exits 0");
            string publicKey = File.ReadAllText(Path.Combine(folder, "glitchpipe-update.pub")).Trim();
            string signature = File.ReadAllText(exe + ".sig").Trim();
            Assert.IsTrue(UpdateSignature.Verify(exe, signature, publicKey), "the scripts' signature verifies");
            File.AppendAllText(exe, "x");
            Assert.IsFalse(UpdateSignature.Verify(exe, signature, publicKey), "a changed byte does not");
            Assert.IsFalse(UpdateSignature.Verify(exe, signature, ""), "no key built in: nothing verifies");
            string keyBefore = File.ReadAllText(Path.Combine(folder, "glitchpipe-update.key"));
            Assert.AreNotEqual(0, RunScript("new-update-key.ps1", folder, TestPassphrase), "an existing key is never written over");
            Assert.AreEqual(keyBefore, File.ReadAllText(Path.Combine(folder, "glitchpipe-update.key")), "an existing key is never written over");
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "glitchpipe-update.key")), "ENCRYPTED PRIVATE KEY", "the key file is encrypted");

            // An empty passphrase: a plain key, and signing asks nothing, so it can run unattended.
            string plain = Path.Combine(folder, "plain");
            Directory.CreateDirectory(plain);
            string plainExe = Path.Combine(plain, "GlitchPipe.exe");
            File.Copy(typeof(UpdateKey).Assembly.Location, plainExe);
            Assert.AreEqual(0, RunScript("new-update-key.ps1", plain, string.Empty), "new-update-key.ps1 with an empty passphrase exits 0");
            StringAssert.Contains(File.ReadAllText(Path.Combine(plain, "glitchpipe-update.key")), "BEGIN PRIVATE KEY", "an empty passphrase writes a plain key");
            Assert.AreEqual(
                0,
                RunScript("sign-release.ps1", plain, null, "-Tag", "261299.1", "-File", plainExe, "-NoUpload"),
                "sign-release.ps1 signs with a plain key without asking (-NonInteractive)");
            Assert.IsTrue(
                UpdateSignature.Verify(
                    plainExe,
                    File.ReadAllText(plainExe + ".sig").Trim(),
                    File.ReadAllText(Path.Combine(plain, "glitchpipe-update.pub")).Trim()),
                "the plain key's signature verifies");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void Only_a_newer_signed_release_is_offered()
    {
        static string Latest(string tag, bool withSignature, string name = "GlitchPipe")
        {
            var assets = new List<string>
            {
                $$"""{"name":"{{name}}-{{tag}}.exe","browser_download_url":"https://example.test/{{tag}}/{{name}}-{{tag}}.exe"}""",
            };
            if (withSignature)
            {
                assets.Add($$"""{"name":"{{name}}-{{tag}}.exe.sig","browser_download_url":"https://example.test/{{tag}}/{{name}}-{{tag}}.exe.sig"}""");
            }

            return $$"""{"tag_name":"{{tag}}","html_url":"https://example.test/{{tag}}/release","assets":[{{string.Join(",", assets)}}]}""";
        }

        UpdateOffer offered = UpdateCheck.Choose(Latest("261299.1", withSignature: true), "261213.2");
        Assert.AreEqual("261299.1", offered.Tag, "a newer signed release is offered");
        Assert.AreEqual("https://example.test/261299.1/GlitchPipe-261299.1.exe", offered.ExeUrl, "the exe asset URL");
        Assert.AreEqual("https://example.test/261299.1/GlitchPipe-261299.1.exe.sig", offered.SigUrl, "the signature asset URL");
        Assert.AreEqual("https://example.test/261299.1/release", offered.PageUrl, "the release page URL");

        UpdateOffer earlier = UpdateCheck.Choose(Latest("261299.1", withSignature: true, name: "Ssh.App"), "261213.2");
        Assert.AreEqual(
            ("261299.1", "https://example.test/261299.1/Ssh.App-261299.1.exe", "https://example.test/261299.1/Ssh.App-261299.1.exe.sig"),
            (earlier.Tag, earlier.ExeUrl, earlier.SigUrl),
            "a release under the earlier name is still offered");

        UpdateOffer same = UpdateCheck.Choose(Latest("261299.1", withSignature: true), "261299.1");
        Assert.IsNull(same.Tag, "the same release is not offered");
        Assert.AreEqual("up to date", same.Reason, "the same release is up to date");
        Assert.AreEqual(NotOfferedKind.UpToDate, same.Kind, "the same release's kind");
        Assert.AreEqual("261299.1", same.Latest, "up to date names the latest release, whose download is kept");

        UpdateOffer older = UpdateCheck.Choose(Latest("261299.1", withSignature: true), "261299.2");
        Assert.IsNull(older.Tag, "an older release is not offered");
        Assert.AreEqual("up to date", older.Reason, "an older release is up to date");
        Assert.AreEqual(NotOfferedKind.UpToDate, older.Kind, "an older release's kind");

        UpdateOffer next = UpdateCheck.Choose(Latest("261299.10", withSignature: true), "261299.9");
        Assert.AreEqual("261299.10", next.Tag, "10 is newer than 9");

        UpdateOffer unsigned = UpdateCheck.Choose(Latest("261299.1", withSignature: false), "261213.2");
        Assert.IsNull(unsigned.ExeUrl, "an unsigned release is not offered");
        Assert.IsNull(unsigned.SigUrl, "an unsigned release has no signature asset");
        Assert.AreEqual("261299.1 is not signed", unsigned.Reason, "an unsigned release says so");
        Assert.AreEqual(NotOfferedKind.NotSigned, unsigned.Kind, "an unsigned release's kind");
        Assert.AreEqual("261299.1", unsigned.Tag, "an unsigned release keeps its tag");

        // An older signed exe put up under a newer tag: its signature is good, its own version is not the tag.
        string signedOlder = typeof(UpdateKey).Assembly.Location;
        string itsVersion = FileVersionInfo.GetVersionInfo(signedOlder).ProductVersion!;
        Assert.IsFalse(UpdateCheck.IsTag(signedOlder, "261299.1"), "another version under this tag is refused");
        Assert.IsTrue(UpdateCheck.IsTag(signedOlder, itsVersion), "the tag's own version is taken");

        UpdateOffer versioned = UpdateCheck.Choose(Latest("v1.2", withSignature: true), "261213.2");
        Assert.IsNull(versioned.Tag, "v1.2 is not offered");
        Assert.AreEqual("no release", versioned.Reason, "a non-YYMMDD.N tag is no release");
        Assert.AreEqual(NotOfferedKind.NoRelease, versioned.Kind, "v1.2 is no release");

        UpdateOffer nightly = UpdateCheck.Choose(Latest("nightly", withSignature: true), "261213.2");
        Assert.IsNull(nightly.Tag, "nightly is not offered");
        Assert.AreEqual("no release", nightly.Reason, "nightly is no release");
        Assert.AreEqual(NotOfferedKind.NoRelease, nightly.Kind, "nightly is no release");

        UpdateOffer empty = UpdateCheck.Choose("{}", "261213.2");
        Assert.IsNull(empty.Tag, "an empty object is not offered");
        Assert.AreEqual("no release", empty.Reason, "an empty object is no release");
        Assert.AreEqual(NotOfferedKind.NoRelease, empty.Kind, "an empty object is no release");

        Assert.AreEqual(("(checking…)", VersionNoteKind.Plain, (string?)null), UpdateCheck.VersionNote(null, checking: true), "while it checks");
        Assert.AreEqual(("click to update", VersionNoteKind.Link, (string?)null), UpdateCheck.VersionNote(new UpdateResult.Ready("261299.1", "x.exe", null, "sig"), checking: false), "a ready update is a link");
        Assert.AreEqual(("(up to date)", VersionNoteKind.UpToDate, (string?)null), UpdateCheck.VersionNote(new UpdateResult.NotOffered("up to date", NotOfferedKind.UpToDate), checking: false), "the latest says so");
        Assert.AreEqual(("(update 261299.1 refused: bad signature)", VersionNoteKind.Warning, "261299.1 not offered: its signature does not verify"), UpdateCheck.VersionNote(new UpdateResult.NotOffered("261299.1 not offered: its signature does not verify", NotOfferedKind.BadSignature, "261299.1"), checking: false), "a refused release warns");
        Assert.AreEqual(("(update 261299.1 not signed yet)", VersionNoteKind.Plain, (string?)null), UpdateCheck.VersionNote(new UpdateResult.NotOffered("261299.1 is not signed", NotOfferedKind.NotSigned, "261299.1"), checking: false), "an unsigned release waits");
        Assert.AreEqual(("(couldn't check for updates)", VersionNoteKind.Plain, "could not check for updates: x"), UpdateCheck.VersionNote(new UpdateResult.Failed("could not check for updates: x"), checking: false), "a failure says so, the reason in the tooltip");
        Assert.AreEqual(("", VersionNoteKind.Plain, (string?)null), UpdateCheck.VersionNote(new UpdateResult.NotOffered("dev build: no updates", NotOfferedKind.DevBuild), checking: false), "a dev build adds nothing");
    }

    [TestMethod]
    public async Task Release_metadata_over_1_MiB_is_refused_as_it_is_read()
    {
        const string Small = """{"tag_name":"261299.1"}""";
        using var small = new StringContent(Small);
        Assert.AreEqual(Small, await UpdateCheck.ReadMetadataAsync(small, CancellationToken.None), "a small answer is read whole");

        using var sized = new ByteArrayContent(new byte[(1024 * 1024) + 1]);
        _ = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => UpdateCheck.ReadMetadataAsync(sized, CancellationToken.None), "an answer that says it is over 1 MiB is refused");

        using var chunked = new StreamContent(new MemoryStream(new byte[(1024 * 1024) + 1]));
        chunked.Headers.ContentLength = null; // a chunked answer: no length to refuse up front
        _ = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => UpdateCheck.ReadMetadataAsync(chunked, CancellationToken.None), "an answer over 1 MiB is refused while it streams");
    }

    [TestMethod]
    public void Restart_installs_only_a_copy_verified_as_it_is_copied()
    {
        (string folder, string current, string cached, byte[] running, byte[] release, string signature, string publicKey) = NewSwap();
        try
        {
            File.WriteAllBytes(cached, [.. release, 7]);
            IOException refused = Assert.ThrowsExactly<IOException>(() => UpdateSwap.Install(current, cached, signature, publicKey), "a cached exe changed after the check");
            Assert.AreEqual("the update's signature does not verify", refused.Message, "the card's message");
            CollectionAssert.AreEqual(running, File.ReadAllBytes(current), "the running exe stays in place");
            Assert.IsFalse(File.Exists(current + ".old"), "nothing is set aside");
            Assert.IsFalse(File.Exists(current + ".new"), "the refused copy is deleted");

            File.Delete(cached);
            _ = Assert.ThrowsExactly<FileNotFoundException>(() => UpdateSwap.Install(current, cached, signature, publicKey), "a download that is gone");
            CollectionAssert.AreEqual(running, File.ReadAllBytes(current), "a missing download moves nothing");

            File.WriteAllBytes(cached, release);
            File.WriteAllText(current + ".new", "stale copy from a killed install");
            File.WriteAllText(current + ".old", "an earlier update");
            UpdateSwap.Install(current, cached, signature, publicKey);
            CollectionAssert.AreEqual(release, File.ReadAllBytes(current), "the verified copy is installed");
            CollectionAssert.AreEqual(running, File.ReadAllBytes(current + ".old"), "the running exe is kept as .old, replacing an older one");
            Assert.IsFalse(File.Exists(current + ".new"), "no .new is left");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void A_swap_that_cannot_set_the_running_exe_aside_changes_nothing()
    {
        (string folder, string current, string cached, byte[] running, byte[] release, string signature, string publicKey) = NewSwap();
        try
        {
            File.WriteAllBytes(cached, release);
            File.WriteAllText(current + ".old", "in use");
            using (File.Open(current + ".old", FileMode.Open, FileAccess.Read, FileShare.None))
            {
                _ = Assert.ThrowsExactly<IOException>(() => UpdateSwap.Install(current, cached, signature, publicKey), "an .old in use cannot be replaced");
            }

            CollectionAssert.AreEqual(running, File.ReadAllBytes(current), "the running exe stays in place");
            Assert.IsFalse(File.Exists(current + ".new"), "the verified copy is removed again");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void Old_downloads_are_pruned_and_the_ready_one_kept()
    {
        string folder = Directory.CreateTempSubdirectory("shh-updates-").FullName;
        try
        {
            string ready = Path.Combine(folder, "Ssh.App-261299.1.exe");
            string readyPart = ready + ".part";
            string older = Path.Combine(folder, "Ssh.App-261200.1.exe");
            string part = Path.Combine(folder, "Ssh.App-261201.1.exe.part");
            string inUse = Path.Combine(folder, "Ssh.App-261202.1.exe");
            string other = Path.Combine(folder, "notes.txt");
            foreach (string file in new[] { ready, readyPart, older, part, inUse, other })
            {
                File.WriteAllText(file, "x");
            }

            using (File.Open(inUse, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                UpdateCheck.PruneUpdates(folder, ready);
            }

            Assert.IsTrue(File.Exists(ready), "the ready download stays");
            Assert.IsFalse(File.Exists(older), "an older download goes");
            Assert.IsFalse(File.Exists(part), "an interrupted .part goes");
            Assert.IsTrue(File.Exists(inUse), "a file in use is skipped, not fatal");
            Assert.IsTrue(File.Exists(other), "only update downloads are touched");

            UpdateCheck.PruneUpdates(folder, keep: ready);
            Assert.IsTrue(File.Exists(ready), "up to date: the latest release's download stays (another build in another folder may be about to install it)");
            Assert.IsTrue(File.Exists(readyPart), "up to date: the latest release's .part stays (another build may be between closing it and verifying it)");
            Assert.IsFalse(File.Exists(inUse), "a file no longer in use goes at the next check");
            UpdateCheck.PruneUpdates(Path.Combine(folder, "missing"), keep: null);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A temp folder with a running exe, a cached download's path, release bytes and a test key's signature over them.</summary>
    private static (string Folder, string Current, string Cached, byte[] Running, byte[] Release, string Signature, string PublicKey) NewSwap()
    {
        string folder = Directory.CreateTempSubdirectory("shh-swap-").FullName;
        string current = Path.Combine(folder, "GlitchPipe.exe");
        byte[] running = "running"u8.ToArray();
        byte[] release = RandomNumberGenerator.GetBytes(300_000); // several copy buffers: the hash spans chunks
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllBytes(current, running);
        return (
            folder,
            current,
            Path.Combine(folder, "Ssh.App-261299.1.exe"),
            running,
            release,
            Convert.ToBase64String(key.SignData(release, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>Runs one tools/release-signing script; -Passphrase is a SecureString.</summary>
    private static int RunScript(string script, string folder, string? passphrase = null, params string[] arguments)
    {
        string path = Path.Combine(FixtureHost.RepoRoot, "tools", "release-signing", script);
        var info = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        if (passphrase is null)
        {
            info.ArgumentList.Add("-File");
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("-Folder");
            info.ArgumentList.Add(folder);
            foreach (string argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }
        }
        else
        {
            info.ArgumentList.Add("-Command");
            string command = "& " + Quote(path) + " -Folder " + Quote(folder) +
                " -Passphrase " + (passphrase.Length == 0
                    ? "([System.Security.SecureString]::new())"
                    : "(ConvertTo-SecureString " + Quote(passphrase) + " -AsPlainText -Force)");
            foreach (string argument in arguments)
            {
                command += " " + (argument.StartsWith('-') ? argument : Quote(argument));
            }

            info.ArgumentList.Add(command);
        }

        using Process process = Process.Start(info) ?? throw new AssertFailedException("pwsh did not start");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Console.WriteLine(output);
        return process.ExitCode;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}

using System.Diagnostics;
using System.IO;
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
            string exe = Path.Combine(folder, "Ssh.App.exe");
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
            Assert.AreNotEqual(0, RunScript("new-update-key.ps1", folder), "an existing key is never written over");
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "glitchpipe-update.key")), "ENCRYPTED PRIVATE KEY", "the key file is encrypted");

            // An empty passphrase: a plain key, and signing asks nothing, so it can run unattended.
            string plain = Path.Combine(folder, "plain");
            Directory.CreateDirectory(plain);
            string plainExe = Path.Combine(plain, "Ssh.App.exe");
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
        static string Latest(string tag, bool withSignature)
        {
            var assets = new List<string>
            {
                $$"""{"name":"Ssh.App-{{tag}}.exe","browser_download_url":"https://example.test/{{tag}}/Ssh.App-{{tag}}.exe"}""",
            };
            if (withSignature)
            {
                assets.Add($$"""{"name":"Ssh.App-{{tag}}.exe.sig","browser_download_url":"https://example.test/{{tag}}/Ssh.App-{{tag}}.exe.sig"}""");
            }

            return $$"""{"tag_name":"{{tag}}","html_url":"https://example.test/{{tag}}/release","assets":[{{string.Join(",", assets)}}]}""";
        }

        UpdateOffer offered = UpdateCheck.Choose(Latest("261299.1", withSignature: true), "261213.2");
        Assert.AreEqual("261299.1", offered.Tag, "a newer signed release is offered");
        Assert.AreEqual("https://example.test/261299.1/Ssh.App-261299.1.exe", offered.ExeUrl, "the exe asset URL");
        Assert.AreEqual("https://example.test/261299.1/Ssh.App-261299.1.exe.sig", offered.SigUrl, "the signature asset URL");
        Assert.AreEqual("https://example.test/261299.1/release", offered.PageUrl, "the release page URL");

        UpdateOffer same = UpdateCheck.Choose(Latest("261299.1", withSignature: true), "261299.1");
        Assert.IsNull(same.Tag, "the same release is not offered");
        Assert.AreEqual("up to date", same.Reason, "the same release is up to date");

        UpdateOffer older = UpdateCheck.Choose(Latest("261299.1", withSignature: true), "261299.2");
        Assert.IsNull(older.Tag, "an older release is not offered");
        Assert.AreEqual("up to date", older.Reason, "an older release is up to date");

        UpdateOffer next = UpdateCheck.Choose(Latest("261299.10", withSignature: true), "261299.9");
        Assert.AreEqual("261299.10", next.Tag, "10 is newer than 9");

        UpdateOffer unsigned = UpdateCheck.Choose(Latest("261299.1", withSignature: false), "261213.2");
        Assert.IsNull(unsigned.Tag, "an unsigned release is not offered");
        Assert.AreEqual("261299.1 is not signed", unsigned.Reason, "an unsigned release says so");

        UpdateOffer versioned = UpdateCheck.Choose(Latest("v1.2", withSignature: true), "261213.2");
        Assert.IsNull(versioned.Tag, "v1.2 is not offered");
        Assert.AreEqual("no release", versioned.Reason, "a non-YYMMDD.N tag is no release");

        UpdateOffer nightly = UpdateCheck.Choose(Latest("nightly", withSignature: true), "261213.2");
        Assert.IsNull(nightly.Tag, "nightly is not offered");
        Assert.AreEqual("no release", nightly.Reason, "nightly is no release");

        UpdateOffer empty = UpdateCheck.Choose("{}", "261213.2");
        Assert.IsNull(empty.Tag, "an empty object is not offered");
        Assert.AreEqual("no release", empty.Reason, "an empty object is no release");

        Assert.AreEqual(("(checking…)", false), UpdateCheck.VersionNote(null, checking: true), "while it checks");
        Assert.AreEqual(("click to update", true), UpdateCheck.VersionNote(new UpdateResult.Ready("261299.1", "x.exe", null), checking: false), "a ready update is a link");
        Assert.AreEqual(("(up to date)", false), UpdateCheck.VersionNote(new UpdateResult.NotOffered("up to date"), checking: false), "the latest says so");
        Assert.AreEqual(("", false), UpdateCheck.VersionNote(new UpdateResult.NotOffered("261299.1 not offered: its signature does not verify"), checking: false), "a refused release adds nothing to the version row");
        Assert.AreEqual(("", false), UpdateCheck.VersionNote(new UpdateResult.Failed("could not check for updates: x"), checking: false), "a failure adds nothing to the version row");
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

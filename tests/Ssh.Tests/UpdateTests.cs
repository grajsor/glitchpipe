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
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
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
        }
        else
        {
            info.ArgumentList.Add("-Command");
            string command = "& " + Quote(path) + " -Folder " + Quote(folder) +
                " -Passphrase (ConvertTo-SecureString " + Quote(passphrase) + " -AsPlainText -Force)";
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

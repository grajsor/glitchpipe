using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class InfraTests
{
    [TestMethod]
    public void The_infra_file_loads_the_same_in_powershell_and_sh()
    {
        string folder = Path.Combine(Path.GetTempPath(), "shh-infra-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string file = Path.Combine(folder, "infra.env");
            File.WriteAllText(
                file,
                "# a comment\n" +
                "\n" +
                "PLAIN=x\n" +
                "SPACED=ssh-ed25519 AAAA b\n" +
                "SLASHED=wintest\\test\n" +
                "EQUALS=a=b\n" +
                "lower=no\n");
            string loader = Path.Combine(FixtureHost.RepoRoot, "ci", "infra.ps1");
            string psCommand = $". '{loader.Replace("'", "''", StringComparison.Ordinal)}'; " +
                "$i = Get-Infra; [string]::Join('|', @($i['PLAIN'], $i['SPACED'], $i['SLASHED'], $i['EQUALS']))";

            (int psCode, string ps) = Run("pwsh", ["-NoProfile", "-Command", psCommand], file);
            Assert.AreEqual(0, psCode, "PowerShell loads the file");
            Assert.AreEqual("x|ssh-ed25519 AAAA b|wintest\\test|a=b", ps, "PowerShell reads values whole");

            string? gitSh = File.Exists(@"C:\Program Files\Git\bin\sh.exe") ? @"C:\Program Files\Git\bin\sh.exe" : null;
            (int shCode, string sh) shResult;
            try
            {
                shResult = Run(
                    gitSh ?? "sh",
                    ["-c", ". ci/runner/infra.sh; printf \"%s|%s|%s|%s\" \"$PLAIN\" \"$SPACED\" \"$SLASHED\" \"$EQUALS\""],
                    file);
            }
            catch (Win32Exception)
            {
                Assert.Inconclusive("no sh");
                return;
            }

            Assert.AreEqual(0, shResult.shCode, "sh loads the file");
            Assert.AreEqual("x|ssh-ed25519 AAAA b|wintest\\test|a=b", shResult.sh, "sh reads them the same");

            string missingFile = Path.Combine(folder, "missing.env");
            (_, string missing) = Run("pwsh", ["-NoProfile", "-Command", $". '{loader.Replace("'", "''", StringComparison.Ordinal)}'; Get-Infra"], missingFile);
            StringAssert.Contains(missing, "no infra.env at", "a missing file says where it looked");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static (int Code, string Output) Run(string exe, string[] arguments, string infraFile)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = FixtureHost.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["GLITCHPIPE_INFRA"] = infraFile;
        using Process process = Process.Start(info) ?? throw new InvalidOperationException($"{exe} did not start");
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + error).Trim());
    }
}

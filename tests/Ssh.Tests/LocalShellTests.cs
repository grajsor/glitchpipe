using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// A local program under the bundled ConPTY, with Windows' own as the fallback
/// (PLAN.md 3.15): names, exit codes, output order, environment, folder and size.
/// </summary>
[TestClass]
public sealed class LocalShellTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [TestMethod]
    public void Names_the_program_and_its_exit_code()
    {
        Assert.AreEqual("pwsh.exe", LocalShell.DefaultProgram(name => name == "pwsh.exe"), "pwsh first");
        Assert.AreEqual("powershell.exe", LocalShell.DefaultProgram(name => name == "powershell.exe"), "then Windows PowerShell");
        Assert.AreEqual("cmd.exe", LocalShell.DefaultProgram(_ => false), "cmd last");
        Assert.AreEqual("pwsh", LocalShell.ProgramNameOf("\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -NoLogo"), "a quoted path with spaces");
        Assert.AreEqual("wsl", LocalShell.ProgramNameOf("wsl.exe -d Ubuntu"));
        Assert.AreEqual("cmd", LocalShell.ProgramNameOf("cmd"));
        Assert.AreEqual("", LocalShell.ProgramNameOf("   "));
        Assert.AreEqual("3", LocalShell.ExitCodeText(3));

        // A bare name is Windows' or PATH's program, never one planted beside the app.
        string planted = Path.Combine(AppContext.BaseDirectory, $"planted-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(planted, []);
        try
        {
            Assert.IsNull(LocalShell.Resolve(Path.GetFileName(planted)), "a program that is only beside the app is not run");
        }
        finally
        {
            File.Delete(planted);
        }

        Assert.AreEqual("0xC000013A", LocalShell.ExitCodeText(unchecked((int)0xC000013A)));
    }

    [TestMethod]
    public async Task Runs_a_program_through_a_pseudo_console()
    {
        string folder = Directory.CreateTempSubdirectory("ssh-local-").FullName;
        try
        {
            foreach (bool force in new[] { false, true })
            {
                await RunPassAsync(folder, force);
            }

            LocalShellException missingProgram = Assert.ThrowsExactly<LocalShellException>(
                () => LocalShell.Open("no-such-program-glitch.exe", folder, [], 80, 25));
            StringAssert.StartsWith(missingProgram.Message, "cannot start no-such-program-glitch:", "a program Windows cannot find says so");

            string missingFolder = Path.Combine(folder, "missing");
            LocalShellException missingStart = Assert.ThrowsExactly<LocalShellException>(
                () => LocalShell.Open("cmd.exe", missingFolder, [], 80, 25));
            Assert.AreEqual($"start folder not found: {missingFolder}", missingStart.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder is better than a failed test.
            }
        }
    }

    private static async Task RunPassAsync(string folder, bool force)
    {
        LocalShell.ForceWindowsConPty = force;
        try
        {
            var text = new StringBuilder();
            var gate = new object();
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            string snapshotAtExit = "";
            string Output()
            {
                lock (gate)
                {
                    return text.ToString();
                }
            }

            void OnData(ReadOnlySpan<byte> data)
            {
                string chunk = Encoding.UTF8.GetString(data);
                lock (gate)
                {
                    _ = text.Append(chunk);
                }
            }

            await using LocalShell shell = LocalShell.Open(
                "cmd.exe /q /k prompt $G", folder, [new KeyValuePair<string, string>("GLITCH_LOCAL", "seen-local")], 80, 25);
            Assert.AreEqual(!force, shell.Bundled, "bundled ConPTY first, Windows' when forced");
            shell.DataReceived += OnData;
            shell.Exited += code =>
            {
                lock (gate)
                {
                    snapshotAtExit = text.ToString();
                }

                _ = exited.TrySetResult(code);
            };
            shell.StartReading();

            _ = shell.Write(Encoding.UTF8.GetBytes("echo %GLITCH_LOCAL%\r"));
            WaitUntil(() => Output().Contains("seen-local", StringComparison.Ordinal), "the environment reaches the program");

            _ = shell.Write(Encoding.UTF8.GetBytes("cd\r"));
            string expectedFolder = folder.TrimEnd('\\');
            WaitUntil(() => Output().Contains(expectedFolder, StringComparison.OrdinalIgnoreCase), "it starts in the folder");

            shell.Resize(100, 30);
            _ = shell.Write(Encoding.UTF8.GetBytes("mode con\r"));
            WaitUntil(() => Regex.IsMatch(Output(), @"Columns:\s+100"), "the program sees the new size");

            _ = shell.Write(Encoding.UTF8.GetBytes("echo last-line& exit 3\r"));
            Assert.IsTrue(exited.Task.Wait(Wait), "the program exits");
            Assert.AreEqual(3, await exited.Task);
            StringAssert.Contains(snapshotAtExit, "last-line\r\n", "the last output is delivered before the exit");
            Assert.IsFalse(shell.Write(Encoding.UTF8.GetBytes("x")), "nothing is written to an ended program");

            void WaitUntil(Func<bool> condition, string message)
            {
                Stopwatch watch = Stopwatch.StartNew();
                while (!condition())
                {
                    if (watch.Elapsed > Wait)
                    {
                        Assert.Fail($"{message} (waited {Wait.TotalSeconds:0} s; output: {Output()})");
                    }

                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            LocalShell.ForceWindowsConPty = false;
        }
    }
}

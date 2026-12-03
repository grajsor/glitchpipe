using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;
using Session = Ssh.App.Session;

namespace Ssh.Tests;

/// <summary>The file browser's live tests (PLAN.md 7.1): SFTP on an open connection.</summary>
public sealed partial class LiveTests
{
    [TestMethod]
    public async Task An_sftp_client_borrows_the_connection()
    {
        RequireFixture();
        using var key = new PrivateKeyFile(KeyPath("client_ed25519"));
        using var ssh = new SshClient(TestHost, ModernPort, PasswordUser, key);
        ssh.Connect();
        SftpClient files = ssh.OpenSftpClient();
        Assert.AreEqual("/home/sshtest", await files.ResolvePathAsync(".", CancellationToken.None));
        files.Dispose();
        Assert.IsTrue(ssh.IsConnected, "disposing the sftp client leaves the connection open");
        using SftpClient again = ssh.OpenSftpClient();
        Assert.AreEqual("/home/sshtest", await again.ResolvePathAsync(".", CancellationToken.None));
    }

    [TestMethod]
    public async Task A_link_is_removed_not_its_target()
    {
        RequireFixture();
        string folder = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{folder}' && printf keep > '{folder}/keep.txt' && ln -s keep.txt '{folder}/link' && ln -s keep.txt '{folder}/other'");
        try
        {
            using var key = new PrivateKeyFile(KeyPath("client_ed25519"));
            using var ssh = new SshClient(TestHost, ModernPort, PasswordUser, key);
            ssh.Connect();
            using SftpClient files = ssh.OpenSftpClient();
            files.LiteralPaths = true;

            await files.DeleteFileAsync($"{folder}/link", CancellationToken.None);

            Assert.AreEqual("keep", RemoteRun($"cat '{folder}/keep.txt'").Trim(), "keep.txt is still there");
            Assert.AreEqual("gone", RemoteRun($"test -L '{folder}/link' && echo here || echo gone").Trim(), "the link is gone");
            Assert.AreEqual(
                $"{folder}/keep.txt",
                await files.ResolvePathAsync($"{folder}/other", CancellationToken.None),
                "resolving a path still asks the server");
        }
        finally
        {
            RemoteRun($"rm -rf '{folder}'");
        }
    }

    [TestMethod]
    public async Task The_server_side_lists_a_folder()
    {
        RequireFixture();
        string folder = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{folder}/sub' && printf hello > '{folder}/five.txt' && printf x > '{folder}/.hidden' && ln -s five.txt '{folder}/link' && mkfifo '{folder}/pipe'");
        try
        {
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            await using (session)
            {
                RemoteFiles? files = session.OpenFiles(out string? refusal);
                Assert.IsNotNull(files, refusal);
                await using (files)
                {
                    IReadOnlyList<FileEntry> entries = await files.ListAsync(folder);
                    Assert.AreEqual(5, entries.Count, string.Join(", ", entries.Select(entry => $"{entry.Name}:{entry.Kind}")));
                    Assert.AreEqual(FileKind.Folder, entries.Single(entry => entry.Name == "sub").Kind);
                    FileEntry five = entries.Single(entry => entry.Name == "five.txt");
                    Assert.AreEqual(FileKind.File, five.Kind);
                    Assert.AreEqual(5, five.Size);
                    FileEntry hidden = entries.Single(entry => entry.Name == ".hidden");
                    Assert.AreEqual(FileKind.File, hidden.Kind);
                    Assert.IsTrue(hidden.Hidden, "a leading dot is hidden");
                    Assert.AreEqual(FileKind.Link, entries.Single(entry => entry.Name == "link").Kind);
                    Assert.AreEqual(FileKind.Other, entries.Single(entry => entry.Name == "pipe").Kind);
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{folder}'");
        }
    }

    [TestMethod]
    public async Task Files_outlive_the_terminal()
    {
        RequireFixture();
        string folder = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{folder}' && printf hi > '{folder}/a.txt'");
        try
        {
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "the files did not open");
            Assert.AreEqual(2, session.SharedCount, "the file tab counts on the connection");
            await session.DisposeAsync();
            IReadOnlyList<FileEntry> entries = await files.ListAsync(folder);
            Assert.AreEqual("a.txt", entries.Single().Name, "the files outlive the terminal");
            await files.DisposeAsync();
            Assert.IsFalse(files.IsConnected, "the files are closed");
        }
        finally
        {
            RemoteRun($"rm -rf '{folder}'");
        }
    }

    [TestMethod]
    public async Task A_server_without_sftp_says_so()
    {
        RequireFixture();
        (Session session, ShellCapture output) = await OpenShellAsync(KeyboardPort, KeyAuth("client_ed25519"));
        await using (session)
        {
            Assert.IsNull(session.OpenFiles(out string? refusal));
            Assert.AreEqual("the server does not offer file transfer (SFTP)", refusal);
            await WriteAsync(session, "echo still-$((2+2))\r");
            Assert.IsTrue(await output.WaitForAsync("still-4", TimeSpan.FromSeconds(10)), output.Text);
        }
    }

    [TestMethod]
    public async Task A_full_connection_refuses_files()
    {
        RequireFixture();
        (Session first, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
        var shells = new List<Session>();
        try
        {
            for (int i = 0; i < 9; i++)
            {
                Session? extra = first.OpenSharedShell(120, 40, out string? refusal);
                Assert.IsNotNull(extra, refusal);
                shells.Add(extra);
            }

            Task<(RemoteFiles? Files, string? Refusal)> open = Task.Run(() =>
            {
                RemoteFiles? files = first.OpenFiles(out string? refusal);
                return (files, refusal);
            });
            (RemoteFiles? opened, string? filesRefusal) = await open.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.IsNull(opened);
            Assert.AreEqual("the server allows no more channels on this connection", filesRefusal);
        }
        finally
        {
            foreach (Session shell in shells)
            {
                await shell.DisposeAsync();
            }

            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task A_folder_copies_both_ways()
    {
        RequireFixture();
        string source = Path.Combine(_directory, "source");
        string backup = Path.Combine(_directory, "backup");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        Directory.CreateDirectory(backup);
        File.WriteAllBytes(Path.Combine(source, "empty.bin"), []);
        byte[] big = new byte[3 * 1024 * 1024];
        Random.Shared.NextBytes(big);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), big);
        File.WriteAllText(Path.Combine(source, "sub", "note.txt"), "note");
        var changed = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, changed);
        }

        string remote = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{remote}'");
        try
        {
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var toServer = new CopyQueue(new LocalFiles(), files);
                    CopyReport there = await RunCopyAsync(
                        toServer,
                        [new CopyItem(CopyDirection.ToServer, _directory, new FileEntry("source", FileKind.Folder, 0, changed, false), remote)],
                        TimeSpan.FromSeconds(60));
                    Assert.AreEqual(3, there.Copied, there.Summary);
                    Assert.AreEqual(0, there.Failed.Count, there.Summary);
                    Assert.AreEqual(string.Empty, RemoteRun($"find '{remote}/source' -name '*.shh-part'"), "no part on the server");

                    var toHere = new CopyQueue(new LocalFiles(), files);
                    CopyReport here = await RunCopyAsync(
                        toHere,
                        [new CopyItem(CopyDirection.ToHere, remote, new FileEntry("source", FileKind.Folder, 0, changed, false), backup)],
                        TimeSpan.FromSeconds(60));
                    Assert.AreEqual(3, here.Copied, here.Summary);
                    Assert.AreEqual(0, here.Failed.Count, here.Summary);

                    Assert.AreEqual(Sha(Path.Combine(source, "big.bin")), Sha(Path.Combine(backup, "source", "big.bin")), "the bytes");
                    Assert.AreEqual(0, new FileInfo(Path.Combine(backup, "source", "empty.bin")).Length);
                    Assert.AreEqual("note", File.ReadAllText(Path.Combine(backup, "source", "sub", "note.txt")));
                    Assert.AreEqual(0, Directory.GetFiles(backup, "*.shh-part", SearchOption.AllDirectories).Length, "no part here");
                    TimeSpan localGap = (File.GetLastWriteTimeUtc(Path.Combine(backup, "source", "big.bin")) - changed).Duration();
                    Assert.IsTrue(localGap <= TimeSpan.FromSeconds(2), $"the local changed time: {localGap}");
                    long remoteChanged = long.Parse(RemoteRun($"stat -c %Y '{remote}/source/big.bin'").Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    long gap = Math.Abs(remoteChanged - new DateTimeOffset(changed).ToUnixTimeSeconds());
                    Assert.IsTrue(gap <= 2, $"the server's changed time differs by {gap} s");
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task Copying_skips_what_it_must()
    {
        RequireFixture();
        string remote = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{remote}/sub' && printf hello > '{remote}/ok.txt' && printf x > '{remote}/bad:name' && printf y > '{remote}/back\\slash' && ln -s sub '{remote}/link' && mkfifo '{remote}/pipe'");
        string target = Path.Combine(_directory, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "ok.txt"), "mine");
        try
        {
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var queue = new CopyQueue(new LocalFiles(), files);
                    CopyReport report = await RunCopyAsync(
                        queue,
                        [
                            new CopyItem(CopyDirection.ToHere, remote, new FileEntry("ok.txt", FileKind.File, 5, DateTime.UtcNow, false), target),
                            new CopyItem(CopyDirection.ToHere, remote, new FileEntry("bad:name", FileKind.File, 1, DateTime.UtcNow, false), target),
                            new CopyItem(CopyDirection.ToHere, remote, new FileEntry("back\\slash", FileKind.File, 1, DateTime.UtcNow, false), target),
                            new CopyItem(CopyDirection.ToHere, remote, new FileEntry("link", FileKind.Link, 0, DateTime.UtcNow, false), target),
                            new CopyItem(CopyDirection.ToHere, remote, new FileEntry("pipe", FileKind.Other, 0, DateTime.UtcNow, false), target),
                        ],
                        TimeSpan.FromSeconds(20));
                    Assert.AreEqual(0, report.Copied, report.Summary);
                    Assert.AreEqual(5, report.Skipped.Count, report.Summary);
                    Assert.AreEqual("already there", report.Skipped.Single(problem => problem.Name == "ok.txt").Reason);
                    StringAssert.Contains(report.Skipped.Single(problem => problem.Name == "bad:name").Reason, "Windows cannot hold");
                    StringAssert.Contains(report.Skipped.Single(problem => problem.Name == "back\\slash").Reason, "Windows cannot hold");
                    Assert.AreEqual("a link to a folder", report.Skipped.Single(problem => problem.Name == "link").Reason);
                    Assert.AreEqual("not a file", report.Skipped.Single(problem => problem.Name == "pipe").Reason);
                    Assert.AreEqual("mine", File.ReadAllText(Path.Combine(target, "ok.txt")), "the existing file is untouched");
                    Assert.AreEqual("ok.txt", string.Join(",", Directory.GetFiles(target, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order()), "no other file was made");
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task A_planted_part_file_is_not_followed()
    {
        RequireFixture();
        string remote = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{remote}' && printf safe > '{remote}/victim.txt' && ln -s victim.txt '{remote}/up.txt.shh-part'");
        string local = Path.Combine(_directory, "local");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "up.txt"), "hello");
        try
        {
            Assert.AreEqual("safe", RemoteRun($"cat '{remote}/victim.txt'"), "the fixture made the victim");
            (Session session, _) = await OpenShellAsync(ModernPort, KeyAuth("client_ed25519"));
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var queue = new CopyQueue(new LocalFiles(), files);
                    CopyReport report = await RunCopyAsync(
                        queue,
                        [new CopyItem(CopyDirection.ToServer, local, new FileEntry("up.txt", FileKind.File, 5, DateTime.UtcNow, false), remote)],
                        TimeSpan.FromSeconds(30));
                    Assert.AreEqual(1, report.Copied, report.Summary);
                    Assert.AreEqual("safe", RemoteRun($"cat '{remote}/victim.txt'"), $"the link's target is untouched: {RemoteRun($"ls -l '{remote}'")}");
                    Assert.AreEqual("hello", RemoteRun($"cat '{remote}/up.txt'"), "the copy is whole");
                    Assert.AreEqual(string.Empty, RemoteRun($"find '{remote}' -name '*.shh-part'"));
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task A_cut_copy_leaves_no_whole_file()
    {
        RequireFixture();
        await using var relay = new TcpRelay(ModernPort) { BytesPerSecond = 1024 * 1024 };
        string remote = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{remote}' && head -c 20000000 /dev/zero > '{remote}/big.bin'");
        string target = Path.Combine(_directory, "target");
        Directory.CreateDirectory(target);
        try
        {
            string[] hostKey = File.ReadAllText(Path.Combine(OutDirectory, "host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string knownHosts = NewKnownHostsPath($"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
            (Session session, _) = await OpenShellAsync(relay.Port, KeyAuth("client_ed25519"), knownHosts: knownHosts);
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var queue = new CopyQueue(new LocalFiles(), files);
                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.Progressed += _ => started.TrySetResult();
                    var finished = new TaskCompletionSource<CopyReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.Finished += report => finished.TrySetResult(report);
                    queue.Add([new CopyItem(CopyDirection.ToHere, remote, new FileEntry("big.bin", FileKind.File, 20000000, DateTime.UtcNow, false), target)]);
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    relay.Drop();
                    CopyReport report = await finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
                    Assert.AreEqual(1, report.Failed.Count, report.Summary);
                    Assert.AreEqual(string.Empty, string.Join(",", Directory.GetFiles(target, "*", SearchOption.AllDirectories).Select(Path.GetFileName)), "no whole file");
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    public async Task A_stopped_copy_leaves_nothing()
    {
        RequireFixture();
        await using var relay = new TcpRelay(ModernPort) { BytesPerSecond = 1024 * 1024 };
        string remote = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{remote}'");
        string local = Path.Combine(_directory, "local");
        Directory.CreateDirectory(local);
        File.WriteAllBytes(Path.Combine(local, "big.bin"), new byte[20000000]);
        try
        {
            string[] hostKey = File.ReadAllText(Path.Combine(OutDirectory, "host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string knownHosts = NewKnownHostsPath($"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
            (Session session, _) = await OpenShellAsync(relay.Port, KeyAuth("client_ed25519"), knownHosts: knownHosts);
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var queue = new CopyQueue(new LocalFiles(), files);
                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.Progressed += _ => started.TrySetResult();
                    var finished = new TaskCompletionSource<CopyReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.Finished += report => finished.TrySetResult(report);
                    queue.Add([new CopyItem(CopyDirection.ToServer, local, new FileEntry("big.bin", FileKind.File, 20000000, DateTime.UtcNow, false), remote)]);
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    queue.Stop();
                    CopyReport report = await finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
                    Assert.IsTrue(report.Stopped, report.Summary);
                    Assert.AreEqual(string.Empty, RemoteRun($"find '{remote}' -mindepth 1"), "the server folder is empty");
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{remote}'");
        }
    }

    [TestMethod]
    [DataRow(CopyDirection.ToHere)]
    [DataRow(CopyDirection.ToServer)]
    public async Task Typing_stays_quick_during_a_copy(CopyDirection direction)
    {
        RequireFixture();
        await using var relay = new TcpRelay(ModernPort) { BytesPerSecond = 512 * 1024 };
        string remote = $"/tmp/shh-files-{Guid.NewGuid():N}";
        RemoteRun($"mkdir -p '{remote}'");
        string local = Path.Combine(_directory, "local");
        string target = Path.Combine(_directory, "target");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(target);
        if (direction == CopyDirection.ToHere)
        {
            RemoteRun($"head -c 6291456 /dev/zero > '{remote}/big.bin'");
        }
        else
        {
            File.WriteAllBytes(Path.Combine(local, "big.bin"), new byte[6291456]);
        }

        try
        {
            string[] hostKey = File.ReadAllText(Path.Combine(OutDirectory, "host_ed25519.pub")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string knownHosts = NewKnownHostsPath($"[127.0.0.1]:{relay.Port} {hostKey[0]} {hostKey[1]}\n");
            (Session session, ShellCapture output) = await OpenShellAsync(relay.Port, KeyAuth("client_ed25519"), knownHosts: knownHosts);
            await using (session)
            {
                RemoteFiles files = session.OpenFiles(out string? refusal) ?? throw new AssertFailedException(refusal ?? "no files");
                await using (files)
                {
                    var queue = new CopyQueue(new LocalFiles(), files);
                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.Progressed += _ => started.TrySetResult();
                    var finished = new TaskCompletionSource<CopyReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.Finished += report => finished.TrySetResult(report);
                    CopyItem item = direction == CopyDirection.ToHere
                        ? new CopyItem(CopyDirection.ToHere, remote, new FileEntry("big.bin", FileKind.File, 6291456, DateTime.UtcNow, false), target)
                        : new CopyItem(CopyDirection.ToServer, local, new FileEntry("big.bin", FileKind.File, 6291456, DateTime.UtcNow, false), remote);
                    queue.Add([item]);
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

                    // The plan's window: from two seconds in, fifteen answers are timed.
                    await Task.Delay(2000);
                    var times = new List<double>();
                    for (int i = 0; i < 15; i++)
                    {
                        var watch = Stopwatch.StartNew();
                        await WriteAsync(session, $"echo t{i}$((1+1))\r");
                        Assert.IsTrue(await output.WaitForAsync($"t{i}2", TimeSpan.FromSeconds(10)), output.Text);
                        times.Add(watch.Elapsed.TotalMilliseconds);
                    }

                    times.Sort();
                    Console.WriteLine($"typing {direction}: {string.Join(",", times.Select(time => time.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}");
                    Assert.IsTrue(times[7] < 600, $"the median answer: {times[7]:0} ms; {string.Join(",", times.Select(time => time.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}");
                    Assert.IsTrue(queue.IsRunning, "the copy was still running");
                    queue.Stop();
                    await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
            }
        }
        finally
        {
            RemoteRun($"rm -rf '{remote}'");
        }
    }

    private static async Task<CopyReport> RunCopyAsync(CopyQueue queue, IReadOnlyList<CopyItem> items, TimeSpan timeout)
    {
        var finished = new TaskCompletionSource<CopyReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Finished += report => finished.TrySetResult(report);
        queue.Add(items);
        return await finished.Task.WaitAsync(timeout);
    }

    private static string Sha(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Runs one command on the fixture as <c>sshtest</c>, through a client of its own.</summary>
    private static string RemoteRun(string command)
    {
        using var key = new PrivateKeyFile(KeyPath("client_ed25519"));
        using var client = new SshClient(TestHost, ModernPort, PasswordUser, key);
        client.Connect();
        return client.RunCommand(command).Execute();
    }
}

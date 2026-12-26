using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SshConfigTests
{
    private static readonly string[] IncludedAliases = ["included", "second", "local"];
    private string _directory = string.Empty;
    private string? _keyDirectory;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);

        // A default key of its own: the note about hosts without a key does not
        // depend on this PC.
        _keyDirectory = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        string keys = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(keys);
        File.WriteAllText(Path.Combine(keys, "id_ed25519"), string.Empty);
        Environment.SetEnvironmentVariable("SSH_KEY_DIR", keys);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("SSH_KEY_DIR", _keyDirectory);
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private string WriteConfig(string text, string name = "config")
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    [TestMethod]
    public void Syntax_quotes_comments_and_defaults()
    {
        string path = WriteConfig("""
            # comment
            Host plain
            Host nas
                HostName "nas.lan"
                User = bmr
                Port 2200
                IdentityFile "~/.ssh/id_ed25519"
            """);

        SshConfigResult result = SshConfig.Load(path);

        Assert.IsNull(result.Notes.SingleOrDefault(note => note.Contains("Match", StringComparison.Ordinal)));
        Assert.AreEqual(2, result.Hosts.Count);
        SshConfigHost plain = result.Hosts[0];
        Assert.AreEqual("plain", plain.HostName);
        Assert.AreEqual(22, plain.Port);
        Assert.AreEqual(Environment.UserName, plain.User);
        Assert.AreEqual(string.Empty, plain.IdentityFile);
        Assert.IsTrue(plain.IsValid);

        SshConfigHost nas = result.Hosts[1];
        Assert.AreEqual("nas.lan", nas.HostName);
        Assert.AreEqual(2200, nas.Port);
        Assert.AreEqual("bmr", nas.User);
        StringAssert.EndsWith(nas.IdentityFile, "id_ed25519");
    }

    [TestMethod]
    public void Patterns_first_value_wins_and_negation_vetoes_a_block()
    {
        string path = WriteConfig("""
            Host *
                User default
                Port 2201
            Host nas
                HostName nas.lan
                User bmr
            Host pi
                HostName pi.lan
            Host *.lan !bad.lan
                User lan
            Host bad.lan
                User bad
            Host !pi
                IdentityFile ~/.ssh/negated
            """);

        SshConfigResult result = SshConfig.Load(path);
        SshConfigHost nas = result.Hosts.Single(host => host.Name == "nas");
        SshConfigHost pi = result.Hosts.Single(host => host.Name == "pi");
        SshConfigHost bad = result.Hosts.Single(host => host.Name == "bad.lan");

        Assert.AreEqual("nas.lan", nas.HostName);
        Assert.AreEqual("default", nas.User);
        Assert.AreEqual(2201, nas.Port);
        Assert.AreEqual("default", pi.User);
        Assert.AreEqual("default", bad.User);
        Assert.IsFalse(result.Hosts.Any(host => host.Name == "*"));
        Assert.IsFalse(result.Hosts.Any(host => host.Name == "!bad.lan"));

        // Like ssh, a block of only negated patterns applies to no host.
        Assert.AreEqual(string.Empty, nas.IdentityFile);
    }

    [TestMethod]
    public void Tokens_resolve_and_an_unknown_token_is_skipped()
    {
        string path = WriteConfig("""
            Host foo
                HostName %h.example.com
                User bob
                IdentityFile ~/.ssh/%h_%n_%u_%r_%%
            Host other
                HostName other.example
                IdentityFile ~/.ssh/%z
            """);

        SshConfigResult result = SshConfig.Load(path);
        SshConfigHost foo = result.Hosts.Single(host => host.Name == "foo");
        SshConfigHost other = result.Hosts.Single(host => host.Name == "other");

        Assert.AreEqual("foo.example.com", foo.HostName);
        // In IdentityFile, %h is the HostName and %n the alias, as in ssh.
        StringAssert.Contains(foo.IdentityFile, "foo.example.com_foo_");
        StringAssert.Contains(foo.IdentityFile, "_bob_%");
        Assert.AreEqual(string.Empty, other.IdentityFile);
        Assert.IsTrue(other.Notes.Any(note => note.Contains("IdentityFile", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Include_globs_relative_paths_and_missing_files()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "conf.d"));
        WriteConfig("Host included\n  HostName included.lan\n", Path.Combine("conf.d", "one.conf"));
        WriteConfig("Host second\n  User bmr\n", Path.Combine("conf.d", "two.conf"));
        // A plain Include names one file, never its neighbours.
        WriteConfig("Host sibling\n", Path.Combine("conf.d", "sibling.txt"));
        string includePath = Path.Combine(_directory, "conf.d", "*.conf");
        string path = WriteConfig($"""
            Include {includePath}
            Include missing.conf
            Include {Path.Combine(_directory, "conf.d", "two.conf")}
            Host local
                HostName local.lan
            """);

        SshConfigResult result = SshConfig.Load(path);

        CollectionAssert.AreEquivalent(
            IncludedAliases,
            result.Hosts.Select(host => host.Name).ToArray());
        Assert.AreEqual("included.lan", result.Hosts.Single(host => host.Name == "included").HostName);
        Assert.AreEqual("bmr", result.Hosts.Single(host => host.Name == "second").User);

        // Two files that include each other: the read ends with one note per
        // loop, and no host is read twice (vetting E-1).
        string loopA = Path.Combine(_directory, "a.conf");
        string loopB = Path.Combine(_directory, "b.conf");
        WriteConfig($"Include {loopB}\nHost from-a\n  HostName a.lan\n", "a.conf");
        WriteConfig($"Include {loopA}\nHost from-b\n  HostName b.lan\n", "b.conf");
        SshConfigResult loop = SshConfig.Load(loopA);
        Assert.AreEqual(
            1,
            loop.Notes.Count(note => note.StartsWith("include loop:", StringComparison.Ordinal)),
            "an include loop is noted and stopped");
        Assert.AreEqual(1, loop.Hosts.Count(host => host.Name == "from-a"), "the looping file's host is read once");

        // A fan-out is not just a loop: every simple path is walked, so three
        // files that each include the other two read many times. The budget
        // must stop that, once, and not hang (vetting E-1/T67-11).
        string fan = Path.Combine(_directory, "fan");
        Directory.CreateDirectory(fan);
        string fanA = Path.Combine(fan, "f1.conf");
        string fanB = Path.Combine(fan, "f2.conf");
        string fanC = Path.Combine(fan, "f3.conf");
        string pad = new string('#', 350_000);
        WriteConfig($"{pad}\nInclude {fanB}\nInclude {fanC}\nHost fan-a\n", Path.Combine("fan", "f1.conf"));
        WriteConfig($"{pad}\nInclude {fanA}\nInclude {fanC}\nHost fan-b\n", Path.Combine("fan", "f2.conf"));
        WriteConfig($"{pad}\nInclude {fanA}\nInclude {fanB}\nHost fan-c\n", Path.Combine("fan", "f3.conf"));

        SshConfigResult? fanResult = null;
        Task read = Task.Run(() => fanResult = SshConfig.Load(fanA));
        Assert.IsTrue(read.Wait(TimeSpan.FromSeconds(30)), "a fan-out include stops at the budget");
        Assert.IsNotNull(fanResult);
        Assert.AreEqual(
            1,
            fanResult.Notes.Count(note => note.StartsWith("include: too much read, stopped at ", StringComparison.Ordinal)),
            "a fan-out include stops at the budget");

        // Nine tiny files that each include the whole folder: every simple
        // path is about a million reads, and at ~150 bytes a file the byte cap
        // would let several thousand through. The 1,000-file cap stops it:
        // exactly 1,000 files are read, so their 1,000 IdentityFile lines are
        // the host's one plus 999 noted, and the budget is noted once though
        // many paths are refused after it (vetting T67-11, F345-4/5).
        string tiny = Path.Combine(_directory, "tiny");
        Directory.CreateDirectory(tiny);
        string tinyAll = Path.Combine(tiny, "*.conf");
        for (int i = 1; i <= 9; i++)
        {
            WriteConfig($"Include {tinyAll}\nHost fanned\n  IdentityFile ~/.ssh/fanned\n", Path.Combine("tiny", $"t{i}.conf"));
        }

        SshConfigResult? tinyResult = null;
        Task tinyRead = Task.Run(() => tinyResult = SshConfig.Load(Path.Combine(tiny, "t1.conf")));
        Assert.IsTrue(tinyRead.Wait(TimeSpan.FromSeconds(30)), "a fan-out of small files stops at the file cap");
        Assert.IsNotNull(tinyResult);
        CollectionAssert.Contains(
            tinyResult.Hosts.Single(host => host.Name == "fanned").Notes.ToList(),
            "999 more IdentityFile line(s) not imported",
            "the 1,000-file cap, not the byte cap, stops a fan-out of small files");
        Assert.AreEqual(
            1,
            tinyResult.Notes.Count(note => note.StartsWith("include: too much read, stopped at ", StringComparison.Ordinal)),
            "a spent budget is noted once, not once per refused path");
    }

    [TestMethod]
    public void A_network_or_device_include_is_not_followed()
    {
        string path = WriteConfig("""
            Include \\127.0.0.1\nonexistent\x
            Include //?/C:/x
            Host a
                HostName a.lan
            """);

        SshConfigResult result = SshConfig.Load(path);

        SshConfigHost host = result.Hosts.Single();
        Assert.AreEqual("a", host.Name);
        Assert.AreEqual("a.lan", host.HostName);
        string[] expected =
        [
            @"include not followed: \\127.0.0.1\nonexistent\x",
            "include not followed: //?/C:/x",
        ];
        CollectionAssert.AreEqual(expected, result.Notes.ToArray());
    }

    [TestMethod]
    public void Match_blocks_are_skipped_but_their_commands_never_run()
    {
        string marker = Path.Combine(_directory, "must-not-exist");
        // No inner quotes: the config's own quoting must not be what keeps the
        // marker from being made (vetting M-22).
        string command = OperatingSystem.IsWindows()
            ? $"cmd /c echo x > {marker}"
            : $"touch {marker}";
        string path = WriteConfig($"""
            Match exec "{command}"
                User ignored
            Host real
                HostName real.lan
            """);

        SshConfigResult result = SshConfig.Load(path);

        Assert.AreEqual(1, result.Hosts.Count);
        Assert.AreEqual("real", result.Hosts[0].Name);
        Assert.AreEqual(Environment.UserName, result.Hosts[0].User);
        Assert.IsTrue(result.Notes.Contains("Match blocks are not imported"));
        Assert.IsFalse(File.Exists(marker), "the Match exec command never runs");
    }

    [TestMethod]
    public void Only_a_single_alias_proxy_jump_is_imported()
    {
        string path = WriteConfig("""
            Host plain
                ProxyJump bastion
            Host chain
                ProxyJump a,b
            Host user
                ProxyJump bmr@bastion.lan:2200
            Host off
                ProxyJump none
            """);

        Dictionary<string, SshConfigHost> hosts = SshConfig.Load(path).Hosts.ToDictionary(host => host.Name);
        Assert.AreEqual("bastion", hosts["plain"].Jump);
        Assert.AreEqual(string.Empty, hosts["chain"].Jump);
        Assert.IsTrue(hosts["chain"].Notes.Contains("ProxyJump a,b is not imported (each hop's own ProxyJump must name the one before it)"), string.Join(" | ", hosts["chain"].Notes));
        Assert.AreEqual(string.Empty, hosts["user"].Jump);
        Assert.IsTrue(hosts["user"].Notes.Any(note => note.StartsWith("ProxyJump bmr@bastion.lan:2200 is not imported", StringComparison.Ordinal)));
        Assert.AreEqual(string.Empty, hosts["off"].Jump);
        Assert.AreEqual(0, hosts["off"].Notes.Count, "none is no jump and nothing to note");

        string chainedPath = WriteConfig("""
            Host far
                ProxyJump near,mid
            Host mid
                ProxyJump near
            Host near
            """);
        Dictionary<string, SshConfigHost> chained = SshConfig.Load(chainedPath).Hosts.ToDictionary(host => host.Name);
        Assert.AreEqual("mid", chained["far"].Jump, "a valid ProxyJump chain is imported");
        Assert.IsFalse(chained["far"].Notes.Any(note => note.StartsWith("ProxyJump", StringComparison.Ordinal)), "and is not noted");

        string brokenPath = WriteConfig("""
            Host far
                ProxyJump near,mid
            Host mid
            Host near
            """);
        SshConfigHost broken = SshConfig.Load(brokenPath).Hosts.Single(host => host.Name == "far");
        Assert.AreEqual(string.Empty, broken.Jump);
        Assert.IsTrue(broken.Notes.Contains("ProxyJump near,mid is not imported (each hop's own ProxyJump must name the one before it)"));
    }

    [TestMethod]
    public void Forwards_are_imported_as_the_apps_lines()
    {
        string path = WriteConfig("""
            Host fwd
                LocalForward 8080 web:80
                LocalForward 0.0.0.0:8080 web:80
                LocalForward [::1]:8080 [fd00::1]:80
                RemoteForward 9000 localhost:22
                DynamicForward 1080
                LocalForward /tmp/s web:80
            """);

        SshConfigHost host = SshConfig.Load(path).Hosts.Single();
        string[] expectedForwards =
        [
            "L 127.0.0.1:8080:web:80",
                "L 0.0.0.0:8080:web:80",
                "L [::1]:8080:[fd00::1]:80",
                "R 127.0.0.1:9000:localhost:22",
            "D 127.0.0.1:1080",
        ];
        CollectionAssert.AreEqual(expectedForwards, host.Forwards.ToArray());
        Assert.IsTrue(host.Notes.Contains("forward not imported: localforward /tmp/s web:80"), string.Join(" | ", host.Notes));
    }

    [TestMethod]
    public void Keepalive_compression_agent_x11_and_setenv_are_imported()
    {
        string path = WriteConfig("""
            Host one
                ServerAliveInterval 15
                Compression yes
                ForwardAgent yes
                ForwardX11 yes
                SetEnv A=1 B=2
                SetEnv C=3
            Host huge
                ServerAliveInterval 99999
            Host none
            Host bad
                SetEnv 1BAD=x
            Host zero
                ServerAliveInterval 0
            Host junk
                ServerAliveInterval abc
            Host caps
                Compression Yes
                ForwardAgent YES
                ForwardX11 True
            """);

        Dictionary<string, SshConfigHost> hosts = SshConfig.Load(path).Hosts.ToDictionary(host => host.Name);
        Assert.AreEqual(0, hosts["zero"].KeepAlive, "0 is keepalive off, not the setting's");
        Assert.IsNull(hosts["junk"].KeepAlive, "not a number is the setting's");
        Assert.IsTrue(hosts["caps"].Compression, "Yes in any case");
        Assert.IsTrue(hosts["caps"].ForwardAgent, "YES in any case");
        Assert.IsTrue(hosts["caps"].ForwardX11, "True in any case");
        Assert.IsNull(hosts["none"].Compression, "none given is the setting's");
        Assert.AreEqual(15, hosts["one"].KeepAlive);
        Assert.AreEqual(AppSettings.MaxKeepAlive, hosts["huge"].KeepAlive);
        Assert.IsNull(hosts["none"].KeepAlive);
        Assert.IsTrue(hosts["one"].Compression);
        Assert.IsTrue(hosts["one"].ForwardAgent);
        Assert.IsTrue(hosts["one"].ForwardX11);
        Assert.IsTrue(hosts["one"].Notes.Contains("X11 forwarding to localhost:0"));
        string[] expectedEnvironment = ["A=1", "B=2"];
        string[] actualEnvironment = hosts["one"].Environment.Select(pair => $"{pair.Key}={pair.Value}").ToArray();
        CollectionAssert.AreEqual(expectedEnvironment, actualEnvironment, string.Join("|", actualEnvironment));
        Assert.IsTrue(hosts["bad"].Notes.Contains("SetEnv 1BAD=x is not NAME=value"));
        Assert.AreEqual(0, hosts["bad"].Environment.Count);
    }

    [TestMethod]
    public void What_the_app_will_not_imitate_is_noted()
    {
        string path = WriteConfig("""
            Host notes
                StrictHostKeyChecking no
                UserKnownHostsFile /tmp/known_hosts
                ProxyCommand nc %h %p
                CertificateFile ~/.ssh/id_ed25519-cert.pub
            """);

        SshConfigHost host = SshConfig.Load(path).Hosts.Single();
        CollectionAssert.Contains(host.Notes.ToList(), "host key checking is always on");
        CollectionAssert.Contains(host.Notes.ToList(), "known_hosts location not imported");
        CollectionAssert.Contains(host.Notes.ToList(), "ProxyCommand is not run");
        CollectionAssert.Contains(host.Notes.ToList(), "certificate file not imported · a <key>-cert.pub beside the key is used");
    }

    [TestMethod]
    public void Unsupported_options_refusals_and_defaults_are_reported()
    {
        string path = WriteConfig("""
            Host jump
                HostName jump.lan
                ProxyJump bastion
                LocalForward 8080 localhost:80
                CertificateFile ~/.ssh/id_ed25519-cert.pub
            Host badport
                Port 0
            Host badhost
                HostName "bad host"
            Host baduser
                User root@10.0.0.1
            """);

        SshConfigResult result = SshConfig.Load(path);
        SshConfigHost jump = result.Hosts.Single(host => host.Name == "jump");
        Assert.AreEqual("bastion", jump.Jump, "a plain alias becomes the jump host");
        Assert.IsTrue(jump.Notes.Contains("goes through jump host bastion"), string.Join(" | ", jump.Notes));
        Assert.IsTrue(jump.Forwards.Contains("L 127.0.0.1:8080:localhost:80"), string.Join(" | ", jump.Forwards));

        Assert.IsFalse(result.Hosts.Single(host => host.Name == "badport").IsValid);
        Assert.IsFalse(result.Hosts.Single(host => host.Name == "badhost").IsValid);
        Assert.IsFalse(result.Hosts.Single(host => host.Name == "baduser").IsValid);
    }

    [TestMethod]
    public void Parser_agrees_with_openssh_g()
    {
        string ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh))
        {
            Assert.Inconclusive("OpenSSH's ssh.exe is not installed");
        }

        string path = WriteConfig("""
            Host nas
                HostName nas.lan
                User bmr
                Port 2222
                IdentityFile ~/.ssh/id_ed25519
            Host *
                User fallback
            """);
        SshConfigResult parsed = SshConfig.Load(path);
        foreach (SshConfigHost host in parsed.Hosts)
        {
            var info = new ProcessStartInfo(ssh)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-G");
            info.ArgumentList.Add("-F");
            info.ArgumentList.Add(path);
            info.ArgumentList.Add(host.Name);
            using Process process = Process.Start(info)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                Assert.Inconclusive($"ssh -G refused the test config: {process.StandardError.ReadToEnd()}");
            }

            Dictionary<string, string> values = output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Select(line => (Index: line.IndexOf(' '), Line: line))
                .Where(item => item.Index > 0)
                .ToDictionary(item => item.Line[..item.Index], item => item.Line[(item.Index + 1)..]);

            Assert.AreEqual(values["hostname"], host.HostName, host.Name);
            Assert.AreEqual(values["user"], host.User, host.Name);
            Assert.AreEqual(int.Parse(values["port"], CultureInfo.InvariantCulture), host.Port, host.Name);
            string firstIdentity = output.Split('\n')
                .First(line => line.TrimStart().StartsWith("identityfile ", StringComparison.Ordinal))
                .Trim()["identityfile ".Length..];
            Assert.AreEqual(NormalizeIdentity(firstIdentity), NormalizeIdentity(host.IdentityFile), host.Name);
        }
    }

    private static string NormalizeIdentity(string path)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(home, path[2..]);
        }

        return Path.GetFullPath(path);
    }
}

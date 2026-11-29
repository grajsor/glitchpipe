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

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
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
        string command = OperatingSystem.IsWindows()
            ? $"cmd /c echo x > \"{marker}\""
            : $"sh -c 'touch \"{marker}\"'";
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
        Assert.IsFalse(File.Exists(marker));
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
        Assert.IsTrue(hosts["chain"].Notes.Contains("ProxyJump a,b is not imported (one saved session only)"));
        Assert.AreEqual(string.Empty, hosts["user"].Jump);
        Assert.IsTrue(hosts["user"].Notes.Any(note => note.StartsWith("ProxyJump bmr@bastion.lan:2200 is not imported", StringComparison.Ordinal)));
        Assert.AreEqual(string.Empty, hosts["off"].Jump);
        Assert.AreEqual(0, hosts["off"].Notes.Count, "none is no jump and nothing to note");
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
        Assert.IsTrue(jump.Notes.Any(note => note.Contains("forwarding", StringComparison.Ordinal)));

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

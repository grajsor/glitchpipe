using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;

namespace Ssh.App;

// Opening the server's shell: the terminal, the environment, and asking for
// agent and X11 forwarding.
public sealed partial class Session
{
    /// <summary>
    /// A shell channel's receive window: the server may send this much before the
    /// terminal has read it, and it is reopened only as the terminal reads
    /// (fkshh.14). A slow terminal therefore holds back only its own shell; the
    /// connection's other channels keep running.
    /// </summary>
    private const uint ReceiveWindow = 1024 * 1024;

    /// <summary>The account's shell; null when the server refuses it a terminal or a shell, and the connection is there (PLAN.md 3.16).</summary>
    private ShellStream? OpenShell(SshClient client)
    {
        IDictionary<TerminalModes, uint> modes = new Dictionary<TerminalModes, uint>
        {
            [TerminalModes.IUTF8] = 1,
            [TerminalModes.VERASE] = 0x7F,
        };

        try
        {
            // On a thread of its own: when the server closes the channel between two requests, SSH.NET waits out its
            // time limit for an answer that cannot come. Looked at twice: one that came before the close still counts.
            ShellStream? asked = null;
            Task<ShellStream?> opening = Task.Factory.StartNew(
                () => OpenShellWithEnvironment(client, modes, made => asked = made),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            for (bool closed = false; Task.WaitAny([opening], 250) < 0;)
            {
                if (closed)
                {
                    // What it still throws at its time limit is no news to anyone.
                    _ = opening.ContinueWith(static late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    WithoutShell();
                    return null;
                }

                closed = Volatile.Read(ref asked) is { CanWrite: false } && client.IsConnected;
            }

            return opening.GetAwaiter().GetResult();
        }
        catch (MissingMemberException)
        {
            // SSH.NET 2026.0.1 has no public way to send an `env` channel
            // request. If the pinned internals ever move, fall back to the
            // public path: the shell still opens, only the environment is missing.
            ColorTermAdvertised = false;
            RefusedEnvironment = [.. _options.Environment.Select(pair => pair.Key)];
            return client.CreateShellStream(
                TerminalType,
                Columns,
                Rows,
                Columns * CellPixelWidth,
                Rows * CellPixelHeight,
                ShellBufferSize,
                modes);
        }
    }

    /// <summary>
    /// SSH.NET exposes neither <c>ChannelSession.SendEnvironmentVariableRequest</c>
    /// nor a ShellStream overload that takes environment variables, and an
    /// OpenSSH server only accepts <c>env</c> while the session is still in the
    /// larval state (before the shell request). This drives ShellStream's own
    /// channel through the pinned internals: open and pty; the rest goes together (<c>RequestShell</c>, fkshh).
    /// </summary>
    private ShellStream? OpenShellWithEnvironment(SshClient client, IDictionary<TerminalModes, uint> modes, Action<ShellStream> made)
    {
        PropertyInfo? sessionProperty = typeof(SshClient).GetProperty(
            "Session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        object? sshSession = sessionProperty?.GetValue(client);
        if (sshSession is null)
        {
            throw new MissingMemberException(typeof(SshClient).FullName, "Session");
        }

        ConstructorInfo? constructor = typeof(ShellStream)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .FirstOrDefault(c =>
            {
                ParameterInfo[] parameters = c.GetParameters();
                return parameters.Length == 3 &&
                    parameters[1].ParameterType == typeof(int) &&
                    parameters[2].ParameterType == typeof(bool);
            });
        if (constructor is null)
        {
            throw new MissingMemberException(typeof(ShellStream).FullName, ".ctor(ISession, int, bool)");
        }

        var shell = (ShellStream)constructor.Invoke([sshSession, ShellBufferSize, false]);
        made(shell);
        try
        {
            // The window opens only as the terminal reads (fkshh.14), so a slow
            // terminal holds back this shell instead of the whole connection.
            shell.PaceReceiveWindow(ReceiveWindow);

            FieldInfo? channelField = typeof(ShellStream).GetField(
                "_channel",
                BindingFlags.Instance | BindingFlags.NonPublic);
            object? channel = channelField?.GetValue(shell);
            if (channel is null)
            {
                throw new MissingMemberException(typeof(ShellStream).FullName, "_channel");
            }

            Type channelType = channel.GetType();
            EventInfo requests = channelType.GetEvent("RequestReceived") ?? throw new MissingMemberException(channelType.FullName, "RequestReceived");
            requests.AddEventHandler(channel, Delegate.CreateDelegate(requests.EventHandlerType!, this, ((Action<object?, EventArgs>)OnShellRequest).Method));
            _ = InvokeChannel(channelType, channel, "Open");

            bool pseudoTerminal = (bool)InvokeChannel(
                channelType,
                channel,
                "SendPseudoTerminalRequest",
                TerminalType,
                Columns,
                Rows,
                Columns * CellPixelWidth,
                Rows * CellPixelHeight,
                modes)!;
            if (!pseudoTerminal)
            {
                return NoShell();
            }

            // Agent forwarding (PLAN.md 3.10): the server's agent channels get
            // fresh connections to the local agent's pipe; asked before the shell.
            AgentForwarded = false;
            AgentForwardedAllKeys = false;
            AgentForwardingAsked = false;
            if (_options.ForwardAgent)
            {
                if (_options.ForwardAllAgentKeys)
                {
                    if (!_agentAnswered)
                    {
                        client.ForwardAgent(() =>
                        {
                            bool asks = AsksBeforeAgentSigns();
                            if (!AgentChannels.TryOpen(
                                // Asking blocks until the user answers: off SSH.NET's receive
                                // thread, so the connection's other channels keep running.
                                () => asks
                                    ? ScopedAgentStream.EveryKey(
                                        request => SshAgent.ExchangeAsync(request, TimeSpan.FromSeconds(60)),
                                        CountAgentSignature,
                                        MaySign)
                                    : new AgentCountStream(SshAgent.OpenPipe(), CountAgentSignature),
                                out Stream stream,
                                // A pass-through cannot ask: it ends once the setting is on, and the program's next channel asks.
                                () => MayForwardAgent() && (asks || !AsksBeforeAgentSigns())))
                            {
                                SayRefused(ref _agentRefusalSaid, AgentRefusal);
                            }

                            return stream;
                        });
                        _agentAnswered = true;
                    }

                    AgentForwardedAllKeys = true;
                }
                else
                {
                    byte[]? key = AuthenticatedKeyBlob;
                    _ = Lent();
                    if (!_agentAnswered)
                    {
                        client.ForwardAgent(() =>
                        {
                            if (!AgentChannels.TryOpen(
                                () => new ScopedAgentStream(
                                    Lent(),
                                    request => SshAgent.ExchangeAsync(request, TimeSpan.FromSeconds(60)),
                                    CountAgentSignature,
                                    MaySign),
                                out Stream stream,
                                MayForwardAgent))
                            {
                                SayRefused(ref _agentRefusalSaid, AgentRefusal);
                            }

                            return stream;
                        });
                        _agentAnswered = true;
                    }

                    // Looked up for each channel: the key can come to the agent, or leave it, while the connection is up.
                    byte[][] Lent()
                    {
                        bool held = key is not null && SshAgent.KeysFor([key]) is not null;
                        Volatile.Write(ref (_agentCounter ?? this)._agentHasKey, held);
                        return held ? [key!] : [];
                    }
                }

                // Switched off since the login began: not asked for, but a Duplicate may ask later (PLAN.md 3.10).
                AgentForwardingAsked = MayForwardAgent();
            }

            // X11 forwarding (PLAN.md 3.11): a one-time cookie for this
            // connection; each x11 channel must present it (X11GateStream).
            X11Forwarded = false;
            byte[]? x11Cookie = null;
            if (_options.X11 is { } display)
            {
                byte[] cookie = _x11Cookie ??= X11GateStream.NewCookie();
                if (!_x11Answered)
                {
                    client.ForwardX11(() =>
                    {
                        if (!_x11Budget.TryOpen(() => new X11GateStream(display, cookie), out Stream stream))
                        {
                            SayRefused(ref _x11RefusalSaid, "X11: more than 16 at once, one was refused");
                        }

                        return stream;
                    });
                    _x11Answered = true;
                }

                x11Cookie = X11GateStream.Hex(cookie);
            }

            // One round trip for all of them (PLAN.md 3.4), and only now: a server that gives no terminal is asked for none.
            KeyValuePair<string, string>[] environment = [new("COLORTERM", "truecolor"), .. _options.Environment];
            var accepted = shell.RequestShell(environment, AgentForwardingAsked, x11Cookie, (uint)(_options.X11?.Screen ?? 0));
            _shellStartedAt = Stopwatch.GetTimestamp();
            ColorTermAdvertised = accepted.Environment[0];
            RefusedEnvironment = [.. environment.Where((_, i) => i > 0 && !accepted.Environment[i]).Select(pair => pair.Key)];
            AgentForwarded = AgentForwardingAsked && (accepted.Agent || _shared is { ForwardsAgent: true });
            X11Forwarded = accepted.X11;
            return accepted.Shell ? shell : NoShell();
        }
        catch when (!shell.CanWrite && client.EndedWith is null && IsLive(client))
        {
            return NoShell(); // the server closed the channel between two requests: no shell either
        }
        catch
        {
            shell.Dispose();
            if (client.EndedWith is { } end)
            {
                throw end; // what failed here failed with the connection
            }

            throw;
        }

        // Its channel is closed: a server that allows one for each connection has it for Files.
        ShellStream? NoShell()
        {
            shell.Dispose();
            if (SpinWait.SpinUntil(() => client.EndedWith is not null, TimeSpan.FromMilliseconds(200)))
            {
                throw client.EndedWith!; // it refused more than the shell
            }

            WithoutShell();
            return null;
        }
    }

    /// <summary>
    /// The server says how the shell ended, on SSH.NET's receive thread and before it closes the shell's channel. One that
    /// failed right after its start, with nothing sent to it, is an account without a shell (PLAN.md 3.16).
    /// </summary>
    private void OnShellRequest(object? sender, EventArgs e)
    {
        if (e.GetType().GetProperty("Info")?.GetValue(e) is not RequestInfo info)
        {
            return;
        }

        bool failed = info.RequestName == "exit-signal" ||
            (info.RequestName == "exit-status" && info.GetType().GetProperty("ExitStatus")?.GetValue(info) is uint and not 0);
        if (failed && !_shellWrittenTo &&
            (_shellStartedAt == 0 || Stopwatch.GetElapsedTime(_shellStartedAt) < TimeSpan.FromSeconds(5)))
        {
            _shellFailedAtOnce = true;
        }
    }

    private static object? InvokeChannel(Type channelType, object channel, string name, params object?[] args)
    {
        MethodInfo? method = channelType
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
        if (method is null)
        {
            throw new MissingMemberException(channelType.FullName, name);
        }

        try
        {
            return method.Invoke(channel, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

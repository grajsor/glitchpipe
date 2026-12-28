using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;

namespace Ssh.App;

// Opening the server's shell, with environment, agent and X11 forwarding.
public sealed partial class Session
{
    /// <summary>
    /// The server may send this much before the terminal reads it. The window reopens only as the terminal reads, so a
    /// slow terminal holds back only its own shell.
    /// </summary>
    private const uint ReceiveWindow = 1024 * 1024;

    /// <summary>Null when the server refuses a terminal or a shell but stays connected (PLAN.md 3.16).</summary>
    private ShellStream? OpenShell(SshClient client)
    {
        IDictionary<TerminalModes, uint> modes = new Dictionary<TerminalModes, uint>
        {
            [TerminalModes.IUTF8] = 1,
            [TerminalModes.VERASE] = 0x7F,
        };

        try
        {
            // This runs on its own thread: if the server closes the channel between two requests, SSH.NET waits out its
            // time limit. "Closed" is checked twice, so an answer from before the close still counts.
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
                    // Its later timeout error does not matter.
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
            // SSH.NET 2026.0.1 has no public way to send an `env` request. If the internals ever move, the public path
            // still opens the shell, without the environment.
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
    /// SSH.NET has no public way to send <c>env</c> requests, and OpenSSH takes them only before the shell request. So
    /// this drives ShellStream's channel through pinned internals: open and pty, then the rest together
    /// (<c>RequestShell</c>, fkshh).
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

            // Agent forwarding (PLAN.md 3.10): each agent channel from the server gets a new connection to the local
            // agent's pipe. Ask for it before the shell.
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
                                () => ScopedAgentStream.EveryKey(
                                    request => SshAgent.ExchangeAsync(request, TimeSpan.FromSeconds(60)),
                                    CountAgentSignature,
                                    MaySign,
                                    oldRsa: !asks),
                                out Stream stream,
                                MayForwardAgent))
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

                    // Looked up for each channel, as the key can join or leave the agent while connected.
                    byte[][] Lent()
                    {
                        bool held = key is not null && SshAgent.KeysFor([key]) is not null;
                        Volatile.Write(ref (_agentCounter ?? this)._agentHasKey, held);
                        return held ? [key!] : [];
                    }
                }

                // If switched off during the login it is not asked for, but a Duplicate may ask later (PLAN.md 3.10).
                AgentForwardingAsked = MayForwardAgent();
            }

            // X11 forwarding (PLAN.md 3.11): each x11 channel must present this connection's one-time cookie
            // (X11GateStream).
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

            // All requests go in one round trip (PLAN.md 3.4), only now, as a server without a terminal is asked for
            // nothing.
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

        // Closing the channel frees it for Files on a server that allows only one.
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
    /// Comes on SSH.NET's receive thread before the channel closes. A failure right after the start, with nothing sent,
    /// means the account has no shell (PLAN.md 3.16).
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

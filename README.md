# ssh

A Windows SSH client: one host per tab, a real xterm-compatible terminal, and a
deliberately modern algorithm allow-list. Revision 1 of [PLAN.md](PLAN.md), in
.NET 11 / WPF, with the look from [DESIGNGUIDE.md](DESIGNGUIDE.md).

## Requirements

- Windows 10/11 with the WebView2 Runtime (it ships with Windows 11).
- .NET 11 SDK (`11.0.100` used here) to build.
- WSL with an Ubuntu distribution for the live tests. The tests use the WSL
  sshd fixture on `localhost:2222–2224`; without it they are **Inconclusive**,
  so `dotnet test` stays green on a machine without WSL.

## Build

```powershell
.\build.ps1               # dotnet test, then publish .\Ssh.App.exe into this folder
.\build.ps1 -NoTest       # publish only
.\build.ps1 -Acceptance   # then the UI acceptance tests against that exe (they open windows)
```

`build.ps1` publishes the single-file exe (section Publish) and copies it to
the repository root as `Ssh.App.exe` (gitignored). For a plain build:
`dotnet build ssh.slnx -c Release`.

## Tests

```powershell
# fixture: three sshd instances, keys, user; idempotent
wsl.exe -e bash tests/sshd/up.sh

dotnet test tests/Ssh.Tests/Ssh.Tests.csproj -c Release

# stop only the pids up.sh wrote
wsl.exe -e bash tests/sshd/down.sh
```

The fixture creates:

| Instance | Port | Auth |
|---|---|---|
| modern | 2222 | key or password, allow-list algorithms only |
| kbd | 2223 | key or keyboard-interactive password |
| legacy | 2224 | legacy algorithms only, so the client must refuse at kex |

Generated keys, the random password and the logs live in `tests/sshd/out/`
(gitignored). The password is in `out/password`; the encrypted key's passphrase
is `fixture-passphrase`. `SSH_TEST_HOST` overrides `127.0.0.1` if WSL's
localhost forwarding is off.

When trying the fixture by hand, point the key field at the **absolute path** of
`tests\sshd\out\client_ed25519` (or `client_ecdsa384`, `client_rsa3072`,
`client_ed25519_enc`). Those keys are not in the app's key dropdown, which lists
only `~/.ssh/id_*`; using your own key there gets the expected
`authentication failed: the server refused the key ~/.ssh/id_ed25519`. The
message now names the refused key so this is visible without reading the server
log.

The 66 unit and live tests cover `known_hosts` parsing/matching/appending
(hashed, wildcard and negated patterns, `@revoked` including `@revoked *`,
lowercase host names), host names that would corrupt a known_hosts line, the
exact applied allow-list, and the live behaviour: all three key types, RSA
signing with `rsa-sha2-512`, encrypted/wrong key, password and
keyboard-interactive, ML-KEM negotiation, `TERM`/`COLORTERM`, the legacy
failure before auth, unknown, changed and revoked host keys, preferring a host
key type that known_hosts already holds, and that 32 MB of output is not kept
in memory after delivery.

The 11 acceptance tests (`TestCategory=Acceptance`, only with
`SSH_ACCEPTANCE=1`) drive the real exe; see [ACCEPTANCE.md](ACCEPTANCE.md).

## Smoke test

```powershell
pwsh -File smoke.ps1                      # artifacts/publish/Ssh.App.exe
pwsh -File smoke.ps1 -Exe src\Ssh.App\bin\Release\net11.0-windows\Ssh.App.exe
```

It starts the exe, finds the window through UI Automation, checks the connect
row and its accessible names, the `new` tab pill and the `not connected` text,
closes the window, and exits with the number of failures.

PLAN.md section 7 is in [ACCEPTANCE.md](ACCEPTANCE.md): almost all of it is
automated by the acceptance tests, which use UI Automation and the WebView2
DevTools protocol and send no OS keystrokes. What still needs a person (a real
host, keyboard-only use, mouse, 150 % DPI, window chrome, the look) is listed
there.

## Publish

```powershell
dotnet publish src\Ssh.App\Ssh.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false -o artifacts\publish

icacls artifacts\publish\Ssh.App.exe /setintegritylevel Medium
```

`IncludeAllContentForSelfExtract` is required for .NET 11 WPF single-file: the
C++/CLI `DirectWriteForwarder.dll` does not load from inside the bundle. The
whole bundle is extracted to `%TEMP%\.net\Ssh.App\<hash>` on first start; the
published folder then contains exactly one file:

```
Ssh.App.exe   153,793,492 bytes (146.7 MiB)
```

The exe was verified from a fresh folder containing only that file: it started
in 0.6 s and connected to the fixture. It is unsigned, so SmartScreen may show
"Windows protected your PC" for a fresh local build.

## What revision 1 does

- `user@host[:port]`, host key checked against `~/.ssh/known_hosts` (plain,
  hashed, comma lists, `[host]:port`, `@revoked`; `@cert-authority` ignored).
  Unknown keys ask with the SHA256 fingerprint and **No** default; accepted
  keys are appended. A changed key is a hard failure with no override.
- Private keys (OpenSSH ed25519/ecdsa/rsa with `rsa-sha2-*`) or a password sent
  as `password` or `keyboard-interactive`. Encrypted keys prompt in place for
  the passphrase; nothing is persisted.
- One shell per tab over `xterm-256color` with `IUTF8`, `ERASE=0x7F` and
  `COLORTERM=truecolor`. ANSI 16, the 256-colour cube, and 24-bit TrueColor are
  rendered by xterm.js 6.0.0 (fit 0.11.0, webgl 0.19.0, unicode11 0.9.0,
  vendored in `src/Ssh.App/term/`).
- Tabs with state words (`connecting`, `closed`, `failed`), `+`, middle-click
  and context-menu close, `Ctrl+Shift+T/W`, `Ctrl+Tab`/`Ctrl+Shift+Tab`, and a
  count in the window-close confirmation.
- Status line with the negotiated KEX, cipher, host-key algorithm, fingerprint
  and grid size.

Not in revision 1: agent/Pageant, port forwarding, SFTP, jump hosts,
`~/.ssh/config`, certificates, saved passwords, a Log page, a light theme.

## Notes from the implementation

**SSH.NET 2026.0.1 environment request.** `ShellStream.ChangeWindowSize` and
`TerminalModes.IUTF8` are public, as PLAN.md assumed. A public `env` channel
request is not: `EnvironmentVariableRequestInfo` and
`ChannelSession.SendEnvironmentVariableRequest` are internal, and
`ConnectionInfo.ChannelRequests` only registers *inbound* request types. An
OpenSSH server also only accepts `env` while the session is still larval
(before the shell request). `Session.OpenShellWithEnvironment` therefore uses
the pinned library's own channel through `ShellStream`'s non-public
constructor and drives it in the correct order: open, pty, `env
COLORTERM=truecolor`, shell. If those internals ever move, it falls back to the
public `CreateShellStream` and the shell still opens (only `COLORTERM` is
missing). `LiveTests.Shell_advertises_xterm_256color_and_truecolor` proves the
result with `echo "$TERM $COLORTERM"` → `xterm-256color truecolor`.

**Terminal colours are not design tokens.** The interface uses the palette in
`Theme.xaml`; the terminal uses the real ANSI palette set explicitly in
`term/index.html`. The 16 colours were sampled from a screenshot and match the
table in PLAN.md exactly (`#0000EE` blue, `#CD0000` red, and so on); the 256
cube/grey ramp and 24-bit gradients pass through unchanged.

**Memory with tabs.** Every tab owns a WebView2, and inactive tabs are
collapsed rather than destroyed so their scrollback and programs survive.
Measured on this machine at 125% DPI by the acceptance tests, counting the app
**and every WebView2 process it starts** (browser, GPU, utility, one renderer
per tab): one connected tab ≈ 518 MB working set; five connected tabs running
`top` ≈ 971 MB working set / 691 MB private. The earlier figure of 219 MB / 161
MB counted only `Ssh.App.exe`. Shared pages make the working-set sum an upper
bound; private bytes are the better number.

**Output flow control.** The session drains SSH.NET's `ShellStream` with a
read loop (its `DataReceived` event alone leaves every byte in its buffer), and
xterm.js acknowledges what it has parsed. More than 1 MiB of unparsed text
pauses the reader, and more than 1 MiB unread in `ShellStream` pauses SSH.NET's
receive thread and with it TCP. Endless output (`yes`) therefore holds memory
flat and `Ctrl+C` shows within ~70 ms; 50 MB of `base64` takes ~1.8 s.

**tmux TrueColor.** `tmux info | grep -i RGB` shows tmux's `setrgbb`/`setrgbf`
capabilities, but tmux 3.6's stock `terminal-features` for `xterm*` does not
include the `RGB` flag, so it also prints `RGB: [missing]`. If you want tmux to
advertise the flag itself, add this on the remote side (not in this client):

```
set -as terminal-features 'xterm*:RGB'
```

**tmux/vim/htop/less** were exercised against the fixture: vim reflows on
resize, `Esc` reaches vim, `Ctrl+C` interrupts, multi-line pasted text is
bracketed by bash, `exit` closes the tab cleanly, emoji and CJK keep their
width, and `htop`/`tmux` render with colour and the alternate screen.

## Layout

```
ssh.slnx, Directory.Build.props, build.ps1, smoke.ps1
AGENTS.md (how the project is kept), ACCEPTANCE.md, RECOMMENDATIONS.md
src/Ssh.App/        WPF app, Theme.xaml, Session.cs, KnownHosts.cs, term/
tests/Ssh.Tests/    KnownHostsTests, AllowListTests, LiveTests, AcceptanceTests (+ AppDriver)
tests/sshd/         up.sh, down.sh, modern.conf, kbd.conf, legacy.conf
```

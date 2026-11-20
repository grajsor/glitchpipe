# ssh

A Windows SSH client: one host per tab, a real xterm-compatible terminal (the
Windows Terminal control), and a deliberately modern algorithm allow-list.
Revisions 1 and 2 of [PLAN.md](PLAN.md), in .NET 11 / WPF, with the look from
[DESIGNGUIDE.md](DESIGNGUIDE.md).

## Requirements

- Windows 10/11 (x64). Nothing else to install: the terminal is a native
  control inside the exe.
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
only `~/.ssh/id_*`. With your own key the fixture refuses it, and the message
names the key: `authentication failed: the server refused the key ~/.ssh/id_ed25519`.

The 97 unit and live tests cover:
- **known_hosts:** parsing, matching and appending, with hashed, wildcard and
  negated patterns, `@revoked` including `@revoked *`, and host names
  lowercased and IP literals canonical, as ssh(1) does. Host names that would
  corrupt a known_hosts line are rejected.
- **The allow-list** as actually applied.
- **The terminal bridge:** mode tracking (mouse, SGR, bracketed paste), mouse
  report encodings, UTF-8 split across reads, and that the native terminal
  binaries are signed by Microsoft.
- **Saved sessions:** round-trip of key and password profiles, malformed
  files, duplicate names, limits, atomic writes, and that the JSON contains
  no password, passphrase or key-material field.
- **Live behaviour:**
  - all three key types, RSA signing with `rsa-sha2-512`, encrypted and wrong
    keys, password and keyboard-interactive;
  - ML-KEM negotiation, `TERM`/`COLORTERM`, the legacy failure before auth;
  - unknown, changed and revoked host keys, and preferring a host key type
    known_hosts already holds;
  - 32 MB of output not kept in memory after delivery.

The 13 acceptance tests (`TestCategory=Acceptance`, only with
`SSH_ACCEPTANCE=1`) drive the real exe; see [ACCEPTANCE.md](ACCEPTANCE.md).

## Smoke test

```powershell
pwsh -File smoke.ps1 -Exe .\Ssh.App.exe
```

It starts the exe, finds the window through UI Automation, checks the connect
row and its accessible names, the `new` tab pill and the `not connected` text,
closes the window, and exits with the number of failures.

PLAN.md section 7 is in [ACCEPTANCE.md](ACCEPTANCE.md). Almost all of it is
automated by the acceptance tests, which never use OS keystrokes or the mouse.
They work through:
- UI Automation, for the WPF controls and the terminal's text;
- window messages posted to the app's own terminal window, for typing and
  clicks;
- captures of that window, for exact colours.

What still needs a person is listed there: a real host, keyboard shortcuts,
mouse gestures with a real Shift key, 150 % DPI, window chrome and the look.

## Publish

```powershell
dotnet publish src\Ssh.App\Ssh.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false -o artifacts\publish

icacls artifacts\publish\Ssh.App.exe /setintegritylevel Medium
```

`IncludeAllContentForSelfExtract` is required for .NET 11 WPF single-file: the
C++/CLI `DirectWriteForwarder.dll` does not load from inside the bundle. It
also carries the terminal's native `Microsoft.Terminal.Control.dll`. The whole
bundle is extracted to `%TEMP%\.net\Ssh.App\<hash>` on first start. The SDK
warns about this mode (`NETSDK1244`); that is expected, not an error.

The published folder then contains exactly one file:

```
Ssh.App.exe   152,686,695 bytes (145.6 MiB)
```

The exe is unsigned, so SmartScreen may show "Windows protected your PC" for a
fresh local build.

## What the app does

Revision 1, plus saved sessions from revision 2.

- **Host keys:** `user@host[:port]`, checked against `~/.ssh/known_hosts`
  (plain, hashed, patterns, `[host]:port`, `@revoked`; `@cert-authority`
  ignored).
  - Unknown keys ask with the SHA256 fingerprint and **No** as the default;
    accepted keys are appended.
  - A changed key is a hard failure with no override.
  - Key types already on record are preferred in negotiation.
- **Authentication:** private keys (OpenSSH ed25519/ecdsa/rsa with
  `rsa-sha2-*`) or a password sent as `password` or `keyboard-interactive`.
  Encrypted keys prompt in place for the passphrase; nothing is persisted.
- **Saved sessions (revision 2):** named local profiles remember the target,
  `key`/`password` choice and, for a key, its path. Several profiles can be
  saved and opened in different tabs. Passwords, passphrases and key material
  are never saved; an encrypted key still prompts every time. Profiles are in
  `%APPDATA%\ssh\sessions.json` (`SSH_SESSIONS` overrides it for tests).
  While a tab is disconnected, its card lists the saved sessions: fill the
  connect row and choose `Save current connection`, or select a row to fill
  the row. `Edit` changes a profile and `Delete` asks first; `+` opens another
  tab for another profile. Selecting or reopening a profile never connects by
  itself.
- **Terminal:** one shell per tab over `xterm-256color` with `IUTF8`,
  `ERASE=0x7F` and `COLORTERM=truecolor`. ANSI 16, the 256-colour cube and
  24-bit TrueColor are rendered by the Windows Terminal control
  (Microsoft.Terminal.Wpf 1.25).
- **Tabs:** state words (`connecting`, `closed`, `failed`), `+`,
  middle-click and context-menu close, `Ctrl+Shift+T/W`,
  `Ctrl+Tab`/`Ctrl+Shift+Tab`, and a count in the window-close confirmation.
- **Copy and paste:**
  - `Ctrl+Shift+C` copies the selection.
  - Double-click and `Shift`+double-click copy the word under the pointer.
  - `Shift`+drag copies a fresh selection.
  - `Ctrl+Shift+V` and right-click paste, bracketed when the program asked.
- **Mouse:** reported to programs that ask for it (tmux, vim, htop), in SGR or
  legacy encoding.
- **Status line:** the negotiated KEX, cipher, host-key algorithm,
  fingerprint and grid size.

Not in revision 1: agent/Pageant, port forwarding, SFTP, jump hosts,
`~/.ssh/config`, certificates, saved passwords, a Log page, a light theme.
Saved sessions are revision 2; they never store a password or passphrase.

## Notes from the implementation

**The terminal is the Windows Terminal control.**
- **What it is:** Microsoft.Terminal.Wpf, the WPF control from the Windows
  Terminal codebase, with its native VT parser and renderer.
- **Where it comes from:** `CI.Microsoft.Terminal.Wpf` 1.25.260303002 on
  nuget.org. That package is a third-party repackage of Microsoft's CI build;
  the binaries inside are Authenticode-signed by Microsoft Corporation, and
  `TerminalBridgeTests.Terminal_binaries_are_signed_by_microsoft` checks that
  on every test run.
- **Why:** it is Windows Terminal's own parser and renderer in one process,
  and it uses less CPU and memory than Windows Terminal + ssh.exe
  (documentation/BENCHMARKS.md).

**What the control does not do, and this app does** (`TerminalBridge.cs`,
`SessionView.FilterTerminalMessage`):
- **How:** the app tracks the program's terminal modes from the output stream
  (mouse tracking and encoding, bracketed paste) and sees every mouse message
  for the terminal window before the control does.
- **Mouse reporting:** programs that enabled it get the events.
- **Paste:** right-click and `Ctrl+Shift+V` paste through the app, with
  bracketed-paste markers when the program asked for them. The clipboard is
  filtered like Windows Terminal (C0/C1 controls and DEL except tab/CR/LF,
  LF folded to CR), so pasted text cannot carry an escape or a marker.
- **Copy gestures:** double-click, Shift+double-click and Shift+drag copy.
  The control clears its selection as it hands the text over.
- **Shift with mouse reporting on:** Shift bypasses reporting, so the control
  selects. It reads the physical Shift key for this, so the tests cannot
  check it.
- **Reduced motion:** with Windows animation effects off, the app asks for a
  steady cursor with `DECSCUSR 2`. The control ignores the theme's cursor
  style for blinking.

**Output path.** The session drains SSH.NET's `ShellStream` with a read loop;
its `DataReceived` event alone leaves every byte in its buffer. The reader
decodes UTF-8 and hands the text straight to the control, which parses it
synchronously on that thread. That is the backpressure: no acknowledgements
or flow window are needed. More than 1 MiB unread in `ShellStream` also
pauses SSH.NET's receive thread, and with it TCP. Endless output (`yes`)
holds memory flat (241 → 223 MB), and `Ctrl+C` reaches the prompt in about
110 ms.

**Cipher order.** The allow-list is unchanged; only its order follows the
CPU. With AES instructions AES-256-GCM goes first: SSH.NET needs 0.55 s
instead of ~1.1 s for 96 MB, and the server saves too. Without them ChaCha20
goes first.

**Terminal colours are not design tokens.** The interface uses the palette in
`Theme.xaml`. The terminal uses the real xterm ANSI palette, set in
`SessionView.MakeTheme`; the acceptance tests check all 16, the 256 cube/grey
ramp and 24-bit colours pixel by pixel.

**Memory with tabs.** Each tab owns one native terminal. Inactive tabs are
hidden, not destroyed, so their scrollback and programs survive. Five
connected tabs running `top` use about 264 MB, all in one process.

**SSH.NET 2026.0.1 environment request.** A public `env` channel request does
not exist in SSH.NET 2026.0.1:
- `EnvironmentVariableRequestInfo` and
  `ChannelSession.SendEnvironmentVariableRequest` are internal;
- an OpenSSH server only accepts `env` before the shell request.

`Session.OpenShellWithEnvironment` therefore drives the pinned library's own
channel through `ShellStream`'s non-public constructor: open, pty,
`env COLORTERM=truecolor`, shell. If those internals move, it falls back to
the public `CreateShellStream`; the shell still opens, only `COLORTERM` is
missing.

**tmux TrueColor.** `tmux info | grep -i RGB` shows tmux's `setrgbb`/`setrgbf`
capabilities. tmux 3.6's stock `terminal-features` for `xterm*` does not
include the `RGB` flag, so it also prints `RGB: [missing]`. To have tmux
advertise the flag, add this on the remote side (not in this client):

```
set -as terminal-features 'xterm*:RGB'
```

## Benchmarks

Full tables, method and explanation:
[documentation/BENCHMARKS.md](documentation/BENCHMARKS.md).

Compared with Windows Terminal 1.25 + `ssh.exe` 9.5 on the same server, with
the same terminal modes (2026-11-20, median of three sessions):

| | Windows Terminal + ssh.exe | this app |
|---|---:|---:|
| Plain text | 51.3 MB/s | 52.4 MB/s |
| Colour-heavy output | 75.0 MB/s | 88.2 MB/s |
| Client CPU, 96 MB plain | 2.03 s | 1.69 s |
| Peak memory, one session | 288 MB | 239 MB |
| Five connected tabs | — | 265 MB |

Plain text is limited by the server's pseudo-terminal for both. `IUTF8`,
which the app sends for correct Backspace over UTF-8, costs the server
4–12 %; Windows' `ssh.exe` doesn't send it, so the benchmark sets it for
every client.

```powershell
$env:SSH_BENCH = '1'; $env:SSH_ACCEPTANCE_EXE = "$PWD\Ssh.App.exe"
dotnet test tests/Ssh.Tests -c Release --filter TestCategory=Benchmark --logger "console;verbosity=detailed"
```

## Layout

```
ssh.slnx, Directory.Build.props, build.ps1, smoke.ps1
AGENTS.md (how the project is kept), ACCEPTANCE.md
src/Ssh.App/        WPF app, Theme.xaml, Session.cs, KnownHosts.cs, AllowList.cs,
                    TerminalBridge.cs, PasteFilter.cs, SavedSession.cs
tests/Ssh.Tests/    KnownHostsTests, AllowListTests, TerminalBridgeTests, LiveTests,
                    SavedSessionStoreTests, AcceptanceTests (+ AppDriver), Benchmarks
tests/sshd/         up.sh, down.sh, modern.conf, kbd.conf, legacy.conf
documentation/      BENCHMARKS.md
```

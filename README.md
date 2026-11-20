# ssh

**A fast, modern SSH client for Windows.** One host per tab, a real
xterm-compatible terminal (the Windows Terminal control), saved sessions with
folders, and a deliberately modern algorithm allow-list. One self-contained
`.exe`, nothing to install.

![A connected tab running htop](documentation/images/connected.png)

## How fast

The same 96 MB of plain text and 21 MB of colour-heavy output, streamed from the
same server, through each client's own window. The time is measured on the
server (`time cat`), so a client that can't keep up slows the transfer down.

| Client | Plain text, 96 MB | Colour output, 21 MB | Client CPU (plain) | Peak memory |
|---|---:|---:|---:|---:|
| **this app** | **1.76 s** · 54.4 MB/s | **0.23 s** · 90.9 MB/s | **1.72 s** | 246 MB |
| Windows Terminal 1.25 + ssh.exe | 1.83 s · 52.5 MB/s | 0.28 s · 76.1 MB/s | 2.27 s | 327 MB ¹ |
| SecureCRT 9.7 | 19.5 s · 4.9 MB/s | 2.38 s · 8.8 MB/s | 19.3 s | 115 MB |
| PuTTY 0.85 | 46.6 s · 2.1 MB/s | 3.33 s · 6.3 MB/s | 41.7 s | **28 MB** |
| Mac OS 9 + NiftyTelnet SSH (1999) | 99 s behind everyone else 🐢 | still dithering | yes | 8 MB, if you're lucky |

The Mac OS 9 row is a joke, not a measurement. Every other number was measured
on 2026-11-20: median of three runs, one machine, all four clients in one sitting.

- **26× faster than PuTTY and 11× faster than SecureCRT** on plain text, with 24×
  and 11× less CPU. On colour output: 14× and 10×.
- **Level with Windows Terminal + ssh.exe on plain text** (54.4 vs 52.5 MB/s:
  both are held back by the server's pseudo-terminal). **19 % faster on colour,
  24 % less CPU, and less memory.**
- **Where it loses:** memory against PuTTY (28 MB) and SecureCRT (115 MB). The
  app carries .NET, WPF and the Windows Terminal renderer in one process.
- **Typing:** 0.50 ms from a keystroke to its echo parsed by the terminal.

¹ Windows Terminal's memory includes its other open windows.
Settings: the other clients ran at 169×33 cells with ChaCha20; the app ran at
154×48 cells (more to draw) with AES-256-GCM. Same `IUTF8` terminal mode for
every client. Method, every per-process number and how to rerun it:
[documentation/BENCHMARKS.md](documentation/BENCHMARKS.md).

## What it looks like

A new tab lists your saved sessions in the console. Right-click one for
**Connect**, **Connect in New Tab**, **Properties**, **Duplicate**, **Delete**
and **Show in Sessions**.

![Saved sessions in a new tab](documentation/images/saved-sessions.png)

**Properties** edits a session in place: user, host, port, auth, key, terminal
type, and a password that's kept in Windows Credential Manager, never in a file.

![Properties of a saved session](documentation/images/properties.png)

**Sessions** manages them all: folders, filter, and import from `~/.ssh/config`.

![The Sessions page](documentation/images/sessions-page.png)

The plan and its standing decisions are in [PLAN.md](PLAN.md); the look is
[DESIGNGUIDE.md](DESIGNGUIDE.md). Built with .NET 11 / WPF.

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
.\build.ps1 -Acceptance        # then the new functions' UI acceptance tests (~1 min, opens windows)
.\build.ps1 -Acceptance -Full  # every acceptance test, the basic app's regression set too (~2.5 min)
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

The 121 unit and live tests cover:
- **known_hosts:** parsing, matching and appending, with hashed, wildcard and
  negated patterns, `@revoked` including `@revoked *`, and host names
  lowercased and IP literals canonical, as ssh(1) does. Host names that would
  corrupt a known_hosts line are rejected.
- **The allow-list** as actually applied.
- **The terminal bridge:** mode tracking (mouse, SGR, bracketed paste), mouse
  report encodings, UTF-8 split across reads, and that the native terminal
  binaries are signed by Microsoft.
- **Saved sessions:** version 1→2 migration, version 2 round-trip, every
  field, folders, duplicate names, the 100-profile limit, atomic writes, v1
  backup, outside changes, and that the JSON contains no password,
  passphrase or key-material field.
- **The `~/.ssh/config` reader:** quoting, comments, `Host` wildcards and
  negation, first value wins, `Include` globs and relative paths, tokens,
  `Match` blocks that are reported and never executed, notes and refusals,
  and agreement with `ssh -G` on the fixture machine.
- **Live behaviour:**
  - all three key types, RSA signing with `rsa-sha2-512`, encrypted and wrong
    keys, password and keyboard-interactive;
  - default key lookup in `~/.ssh` (or `SSH_KEY_DIR`), unencrypted keys
    offered together, and the encrypted one prompting;
  - ML-KEM negotiation, `TERM`/`COLORTERM`, every terminal type, the legacy
    failure before auth;
  - unknown, changed and revoked host keys, and preferring a host key type
    known_hosts already holds;
  - 32 MB of output not kept in memory after delivery.

The 33 acceptance tests (`TestCategory=Acceptance`, only with
`SSH_ACCEPTANCE=1`) drive the real exe through `AcceptanceTests`. The 12 for
the basic app (host keys, key types, colours, programs, flood, five tabs, copy
gestures, cursor blink) are also `TestCategory=Regression` and run only with
`-Full`; the default run is the new functions (21 tests, about a minute).

## Smoke test

```powershell
pwsh -File smoke.ps1 -Exe .\Ssh.App.exe
```

It starts the exe, finds the window through UI Automation, checks the connect
row and its accessible names, the `new` tab pill and the `not connected` text,
closes the window, and exits with the number of failures.

The acceptance tests are the executable checklist. Almost all of it is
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
Ssh.App.exe   152,780,903 bytes (145.7 MiB)
```

The exe is unsigned, so SmartScreen may show "Windows protected your PC" for a
fresh local build.

## What the app does

Revision 1, plus saved sessions from revision 2 and the host editor from
revision 3.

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
- **Saved sessions (revision 3):** named local profiles remember the target,
  folder, `key`/`password` choice, key path and terminal type. Profiles are in
  `%APPDATA%\ssh\sessions.json` (`SSH_SESSIONS` overrides it for tests).
  - **Saved passwords** (revision 4): set in Properties, kept only in Windows
    Credential Manager as `ssh:user@host[:port]` (encrypted for your Windows
    user), never in a file. A password session with one connects without
    asking; a refused one says `the server refused the saved password` and
    asks. Editing the host, port or user (in Properties or on the Sessions
    page) moves it; switching to key auth or deleting the session forgets it.
    Passphrases and key material are never saved.
  - **The console list** (revision 4): a tab that is not connected lists the
    saved sessions. Right-click (or the Menu key) for `Connect`,
    `Connect in New Tab`, `Properties`, `Duplicate`, `Delete` and
    `Show in Sessions`; `F2` opens Properties and `Delete` deletes.
    Properties edits name, folder, host, port, user, auth, password, key and
    terminal type in place.
  - `Sessions` opens a page over the tabs; terminals keep running underneath.
  - The table groups by folder (folderless first), with a count and a chevron;
    `Filter` matches words in name, folder, host and user.
  - `New Session` edits in place; `Delete` asks and `Duplicate` acts there; the
    editor holds folder, host/port, user, auth, key and terminal type.
  - The key field offers the default lookup and the `id_*` files under
    `~/.ssh` (or `SSH_KEY_DIR`); `default` tries unencrypted keys together.
  - Terminal types are `xterm-256color` (default), `xterm-direct` and `xterm`.
  - `Import from ~/.ssh/config` previews concrete aliases with resolved
    values, notes and refusals; selected rows are written to one folder in one
    write. `Match` blocks are reported, never executed. The config is only
    read, never changed.
  - While a tab is disconnected, its card lists the profiles as
    `folder / name`, sorted by folder then name. `Connect` uses the saved
    terminal type, `Edit` opens the page with that row selected and its folder
    expanded, and `+` opens another tab. The card has no Delete.
  - `Save` is next to `Connect`, and in the status line while connected. Its
    name starts as the tab's saved session (keep it to update that session,
    folder and terminal type included) or a suggestion (a new session).
- **Terminal:** one shell per tab over `xterm-256color` (or the saved
  session's terminal type) with `IUTF8`,
  `ERASE=0x7F` and `COLORTERM=truecolor`. ANSI 16, the 256-colour cube and
  24-bit TrueColor are rendered by the Windows Terminal control
  (Microsoft.Terminal.Wpf 1.25).
- **Console first:** a connected tab has no connect row or message line; the
  terminal starts under the header, and `Save`/`Disconnect` sit at the right
  of the status line. The connect row returns when the tab disconnects.
- **Questions:** deleting, closing a connected tab and closing the window ask
  in the header bar (Cancel is the default); unsaved edits on the Sessions
  page ask in the page. Only the unknown host-key prompt is a Windows dialog.
- **A refused key** falls back to the password, like ssh(1), when the server
  still allows one: the tab switches to `password` and asks in place.
- **Tabs:** state words (`connecting`, `closed`, `failed`), `+`, a close
  button on every pill (closing the last tab closes the window), middle-click,
  the pill menu (`Close tab`, `Duplicate tab`: a copy with the same target,
  auth, key and terminal type that connects at once, or asks for the
  password), `Ctrl+Shift+T/W`, `Ctrl+Tab`/`Ctrl+Shift+Tab`, and a count in the
  window-close confirmation.
- **Copy and paste:**
  - `Ctrl+Shift+C` copies the selection.
  - Double-click copies the word under the pointer.
  - `Shift`+click (the word), `Shift`+double-click (the word) and
    `Shift`+drag (a fresh selection) open a **copy box** at the pointer with
    that text, editable; `Copy` or Enter puts it on the clipboard, `Cancel`,
    Escape or a click elsewhere drops it.
  - `Ctrl+Shift+V` and right-click paste, bracketed when the program asked.
- **Mouse:** reported to programs that ask for it (tmux, vim, htop), in SGR or
  legacy encoding.
- **Status line:** the negotiated KEX, cipher, host-key algorithm,
  fingerprint, terminal type and grid size.

Not supported: agent/Pageant, port forwarding, SFTP, jump hosts, `Match`
blocks, certificates, a Log page, a light theme. Passphrases are never saved.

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

The headline table is at the top ([How fast](#how-fast)): this app, Windows
Terminal 1.25 + `ssh.exe` 9.5, SecureCRT 9.7 and PuTTY 0.85, all four measured on
2026-11-20 in one sitting. Also measured: five connected tabs take 265 MB, and
a keystroke's echo is parsed by the terminal 0.50 ms after the key.

Plain text is limited by the server's pseudo-terminal for both. `IUTF8`,
which the app sends for correct Backspace over UTF-8, costs the server
4–12 %; Windows' `ssh.exe` doesn't send it, so the benchmark sets it for
every client.

```powershell
$env:SSH_BENCH = '1'; $env:SSH_ACCEPTANCE_EXE = "$PWD\Ssh.App.exe"
$env:SSH_BENCH_PUTTY = "C:\path\to\putty.exe"   # optional: portable PuTTY
dotnet test tests/Ssh.Tests -c Release --filter TestCategory=Benchmark --logger "console;verbosity=detailed"
```

The README screenshots are retaken with `SSH_SCREENSHOTS=1` (`Screenshots.cs`,
made-up saved sessions and the WSL test server, written to `documentation/images/`).

## Layout

```
ssh.slnx, Directory.Build.props, build.ps1, smoke.ps1
AGENTS.md (how the project is kept)
src/Ssh.App/        WPF app, Theme.xaml, Session.cs, KnownHosts.cs, AllowList.cs,
                    TerminalBridge.cs, PasteFilter.cs, SavedSession.cs
tests/Ssh.Tests/    KnownHostsTests, AllowListTests, TerminalBridgeTests, LiveTests,
                    SavedSessionStoreTests, AcceptanceTests (+ AppDriver), Benchmarks
tests/sshd/         up.sh, down.sh, modern.conf, kbd.conf, legacy.conf
documentation/      BENCHMARKS.md
```

# fkshh

**fkshh** is a fast, modern SSH client for Windows. One host per tab, a real
xterm-compatible terminal (the Windows Terminal control), a session manager
with folders, saved passwords and sessions that connect at startup, Kerberos
single sign-on, automatic reconnect, your choice of fonts, and a deliberately
modern algorithm allow-list. One self-contained `.exe`, nothing to
install.

## Get it

You need Windows 10/11 (x64), git and the [.NET 11 SDK](https://dotnet.microsoft.com/download).
In PowerShell:

```powershell
git clone https://scm.safehex.se/bmr/shh.git fkshh
cd fkshh
.\build.ps1          # builds SSH.NET with the Kerberos patch, runs the tests, builds .\Ssh.App.exe
.\Ssh.App.exe
```

`.\build.ps1 -NoTest` skips the tests. The result is a single `Ssh.App.exe` in
the repository folder; copy it anywhere you like (it needs no installer and no
.NET runtime on the machine that runs it). Without WSL, the tests that need
the WSL test server are skipped, not failed.

![The connect screen: saved sessions on the left, every option of the connection on the right](documentation/images/connect-screen.png)

## How fast

The same 96 MB of plain text and 21 MB of colour-heavy output, streamed from the
same server, through each client's own window. The time is measured on the
server (`time cat`), so a client that can't keep up slows the transfer down.

| Client | Plain text, 96 MB | Colour output, 21 MB | Client CPU (plain) | Peak memory |
|---|---:|---:|---:|---:|
| **fkshh** | **1.76 s** · 54.4 MB/s | **0.23 s** · 90.9 MB/s | **1.72 s** | 246 MB |
| Windows Terminal 1.25 + ssh.exe | 1.83 s · 52.5 MB/s | 0.28 s · 76.1 MB/s | 2.27 s | 327 MB ¹ |
| SecureCRT 9.7 | 19.5 s · 4.9 MB/s | 2.38 s · 8.8 MB/s | 19.3 s | 115 MB |
| PuTTY 0.85 | 46.6 s · 2.1 MB/s | 3.33 s · 6.3 MB/s | 41.7 s | **28 MB** |
| MobaXterm 26.6 ² | 49.3 s · 1.9 MB/s | 3.71 s · 5.7 MB/s | 0.88 s | 115 MB |
| Mac OS 9 + NiftyTelnet SSH (1999) | 99 s behind everyone else 🐢 | still dithering | yes | 8 MB, if you're lucky |

The Mac OS 9 row is a joke, not a measurement. Every other number is the
median of three runs on one machine; the first four rows were measured in one
sitting on 2026-11-20, MobaXterm on 2026-11-21 (²).

- **26× faster than PuTTY and 11× faster than SecureCRT** on plain text, with 24×
  and 11× less CPU. On colour output: 14× and 10×.
- **29× faster than MobaXterm** on plain text and 16× on colour, in its own SSH
  session (it is close to PuTTY, whose SSH engine it builds on).
- **Level with Windows Terminal + ssh.exe on plain text** (54.4 vs 52.5 MB/s:
  both are held back by the server's pseudo-terminal), and **19 % faster on
  colour**, on both days.
- **CPU and memory against Windows Terminal vary between sittings.** On
  2026-11-20 fkshh used 24 % less CPU and less memory (table). On 2026-11-21,
  with the new connect screen, it used 1.56–2.69 s of CPU against Windows
  Terminal's 1.94–2.19 s, and about 290 MB against 216 MB: the connect screen
  added about 44 MB (measured against the previous build). Being looked into.
- **Where it loses:** memory against PuTTY (28 MB), SecureCRT and MobaXterm
  (115 MB each): fkshh carries .NET, WPF and the Windows Terminal renderer in
  one process. And CPU against MobaXterm (0.88 s against 1.72 s): MobaXterm is
  not working flat out, it takes 49 s to show what fkshh shows in 1.8 s.
- **Typing:** 0.50 ms from a keystroke to its echo parsed by the terminal.

¹ Windows Terminal's memory includes its other open windows.
² Measured on 2026-11-21 (PuTTY and SecureCRT re-measured within 5 % that day),
in a saved MobaXterm SSH session at the same 169×33 grid. Its local terminal
(`MobaXterm.exe -newtab` running its bundled OpenSSH) is far slower: 5 MB took
55.7 s there, 0.09 MB/s.
Settings: the other clients ran at 169×33 cells with ChaCha20; fkshh ran at
154×48 cells (more to draw) with AES-256-GCM. Same `IUTF8` terminal mode for
every client. Method, every per-process number and how to rerun it:
[documentation/BENCHMARKS.md](documentation/BENCHMARKS.md).

## Using it

### Connect

Start `Ssh.App.exe`. Every tab that isn't connected shows the **connect
screen**: your saved sessions on the left, every option of the connection on
the right.

1. **Host** and **port**. You can also type `user@host:port` in the host field
   (or pick a recent target from its list); fkshh splits it into host, user
   and port.
2. **User.** Left empty, **if empty** decides, as in PuTTY: `Windows user`
   (the default, as with `ssh`) logs in as your Windows user name; `ask
   (login as)` says `login as: enter the user name` when you connect and
   waits for it.
3. **Auth:**
   - **key:** pick `default` (the keys OpenSSH tries: `~/.ssh/id_rsa`,
     `id_ecdsa`, `id_ed25519`), one of your `~/.ssh/id_*` keys, or
     **Browse…** for any other key file. An encrypted key asks for its
     passphrase in place; passphrases are never saved.
   - **password:** type it. Tick **save password** to keep it for next time.
   - **kerberos:** nothing to type. fkshh asks Windows for your logon's
     Kerberos ticket for `host/<host as typed>` and logs in with
     `gssapi-with-mic`, as PuTTY does (see [Kerberos](#kerberos)).
4. **Terminal:** `xterm-256color` suits every modern server; `xterm-direct`
   for 24-bit colour in programs that support it; `xterm` for old servers.
   Next to it, **font** and **size** for this connection's terminal; `default`
   and empty use the [Settings](#settings) page's.
5. **Connect**, or press Enter. The first connection to a host shows its key's
   fingerprint and asks, with **No** as the default.

If the server refuses your key but still accepts a password, fkshh switches to
password and asks for it, the way `ssh` does.

![A connected tab running htop](documentation/images/connected.png)

### Save it

Give it a **name** (and a **folder** if you like) and press **Save**, or
**Save & Connect**. It appears on the left, under its folder.

- **Click a saved session** to fill the form; change anything and **Save**
  again to update it (a new name renames it). **New** empties the form.
- **Double-click** or Enter connects. **Right-click** (or the Menu key) for
  **Connect**, **Connect in New Tab**, **Duplicate**, **Delete** and
  **Show in Sessions**.
- **Already connected?** **Save** sits at the right of the status line; it
  saves the running connection.

### Passwords

Tick **save password** and the password goes to **Windows Credential Manager**
(`ssh:user@host[:port]`, encrypted for your Windows user), never to a file.
Next time the session connects without asking. If the server refuses it, fkshh
says so and asks; type the new one, tick **save password** and **Save**.
Untick it and **Save** to forget it.

### Connect at startup

Tick **connect at startup** on the sessions you always want: a ⚡ marks them.
When fkshh starts, each opens in its own tab and connects. A session that
needs you (no saved password, an encrypted key, a new host key) waits in its
tab with the question, and the others carry on. With none ticked, fkshh opens
one empty tab.

### The Sessions page

**Sessions** (top right) manages everything at once: folders you can collapse
and rename, a filter, the editor, and **Import from ~/.ssh/config**. The import
shows a preview of every host first; `Match` blocks are skipped, never run,
and your config is never changed. Terminals keep running behind the page.

![The Sessions page](documentation/images/sessions-page.png)

### Advanced options

**Show Advanced** in the connect form opens the options most connections never
need. They are saved with the session, and a session that uses one opens with
them shown. Empty (or `default`) uses the [Settings](#settings) page's value.

| Option | What it does |
|---|---|
| keepalive | seconds between keepalive messages, so idle connections through firewalls stay up; `0` turns them off. Empty: 30 s |
| compression | `zlib` compresses after login (`zlib@openssh.com`, like `ssh -C`), worth it on slow links only; `off`; `default` (off). The status line shows `zlib` when it is on |
| environment | `NAME=value` per line, sent to the server as `env` requests. The server's `AcceptEnv` decides; names it refuses show in the status line (`env not accepted: …`) |
| forwards | port forwards, one per line, as OpenSSH writes them (below) |

```
L 8080:intranet:80        local: 127.0.0.1:8080 here → intranet:80, reached from the server
R 9000:127.0.0.1:22       remote: the server's 127.0.0.1:9000 → 127.0.0.1:22 here
D 1080                    dynamic: a SOCKS4/5 proxy on 127.0.0.1:1080
L 0.0.0.0:8080:db:5432    an address first: listen there instead of 127.0.0.1
L [::1]:8080:[fe80::1]:80 IPv6 in brackets
```

Every forward listens on 127.0.0.1 (this machine's for `L` and `D`, the
server's for `R`) unless you type an address. Active forwards show in the
status line (`fwd L 8080, D 1080`). One that can't listen (the port is taken,
or the server refuses) is named there (`fwd failed: L 8080 (…)`) and the
session carries on; if the target behind a forward is down, only that one
connection closes.

### Settings

**Settings** (top right, next to Sessions) sets what every session uses when it
says `default`, and the look of the interface. **Save** applies it at once,
also to connected tabs; leaving the page without saving drops the changes.

| Setting | Default | Per connection |
|---|---|---|
| interface font | Cascadia Mono (installed monospace families only) | – |
| terminal font, size | Cascadia Mono, 10 pt (6–36) | font, size |
| keepalive | 30 s (0 off, up to 3600) | keepalive |
| compression | off | compression |

Settings live in `%APPDATA%\ssh\settings.json`; sessions in
`%APPDATA%\ssh\sessions.json`. Neither holds a password or key.

### When the connection drops

If the connection breaks (the network goes, the server restarts) and you didn't
`exit` or press **Disconnect**, the tab keeps its terminal and scrollback and
says so:

```
[connection lost: An established connection was aborted by the server · reconnecting every 15 s · r retries now]
[reconnected after 3 attempts]
```

- It tries again every **15 s**. Press `r` to try now.
- After **5 minutes** of failures it stops and waits:
  `[could not reconnect for 5 minutes: … · press r to retry]`. `r` tries and
  starts another five minutes; Escape gives up and shows the connect screen.
- Key, Kerberos and saved-password sessions retry on their own. One that
  needed a typed password or passphrase waits for `r`, which opens the form
  and asks for it: fkshh never keeps a typed secret.
- A refused login or a changed host key stops at once with the reason; it is
  never retried.

### Kerberos

Pick **kerberos** as auth on a domain-joined Windows logon. fkshh asks Windows
(SSPI) for your ticket for `host/<host as typed>`, so the server's principal
must be known to the domain under that name: if the short name fails with
`kerberos: the domain does not know host/x`, type the host's full name. Your
ticket is never forwarded to the server, and GSSAPI key exchange is not used,
so the host key is still checked first. Kerberos needs no password, so a
session with it reconnects on its own.

### In the terminal

| | |
|---|---|
| Copy | `Ctrl+Shift+C`; double-click copies a word |
| Copy with a check | `Shift`+click, `Shift`+double-click or `Shift`+drag opens a box with the text to edit, then **Copy** |
| Paste | right-click, `Ctrl+Shift+V` or `Shift+Insert`; multi-line text is bracketed when the program asks for it |
| Tabs | `Ctrl+Shift+T` new, `Ctrl+Shift+W` close, `Ctrl+Tab` / `Ctrl+Shift+Tab` switch; × on a tab closes it; right-click a tab to duplicate it |
| Disconnect | **Disconnect** in the status line, or `exit` |

Deleting a session, closing a connected tab and closing the window ask in the
header bar, with **Cancel** as the default.

The plan and its standing decisions are in [PLAN.md](PLAN.md); the look is
[DESIGNGUIDE.md](DESIGNGUIDE.md). Built with .NET 11 / WPF.

## Requirements

- Windows 10/11 (x64). Nothing else to install: the terminal is a native
  control inside the exe.
- .NET 11 SDK (`11.0.100` used here) to build.
- git and network access on the first build: SSH.NET is fetched from its
  repository and built with the Kerberos patch (section Notes).
- WSL with an Ubuntu distribution for the live tests. The tests use the WSL
  sshd fixture on `localhost:2222–2225` and its Kerberos KDC; without it they
  are **Inconclusive**, so `dotnet test` stays green on a machine without WSL.

## Build

```powershell
.\build.ps1               # dotnet test, then publish .\Ssh.App.exe into this folder
.\build.ps1 -NoTest       # publish only
.\build.ps1 -Acceptance        # then the new functions' UI acceptance tests (~1 min, opens windows)
.\build.ps1 -Acceptance -Full  # every acceptance test, the basic app's regression set too (~2.5 min)
```

`build.ps1` publishes the single-file exe (section Publish) and copies it to
the repository root as `Ssh.App.exe` (gitignored). For a plain build, after
one `.\build.ps1` (or `.\external\sshnet\build.ps1`) has made the SSH.NET
package: `dotnet build ssh.slnx -c Release`.

## Tests

```powershell
# fixture: four sshd instances, a Kerberos KDC, keys, user; idempotent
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
| kerberos | 2225 | Kerberos (`gssapi-with-mic`, realm `SSHTEST.TEST`) or password; no keys |

The KDC for `SSHTEST.TEST` listens on `127.0.0.1:8888` inside WSL; its
config, database and sshd's keytab are in `tests/sshd/out/krb5` (the distro's
`/etc/krb5.conf` is not used). Windows cannot use that realm without system
changes, so the Kerberos live tests make their tokens with MIT GSS-API in WSL
(`tests/sshd/gss_client.sh`). The app's own Kerberos (Windows SSPI) is tested
by hand against a domain host.

Generated keys, the random password and the logs live in `tests/sshd/out/`
(gitignored). The password is in `out/password`; the encrypted key's passphrase
is `fixture-passphrase`. `SSH_TEST_HOST` overrides `127.0.0.1` if WSL's
localhost forwarding is off.

When trying the fixture by hand, point the key field at the **absolute path** of
`tests\sshd\out\client_ed25519` (or `client_ecdsa384`, `client_rsa3072`,
`client_ed25519_enc`). Those keys are not in fkshh's key dropdown, which lists
only `~/.ssh/id_*`. With your own key the fixture refuses it, and the message
names the key: `authentication failed: the server refused the key ~/.ssh/id_ed25519`.

The 162 unit and live tests cover:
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
  - Kerberos (`gssapi-with-mic`, MIC checked by sshd), a refused principal,
    a context error, and a server without Kerberos;
  - default key lookup in `~/.ssh` (or `SSH_KEY_DIR`), unencrypted keys
    offered together, and the encrypted one prompting;
  - ML-KEM negotiation, `TERM`/`COLORTERM`, every terminal type, the legacy
    failure before auth;
  - unknown, changed and revoked host keys, and preferring a host key type
    known_hosts already holds;
  - 32 MB of output not kept in memory after delivery;
  - compression (`zlib@openssh.com`, 200 000 lines through it intact),
    environment variables accepted and refused, local, remote and SOCKS5
    forwards, and a forward whose port is taken;
  - a cut connection told apart from `exit`, and which failures are worth
    retrying.
- **Settings and parsers:** `settings.json` round-trip and bad files, font
  and keepalive limits, monospace detection, environment lines, and port
  forward lines (good, bad, IPv6, limits).

The 39 acceptance tests (`TestCategory=Acceptance`, only with
`SSH_ACCEPTANCE=1`) drive the real exe through `AcceptanceTests`. The 12 for
the basic app (host keys, key types, colours, programs, flood, five tabs, copy
gestures, cursor blink) are also `TestCategory=Regression` and run only with
`-Full`; the default run is the new functions (27 tests, about two minutes).
Each test window takes focus: don't type while they run.

The app reads these variables so tests never touch your own files or wait
minutes: `SSH_KNOWN_HOSTS`, `SSH_SESSIONS`, `SSH_SETTINGS`, `SSH_CONFIG`,
`SSH_KEY_DIR`, `SSH_CREDENTIAL_PREFIX` (paths and the Credential Manager
prefix), and `SSH_RECONNECT_INTERVAL` / `SSH_RECONNECT_GIVEUP` (seconds;
15 and 300 otherwise).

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
- window messages posted to fkshh's own terminal window, for typing and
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

## What fkshh does

Revision 1, plus saved sessions (revision 2), the host editor (3), the
console list and saved passwords (4), the connect screen (5), Kerberos (6),
reconnect (8), and settings, fonts, advanced options and port forwarding
(revision 7, steps 1–3). [PLAN.md](PLAN.md) has each in full.

- **Host keys:** `user@host[:port]`, checked against `~/.ssh/known_hosts`
  (plain, hashed, patterns, `[host]:port`, `@revoked`; `@cert-authority`
  ignored).
  - Unknown keys ask with the SHA256 fingerprint and **No** as the default;
    accepted keys are appended.
  - A changed key is a hard failure with no override.
  - Key types already on record are preferred in negotiation.
- **Authentication:** private keys (OpenSSH ed25519/ecdsa/rsa with
  `rsa-sha2-*`), a password sent as `password` or `keyboard-interactive`, or
  Kerberos as `gssapi-with-mic` through Windows SSPI (no delegation, no
  GSSAPI key exchange). Encrypted keys prompt in place for the passphrase;
  nothing is persisted.
  - **An empty user** is the Windows user name, or (per session, `ask (login
    as)`) asked for when connecting, as PuTTY's "when username is not
    specified".
- **Saved sessions:** named local profiles remember the target, folder,
  `key`/`password`/`kerberos` choice, key path, terminal type, terminal font,
  the empty-user choice, the advanced options and whether to connect at
  startup. Profiles are in `%APPDATA%\ssh\sessions.json` (`SSH_SESSIONS`
  overrides it for tests).
  - **The connect screen** (revision 5): every tab that is not connected shows
    the saved sessions by folder and a form with every option; Connect, Save,
    Save & Connect (see [Using it](#using-it)).
  - **Connect at startup** (revision 5): each ticked session opens in its own
    tab when the app starts; one that needs the user waits in its tab.
  - **Saved passwords** (revision 4): kept only in Windows Credential Manager
    as `ssh:user@host[:port]` (encrypted for your Windows user), never in a
    file. A password session with one connects without asking; a refused one
    says `the server refused the saved password` and asks. Editing the host,
    port or user moves it; switching to key auth or deleting the session
    forgets it. Passphrases and key material are never saved.
  - **Keys are picked, not typed:** `default`, the `~/.ssh/id_*` files, or a
    file chosen with Browse…, in the connect screen and on the Sessions page.
  - `Sessions` opens a page over the tabs; terminals keep running underneath.
  - The table groups by folder (folderless first), with a count and a chevron;
    `Filter` matches words in name, folder, host and user.
  - `New Session` edits in place; `Delete` asks and `Duplicate` acts there; the
    editor holds folder, host/port, user, auth, key and terminal type.
  - The key list offers the default lookup and the `id_*` files under
    `~/.ssh` (or `SSH_KEY_DIR`); `default` tries unencrypted keys together.
  - Terminal types are `xterm-256color` (default), `xterm-direct` and `xterm`.
  - `Import from ~/.ssh/config` previews concrete aliases with resolved
    values, notes and refusals; selected rows are written to one folder in one
    write. `Match` blocks are reported, never executed. The config is only
    read, never changed.
  - While connected, `Save` in the status line saves the running
    connection; its name starts as the tab's saved session (keep it to update
    that session) or a suggestion (a new session).
- **Terminal:** one shell per tab over `xterm-256color` (or the saved
  session's terminal type) with `IUTF8`,
  `ERASE=0x7F` and `COLORTERM=truecolor`. ANSI 16, the 256-colour cube and
  24-bit TrueColor are rendered by the Windows Terminal control
  (Microsoft.Terminal.Wpf 1.25).
- **Console first:** a connected tab is all terminal: it starts under the
  header, and `Save`/`Disconnect` sit at the right of the status line. The
  connect screen returns when the tab disconnects.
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
- **Settings page:** interface font, default terminal font and size,
  default keepalive and compression; applied at once to connected tabs.
- **Advanced options** per connection: keepalive, `zlib@openssh.com`
  compression (opt-in on the allow-list), environment variables and port
  forwards (local, remote, dynamic SOCKS4/5).
- **Reconnect:** a lost connection keeps the tab's terminal, retries every
  15 s for 5 minutes, then waits for `r`; never for refusals, never with a
  typed secret.
- **Status line:** the negotiated KEX, cipher, host-key algorithm,
  fingerprint, terminal type and grid size; `zlib`, active and failed
  forwards and refused environment variables when there are any.

Not supported yet: proxies, jump hosts, agent/Pageant, certificates (the
next steps of [PLAN.md](PLAN.md) section 13); SFTP, `Match` blocks, a Log
page, a light theme. Passphrases are never saved.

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

**What the control does not do, and fkshh does** (`TerminalBridge.cs`,
`SessionView.FilterTerminalMessage`):
- **How:** fkshh tracks the program's terminal modes from the output stream
  (mouse tracking and encoding, bracketed paste) and sees every mouse message
  for the terminal window before the control does.
- **Mouse reporting:** programs that enabled it get the events.
- **Paste:** right-click and `Ctrl+Shift+V` paste through fkshh, with
  bracketed-paste markers when the program asked for them. The clipboard is
  filtered like Windows Terminal (C0/C1 controls and DEL except tab/CR/LF,
  LF folded to CR), so pasted text cannot carry an escape or a marker.
- **Copy gestures:** double-click, Shift+double-click and Shift+drag copy.
  The control clears its selection as it hands the text over.
- **Shift with mouse reporting on:** Shift bypasses reporting, so the control
  selects. It reads the physical Shift key for this, so the tests cannot
  check it.
- **Reduced motion:** with Windows animation effects off, fkshh asks for a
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

**Exit or loss.** SSH.NET raises `ShellStream.Closed` only for the server's
channel close, never for a broken connection, so that is what tells an `exit`
from a loss. After an `exit` OpenSSH drops TCP at once and SSH.NET raises
`Closed` on another thread, so `Session` waits up to 500 ms for it before
calling the end a loss.

**Reconnect keeps the scrollback in place.** Resetting the scroll region
homes the cursor, and leaving the alternate screen restores a saved cursor
even when none was saved; the reset after a disconnect therefore saves and
restores the cursor around the one and only leaves the alternate screen when
the terminal is on it (`VtModes.AlternateScreen`).

**SSH.NET with the Kerberos patch.** SSH.NET has no GSS-API support and keeps
what it would need internal. `external/sshnet/build.ps1` fetches upstream's
2026.0.1 tag by commit, applies `external/sshnet/gssapi.patch`
(`IGssapiContext`, `GssapiWithMicAuthenticationMethod`, RFC 4462 messages)
and packs `SSH.NET 2026.0.1-gssapi.1` into `external/sshnet/packages`
(gitignored), which `nuget.config` makes the only source for SSH.NET. A change
to the patch needs a new version there and in `Ssh.App.csproj`, because NuGet
caches packages by version.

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

The headline table is at the top ([How fast](#how-fast)): fkshh, Windows
Terminal 1.25 + `ssh.exe` 9.5, SecureCRT 9.7 and PuTTY 0.85, all four measured on
2026-11-20 in one sitting. Also measured: five connected tabs take 265 MB, and
a keystroke's echo is parsed by the terminal 0.50 ms after the key.

Plain text is limited by the server's pseudo-terminal for both. `IUTF8`,
which fkshh sends for correct Backspace over UTF-8, costs the server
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
ssh.slnx, Directory.Build.props, nuget.config, build.ps1, smoke.ps1
AGENTS.md (how the project is kept)
src/Ssh.App/        WPF app, Theme.xaml, Session.cs, KnownHosts.cs, AllowList.cs,
                    TerminalBridge.cs, PasteFilter.cs, SavedSession.cs, Kerberos.cs,
                    AppSettings.cs + SettingsPage (settings.json), PortForward.cs
tests/Ssh.Tests/    KnownHostsTests, AllowListTests, TerminalBridgeTests, LiveTests,
                    SavedSessionStoreTests, AppSettingsTests, PortForwardTests,
                    AcceptanceTests (+ AppDriver), WslKerberosContext, Benchmarks
tests/sshd/         up.sh, down.sh, modern.conf, kbd.conf, legacy.conf, kerberos.conf,
                    gss_client.sh/.py (Kerberos tokens for LiveTests)
external/sshnet/    gssapi.patch, build.ps1: SSH.NET with Kerberos
documentation/      BENCHMARKS.md
```

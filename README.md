# GlitchPipe

**GlitchPipe** (GLPi for short) is a fast SSH and RDP client for Windows. Each
host gets a tab:

- an SSH tab is a real xterm-compatible terminal (the Windows Terminal control);
- an RDP tab is Windows' own Remote Desktop control, fitted to the tab.

It has saved sessions in folders, with passwords in Windows Credential Manager,
and Kerberos single sign-on. Port forwards can be read and changed while
connected, and a connection can go through a proxy or a jump host. A file tab
copies files over the connection the tab already has. Tabs reconnect on their
own, and the algorithm allow-list is deliberately modern. It is one
self-contained `.exe`, with nothing to install.

How it behaves, in detail, is [PLAN.md](PLAN.md); this file is the short tour.

## Get it

**A release:** each release on
[the releases page](https://scm.safehex.se/bmr/shh/releases) is tagged
`YYMMDD.N` and has its exe attached as `Ssh.App-<tag>.exe`. Download it and
run it. It needs no installer and no .NET runtime. The exe is not signed, so
Windows SmartScreen may ask the first time.

**From source:** you need Windows 10/11 (x64), git and the
[.NET 11 SDK](https://dotnet.microsoft.com/download). In PowerShell:

```powershell
git clone https://scm.safehex.se/bmr/shh.git
cd shh
.\build.ps1 -NoTest    # builds the patched SSH.NET once, then .\Ssh.App.exe
.\Ssh.App.exe
```

[TOOLING.md](TOOLING.md) has the rest: the tests, the test server, the
machines and the release.

![The connection form in its dialog over the window; the empty state is behind it](documentation/images/connect-screen.png)

## How fast

The same 96 MB of plain text and 21 MB of colour-heavy output, streamed from
the same server, through each client's own window. The time is measured on the
server (`time cat`), so a client that can't keep up slows the transfer down.

| Client | Plain text, 96 MB | Colour output, 21 MB | Client CPU (plain) | Peak memory |
|---|---:|---:|---:|---:|
| **GlitchPipe** | **1.91 s** · 50.2 MB/s | **0.23 s** · 93.3 MB/s | 1.2–2.4 s | 271 MB |
| Windows Terminal 1.25 + ssh.exe | 1.83 s · 52.5 MB/s | 0.28 s · 76.1 MB/s | 2.27 s | 327 MB ¹ |
| SecureCRT 9.7 | 19.5 s · 4.9 MB/s | 2.38 s · 8.8 MB/s | 19.3 s | 115 MB |
| PuTTY 0.85 | 46.6 s · 2.1 MB/s | 3.33 s · 6.3 MB/s | 41.7 s | **28 MB** |
| MobaXterm 26.6 | 49.3 s · 1.9 MB/s | 3.71 s · 5.7 MB/s | 0.88 s | 115 MB |
| Mac OS 9 + NiftyTelnet SSH (1999) | 99 s behind everyone else 🐢 | still dithering | yes | 8 MB, if you're lucky |

- **24× faster than PuTTY and 10× faster than SecureCRT** on plain text, with
  far less CPU; 26× faster than MobaXterm.
- **Within 4 % of Windows Terminal + ssh.exe** on plain text (both are held
  back by the server's pseudo-terminal), and 23 % faster on colour.
- **Where it loses:** memory against PuTTY, SecureCRT and MobaXterm. GlitchPipe
  carries .NET, WPF and the Windows Terminal renderer in one process.
- **Typing:** 0.61 ms from a keystroke to its echo parsed by the terminal.

The Mac OS 9 row is a joke, not a measurement. Every other number is the median
of three runs on one machine, measured on 2026-11-20 to 11-29. ¹ Windows
Terminal's memory includes its other open windows. The method, every
per-process number and how to rerun them are in
[documentation/BENCHMARKS.md](documentation/BENCHMARKS.md).

## Using it

### Connect

`+` (or `Ctrl+Shift+T`) opens the saved sessions to pick from. With none saved,
it opens the **connection dialog**:

- **Host:** `user@host:port` in the host field is split for you.
- **User:** left empty, it is your Windows user name, or `login as:` asks.
- **Auth:** pick one of these:
  - **key:** your `~/.ssh/id_*` keys or any key file; an OpenSSH certificate
    beside it is used too;
  - **agent:** the Windows OpenSSH agent, or Pageant;
  - **password:** tick **save password** to keep it in Credential Manager;
  - **kerberos:** your Windows logon's ticket.
- **Terminal:** its type, and a font and size for this session.
- **Show Advanced** has the rest: keepalive, compression, environment
  variables, port forwards, a proxy, a jump host, agent and X11 forwarding,
  Kerberos delegation, logging to a file and wake-on-LAN.

The first connection to a host shows its key's fingerprint in the terminal and
asks `Accept and save? (y/n):`. A host whose key has changed asks whether to
**Replace** the stored key; Cancel is the default.

A password or passphrase the app needs later (a saved session, a reconnect, a
jump host) is asked in the tab's terminal for SSH, and in a dialog for RDP. A
password is saved only after the login succeeds.

From the command line, `Ssh.App.exe nas ssh://user@host:2222` opens one tab
per argument: a saved session's name, or a target.

![A connected tab running htop](documentation/images/connected.png)

### Saved sessions

The app's icon in the top-left corner, or `Ctrl+Shift+O`, slides out the saved
sessions over whatever you are doing:

- **Filter:** type to narrow the list, and Enter opens the first match.
- **Open:** a double-click opens a session in a new tab, or in place of an
  ended one.
- **Right-click:** **Open**, **Open in New Tab**, **Edit**, **Duplicate**,
  **Move to** and **Delete**.
- **Folders:** drag sessions and folders to their place.

**Import…** reads sessions from `~/.ssh/config`, PuTTY, SecureCRT or an
export file, without changing the source. **Export…** writes the
sessions you tick to a file; their saved passwords go along only if you ask,
encrypted with a passphrase you choose.

Sessions in Settings → **Startup** connect when the app starts, in their order.
**Reopen the tabs from last time** (off by default) brings back the last
window's tabs after them.

![The drawer](documentation/images/drawer.png)

### Tabs

- **The tab menu:** `▾` left of the tabs, or a right-click on a tab. It has:
  - Copy, Paste, Select All and Find…;
  - Forwards…, Files (SFTP) and Log to File;
  - Reset Screen and Scrollback;
  - Duplicate Tab and Edit Session…;
  - Send Input to All Tabs, and Leave This Tab Out;
  - Close Tab, Settings and About.

  Items that can't be used right now are greyed, and on/off items show a tick.
- **Duplicate** on a connected SSH tab opens a second shell on the same
  connection, without a new login.
- **Shortcuts:**
  - `Ctrl+Shift+T` opens a new tab, `Ctrl+Shift+W` closes one and
    `Ctrl+Shift+D` duplicates one;
  - `Ctrl+Tab`, `Ctrl+Shift+Tab` and `Alt+1` … `Alt+9` switch tabs;
  - `Ctrl+Shift+PageUp`/`PageDown` move the tab one place.

  Drag a tab to move it.
- **A dropped connection:** the tab keeps its terminal and scrollback, and
  tries again every 15 s for 5 minutes (`r` tries at once).
- **Ending a session:** `exit` ends it. The tab keeps its terminal and offers
  `Reconnect` and `Edit Session…`.

### In the terminal

| | |
|---|---|
| Copy | as in SecureCRT: a double-click or `Shift`+click copies a word, and a drag copies what it selects (`Shift`+drag in programs that use the mouse); `Ctrl+Shift+C` copies the selection |
| Paste | right-click, `Ctrl+Shift+V` or `Shift+Insert`; text with several lines opens the paste box first, so nothing runs before you press Enter |
| Links | `Ctrl`+click a link |
| Find | `Ctrl+Shift+F` |
| Font size | `Ctrl`+plus/minus or `Ctrl`+wheel, `Ctrl+0` resets; for this tab only |

Every other key goes to the server, `Esc`, `Ctrl+C` and `Alt+…` included.
Programs that use the mouse (tmux, vim, htop) get it. The status line starts
with `connected · <host>`; hover over it for the algorithms, the fingerprint
and the terminal's size.

### Files

**Files (SFTP)** in a connected SSH tab's menu opens a file tab on the same
connection, with no second login. It shows this PC on the left and the server
on the right:

- **Keys:** F5 copies, F6 moves, F2 renames, F7 makes a folder, F8 deletes and
  F4 edits a server file in your editor (saved back on every save);
- **Drags:** between the panes, and out to Explorer;
- **Overwrites** ask first;
- **Commands:** an `sftp`-style command line sits under the panes.

### RDP sessions

Set **protocol** to `rdp`: the tab hosts Windows' Remote Desktop control, and
the remote desktop follows the tab's size. The user can be `DOMAIN\user` or
`user@domain`. Clipboard, drives, printers, smart cards, audio and the Windows
key are per-session options. An RDP session can go through an SSH session as
its jump host; the app then checks the server's certificate itself and pins it,
as `known_hosts` does for SSH.

### Port forwards

One per line, as OpenSSH writes them:

```
L 8080:intranet:80        local: 127.0.0.1:8080 here → intranet:80, reached from the server
R 9000:127.0.0.1:22       remote: the server's 127.0.0.1:9000 → 127.0.0.1:22 here
D 1080                    dynamic: a SOCKS4/5 proxy on 127.0.0.1:1080
L 0.0.0.0:8080:db:5432    an address first: listen there instead of 127.0.0.1
```

While connected, **Forwards…** in the tab menu shows each forward's state and
lets you add and remove them for that tab, or save them to the session.

### Settings

The drawer's `⚙`, or Settings in the tab menu, has five pages:

- **Appearance:** fonts, the tab title, the colour scheme and the cursor.
- **Terminal:** copy and paste, scrollback, the bell and its tone, and session
  logs.
- **Connections:** keepalive and compression defaults, the wake program, and
  agent forwarding (off by default).
- **Files:** the editor F4 opens.
- **Startup:** the sessions that connect at start, and reopening last time's
  tabs.

A session's own option wins over the setting. The full table is in
[PLAN.md](PLAN.md) section 5.

## Security in short

- **Host keys:** checked against `~/.ssh/known_hosts` before anything is sent.
  An unknown key asks, a changed key asks whether to replace it, and
  `@revoked` always wins. Accepted keys are appended in OpenSSH's format.
- **Only modern algorithms:**
  - key exchange: ML-KEM and sntrup761 hybrids, curve25519 and ECDH;
  - host keys: ed25519, ECDSA and `rsa-sha2-*`;
  - ciphers: AES-GCM and ChaCha20-Poly1305.

  User keys sign with SHA-2 only, a forwarded agent included. A server that
  offers nothing else fails before login, naming what it offered.
- **Secrets:**
  - a saved password lives only in Windows Credential Manager;
  - passphrases and key material are never stored;
  - nothing secret goes into a file, a log or a message.
- **Forwarding is opt-in:**
  - agent forwarding needs the setting and the session's box, and lends only
    the session's own key unless you choose every key;
  - X11 lets through only connections that carry the session's cookie;
  - a jump host's tunnel answers only GlitchPipe's own process.
- **Paste** is filtered like Windows Terminal's, so pasted text cannot carry
  an escape sequence.
- **The terminal control** is built here from Microsoft's source at a pinned
  release, and a test checks that the app ships exactly that build.

## Where things are kept

| What | Where |
|---|---|
| saved sessions, settings, recent targets | `%APPDATA%\ssh\sessions.json`, `settings.json`, `recent.json` |
| the window's size, last time's tabs | `%APPDATA%\ssh\window.json`, `tabs.json` |
| pinned RDP certificates (through a jump host) | `%APPDATA%\ssh\rdp_known_hosts` |
| saved passwords | Windows Credential Manager: `ssh:user@host[:port]`, `rdp:user@host:port`, proxies as `ssh:proxy:user@host:port` |
| host keys, keys | `%USERPROFILE%\.ssh\known_hosts`, `%USERPROFILE%\.ssh` |
| session logs | `Documents\GlitchPipe logs` (a setting) |
| crash reports | `%LOCALAPPDATA%\ssh\crash-<time>.txt`: the exception only, no session data |

## The project

| File | What it holds |
|---|---|
| [PLAN.md](PLAN.md) | what the app does: every decision a change is held to |
| [DESIGNGUIDE.md](DESIGNGUIDE.md) | how it looks |
| [ACCEPTANCE.md](ACCEPTANCE.md) | every behaviour and the test that proves it; what needs a person |
| [TOOLING.md](TOOLING.md) | the workshop: building, the tests and their server, the machines, CI, diagnostics, releases, and how the app works inside |
| [FUTURE.md](FUTURE.md) | ideas not planned yet, and what is done |
| [documentation/BENCHMARKS.md](documentation/BENCHMARKS.md) | the speed measurements |

The suite is 1,080 tests (844 unit and live, 221 acceptance, 15 Windows RDP).
The acceptance tests drive the real exe through UI Automation; each test window
takes focus, so don't type while they run.

```
src/Ssh.App/        the app
tests/Ssh.Tests/    unit, live (against the test server) and acceptance (the real exe) tests
tests/sshd/         the test server: sshd instances, xrdp and a Kerberos realm
external/sshnet/    SSH.NET with this project's patch (Kerberos, agent and X11 forwarding, …)
external/terminal/  the Windows Terminal control, built from Microsoft's source with a small patch
ci/                 the build VM's gate and focused runs
documentation/      BENCHMARKS.md and the README's images
```

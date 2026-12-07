# fkshh

**fkshh** is a fast, modern SSH and RDP client for Windows. One host per tab in
a real xterm-compatible terminal (the Windows Terminal control), or in Windows'
own Remote Desktop control for `rdp` sessions; saved sessions in folders, with
passwords kept in Windows Credential Manager; Kerberos single sign-on; port
forwarding you can read and change while connected, proxies and jump hosts; RDP through an SSH session, fitted to the
tab; a file browser on the tab's own connection (this PC and the server side
by side, F5 to copy, F2/F6/F7/F8 to rename, move, make a folder and delete,
a copy asking before it overwrites, the right-click menu and drags between the
panes and out to Explorer, and an
`sftp`-style command line under them); automatic reconnect; your choice of fonts; and a deliberately modern
algorithm allow-list. One self-contained `.exe`, nothing to install.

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
.NET runtime on the machine that runs it). Without WSL or the fixture
container, the tests that need the test server are skipped, not failed.

![The connection form in its dialog over the window; the empty state is behind it](documentation/images/connect-screen.png)

## How fast

The same 96 MB of plain text and 21 MB of colour-heavy output, streamed from the
same server, through each client's own window. The time is measured on the
server (`time cat`), so a client that can't keep up slows the transfer down.

| Client | Plain text, 96 MB | Colour output, 21 MB | Client CPU (plain) | Peak memory |
|---|---:|---:|---:|---:|
| **fkshh** | **1.91 s** · 50.2 MB/s | **0.23 s** · 93.3 MB/s | 1.2–2.4 s | 271 MB |
| Windows Terminal 1.25 + ssh.exe | 1.83 s · 52.5 MB/s | 0.28 s · 76.1 MB/s | 2.27 s | 327 MB ¹ |
| SecureCRT 9.7 | 19.5 s · 4.9 MB/s | 2.38 s · 8.8 MB/s | 19.3 s | 115 MB |
| PuTTY 0.85 | 46.6 s · 2.1 MB/s | 3.33 s · 6.3 MB/s | 41.7 s | **28 MB** |
| MobaXterm 26.6 ² | 49.3 s · 1.9 MB/s | 3.71 s · 5.7 MB/s | 0.88 s | 115 MB |
| Mac OS 9 + NiftyTelnet SSH (1999) | 99 s behind everyone else 🐢 | still dithering | yes | 8 MB, if you're lucky |

The Mac OS 9 row is a joke, not a measurement. Every other number is the
median of three runs on one machine; the first four rows were measured in one
sitting on 2026-11-20, MobaXterm on 2026-11-21 (²); the fkshh row was
re-measured on 2026-11-29 with our PGO-linked build of the control
(documentation/BENCHMARKS.md, "End to end with the PGO build"). Its CPU is
the range of those three runs: they spread too widely for one figure.

- **24× faster than PuTTY and 10× faster than SecureCRT** on plain text, with
  17–34× and 8–16× less CPU. On colour output: 15× and 11×.
- **26× faster than MobaXterm** on plain text and 16× on colour, in its own SSH
  session (it is close to PuTTY, whose SSH engine it builds on).
- **On plain text it is within 4 % of Windows Terminal + ssh.exe** (50.2 vs
  52.5 MB/s: both are held back by the server's pseudo-terminal), and **23 %
  faster on colour**. The Windows Terminal rows are from 2026-11-20; the fkshh
  row is the 2026-11-29 PGO build, same machine and fixture.
- **CPU and memory against Windows Terminal vary between sittings.** On
  2026-11-20 fkshh used 24 % less CPU and less memory (table). On 2026-11-21
  it used 1.56–2.69 s of CPU against Windows Terminal's 1.94–2.19 s, and about
  290 MB against 216 MB; about 44 MB of that is the connection dialog. On
  2026-11-29, with the PGO build: 1.2–2.4 s against 2.27 s on plain text and
  0.33–0.55 s against 0.55 s on colour (the runs spread too widely to call it
  a saving), 271 MB against 327 MB, and 50.2 against 52.5 MB/s plain, 93.3
  against 76.1 MB/s colour. The PGO build's own gain is measured without ssh
  in the way: the control parses plain text 21 % and colour 28 % faster, with
  10–15 % less CPU (documentation/BENCHMARKS.md).
- **Where it loses:** memory against PuTTY (28 MB), SecureCRT and MobaXterm
  (115 MB each): fkshh carries .NET, WPF and the Windows Terminal renderer in
  one process. And CPU against MobaXterm (0.88 s against 1.2–2.4 s): MobaXterm is
  not working flat out, it takes 49 s to show what fkshh shows in 1.9 s.
- **Typing:** 0.61 ms from a keystroke to its echo parsed by the terminal
  (0.66 ms with the old control).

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

If a tab needs a password or key passphrase and you were not already in the
form (a saved session, a reconnect, an encrypted key), an SSH tab asks in its
terminal; an RDP tab asks in a centred dialog with the target, user, password
and **save password** when the session can keep one. A password is written only
after the login succeeds. Escape or × returns to the form with `not connected`;
Cancel ends the tab. An RDP tab's jump host asks its unknown key in that same
dialog, with **Cancel** the default.

### From the command line

```powershell
Ssh.App.exe nas
Ssh.App.exe ssh://user@host:2222
```

Each positional argument opens one tab: a saved session by name (ignoring
case), or `[ssh://]user@host[:port]`. A typed target connects like the form
does, with no saved-session name or saved password. Startup sessions are
skipped. Up to 16 targets; a password in the target and unknown options are
refused in the tab's message line.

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
     passphrase in place; passphrases are never saved. An OpenSSH
     certificate beside the key (`id_ed25519-cert.pub`) is used
     automatically, as `ssh` does.
   - **agent:** the keys in your SSH agent: the Windows OpenSSH agent
     (`ssh-add` to load a key), or Pageant through the pipe `SSH_AUTH_SOCK`
     names (start Pageant with `--openssh-config` to see it). The agent
     signs; the key never leaves it.
   - **password:** type it. Tick **save password** to keep it for next time.
   - **kerberos:** nothing to type: your Windows logon's ticket
     ([Kerberos](#kerberos)).
4. **Terminal:** `xterm-256color` suits every modern server; `xterm-direct`
   for 24-bit colour in programs that support it; `xterm` for old servers.
   Next to it, **font** and **size** for this connection's terminal; `default`
   and empty use the [Settings](#settings) page's.
5. **Connect**, or press Enter. The first connection to a host prints its key's
   fingerprint in the tab's terminal and asks `Accept and save? (y/n):`;
   `y`/`yes` accepts, `n`/`no` declines.

If the server refuses your key but still accepts a password, fkshh switches to
password and asks for it, the way `ssh` does.

![A connected tab running htop](documentation/images/connected.png)

### Save it

Give it a **name** (and a **folder** if you like) and press **Save**, or
**Save & Connect**. It appears on the left, under its folder.

- **Click a saved session** to open the dialog filled in; change anything and
  **Save** again to update it (a new name renames it). **New** empties the
  dialog.
- **Double-click** or Enter connects. **Right-click** (or the Menu key) for
  **Connect**, **Connect in New Tab**, **Duplicate**, **Delete** and
  **Show in Sessions**.
- **Already connected?** `exit` keeps the terminal and shows `Reconnect` and
  `Edit Session…`; Edit opens the dialog filled in, where **Save** keeps it.

### Passwords

Tick **save password** and the password goes to **Windows Credential Manager**
(`ssh:user@host[:port]`, encrypted for your Windows user), never to a file.
Next time the session connects without asking. If the server refuses it, fkshh
says so and asks; type the new one, tick **save password** and **Save**.
Untick it and **Save** to forget it. Changing the session's host, port or user
moves the saved password with it; switching to key auth or deleting the
session forgets it.

### Connect at startup

Tick **connect at startup** on the sessions you always want: a ⚡ marks them.
When fkshh starts, each opens in its own tab and connects. A session that
needs you (no saved password, an encrypted key, a new host key, `login as`)
waits in its tab with the question, and the others carry on. With none ticked,
fkshh opens the launcher drawer if there are saved sessions, else the
connection dialog over the empty state.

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
| proxy | `socks5://host:1080`, `socks4://host:1080` or `http://[user@]host:3128` to reach the server through a proxy (below) |
| jump host | another saved session to go through first, like `ssh -J` (below) |
| delegate kerberos ticket | for kerberos auth: gives the server a copy of your ticket, like `ssh -K`, so it can reach other Kerberos services as you; anyone with root there can too, so it is off unless you tick it |
| X11 display | `localhost:0` shows the server's X11 programs on the X server on this PC (VcXsrv, X410), like `ssh -X`; empty is off (below) |
| forward agent | lends the server your SSH agent, like `ssh -A`: an `ssh` or `git` there can use **only the key this session logged in with** by default. `every key in the agent` gives full forwarding; anyone with root on that server can then sign with every key you hold, so it is a deliberate choice. Settings' **Allow agent forwarding** must also be on (off by default); a session that asks while it is off says `agent forwarding off in settings`. The status line says `agent forwarded · 1 key`, `· no key`, or `· every key` in `Warn` |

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
session carries on. Each line reads back in the form in plain words, and a
connection whose target is down names its forward once in the status line
(`fwd L 8080: target refused`, with the reason in the tooltip) while only that
connection closes; a good connection clears it.

While connected, **Forwards…** in the tab menu opens the Forwards card over
the tab: each forward's sentence and state (`listening`, `failed: …`,
`target refused HH:mm:ss`, `not connected`), **Open in browser** for local
forwards (`http://localhost:<port>/`) and **Remove**; the add row takes a
direction, a port and a target, or a whole OpenSSH line, and shows the line and
sentence before **Add**. Changes act on the connection at once and belong to
the tab; a reconnect restarts that set, and **Save to session** (only for a tab
opened from a saved session, while it differs) writes it into that session's
`forwards` in `sessions.json`, replacing nothing else. The card says
`changes are for this tab only` while they are unsaved.

**A proxy** carries the connection to the server and nothing more: the host
key and the login are still the server's. A proxy with a user needs a
password: type it in the **password** box next to the proxy. It never goes in
the URL; **Save** keeps it in Windows Credential Manager
(`ssh:proxy:user@host:port`), and it is forgotten when no saved session uses
that proxy any more. The status line shows `via http proxy.corp:3128`.

**X11** goes to the X server on this PC: start VcXsrv (with "Disable access
control") or X410, set `X11 display` to `localhost:0`, and `xeyes` on the
server opens here. fkshh gives the server a one-time cookie and lets through
only X11 connections that carry it, so other users on the server can't reach
your X server; the status line says `X11 to localhost:0`.

**A jump host** is another saved session: fkshh connects to it first, then to
the server through it. Each host's key is checked under its own name, so a
first connection asks twice, once per host. The jump session has to connect
without asking (a key without a passphrase, Kerberos, or a saved password),
because nothing can ask on the way; fkshh says so if it can't. One hop: the
jump session's own jump host and proxy are not used. The status line shows
`via jump bastion`. Importing a `~/.ssh/config` brings a `ProxyJump bastion`
along as the jump host.

### RDP sessions

Set **protocol** to `rdp` in the connect form: the tab
then opens Windows' own Remote Desktop control instead of the terminal. Host,
port (3389 by default), user (`DOMAIN\user` and `user@domain` work as typed;
an empty user asks) and password work as for SSH, and the password is kept in
Credential Manager under `rdp:user@host:port`, never in a file.

| Setting | Default | What it does |
|---|---|---|
| clipboard | on | share the clipboard with the remote desktop |
| drives | off | show your drives there |
| printers | on | use your printers there |
| smart cards | off | pass smart cards through |
| audio | play here | `play here`, `play on the remote` or `off` |
| keys | on the remote | `here`, `on the remote` or `full screen only`; the remote side gets the Windows key |

**The remote desktop fits the tab.** Dragging the window edge changes the
remote resolution (debounced 300 ms), not the picture's scale; a server that
cannot resize in place is reconnected at the new size, and the status line says
`resized by reconnecting`. Moving to a monitor with another scale counts too.
The status line shows `connected · rdp · 1920×1080 @125%`.

**The certificate warning is yours.** fkshh never turns off the identity check
and never answers the control's warning; `Yes` is only the control's default
prompt, and the "don't ask me again" box is yours to tick or not. A tunnel
makes the warning more likely, because the control dials `127.0.0.1`.

**An RDP session can go through an SSH session.** Pick the SSH session in
`jump host`: fkshh opens it with the same rules as above (its key is checked,
it must not need to ask), forwards a local port to the RDP host, and the tab's
remote desktop dials that port. A tunnel lives only while its tab does; if
that SSH connection drops, the tab ends at once as `jump host bastion: …` and
the tunnel port closes. The status line shows `via bastion (:50123)`. Only an
`ssh` session can be the jump host for either protocol.

### Settings

**Settings** (the drawer's `⚙`) sets what every session uses when it says
`default`, and the look of the interface. **Apply** applies it at once, also to
connected tabs; **OK** applies and closes; **Cancel**, Escape or a click outside
the card drops unsaved changes; **Defaults** fills the built-in values without
saving them.

| Setting | Default | Per connection |
|---|---|---|
| interface font | Cascadia Mono (installed monospace families only) | – |
| terminal font, size | Cascadia Mono, 10 pt (6–36) | font, size |
| tab title | `name`, the saved session's name (also `user@host`, `user@name`, `host`); a tab you connected by typing a host shows `user@host` | – |
| tab font, width | Segoe UI, normal: Windows Terminal's tab font (any installed font, a narrow one fits more of each title; the width where the font has it) | – |
| keepalive | 30 s (0 off, up to 3600) | keepalive |
| compression | off | compression |
| word delimiters | SecureCRT's: everything but letters, digits and `_` (**Default** puts them back); a space alone makes `pi5.lan:22/x-y` one word | – |
| click drift | 5 px (0–50): how far the pointer may move during a click, or between a double-click's two presses, and still count as a click, not a drag | – |
| right-click pastes | on: a plain right-click pastes; `Shift`+right-click always does | – |
| edit a paste with line breaks | on: the paste box | – |

### When the connection drops

If the connection breaks (the network goes, the server restarts) and you didn't
`exit`, the tab keeps its terminal and scrollback and
says so:

```
[connection lost: An established connection was aborted by the server · reconnecting every 15 s · r retries now]
[reconnected after 3 attempts]
```

- It tries again every **15 s**. Press `r` to try now.
- After **5 minutes** of failures it stops and waits:
  `[could not reconnect for 5 minutes: … · press r to retry]`. `r` tries and
  starts another five minutes; Escape gives up to the ended tab, with
  `Reconnect` and `Edit Session…`.
- Key, Kerberos and saved-password sessions retry on their own. One that
  needed a typed password or passphrase ends in the tab; `r` or Reconnect
  opens the dialog and asks for it: fkshh never keeps a typed secret.
- A refused login or a changed host key stops at once with the reason; it is
  never retried.

### Kerberos

Pick **kerberos** as auth on a domain-joined Windows logon. fkshh asks Windows
(SSPI) for your ticket for `host/<host as typed>` and logs in with
`gssapi-with-mic`, as PuTTY does. The server's principal must be known to the
domain under that name: if a short name fails with
`kerberos: the domain does not know host/x`, type the host's full name. Your
ticket goes to the server only if you tick **delegate kerberos ticket**, and
GSSAPI key exchange is not used, so the host key is still checked first.

### Saved sessions

**The app's icon** (top left), or `Ctrl+Shift+O`, slides out the saved sessions over
whatever you are doing, terminal or remote desktop, without resizing it. They
are grouped by folder under a filter (`Ctrl+F`; every word must match the name,
folder, host or user). Double-click or Enter opens a session in a new tab, or in
the place of the tab in front when that one has ended; right-click one, or press
the Menu key, for **Open**, **Open in New Tab** (always a new tab), **Edit**,
**Duplicate**, **Move to** and **Delete**;
`F2` edits and `Delete` deletes. **Edit** opens the dialog filled in without
connecting or adding a tab, and its **Save** writes the session with every
field.

Folders: **New Folder** creates one (empty folders stay), a folder's chevron
collapses it, its menu (or `F2`) renames it, and **Delete Folder** moves its
sessions back to the top level — it never deletes a session or its saved
password. Drag a session or a folder to its place, or use
**Move to**. `+` opens the drawer as a launcher when there are saved sessions
(type to filter, Enter opens the first match in a tab); with none it opens the
connection dialog. No tab is made until Connect.

**Import…** reads sessions from another source without changing it:
`~/.ssh/config`, an shh export file, PuTTY's saved sessions or SecureCRT's
(settings, folders and RDP sessions only, never their stored passwords). A
session you already have is shown as `already saved`; one whose name is taken
by a different session comes in as `name (2)`.

**Export…** writes the sessions you tick to a `.json` file, to share with a
colleague or move to another PC; they bring it in with **Import…** → `shh
export file`. The file carries the protocol and RDP settings too. Saved
passwords stay out of the file unless you tick `include
saved passwords`; then they are encrypted (AES-256-GCM) with a passphrase you
choose, which you give to the other person separately.

From `~/.ssh/config`, the import shows every host first, resolved the way `ssh -G`
resolves it (`HostName`, `User`, `Port`, the first `IdentityFile`, a
single-alias `ProxyJump`), and carries the options that make a host work:
`LocalForward`/`RemoteForward`/`DynamicForward` as the app's own forward
lines, `ServerAliveInterval`, `Compression`, `SetEnv`, `ForwardAgent` and
`ForwardX11`. It names what it will not imitate (`ProxyCommand`,
`StrictHostKeyChecking`, `UserKnownHostsFile`, a certificate file, a forward
it cannot express). `Match` blocks are skipped, never run, and your config is
only read. Pick the hosts and a folder, and they are imported in one go.

![The drawer](documentation/images/drawer.png)

### In the terminal

| | |
|---|---|
| Copy | at once, as in SecureCRT: double-click or `Shift`+click copies a word, a drag copies what it selects (`Shift`+drag in programs that use the mouse, like tmux); `Ctrl+Shift+C` copies the selection. What ends a word is a setting |
| Paste | right-click (plain by default, and with `Shift`), `Ctrl+Shift+V` or `Shift+Insert`. A right press while text is still marked copies it and clears the marker instead; the next press pastes. Text with more than one line opens the **paste box** first: change it, then **Paste** (`Ctrl+Enter`) or **Cancel** (`Esc`). It is bracketed when the program asks for it, so nothing runs before you press Enter |
| Links | `Ctrl`+click an `http(s)` link, OSC 8 or plain text; other schemes do nothing; a program using the mouse keeps the click |
| Find | `Ctrl+Shift+F` or the tab menu's **Find…**: type, Enter/Shift+Enter step through the matches, Escape or × closes and returns the keyboard |
| Font size | `Ctrl` with plus/minus (numpad or main row) or `Ctrl`+wheel; `Ctrl+0` resets; per tab, not saved |
| Tabs | `Ctrl+Shift+T` new, `Ctrl+Shift+W` close, `Ctrl+Shift+D` duplicate, `Ctrl+Tab` / `Ctrl+Shift+Tab` switch, `Alt+1` … `Alt+9` go to that tab; × on a tab closes it; right-click a tab to duplicate it; the `▾` menu left of the strip acts on the active tab (Copy, Paste, Select All, Reset Screen and Scrollback, Duplicate Tab, Close Tab, About) |
| Disconnect | `exit` (the tab keeps its terminal and shows `Reconnect` / `Edit Session…`), or × on the tab |

Every other key goes to the server, `Esc`, `Ctrl+C` and `Alt+…` included.
Programs that use the mouse (tmux, vim, htop) get it. The status line shows
what was negotiated: key exchange, cipher, host key and its fingerprint,
terminal type and size, then `zlib`, forwards and refused variables when there
are any.

Deleting a session, closing a connected tab and closing the window ask in the
header bar, with **Cancel** as the default. An SSH host key is asked in the
tab's terminal; an RDP tab's jump host asks in the tab's own dialog, so no
system dialog is left on the login path.

## Security in short

- **Host keys** are checked against `~/.ssh/known_hosts` (plain, hashed,
  patterns, `[host]:port`, `@revoked`) before anything is sent. An unknown key
  asks in the terminal (`y`/`yes` accepts, `n`/`no` declines); a changed key is
  a hard failure with no override; a new key type for a known host is announced
  as such. Accepted
  keys are appended in OpenSSH's format; existing lines are never rewritten.
- **Only modern algorithms** are offered: ML-KEM and sntrup761 hybrids,
  curve25519 and ECDH key exchange; ed25519, ECDSA and `rsa-sha2-*` host
  keys; AES-GCM and ChaCha20-Poly1305. User keys sign with SHA-2 only, never
  `ssh-rsa`. Compression only when a connection asks for it. A server that offers nothing else fails before login, naming what it
  offered.
- **Secrets:** passphrases and key material are never stored; a saved password
  lives only in Windows Credential Manager; nothing secret goes into a file, a
  log or a message, and password boxes are cleared after use.
- **Paste** is filtered like Windows Terminal, so pasted text cannot carry an
  escape sequence.
- **The terminal control** is built here from Microsoft's source at a pinned
  release (`external/terminal`); a test checks on every run that the app ships
  exactly that build.

The full set of decisions is in [PLAN.md](PLAN.md).

## Where things are kept

| What | Where |
|---|---|
| saved sessions | `%APPDATA%\ssh\sessions.json` (no secrets; versions 1 and 2 are upgraded on the first save, keeping `sessions.v1.json` / `sessions.v2.json`) |
| settings | `%APPDATA%\ssh\settings.json` |
| recent targets | `%APPDATA%\ssh\recent.json` |
| saved passwords | Windows Credential Manager, `ssh:user@host[:port]`; proxy passwords `ssh:proxy:user@host:port` |
| host keys | `%USERPROFILE%\.ssh\known_hosts` |
| keys and the config import | `%USERPROFILE%\.ssh` |

## Build and test

### Requirements

- Windows 10/11 (x64). Nothing else to run the exe: the terminal is a native
  control inside it.
- The .NET 11 SDK (`11.0.100` used here) to build, with git and network access
  the first time (SSH.NET is fetched and built with its patch).
- WSL with an Ubuntu distribution, **or** the fixture container reached with
  `SSH_FIXTURE_REMOTE`, for the live and acceptance tests; without either they
  are **Inconclusive** or skipped, so `dotnet test` stays green.

### Build

```powershell
.\build.ps1                    # build, run the unit/live tests, publish .\Ssh.App.exe into this folder
.\build.ps1 -NoTest            # publish only
.\build.ps1 -Acceptance        # then the 57 release UI acceptance tests (opens windows)
.\build.ps1 -Acceptance -Full  # all 218, as the nightly's gate runs them
```

`build.ps1` first makes the patched SSH.NET package if it isn't there yet,
builds the solution, runs the unit/live tests, then publishes the single-file
exe and copies it to the repository root as `Ssh.App.exe` (gitignored). With
`-Acceptance` the terminal-native tests run first on their own (their native
terminal windows disturbed the RDP size tests when concurrent), then the rest
of the unit/live suite runs behind the UI tests; the four tests that stop and
restart the fixture run last in their own process. After that, a plain
`dotnet build ssh.slnx -c Release` works too. The build has no warnings:
warnings are errors. What each step does, publishing by hand and the
dependency report are in [TOOLING.md](TOOLING.md).

### Tests

```powershell
# WSL (the default):
wsl.exe -e bash tests/sshd/up.sh     # the fixture; idempotent
dotnet test tests/Ssh.Tests/Ssh.Tests.csproj -c Release
wsl.exe -e bash tests/sshd/down.sh   # stops only what up.sh started

# The fixture container:
$env:SSH_FIXTURE_REMOTE = 'root@<container>'
.\build.ps1 -Acceptance -Full
```

By default the fixture runs in WSL. With `SSH_FIXTURE_REMOTE` it runs in the
container: `build.ps1` syncs `tests/sshd` over ssh, starts `up.sh`, copies the
container's `out/` back for the tests, and sets `SSH_TEST_HOST`. Both modes
provide four sshd instances (2222–2225), an xrdp server (3390) and a Kerberos
realm. Its instances, keys and password, the test switches and how to run a
single test are in [TOOLING.md](TOOLING.md#tests).

The 851 unit and live tests cover `known_hosts`, the allow-list as
applied, the terminal bridge (mode tracking, mouse encodings, split UTF-8, the
Microsoft signatures), the session and settings stores, the RDP control's
resize math and settings, the `~/.ssh/config`
reader (cross-checked with `ssh -G`), the environment and forward parsers, and
against the fixture: every key type and auth path including Kerberos (and its delegation), the
default-key lookup, every host-key state, ML-KEM, `TERM`/`COLORTERM`,
compression, environment variables, local, remote and SOCKS forwards, a
tunnel through a jump host,
SOCKS4, SOCKS5 and HTTP proxies (with a password, a wrong one, none there),
jump hosts (both host keys, an unreachable target, a refused or encrypted jump
login), certificates (ed25519 and RSA, another principal, another key, no
SHA-1), the agent (a test agent on its own pipe: ed25519, RSA with SHA-512, a
certificate, none, empty, refused, a downgraded signature, a malformed answer;
and forwarded to the server), X11 forwarding (through with the cookie, which
the X server never sees; a wrong cookie never through; refused), telling
a lost connection from an `exit`, and output not kept in memory.

The suite is 1,073 tests in all (840 unit and live, 218 acceptance, 15 Windows
RDP). The 218 acceptance tests (`TestCategory=Acceptance`, only with
`SSH_ACCEPTANCE=1`) drive the real exe through UI Automation and messages
posted to its own windows, never your keyboard or mouse (the few `RealInput`
tests use them, on the build VM only), and never a system setting; but each test window takes focus, so don't type while they run.
A release runs the 57 tests that drive the app (`TestCategory=Release`, about
8 minutes: logging in, the terminal, tabs, saved sessions and settings, RDP,
forwarding, starting and closing, layout, and the file browser's main paths);
every other acceptance test is nightly-only, so a new test never slows a
release unless its plan says it should. The nightly's gate runs all of them
with `-Full`, long-running ones (host keys, every key type, colours, a flood
of output, five tabs, the file browser's 20,000-file folder) included.
[ACCEPTANCE.md](ACCEPTANCE.md) maps every behaviour to its test and
lists what needs a person. The 15 Windows RDP tests (`TestCategory=WindowsRdp`,
only with `SSH_WINRDP_HOST` set) run the RDP side against a real Windows host.

Every test points the app at its own files and Credential Manager prefix, so
your own sessions, keys and passwords are never touched (TOOLING.md, "Test
isolation and switches").

## How it works

**The terminal is the Windows Terminal control.**
- **What it is:** Microsoft.Terminal.Wpf, the WPF control from the Windows
  Terminal codebase, with its native VT parser and renderer.
- **Where it comes from:** built from microsoft/terminal at the stable
  release `v1.25.3131.0` with a small patch (`external/terminal/fkshh.patch`:
  a settable history size, the word delimiters, scroll-to-bottom on typing,
  and reading the selection without clearing it). Both DLLs, the managed
  wrapper and the native control, are committed in `external/terminal/bin`
  with their SHA-256 sums, so a normal build needs no C++ tools and no
  package; `TerminalBridgeTests.Terminal_binaries_are_our_own_build` checks
  the shipped files against the sums and that the patch's exports are there.
  `check-updates.ps1` says when Microsoft releases a newer version.
- **Why:** it is Windows Terminal's own parser and renderer in one process,
  and it uses less CPU and memory than Windows Terminal + ssh.exe
  (documentation/BENCHMARKS.md).

**What the control does not do, and fkshh does** (`TerminalBridge.cs`,
`SessionView.FilterTerminalMessage`):
- **How:** fkshh tracks the program's terminal modes from the output stream
  (mouse tracking and encoding, bracketed paste, the alternate screen) and
  sees every mouse message for the terminal window before the control does.
- **Mouse reporting:** programs that enabled it get the events.
- **Paste:** right-click (plain, and with Shift) and `Ctrl+Shift+V` paste through fkshh, with
  bracketed-paste markers when the program asked for them. The clipboard is
  filtered like Windows Terminal (C0/C1 controls and DEL except tab/CR/LF,
  LF folded to CR), so pasted text cannot carry an escape or a marker.
- **Copy gestures:** the control has no word-delimiter setting and only hands
  out its selection, so for a word fkshh selects the clicked row with posted
  mouse messages, reads it back and splits it at your delimiters. The control
  clears its selection as it hands the text over.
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

**Cipher order.** Only the order of the allow-list follows the CPU. With AES
instructions AES-256-GCM goes first: SSH.NET needs 0.55 s instead of ~1.1 s
for 96 MB, and the server saves too. Without them ChaCha20 goes first.

**Terminal colours are not design tokens.** The interface uses the palette in
`Theme.xaml`. The terminal uses the real xterm ANSI palette, set in
`SessionView.MakeTheme`; the acceptance tests check all 16, the 256 cube and
grey ramp and 24-bit colours pixel by pixel.

**Memory with tabs.** Each tab owns one native terminal. Inactive tabs are
hidden, not destroyed, so their scrollback and programs survive. Five
connected tabs running `top` use about 264 MB, all in one process.

**SSH.NET with a patch.** SSH.NET has neither GSS-API nor agent forwarding,
and keeps what they would need internal. `external/sshnet/build.ps1` fetches
upstream's 2026.0.1 tag by commit, applies `external/sshnet/fkshh.patch`
(Kerberos: `IGssapiContext`, `GssapiWithMicAuthenticationMethod`, the RFC
4462 messages; agent and X11 forwarding: `SshClient.ForwardAgent` and
`ForwardX11`, and server-opened channels bound to a stream; a forwarding gate
opens only on the request's success reply, and a dynamic forward holds the
server's first bytes until the SOCKS reply is written; fkshh.5 raises the
server's open-failure reason for a direct-tcpip channel, so a refused forward
target is reported) and packs
`SSH.NET 2026.0.1-fkshh.5` into `external/sshnet/packages`
(gitignored), which `nuget.config` makes the only source for SSH.NET. A change
to the patch needs a new version there and in `Ssh.App.csproj`, because NuGet
caches packages by version. On Windows the tokens come from SSPI through
`NegotiateAuthentication` (`Kerberos.cs`).

**Environment variables need SSH.NET's internals.** SSH.NET 2026.0.1 has no
public `env` request, and an OpenSSH server only accepts `env` before the
shell request. `Session.OpenShellWithEnvironment` therefore drives the
library's own channel through `ShellStream`'s non-public constructor: open,
pty, `env` (`COLORTERM=truecolor`, then the session's variables), shell. If
those internals move, it falls back to the public `CreateShellStream`; the
shell still opens, only the variables are missing.

**Telling an exit from a loss.** SSH.NET raises `ShellStream.Closed` only for
the server's channel close, never for a broken connection, so that is the
signal. After an `exit` OpenSSH drops TCP at once and SSH.NET raises `Closed`
on another thread, so `Session` waits up to 500 ms for it before calling the
end a loss.

**Reconnect keeps the scrollback in place.** Resetting the scroll region homes
the cursor, and leaving the alternate screen restores a saved cursor even when
none was saved; the reset after a disconnect therefore saves and restores the
cursor around the first and only leaves the alternate screen when the
terminal is on it (`VtModes.AlternateScreen`).

**tmux TrueColor.** `tmux info | grep -i RGB` shows tmux's `setrgbb`/`setrgbf`
capabilities. tmux 3.6's stock `terminal-features` for `xterm*` does not
include the `RGB` flag, so it also prints `RGB: [missing]`. To have tmux
advertise the flag, add this on the remote side (not in this client):

```
set -as terminal-features 'xterm*:RGB'
```

## Benchmarks

Full tables, method and explanation:
[documentation/BENCHMARKS.md](documentation/BENCHMARKS.md). The headline table
is at the top ([How fast](#how-fast)). Also measured: five connected tabs take
265 MB, and a keystroke's echo is parsed by the terminal 0.50 ms after the key.

Plain text is limited by the server's pseudo-terminal for both fkshh and
Windows Terminal. `IUTF8`, which fkshh sends for correct Backspace over UTF-8,
costs the server 4–12 %; Windows' `ssh.exe` doesn't send it, so the benchmark
sets it for every client.

How to run them, and how the README screenshots are retaken, is in
[TOOLING.md](TOOLING.md#benchmarks).

## Layout

```
ssh.slnx, Directory.Build.props, nuget.config, build.ps1, smoke.ps1
PLAN.md             what the app is and how it behaves
ACCEPTANCE.md       every behaviour and its test; the manual list
DESIGNGUIDE.md      the look
TOOLING.md          the workshop: machines, build, tests, diagnostics, release
src/Ssh.App/        the app: Session.cs (connection, auth, forwards, reconnect signal),
                    KnownHosts.cs, AllowList.cs, Kerberos.cs, Agent.cs, X11.cs, PortForward.cs,
                    TerminalBridge.cs, PasteFilter.cs, SavedSession.cs, SavedPasswords.cs,
                    SshConfig.cs, AppSettings.cs, SessionView (a tab), SessionsPage,
                    SettingsPage, MainWindow, Theme.xaml
tests/Ssh.Tests/    unit, live (fixture) and acceptance (real exe) tests, Benchmarks
tests/sshd/         the fixture: up.sh, down.sh, sync.ps1, four sshd configs, gss_client.sh/.py
external/sshnet/    fkshh.patch, build.ps1: SSH.NET with Kerberos, agent and X11 forwarding
documentation/      BENCHMARKS.md, images
```

<p align="center">
  <img src="documentation/images/banner.svg" width="440" alt="GlitchPipe">
</p>

<p align="center">
  <b>A fast SSH and RDP client for Windows.</b><br>
  Windows Terminal's own renderer, Windows' own Remote Desktop, one exe,
  nothing to install.<br>
  Heavily AI-assisted by Claude.
</p>

<p align="center">
  <a href="https://scm.safehex.se/bmr/shh/releases"><b>Download</b></a> ·
  <a href="#features">Features</a> ·
  <a href="#how-fast">How fast</a> ·
  <a href="#security">Security</a> ·
  <a href="PLAN.md">How it behaves</a>
</p>

## Why it's different

- **It keeps up.** Output goes straight from SSH into the Windows Terminal
  renderer, in one process: about 25× faster than PuTTY and 11× faster than
  SecureCRT, and level with Windows Terminal itself ([How fast](#how-fast)).
- **Tabs go where you want them.** Drag a tab out of the window, onto another
  monitor or into another window, and it moves live: the session never
  reconnects.
- **One exe.** No installer, no .NET to install, no settings in the registry.
  Copy it anywhere and run it. It keeps itself up to date, and runs only
  updates signed with the author's own key.
- **SSH, RDP and your local shell side by side.** An RDP session is a tab too,
  in Windows' own Remote Desktop control, fitted to the tab, full screen when
  you want it, and able to go through an SSH jump host. A local tab runs
  PowerShell or any other program beside your servers.
- **Modern only, on purpose.** ML-KEM key exchange, ed25519, AES-GCM and
  ChaCha20, SHA-2 signatures. Nothing older is ever offered.

<p align="center">
  <img src="documentation/images/hero.png" width="720" alt="Three connected tabs side by side in one window: code in vim, btop with its graphs, and a git history as a coloured graph">
</p>

## Features

<table>
<tr>
<td>

### As many windows as you like

Drag a tab's pill out of its window and let go, on any monitor: it opens as a
window of its own right there. Drop it on another window, into its strip or
one of its groups, and it joins that window. The tab moves live, with no
reconnect: its scrollback, file pane, forwards and any open question go with
it, and an RDP tab takes its remote screen along. **New Window**
(`Ctrl+Shift+N`) opens an empty one, every window comes back in its place at
the next start, and a saved session can be marked `open in its own window`.

</td>
<td width="50%"><img src="documentation/images/windows.png" alt="Two windows of the app, one overlapping the other, each with its own tabs"></td>
</tr>
<tr>
<td width="50%"><img src="documentation/images/send-to-all.png" alt="Input sent to every tab"></td>
<td>

### Tabs that work for you

Each tab reconnects on its own and keeps its scrollback; one that ended says
so and comes back with `r`, and **Reconnect All** brings every tab back at
once. Give a session or a folder a colour and its tabs carry it, so
production looks like production. A background tab shows when it has new
output or rang its bell. Tabs can sit in **groups**, several on screen at
once, side by side or stacked. **Duplicate** opens a second shell on the same
connection, without logging in again; **Send Input to All Tabs** types into
every server at once; **Send Command** types one of your saved commands.

</td>
</tr>
<tr>
<td>

### Your own shell, in a tab

The sessions drawer starts with a launch card: one click opens a local tab
with PowerShell, Command Prompt or any program you name, through Windows'
own ConPTY, as Windows Terminal does. It looks, copies, pastes and finds like
every other tab, and when the program exits, `r` starts it again.

</td>
<td width="50%"><img src="documentation/images/local.png" alt="A local PowerShell tab beside three SSH tabs"></td>
</tr>
<tr>
<td width="50%"><img src="documentation/images/highlight.png" alt="A service log with errors in red, warnings in yellow, successes in green and addresses in cyan"></td>
<td>

### See what matters

Keyword highlighting colours the words you care about as the output
streams past: four colours, each a line of plain words or `/regexes/`. The
terminal draws them itself, without changing the output, and they are one
switch away from off.

</td>
</tr>
<tr>
<td>

### Files on the same connection

**Files (SFTP)** opens two file panes over the connection the tab already has:
no second login, no second 2FA prompt. Either side can show any of this PC's
drives or the server from its drop-down (`this PC ▾` / host ` ▾`); `Alt+F1` and
`Alt+F2` switch between this PC and the server. As in Total Commander, the right
mouse button marks files (click, or drag over several) and opens the menu when
held; Insert and Space mark too, and Space on a folder also shows how much is in it.
`+` and `-` on the number pad mark and unmark by pattern (`*.log`) and `*` turns
the marks around. `Ctrl+U` swaps the panes, `Alt+I` opens the same folder in both,
`Alt+Left` and `Alt+Right` go back and forward, `Alt+C` and `Alt+P` copy a name or a
path, `Ctrl+Enter` puts the name on the command line and `Shift+F4` makes a new
file. `Ctrl+S` filters the list as you type, `Ctrl+D` or the star opens your favourite
folders, `Shift+F2` compares the two folders and marks what differs, `Alt+F7` searches a
folder and everything in it for a name or for a text in the files, here or on the server,
`F2` with several files marked renames them all in one window (Total Commander's codes such
as `[N]`, `[C]` and `[YMD]`, search and replace, regular expressions, capitals, saved settings,
the new names as you type, and `Undo`), and `Alt+Enter`
changes permissions on the server. All of these are also in the `≡` menu of each side
or in the right-click menu, with their keys. `Synchronise…` in that menu makes the two
folders alike, with everything inside them: it lists what differs, an arrow says which way
each file goes, and nothing happens until you press Start. `skip` leaves out names such as `.git/`
or `*.log`, and before a file is deleted or a newer one replaced by an older it asks once more. The line above the command line drags; a double-click puts it back. A copy on the server is done by the server itself where it can; a
copy between this PC's folders stays here and carries on without the
connection. F3, Enter or a double-click views a file and finds text in it, a log of several gigabytes
too, F4 edits a server file in your own editor and saves it back (a save that
fails stays on screen until it is done), F5 copies and F6 moves, and files drag to and from Explorer.
F5 and F6 open a dialog where the copy or move can get another name or folder,
leave files out with `only` and `skip` patterns (case-insensitive, and a
folder pattern ends in `/`), and say what happens to files already there
(`ask`, `overwrite`, `skip`, `overwrite older`); Enter confirms it. Drags,
drops and typed commands still start at once. A
copy to or from the server that a dropped connection cut off continues where it
stopped, and a file never lands half-written. An `sftp`-style command line sits underneath.

</td>
<td width="50%"><img src="documentation/images/files.png" alt="The file tab"></td>
</tr>
<tr>
<td width="50%"><img src="documentation/images/drawer.png" alt="The saved sessions"></td>
<td>

### Saved sessions, one keystroke away

`Shift+Tab` slides out your sessions over whatever you're doing. Folders,
drag to reorder, a filter that matches name, host and user. Passwords live in
Windows Credential Manager, never in a file. Import from `~/.ssh/config`,
PuTTY or SecureCRT; export sessions to share with a colleague, or your whole
profile to move to another PC, encrypted under a passphrase. **New key…**
makes an ed25519 key, and **Install Public Key…** puts it on the server you're
logged in to.

</td>
</tr>
<tr>
<td>

### Forwards you can see

Port forwards are written as OpenSSH writes them and read back as plain
sentences. While connected, **Forwards…** shows each one's state, opens it in
the browser, and adds or removes forwards on the live connection. Proxies,
chains of jump hosts, agent and X11 forwarding, Kerberos single sign-on and
delegation are all per session.

</td>
<td width="50%"><img src="documentation/images/forwards.png" alt="The Forwards card"></td>
</tr>
<tr>
<td width="50%"><img src="documentation/images/settings.png" alt="Settings, the Terminal page at keyword highlighting"></td>
<td>

### Yours to tune

Five colour schemes; a dark or light window, or as Windows is; your fonts,
the cursor's shape and blink, the bell, scrollback, the words to highlight
and every keyboard shortcut. Session logs go to plain text if you want them.
The sessions that open at startup come in their order, with the one to land
on, or last time's tabs reopen. The agent's keys are listed and changed in
one place.

</td>
</tr>
<tr>
<td>

### Up to date by itself

A new release shows as a pill in the title bar. It has already been
downloaded and its signature checked against the key built into the app; one
click restarts into it and reopens your tabs. About says whether you are up
to date, and checks again when you open it.

</td>
<td width="50%"><img src="documentation/images/update.png" alt="The update card under the title bar's pill"></td>
</tr>
</table>

**And more:** log in with keys (OpenSSH certificates too), the SSH agent,
passwords or one-time codes; text copies as you select it and a right-click
pastes; `Ctrl+Shift+F` finds in the scrollback; `Ctrl` with the wheel zooms;
saved layouts bring a set of tabs and groups back; RDP full screen that sends
Windows' own key combinations to the remote desktop when you want it to,
`Ctrl+Alt` with an arrow to leave a remote desktop without a mouse (a box in its session),
wake-on-LAN before connecting, commands run after login, the taskbar's jump
list of your favorite and recent sessions, a `Ctrl`+click on any web link,
`Shift` with the wheel to scroll five times as fast, and a paste box that shows
a multi-line paste before it runs.

## How fast

The same 96 MB of plain text and 21 MB of colour-heavy output, streamed from
the same server through each client's own window, timed on the server.

<p align="center">
  <img src="documentation/images/speed.svg" width="800" alt="Throughput in MB/s: GlitchPipe 53.7 plain and 75.0 colour; Windows Terminal with ssh.exe 52.5 and 76.1; SecureCRT 4.9 and 8.8; PuTTY 2.1 and 6.3; MobaXterm 1.9 and 5.7">
</p>

- **Level with Windows Terminal + `ssh.exe`** on plain text, where the
  server's pseudo-terminal is the limit for both, and on colour, with about
  half its CPU.
- **11–28× faster than SecureCRT, PuTTY and MobaXterm** on plain text and
  8–13× on colour.
- **0.53 ms** from a keystroke to its echo in the terminal, on the same
  machine.
- **Files at about 200 MB/s** each way for one big file, ahead of `sftp.exe`;
  10,000 small files upload three times as fast as it, six at a time.
- **Where it loses:** memory. .NET, WPF and the Windows Terminal renderer in one
  process take about 280 MB, where PuTTY needs 28.

GlitchPipe measured in December 2026, the other clients in November 2026, on
one machine; the method and every number are in
[BENCHMARKS.md](documentation/BENCHMARKS.md).

## Security

- **Host keys** are checked against `~/.ssh/known_hosts` before anything is
  sent. An unknown key asks, a changed key asks whether to replace it, and
  `@revoked` always wins.
- **Secrets** stay in Windows Credential Manager. Passphrases and keys are
  never stored, and nothing secret is written to a file, a log or a message.
- **Forwarding is opt-in.** The agent lends only the session's own key unless
  you choose otherwise; X11 lets through only connections with the session's
  cookie; a jump host's tunnel answers only GlitchPipe itself.
- **Through a jump host, RDP certificates are pinned,** as `known_hosts` does
  for SSH.
- **Paste is filtered** like Windows Terminal's, so it can't carry an escape
  sequence.
- **Updates are signed.** A release is signed with the author's own key on a
  machine of its own, and the app checks that signature before it will run a
  download.

## Get it

Download `Ssh.App-<version>.exe` from
**[the releases page](https://scm.safehex.se/bmr/shh/releases)** and run it.
It needs Windows 10 or 11 (x64). The exe isn't signed, so SmartScreen may ask
the first time. After that, the app offers each new release itself, once it has
checked its signature.

<details>
<summary><b>Check the first download yourself</b></summary>

Each release also has `Ssh.App-<version>.exe.sig`, the author's signature. With
it in the same folder as the exe, in PowerShell 7 (put the version in):

```powershell
$exe = "$PWD\Ssh.App-<version>.exe"
$key = [Security.Cryptography.ECDsa]::Create()
$key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String('MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEr8lBjL3H3r6yrklmxkyaoz/vTK8E/tlUXm9THE8xYmEjYRuuK9G9gr9nWaFUvKq9mh9LrAvXbU6VhLiljQ7y/Q=='), [ref]0)
$key.VerifyData([IO.File]::ReadAllBytes($exe), [Convert]::FromBase64String((Get-Content "$exe.sig")), 'SHA256', 'Rfc3279DerSequence')
```

`True`: the author signed exactly this file. Anything else: don't run it. The
key is the one in [src/Ssh.App/UpdateKey.cs](src/Ssh.App/UpdateKey.cs).

`Ssh.App-<version>.exe.sha256` only shows that a download arrived whole
(`Get-FileHash`).

</details>

To build it yourself, you need git and the
[.NET 11 SDK](https://dotnet.microsoft.com/download):

```powershell
git clone https://scm.safehex.se/bmr/shh.git
cd shh
.\build.ps1 -NoTest
.\Ssh.App.exe
```

<details>
<summary><b>Where things are kept</b></summary>

| What | Where |
|---|---|
| saved sessions, settings, recent targets | `%APPDATA%\ssh\sessions.json`, `settings.json`, `recent.json` |
| the saved sessions before the last change | `%APPDATA%\ssh\sessions.json.bak`; to begin anew, delete both |
| server files changed in an editor and not saved to the server yet | `%LOCALAPPDATA%\ssh\edit`, for a week after the app told you |
| every window's place, last time's tabs | `%APPDATA%\ssh\window.json`, `tabs.json` |
| saved layouts, favourite folders | `%APPDATA%\ssh\layouts.json`, `favourites.json` |
| sessions' own-window places | `%APPDATA%\ssh\session-windows.json` |
| pinned RDP certificates | `%APPDATA%\ssh\rdp_known_hosts` |
| saved passwords | Windows Credential Manager (`ssh:…`, remote desktops `ssh:rdp:…`, proxies `ssh:proxy:…`) |
| host keys, keys | `%USERPROFILE%\.ssh\known_hosts`, `%USERPROFILE%\.ssh` |
| session logs | `Documents\GlitchPipe logs` (a setting) |
| crash reports | `%LOCALAPPDATA%\ssh\crash-<time>.txt`, the exception only; `running-….txt` there stands while the app runs |

</details>

## The project

| | |
|---|---|
| [PLAN.md](PLAN.md) | what the app does, in detail |
| [DESIGNGUIDE.md](DESIGNGUIDE.md) | how it looks: the design system |
| [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) | the licences of the parts others made; also in About |
| [SCREENS.md](SCREENS.md) | the app's screens |
| [ACCEPTANCE.md](ACCEPTANCE.md) | every behaviour and the test that proves it |
| [TOOLING.md](TOOLING.md) | building, testing, CI and releases; how it works inside |
| [FUTURE.md](FUTURE.md) | ideas not planned yet |
| [BENCHMARKS.md](documentation/BENCHMARKS.md) | the speed measurements |

1,211 tests: 1,000 unit and live, 194 that drive the real exe, 17 against a
real Windows host. The test server does SSH, RDP and Kerberos.

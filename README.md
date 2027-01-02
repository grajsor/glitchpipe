<p align="center">
  <img src="documentation/images/banner.svg" width="440" alt="GlitchPipe">
</p>

<h3 align="center">SSH, files and Remote Desktop in one window.</h3>

<p align="center">
  A fast client for Windows 10 and 11, built on Windows Terminal's renderer<br>
  and Windows' own Remote Desktop. One exe, nothing to install.
</p>

<p align="center">
  <a href="https://github.com/grajsor/glitchpipe/releases/latest"><b>Download</b></a> ·
  <a href="#features">Features</a> ·
  <a href="#speed">Speed</a> ·
  <a href="#security">Security</a> ·
  <a href="#get-it">Get it</a> ·
  <a href="#documentation">Documentation</a>
</p>

<p align="center">
  <img src="documentation/images/hero.png" width="900" alt="Three connected tabs at once in one window: code in vim, btop with its graphs, and a git history as a coloured graph">
</p>

<table>
<tr>
<td width="33%" valign="top"><b>Keeps up</b><br>Level with Windows Terminal, and 11–28× faster than SecureCRT, PuTTY and MobaXterm on plain text.</td>
<td width="33%" valign="top"><b>Files built in</b><br>A two-pane file manager on the login you already have. No second password or 2FA prompt.</td>
<td width="33%" valign="top"><b>SSH, RDP and your shell</b><br>All of them tabs. A desktop behind a bastion opens through an SSH jump host.</td>
</tr>
<tr>
<td valign="top"><b>Tabs that move</b><br>Drag one to another window or monitor. It stays connected on the way.</td>
<td valign="top"><b>Careful with your keys</b><br>Modern cryptography by default, post-quantum key exchange, and agent forwarding that lends one key, not all.</td>
<td valign="top"><b>Just one exe</b><br>No installer and no .NET to install. Updates are signed, and checked before they run.</td>
</tr>
</table>

## Features

### Files, without logging in again

**Files (SFTP)** opens two panes, this PC and the server, over the connection
your tab already has. If you know Total Commander, most keys will be familiar:
`Alt+F1` and `Alt+F2` choose the drive, or the server, for the left and the right
pane.

<p align="center">
  <img src="documentation/images/files.png" width="900" alt="The file tab: a folder on this PC beside a folder on the server, with a command line underneath">
</p>

- **View** a log of several gigabytes straight from the server, and find text in it.
- **Edit** a server file in your own editor. Each save goes back, and it asks
  first if the file changed on the server meanwhile.
- **Find and change in bulk:** search by name or inside files, rename many at
  once with a preview and undo, and synchronise two folders once you have seen
  what will change.
- **Copy with care:** a file is written under a temporary name first, and a copy
  cut off by a dropped connection goes on by itself when the tab is connected
  again.
- **Edit system files:** the file tab can work as root on servers where you log in
  as an ordinary user, for example to change files in `/etc`. You turn it on per
  session, and the server must allow `sudo` without a password for it.
- **Drag** files to and from Explorer, or type `sftp` commands underneath.

### Tabs and windows

Drag a tab out and it becomes a window, on any monitor. Drop it on another
window and it joins that one, scrollback and all.

<p align="center">
  <img src="documentation/images/windows.png" width="900" alt="Two windows of the app, one overlapping the other, each with its own tabs">
</p>

- **Groups** put several sessions on screen at once, side by side or stacked.
  Save your tabs as a **layout**; opening it later replaces what is open.
- **Reconnect:** after a dropped connection the app logs in again by itself,
  with your old output still on screen. A tab whose password you typed and did
  not save waits for `r`. After a crash or a power cut, the next start offers
  your tabs back.
- **Duplicate** opens a second shell without logging in again. **Send Input to
  All Tabs** types into every SSH tab of the window; one that connects later starts left out.
- **Colour** a session or a whole folder, so production looks like production.
- **A local tab** runs PowerShell, Command Prompt or any program you name.

### Remote desktops

RDP sessions are tabs too, in Windows' own Remote Desktop control.

- Fitted to the tab at native resolution, or full screen.
- **Get back out with the keyboard:** what you type goes to the remote desktop. If
  you tick it for a session, `Ctrl+Alt` and an arrow bring you back to your other
  tabs.
- **Reach a PC behind a server:** pick the SSH server to go through, and the app
  does the rest. It asks you first if a different PC seems to answer next time.
- Clipboard, drives, printers, smart cards and sound, chosen per session. The
  status line says when your clipboard or drives are shared.
- Wake-on-LAN first, for a PC on your network that is asleep.

### A terminal that helps

Programs like `vim`, `htop` and `tmux` look and work as they do in Windows
Terminal, with full colour and the mouse.

<p align="center">
  <img src="documentation/images/highlight.png" width="900" alt="A service log with errors in red, warnings in yellow, successes in green and addresses in cyan">
</p>

- **Highlight** errors, warnings or your own words and `/regexes/`, without
  changing the output. You switch it on in Settings.
- Selecting copies and right-click pastes. A paste of several lines is shown
  before it runs; a setting skips that where no line would run by itself.
- `Ctrl+Shift+F` finds in the scrollback, `Ctrl`+click opens a web link, and the
  status line shows the server's latency.
- Six colour schemes, one of them light, for all sessions or one, a dark or light
  window, and your own keys for the app's commands.

### Your sessions, one keystroke away

`Shift+Tab` slides out your saved sessions, with folders and a filter. If you need
that key in the shell, choose another one in Settings. Bring your sessions along
from `~/.ssh/config`, PuTTY, KiTTY, SecureCRT, WinSCP or `.rdp` files (their saved passwords stay behind). Export some to share with a colleague, or
your whole profile to move to another PC, encrypted under a passphrase. Saved
passwords go along unless you untick them.

Before you import a file from somebody else, you see if a session in it would run
commands or use your keys. Importing the same file again adds nothing, and a session
you already have can take the file's settings.

### And the rest of the day

| | |
|---|---|
| **Log in with** | ed25519, ECDSA and RSA keys (PuTTY's `.ppk` too), OpenSSH certificates, the Windows OpenSSH agent (or Pageant, through `SSH_AUTH_SOCK`), Kerberos, passwords and one-time codes |
| **Get there through** | chains of jump hosts, SOCKS and HTTP proxies, wake-on-LAN |
| **Forward** | local, remote and SOCKS ports, shown in plain words and changed while connected; X11 and your agent |
| **Manage keys** | make an ed25519 key, install it on the server, add and remove the agent's keys |
| **Start quickly** | the taskbar's jump list, `user@host` on the command line, sessions that open at startup |

<details>
<summary><b>More screenshots</b></summary>

<table>
<tr>
<td width="50%"><img src="documentation/images/forwards.png" alt="The Forwards card: a local forward and a SOCKS proxy, both listening"></td>
<td width="50%"><img src="documentation/images/drawer.png" alt="The saved sessions in folders, beside a connected tab"></td>
</tr>
<tr>
<td><img src="documentation/images/send-to-all.png" alt="Input sent to three tabs at once"></td>
<td><img src="documentation/images/local.png" alt="A local PowerShell tab beside three SSH tabs"></td>
</tr>
<tr>
<td><img src="documentation/images/settings.png" alt="Settings, the Terminal page at keyword highlighting"></td>
<td><img src="documentation/images/update.png" alt="The update card under the title bar's pill"></td>
</tr>
</table>

</details>

## Speed

<p align="center">
  <img src="documentation/images/speed.svg" width="800" alt="Throughput in MB/s: GlitchPipe 53.7 plain and 75.0 colour; Windows Terminal with ssh.exe 52.5 and 76.1; SecureCRT 4.9 and 8.8; PuTTY 2.1 and 6.3; MobaXterm 1.9 and 5.7">
</p>

- **Level with Windows Terminal + `ssh.exe`**, on about two-thirds of the CPU for
  plain text.
- **11–28× faster than SecureCRT, PuTTY and MobaXterm** on plain text, and
  8–13× on colour.
- **No delay you can feel when typing:** a key's echo is back in the terminal in
  about half a millisecond, with the server on the same PC.
- **About 200 MB/s** each way for one big file: faster than `sftp.exe` down, about level with it up. 10,000
  small files upload three times as fast as with it.
- **The price is memory:** about 280 MB with one busy session, where PuTTY
  needs 28.

GlitchPipe measured in December 2026, the other clients in November 2026.
[Method and every number](documentation/BENCHMARKS.md).

## Security

- **Modern cryptography.** ML-KEM and sntrup761 post-quantum key
  exchange, ed25519, AES-GCM, ChaCha20 and SHA-2 signatures. The whole list is
  [one short file](src/Ssh.App/AllowList.cs). A session can be allowed older,
  unbroken algorithms for an old device; the status line then says so.
- **Host keys** are shared with OpenSSH's `known_hosts` and checked before you
  log in. A changed key stops the connection, and `@revoked` always wins.
- **Agent forwarding is off** until you allow it. It then lends only the
  session's own key unless you choose otherwise, and can ask before each use.
- **Passwords** go to Windows Credential Manager. They leave it only in an export
  you make, encrypted. Typed passphrases are never stored.
- **Tunnels are yours alone:** other programs on your PC can't slip through a
  connection you opened by way of a jump host.
- **Safer pasting:** hidden control characters in text you copied, from a web page
  for example, are removed.
- **Updates are signed** with the project's release key on a separate machine,
  and checked before they run.
- **No telemetry.** The one call home is the update check, which you can turn off.

Found a fault or a security hole? Write to `gryzor<at>safehex.se`.

## Get it

Download `GlitchPipe-<version>.exe` from
**[the releases page](https://github.com/grajsor/glitchpipe/releases/latest)** and run
it. It needs Windows 10 or 11 (x64); it is tested on Windows 11 only. The exe has no Windows code signature, so
SmartScreen may ask the first time. After that the app offers each new release
itself.

<details>
<summary><b>Check the first download yourself</b></summary>

Each release also has `GlitchPipe-<version>.exe.sig`. Put it beside the exe, open
PowerShell 7 in that folder and run (with the version filled in):

```powershell
$exe = "$PWD\GlitchPipe-<version>.exe"
$key = [Security.Cryptography.ECDsa]::Create()
$key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String('MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEr8lBjL3H3r6yrklmxkyaoz/vTK8E/tlUXm9THE8xYmEjYRuuK9G9gr9nWaFUvKq9mh9LrAvXbU6VhLiljQ7y/Q=='), [ref]0)
$key.VerifyData([IO.File]::ReadAllBytes($exe), [Convert]::FromBase64String((Get-Content "$exe.sig")), 'SHA256', 'Rfc3279DerSequence')
```

`True`: the release key signed exactly this file. Anything else: don't run it.
The key is the one in [src/Ssh.App/UpdateKey.cs](src/Ssh.App/UpdateKey.cs).

`GlitchPipe-<version>.exe.sha256` only shows that a download arrived whole
(`Get-FileHash`).

</details>

<details>
<summary><b>Build it from source</b></summary>

You need git, PowerShell 7 and the
[.NET 11 SDK](https://dotnet.microsoft.com/download). The first build fetches
SSH.NET from GitHub and patches it.

```powershell
git clone https://github.com/grajsor/glitchpipe.git
cd glitchpipe
.\build.ps1 -NoTest
.\GlitchPipe.exe
```

</details>

<details>
<summary><b>Where your data is kept</b></summary>

In the folder `GlitchPipe` beside the exe: carry the exe and that folder together, on a USB stick too, and the settings come along (saved passwords and host keys don't: they stay with Windows).
Tick `settings follow me to other PCs` in Settings, Startup, and the settings are in `%APPDATA%\GlitchPipe` instead, for a company that
copies that folder from PC to PC. They are there too when you had the app before it kept them beside the exe, or when it may not write
beside its exe (settings that somebody put there are then read until you have your own). That page shows the folder in use; when you change the box, the app moves the settings.

| What | Where |
|---|---|
| saved sessions, settings, recent targets | the settings folder: `sessions.json`, `settings.json`, `recent.json`, `recent-sessions.json` |
| the saved sessions before the last change | `sessions.json.bak` in it; to begin anew, delete both |
| saved layouts, favourite folders, pinned RDP certificates | `layouts.json`, `favourites.json`, `rdp_known_hosts` in it |
| settings that gave way to others when you changed the box | `GlitchPipe before <date>` beside their folder; delete it when you don't need it |
| every window's place, last time's tabs | always beside the exe (`%LOCALAPPDATA%\GlitchPipe` where the app may not write there): `window.json`, `session-windows.json`, `tabs.json` and, for each copy of the app, a `tabs-exe-….json` |
| saved passwords | Windows Credential Manager (`ssh:…`, remote desktops `ssh:rdp:…`, proxies `ssh:proxy:…`) |
| host keys, keys | `%USERPROFILE%\.ssh\known_hosts`, `%USERPROFILE%\.ssh` |
| session logs | `Documents\GlitchPipe logs` (a setting) |
| copies of server files opened in an editor or viewer, and files dropped from a mail or a zip folder | `edit` and `view` in the same folder as the windows' places, deleted when the file tab closes, dropped ones as soon as they are copied; what a program still has open or was changed here goes after about a week, and edits that never reached the server are kept longer |
| downloaded updates, crash reports | `updates` and `crash-<time>-exe-….txt` in that folder too (the exception only) |
| that `ssh://` links may open here, only while that box in Settings is ticked | the registry, `HKEY_CURRENT_USER\Software`: `Classes\GlitchPipe.ssh`, `GlitchPipe\Capabilities` and the value `GlitchPipe` in `RegisteredApplications` |
| the app itself, unpacked by the first start of each build | `%TEMP%\.net\<the exe's name>` (without `.exe`); a start deletes the ones there, and those of older versions in `%TEMP%\.net\Ssh.App`, that were not used for a day |

**To move the app,** close it and move the exe and the folder `GlitchPipe` beside it together.
After Windows was installed anew, that folder belongs to your old account and the app does not use it: close the app, rename the folder, make a new `GlitchPipe` beside the exe and copy the files into it (Windows may ask for an administrator).
On the PC's own drives the app makes that folder for you alone: other users of the PC can't open it, only its administrators. A folder you made or copied yourself, and one on a stick, has the rights of the place it is in.

**To remove the app,** untick `open ssh:// links with GlitchPipe` in Settings, Connections, and press OK, if you had ticked it (if the exe was moved since, the box is empty: tick it and press Apply first), then close the app, unpin it from the taskbar and delete the exe, the folder `GlitchPipe` beside it, `%TEMP%\.net\<the exe's name>` and, where they are there, `%APPDATA%\GlitchPipe`, `%LOCALAPPDATA%\GlitchPipe`, any `GlitchPipe before <date>` and, from before
the app kept its settings beside the exe, `%APPDATA%\ssh` (by now often only a link to `%APPDATA%\GlitchPipe`) and `%LOCALAPPDATA%\ssh`. Then delete
the session logs and, in Credential Manager, the entries that begin with `ssh:`. The app itself writes nothing to the registry but the `ssh://` links' entries, which go when that box is unticked. `%USERPROFILE%\.ssh` stays: OpenSSH uses it too.

</details>

### Know before you switch

- Servers that only offer broken or SHA-1 algorithms can't be reached: `ssh-rsa`
  or DSA keys, SHA-1 key exchange, CBC ciphers. AES-CTR and Diffie-Hellman with
  SHA-2 have to be allowed in the session.
- No FIDO2 security keys and no SSH host certificates.
- If a server file has extra access rules (ACLs) or several names (hard links),
  replacing or editing it here loses them, and its group may then have more
  access. Its owner and normal permissions stay.
- Remote Desktop has no multi-monitor mode. It can go through an RD Gateway, but that is not yet tried with a real gateway.
- No telnet, serial or scripting. Windows x64 only.

## Documentation

| | |
|---|---|
| [PLAN.md](PLAN.md) | how the app behaves, in detail: the index of the files in `PLANS/` |
| [TOOLING.md](TOOLING.md) | building, testing, releases, and how it works inside |
| [ACCEPTANCE.md](ACCEPTANCE.md) | behaviours and the tests that prove them |
| [BENCHMARKS.md](documentation/BENCHMARKS.md) | the speed measurements |
| [DESIGNGUIDE.md](DESIGNGUIDE.md), [SCREENS.md](SCREENS.md) | the design system and the app's screens |
| [FUTURE.md](FUTURE.md) | ideas not planned yet |
| [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) | licences of the parts others made; also in About |

---

<p align="center">Built with heavy AI assistance from Claude.</p>

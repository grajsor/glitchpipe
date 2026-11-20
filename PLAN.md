# PLAN.md

A Windows SSH client in .NET 11 / WPF. Revision 1: connect to one host with a
key or a password and get a working modern terminal. The look is
[DESIGNGUIDE.md](DESIGNGUIDE.md) applied as-is; the workshop rules come from
[TOOLING.md](TOOLING.md) (written for cfetch, carried over where they apply).

## Changes since this plan

**2026-11-20: the terminal is native.** xterm.js in WebView2 (sections 2, 3,
5 and phase 2 below) was replaced by **Microsoft.Terminal.Wpf**, the WPF
control from the Windows Terminal codebase, through the NuGet package
`CI.Microsoft.Terminal.Wpf` 1.25.260303002. That package is a third-party
repackage; its binaries are Microsoft-signed, which a test checks on every run.

What changes against the plan below:

- **Output** goes from `Session`'s reader thread straight into the control,
  which parses synchronously; that is the backpressure. There is no page, no
  bridge messages, no flow window.
- **Gaps the control leaves are filled in `TerminalBridge.cs` and
  `SessionView`:**
  - mouse reporting to programs;
  - bracketed paste on right-click and `Ctrl+Shift+V`;
  - the copy gestures;
  - a steady cursor under reduced motion.
- **The ANSI palette** from section 4 is set through the control's theme;
  colours are unchanged.
- **Cipher order:** AES-256-GCM goes first on CPUs with AES instructions,
  ChaCha20 elsewhere. The allow-list itself is unchanged.
- **Why:** documentation/BENCHMARKS.md. Against the WebView2 version it
  used about half the CPU and a third of the memory. Against Windows
  Terminal + ssh.exe (same terminal modes) it is level on plain text, 18 %
  faster on colour-heavy output, and uses 17 % less CPU and less memory.

The rest of this plan stays as written, for the record of how revision 1
was specified.

## 1. Scope

### Revision 1 does

- Connect to `user@host[:port]` over TCP.
- Verify the host key against `~/.ssh/known_hosts` (OpenSSH format, plain and
  hashed entries). Unknown host: native confirm with the SHA256 fingerprint,
  **No** default; accepted keys are appended. Changed key: hard failure, no
  override button.
- Authenticate with:
  - a private key file (OpenSSH format; ed25519, ecdsa, rsa via
    `rsa-sha2-256/512`), with passphrase prompt when encrypted;
  - a password, sent as `password` **or** `keyboard-interactive` (many PAM
    servers only offer the latter; it is still “a password” to the user).
- Open interactive shells: PTY `xterm-256color`, UTF-8 only, mouse,
  alternate screen, bracketed paste, resize.
- Colour: ANSI 16 (`SGR 30–37/90–97`, `40–47/100–107`), 256-colour
  (`SGR 38;5;n` / `48;5;n`) and 24-bit TrueColor (`SGR 38;2;r;g;b` /
  `48;2;r;g;b`, both `;` and `:` separators), all rendered by the terminal
  (xterm.js at first; the Windows Terminal control since 2026-11-20).
  Advertised to the remote by `TERM=xterm-256color` and an env request
  `COLORTERM=truecolor`. Ubuntu/Debian sshd accepts `COLORTERM` by default
  (`AcceptEnv`); where a server refuses it, the session still opens.
- Tabs: several sessions in one window, one per tab, each with its own
  connect row, terminal and status line. Tabs are independent; one dropping
  never touches the others.
- Show negotiated algorithms and the host fingerprint in the status line.

### Revision 1 does not

Agent / Pageant, port forwarding, SFTP, jump hosts, `~/.ssh/config`,
certificates, saved passwords, a Log page, a light theme, dragging tabs
between windows, a tab overflow menu. Saved connection profiles are revision 2
(section 10); the rest are later revisions (section 9), not scaffolding now.

### “Modern only”: the allow-list

SSH.NET 2026.0.1 ships legacy algorithms; we remove them from
`ConnectionInfo` before connecting. Anything not listed is never offered.

| Kind | Allowed, in preference order |
|---|---|
| Key exchange | `mlkem768x25519-sha256`, `sntrup761x25519-sha512`, `sntrup761x25519-sha512@openssh.com`, `curve25519-sha256`, `curve25519-sha256@libssh.org`, `ecdh-sha2-nistp256/384/521` |
| Host key | `ssh-ed25519`, `ecdsa-sha2-nistp256/384/521`, `rsa-sha2-512`, `rsa-sha2-256` |
| Cipher | `chacha20-poly1305@openssh.com`, `aes256-gcm@openssh.com`, `aes128-gcm@openssh.com` |
| MAC | `hmac-sha2-512-etm@openssh.com`, `hmac-sha2-256-etm@openssh.com` (only used if a non-AEAD cipher ever is; none is) |
| Compression | `none` |
| User key | ed25519, ecdsa, rsa (signed with `rsa-sha2-*`) |

Dropped on purpose: every `diffie-hellman-*`, `ssh-rsa` (SHA-1), DSA, CBC and
CTR ciphers, non-ETM and SHA-1 MACs, PuTTY `.ppk`/ssh.com/PEM-3DES key files.
A server with none of the allowed algorithms fails with one sentence naming
the kind that did not match (e.g. “no common cipher: server offers only
aes128-cbc”). That is the intended outcome, not a bug.

Terminal side: xterm-compatible only. No VT52, no codepages, no 8-bit C1
controls, no Telnet-era options.

## 2. Stack

| Part | Choice | Why |
|---|---|---|
| Runtime | .NET 11 (SDK 11.0.100 installed), `net11.0-windows`, `win-x64` | asked for |
| UI | WPF | DESIGNGUIDE is a WPF theme; section 10.3 maps straight onto it |
| SSH | `SSH.NET` 2026.0.1 (pinned) | supports every algorithm in the allow-list, OpenSSH keys, keyboard-interactive, `ShellStream` resize |
| Terminal | `@xterm/xterm` 6.0.0 + `addon-fit` 0.11.0, `addon-webgl` 0.19.0, `addon-unicode11` 0.9.0, vendored as files | a correct VT/xterm emulator is months of work; xterm.js is what VS Code uses |
| Terminal host | `Microsoft.Web.WebView2` 1.0.4314.35 (pinned), runtime ships with Windows 11 | hosts xterm.js; no network, files served from a virtual host mapping |
| Tests | MSTest, as in TOOLING.md | |

Versions were current on 2026-11-19; pin exactly, per TOOLING.md.

## 3. Layout

```
ssh.slnx
Directory.Build.props        # TFM in one place, TreatWarningsAsErrors, AnalysisLevel=latest, no Release PDBs
.gitattributes               # * text=auto eol=lf
src/Ssh.App/
  Ssh.App.csproj
  app.manifest               # PerMonitorV2
  App.xaml(.cs)
  Theme.xaml                 # every token and template; views use keys only
  MainWindow.xaml(.cs)       # chrome, tab pills, hosts the SessionViews
  SessionView.xaml(.cs)      # one tab: connect row, message line, terminal card, status line
  Session.cs                 # allow-list, connect, auth, shell stream, events
  KnownHosts.cs              # read/match/append ~/.ssh/known_hosts
  term/index.html            # xterm.js page + bridge, theme from Theme tokens
  term/xterm.js, xterm.css, addon-*.js
tests/Ssh.Tests/
  Ssh.Tests.csproj
  KnownHostsTests.cs
  AllowListTests.cs
  LiveTests.cs               # against the WSL sshd fixture; skipped (Inconclusive) when it is down
tests/sshd/
  up.sh                      # WSL: install, keys, test user, start the sshd instances
  down.sh                    # stops only the pids up.sh wrote
  modern.conf, kbd.conf, legacy.conf
  .gitignore                 # generated keys and pidfiles
```

No interfaces, no DI container, no MVVM framework: one window, code-behind,
one `SessionView` + `Session` per tab.

## 4. Look (DESIGNGUIDE applied)

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ [▣] ssh  v0.1   [bmr@nas] [root@pi closed] [new] [+]                 – □ ×  │ 48 px header
├──────────────────────────────────────────────────────────────────────────────┤
│ [ bmr@nas:22                ▾] [ key ▾ ][ ~/.ssh/id_ed25519        ] [Connect]│ connect row, 10 px below header
│ message line (18 px min): errors Bad, left · prompts Warn                     │
│ ┌ card ─────────────────────────────────────────────────────────────────────┐│
│ │▔▔▔ 2 px busy line while connecting/authenticating                         ││
│ │ $ _                                                                       ││ terminal fills remaining height
│ │                                                                           ││
│ └───────────────────────────────────────────────────────────────────────────┘│
│ connected · curve25519-sha256 · chacha20-poly1305 · ssh-ed25519 SHA256:… · 120×40 │ Dim status line
└──────────────────────────────────────────────────────────────────────────────┘
```

- Window 1280 × 840, min 900 × 520, custom chrome per 6.1 (42 px caption,
  6 px resize border, 46 × 48 caption buttons, close red on hover only,
  8 px maximize inset). App mark: 20 px rounded square, `Acc` `>_` glyph.
- Tabs are the guide's view-tab pills (6.2) in the header, one per session,
  after the version label: inactive transparent/`Line`/`Dim`, hover
  `RowHover`/`Fg`, active `BtnBg`/`BtnLine`/`Bright`. Active state is
  data-driven, not a toggle.
  - Label is `user@host` (just `new` before the first connect). A tab that
    is not connected carries a neutral 11 px badge after the name:
    `connecting`, `closed`, `failed`. Every state has a word; colour only
    reinforces it.
  - A trailing `+` pill (tooltip and accessible name `New tab`) opens a tab
    with an empty connect row and focuses the target field.
  - Close: middle-click, `Ctrl+Shift+W`, or the pill's context menu
    (`Close tab`, `Duplicate tab`, which opens the same target in a new tab).
    No ✕ inside the pill: it could not reach the 24 px hit target at pill
    height. Closing a connected tab asks first (native, No default).
  - Pills opt out of the caption drag region. Names shrink with `…` down to
    10 characters. Past that, pills clip. The ceiling is about 8 tabs at
    1280 px; an overflow menu comes when someone hits it.
  - Keys (taken before the terminal sees them): `Ctrl+Shift+T` new tab,
    `Ctrl+Shift+W` close, `Ctrl+Tab` / `Ctrl+Shift+Tab` next/previous.
  - Closing the window with connected tabs: one native confirm naming the
    count (`3 sessions open · close all?`), No default.
- Connect row (per tab): editable combo for the target (last 20 targets in
  `%APPDATA%\ssh\recent.json`, no secrets), combo `key` / `password`, then
  either the key path (combo of `~/.ssh/id_*` without `.pub`, editable) or a
  `PasswordBox`. Neutral `Connect` button; becomes `Disconnect` when
  connected. Labels lowercase, actions Title Case.
- Passphrase: when the key is encrypted the message line says
  `key is encrypted — enter passphrase` in `Warn` and the path field swaps to a
  `PasswordBox` in place. No modal.
- Unknown host key: native `MessageBox`, Yes/No, **No** default, text
  `first connection to nas:22 · ED25519 SHA256:… · trust and remember?`.
- Errors inline in `Bad`, one sentence, no toasts.
- Terminal card: the card itself is interface (1 px `Line` border, radius
  6). Everything inside it, including its 8 px inner padding, is terminal
  and painted the terminal background, so there is no seam. xterm.js font
  `"Cascadia Mono", Consolas, "Courier New"`, 13 px, line height 1.35 →
  check it renders crisp; fall back to 1.2 if cells look loose.
- **Terminal colours are real ANSI, not design tokens.** The DESIGNGUIDE
  palette is for the interface only and never reaches the terminal. The
  16 colours are the standard xterm defaults, set explicitly in
  `index.html` so they don't depend on xterm.js's own (Tango) defaults:

  | ANSI | normal | bright |
  |---|---|---|
  | black | `#000000` | `#7F7F7F` |
  | red | `#CD0000` | `#FF0000` |
  | green | `#00CD00` | `#00FF00` |
  | yellow | `#CDCD00` | `#FFFF00` |
  | blue | `#0000EE` | `#5C5CFF` |
  | magenta | `#CD00CD` | `#FF00FF` |
  | cyan | `#00CDCD` | `#00FFFF` |
  | white | `#E5E5E5` | `#FFFFFF` |

  Colours 16–255 are the standard xterm 6×6×6 cube (16–231) and 24-step grey
  ramp (232–255), computed by xterm.js. They aren't overridden. 24-bit colour
  passes through exactly; no palette quantisation (the webgl renderer keeps
  full RGB). Default background
  `#000000`, default foreground `#E5E5E5` (ANSI white); cursor and selection
  stay xterm.js defaults. No `Theme.xaml` tokens are added for the terminal.
  DESIGNGUIDE.md gets a short “3.8 Terminal content” note saying so.
- Scrollbar: xterm's viewport styled with the 11 px thumb-only CSS from
  section 10.2. Scrollback 10 000 lines.
- Deliberate departures, listed in the DESIGNGUIDE addendum: inside the
  terminal **every key goes to the remote** (`Esc`, `Ctrl+C`, `/`, `F5`,
  `Alt+…`); copy is `Ctrl+Shift+C`, a double-click or `Shift`+double-click on a word, or a `Shift`+drag
  selection (there is no general copy-on-select), paste `Ctrl+Shift+V` /
  right-click. `Ctrl+Shift+V` uses bracketed paste when the remote enabled it
  (xterm.js does this).

## 5. How the parts talk

```
xterm.js  ──onData(string)──▶ postMessage {t:"in",d}      ─▶ ShellStream.Write(UTF-8)
xterm.js  ──onResize────────▶ postMessage {t:"size",c,r}  ─▶ ShellStream.ChangeWindowSize
ShellStream.DataReceived ─▶ UTF-8 Decoder (stateful) ─▶ 8 ms batch ─▶ PostWebMessageAsString ─▶ term.write
```

- One stateful `Decoder` so multi-byte characters split across packets
  survive. Batching keeps `cat bigfile` from flooding the UI thread.
- Shell opened with `CreateShellStream("xterm-256color", cols, rows, px w,
  px h, 64 KiB, modes)` where modes set `IUTF8` and `ERASE` = `0x7F`. Cols and
  rows come from `fit` *before* the shell opens, so the first prompt is the
  right width.
- Keepalive 30 s (`SshClient.KeepAliveInterval`). Remote close or socket
  loss: terminal stays readable, status line `disconnected · <reason>` in
  `Dim`/`Bad`, button back to `Connect`.
- The password/passphrase string is passed to SSH.NET and the field cleared
  right after auth; nothing is persisted.
- WebView2 airspace: WPF cannot draw over the terminal, so the busy line sits
  in the card *above* the WebView2, not on top of it. If focus/IME/keyboard
  routing misbehaves with the HWND control, try `WebView2CompositionControl`
  before writing workarounds.
- WebView2 locked down: `SetVirtualHostNameToFolderMapping` for `term/`,
  `NavigationStarting` cancels anything else, dev tools and context menu off
  in Release, `AreDefaultScriptDialogsEnabled = false`. Links in the terminal
  are not clickable in rev 1.
- WebView2 user-data folder in `%LOCALAPPDATA%\ssh\webview` (not beside the
  exe, which may be read-only or Low-integrity).
- Tabs: one `WebView2` per tab, all created from one shared
  `CoreWebView2Environment` (one browser process; one renderer per tab).
  Inactive tabs are collapsed, not destroyed, so scrollback and running
  programs survive tab switches. A closed tab disposes its `Session` and its
  `WebView2`. The tab keys are caught in `AcceleratorKeyPressed` (and on the
  WPF window) before xterm.js sees them; every other key goes to the remote.

## 6. Phases

Each phase ends with its check passing. Commit per phase, files staged by
name.

### Phase 0 — scaffold and theme

1. `ssh.slnx`, `Directory.Build.props`, `.gitattributes`, both projects,
   pinned packages, `app.manifest` with PerMonitorV2.
2. `Theme.xaml`: every token from DESIGNGUIDE 3.1–3.3 (interface only; the
   terminal palette lives in `index.html`); Mono font resource; Button, Button.Small (≥ 24 px), TextBox,
   PasswordBox, ComboBox, Card, Tab, ToolTip, ScrollBar, busy line — with the
   section 14 fixes built in (checkbox border `Dim`, focus on icon buttons,
   automation names on caption buttons).
3. `MainWindow`: chrome, header, empty connect row, empty card with
   `not connected` in `Dim`.

**Check:** `dotnet build -c Release` warning-free; the window opens at
1280 × 840 and 900 × 520, at 100 % and 125 %, and looks like the guide;
`Alt+F4`, snap and the system menu work.

### Phase 1 — SSH core, no UI

1. `KnownHosts`: parse `host`, `[host]:port`, comma lists, `|1|salt|hash`
   (HMAC-SHA1), markers `@revoked` (reject) and `@cert-authority` (ignore in
   rev 1); match by key type + blob; append new entries in plain form
   `[host]:port` only when port ≠ 22.
2. `Session.ConnectAsync(target, auth, cols, rows, knownHostsPath)`: the
   path is a parameter so tests use a temp file and never touch the user's
   `~/.ssh/known_hosts`. Build `ConnectionInfo`,
   apply the allow-list, hook `HostKeyReceived` → `KnownHosts` → ask the UI
   via a callback, auth methods: `PrivateKeyAuthenticationMethod` with
   `PrivateKeyFile(path, passphrase)`, or `PasswordAuthenticationMethod` +
   `KeyboardInteractiveAuthenticationMethod` answering every echo-off prompt
   with the password. Expose `Data`, `Closed`, `Write`, `Resize`, the
   negotiated algorithm names, and `DisposeAsync`.
3. Map SSH.NET exceptions to one-line messages: auth refused, no common
   algorithm (name the kind), host key changed, encrypted key without
   passphrase / wrong passphrase, DNS, refused, timeout (10 s connect).

**Test fixture (WSL Ubuntu 26.04, OpenSSH 10.2, passwordless sudo):**

`tests/sshd/up.sh`, run as `wsl.exe -e bash tests/sshd/up.sh`, is
idempotent:

1. `sudo apt-get install -y openssh-server vim htop tmux` if missing, then
   `sudo systemctl disable --now ssh.socket ssh.service`. The tests start
   their own instances; there's no reason to keep a port-22 daemon running.
2. Create the user `sshtest` with a password generated at random and written
   to `tests/sshd/out/password` (gitignored). Create the user only if
   missing.
3. Generate host keys (ed25519, ecdsa-256, rsa-3072) and client keys
   (ed25519, ecdsa-384, rsa-3072, and ed25519 encrypted with a known
   passphrase) into `tests/sshd/out/`; authorize the client public keys for
   `sshtest`.
4. Start three foreground daemons in the background as root:
   `sudo /usr/sbin/sshd -D -e -f <conf>`, one per port. Root is needed
   because password and PAM auth can't read `/etc/shadow` otherwise. Write
   the pids to `out/*.pid`.

| Instance | Port | Config |
|---|---|---|
| `modern` | 2222 | the allow-list from section 1 (`KexAlgorithms`, `Ciphers`, `MACs`, `HostKeyAlgorithms`, `PubkeyAcceptedAlgorithms`); `PubkeyAuthentication yes`, `PasswordAuthentication yes`, `KbdInteractiveAuthentication no` |
| `kbd` | 2223 | same algorithms; `PasswordAuthentication no`, `KbdInteractiveAuthentication yes`, `UsePAM yes` |
| `legacy` | 2224 | only `diffie-hellman-group14-sha1`, `aes128-cbc`, `hmac-sha1`, `ssh-rsa` (whatever 10.2 still compiles in; `up.sh` checks with `sshd -T` and fails loudly if a config is rejected) |

`down.sh` kills only the pids in `out/*.pid`. It never runs
`pkill sshd`, per TOOLING.md. Windows reaches the daemons on
`localhost:2222–2224` through WSL's NAT localhost forwarding. If that is off,
`up.sh` prints the WSL IP and the tests read `SSH_TEST_HOST`.

**Check:**
- `KnownHostsTests`: plain, hashed, bracketed port, multiple keys per host,
  revoked, mismatch, append round-trip.
- `AllowListTests`: after configuration, `ConnectionInfo` contains exactly
  the allow-list.
- `LiveTests` (fixture up; `Inconclusive` if not, so `dotnet test` stays
  green on a machine without WSL):
  - each client key type logs in on `modern`; `echo` round-trips;
    `rsa` signs with `rsa-sha2-512`;
  - the encrypted key works with the right passphrase and gives the
    passphrase message with the wrong one;
  - password on `modern`, password via keyboard-interactive on `kbd`, and a
    wrong password fails with the auth message on both;
  - negotiated kex is `mlkem768x25519-sha256` (OpenSSH 10 prefers it);
  - in the opened shell `echo "$TERM $COLORTERM"` returns
    `xterm-256color truecolor` (fixture configs set
    `AcceptEnv LANG LC_* COLORTERM`);
  - `legacy` fails with “no common key exchange …” before any auth is
    attempted (sshd log `-e` shows no auth line);
  - an empty temp known_hosts goes to the prompt callback, and declining
    aborts; a temp known_hosts holding a different key for `[localhost]:2222`
    → host-key-changed failure.

### Phase 2 — terminal

1. Vendor xterm.js files into `term/` (from the npm tarballs, versions in
   section 2; record them in a comment at the top of `index.html`).
2. `index.html`: the xterm ANSI palette from section 4, fit on resize with a 50 ms
   debounce, webgl addon with DOM fallback on context loss, unicode11
   active, `Ctrl+Shift+C/V` handlers, message bridge.
3. Wire `Session` ↔ WebView2 as in section 5.

**Check (manual, against the WSL `modern` instance as `sshtest`; `up.sh`
installed the programs):** `vim`, `htop`, `tmux` with mouse,
`less` on a large file, `cat` of a 50 MB file stays responsive, resize while
in `vim` reflows, `printf '\e[38;2;255;100;0mTRUE\e[0m'`, emoji and CJK
width, `Ctrl+C` interrupts, `Esc` reaches `vim`, paste of multi-line text is
bracketed in `bash`, `exit` closes cleanly, and
`for i in 0 1 2 3 4 5 6 7; do printf '\e[3%sm■\e[9%sm■' $i $i; done` shows
the xterm palette from section 4 (pure `#0000EE` blue, not a themed one);
`for i in $(seq 0 255); do printf '\e[48;5;%sm  ' $i; done; printf '\e[0m\n'`
shows the full 256 cube and grey ramp; a 24-bit gradient
(`awk 'BEGIN{for(i=0;i<80;i++)printf "\033[48;2;%d;%d;%dm ",i*3,255-i*3,128;print "\033[0m"}'`)
is smooth with no banding; `echo $COLORTERM` prints `truecolor`; `vim` with
`termguicolors` and `tmux` (`tmux info | grep -i RGB`) both see TrueColor.

### Phase 3 — connect flow and tabs

1. `SessionView`: connect row, recent targets, key/password switch,
   passphrase-in-place, host key dialog, busy line, message line, status
   line.
2. Tabs in `MainWindow`: pills with state badges, `+`, context menu,
   middle-click, the tab keys, close confirmations (tab and window). The
   window opens with one `new` tab.
3. Keyboard: `Enter` in the connect row connects; focus moves into the
   terminal on connect and back to the target field on disconnect; switching
   tabs puts focus where it last was in that tab.
4. Disconnect / remote exit / network loss handling per tab: pill badge
   `closed` or `failed`, terminal stays readable, other tabs unaffected.
5. Reduced motion: no busy-line sweep when
   `SystemParameters.ClientAreaAnimation` is false; xterm cursor blink off.

**Check:** a `smoke.ps1` in the style of TOOLING.md — start the published exe,
find the window through UI Automation, assert the connect row controls, their
automation names and the `not connected` text, close it, exit code =
failures. Then the manual list in section 7.

### Phase 4 — publish

Self-contained single-file `win-x64` with `IncludeAllContentForSelfExtract`
(TOOLING.md: .NET 11 WPF dies in the bundle without it), `term/` included as
content, one `.exe` in the publish folder, `icacls` to Medium integrity, note
the exe size.

**Check:** the published exe runs from a fresh folder and connects.

## 7. Acceptance (rev 1 done when all pass)

Automated by `LiveTests` against the WSL fixture: key types, encrypted key,
password, keyboard-interactive, legacy rejection and host-key mismatch.
Repeat them once by hand in the UI, against the fixture, to see the
messages:

- [ ] ed25519 / ecdsa / rsa key → shell.
- [ ] Encrypted key: passphrase prompt in place; wrong passphrase says so.
- [ ] Password on `:2222`, keyboard-interactive password on `:2223`.
- [ ] First connection asks; second does not; edited `known_hosts` entry →
      hard failure naming the fingerprint.
- [ ] `:2224` → “no common …” message.
- [ ] One real host of yours, not the fixture.
- [ ] Phase 2 terminal list.
- [ ] Five tabs on the fixture at once (mix of key and password), `top`
      running in each; switching keeps scrollback and output; `Ctrl+Tab`
      cycles even while `vim` has focus.
- [ ] `down.sh` while tabs are connected: every tab shows `closed` with a
      reason; reconnecting one does not touch the others.
- [ ] Closing a connected tab asks; closing the window asks once with the
      count; No keeps everything.
- [ ] Memory with five tabs noted in the README (WebView2 renderer per tab).
- [ ] Window at 900 × 520 and 150 % DPI; moved between monitors with
      different scaling stays sharp.
- [ ] Keyboard-only: target, auth, connect, use the shell, disconnect.

## 8. Risks

| Risk | Plan |
|---|---|
| WebView2 eats or misroutes keys (`F10`, `Alt`, `Ctrl+Tab`) | test early in phase 2; `AcceleratorKeyPressed` to stop WPF handling; composition control as fallback |
| `ShellStream.ChangeWindowSize`, `TerminalModes.IUTF8` and a public way to send an `env` channel request (for `COLORTERM`) assumed from memory, not checked against 2026.0.1 | confirm first thing in phase 1; if one is missing, send that channel request ourselves (`window-change` / `env`, both trivial SSH messages) |
| SSH.NET's `ShellStream` buffering adds latency | read via `DataReceived` event, not `Read` polling; measure keystroke echo on a LAN host |
| Some servers only have `diffie-hellman-group16/18` or `aes*-ctr` (old RHEL/FIPS) | they fail by design; the message names what the server offered. Revisit only if a real host the user needs fails |
| xterm.js webgl on odd GPUs/RDP | DOM renderer fallback on context loss |
| .NET 11 single-file WPF quirks | TOOLING.md already solved the `DirectWriteForwarder` case |
| OpenSSH 10.2 may no longer compile in some legacy algorithms the `legacy` config names | `up.sh` validates with `sshd -T`; swap in any non-allow-listed algorithm that still exists, since the test only needs “nothing in common” |
| One WebView2 renderer per tab costs memory (~tens of MB each) | measure at five tabs; if it hurts, move to one WebView2 hosting several xterm instances, which is a bigger bridge but one renderer |
| WSL localhost forwarding off or WSL stopped | tests go `Inconclusive`, not red; `SSH_TEST_HOST` overrides the host |

## 9. Later revisions (not now)

1. `~/.ssh/config` (`Host`, `HostName`, `User`, `Port`, `IdentityFile`).
2. Windows OpenSSH agent (`\\.\pipe\openssh-ssh-agent`) for keys.
3. Log page (DESIGNGUIDE 7.13) with connection stages.
4. Local/remote port forwarding; jump host (`ProxyJump`).
5. SFTP as a second view with the data table from 7.7.
6. Tab overflow menu, tab reordering, tear-off to a new window.
7. Saved connection profiles (revision 2, specified in section 10).

## 10. Revision 2 — saved sessions

Revision 1 remembers only the last 20 targets in `recent.json`; it does not
remember whether a target used a key, or where that key is. Revision 2 adds
named **saved sessions** locally, including the key **path** — never the key
itself, its passphrase, or a password.

A saved session is connection metadata, not a live session: opening it starts
a fresh SSH connection in a tab. Scrollback, running programs and the TCP
session are not restored.

### 10.1 Scope

Revision 2 does:

- save a named session with `user@host[:port]`, `key` or `password` auth, and
  for `key` the key path;
- keep several saved sessions and show them when a tab is not connected;
- select one to fill the connect row, save/update the current details, rename,
  edit and delete with a native confirmation;
- keep the connect row usable for one-off targets, and keep `recent.json`;
- open several saved sessions in several tabs (one fresh connection each).

Revision 2 does **not**:

- store key material, passwords, passphrases, or copy a key file;
- auto-connect on startup, restore a live session, or reconnect silently;
- read `~/.ssh/config`, use an agent, or sync profiles between machines;
- replace `known_hosts`; every saved-session connection still verifies the
  host key through the existing flow.

### 10.2 Storage

File: `%APPDATA%\ssh\sessions.json`, overridable with `SSH_SESSIONS` so tests
and acceptance runs never touch the real file. `recent.json` stays separate.

```json
{
  "version": 1,
  "sessions": [
    {
      "name": "nas",
      "target": "bmr@nas:22",
      "auth": "key",
      "keyPath": "~/.ssh/id_ed25519"
    }
  ]
}
```

- `name`: trimmed, 1–60 characters, unique case-insensitively; display only,
  never used as a path.
- `target`: validated with `Session.ParseTarget`; at most 512 characters.
- `auth`: exactly `key` or `password`.
- `keyPath`: required for `key`, empty for `password`; at most 1024
  characters, stored as typed (`~` stays `~`) and expanded only at connect
  time. It may point outside the home directory because the user chose it.
- No other fields are read or written. In particular there is no password,
  passphrase, key blob, fingerprint or known-host field.
- Missing file: empty list. Malformed file or unknown `version`: show
  `saved sessions could not be read` inline, keep the existing file untouched,
  and disable saving until it is fixed. Never silently overwrite it.
- Writes are atomic (temporary file in the same directory, then replace) and
  happen only on an explicit save, update, rename or delete.
- At most 100 sessions. A duplicate name gets a numeric suffix only when it is
  auto-generated; a user-entered duplicate is refused inline.

### 10.3 UI

The connect row keeps its current shape and width. When the tab is **not
connected**, the terminal card shows the saved-session guide instead of an
empty terminal:

```
saved sessions
┌──────────────────────────────────────────────────────────────────────────┐
│ nas        bmr@nas:22                         key       Connect Edit Del │
│ pi         root@pi                            password  Connect Edit Del │
└──────────────────────────────────────────────────────────────────────────┘
Save current connection
```

- Empty state, one sentence plus the guide:
  `no saved sessions yet · enter a target above, then Save current connection`.
- Selecting a row fills the connect row with its target, auth and key path;
  double-clicking the row connects. The tab's normal `Connect` button still
  starts the connection, so a saved row is never a second, hidden connect
  mechanism.
- `Save current connection` appears only while disconnected. It checks the
  fields with the same rules as Connect, then shows one inline name field with
  `Save` and `Cancel`; the default name is `user@host`. Escape cancels.
- With a saved row selected, the action reads `Update <name>`; `Save as new`
  is a separate quiet action. Editing a row fills the connect row and opens
  the name field. Renaming is an inline text field in the row, not a dialog.
- `Delete` asks first: `delete saved session nas?`, native Yes/No, **No**
  default. Nothing is deleted until Yes.
- The list is keyboard reachable: Up/Down moves, Enter connects, Edit/Save and
  Delete are ordinary buttons with accessible names (`Edit nas`, `Delete nas`),
  and the name field has a visible `Acc` focus ring.
- A saved `password` session leaves the password box empty every time; a saved
  encrypted-key session still swaps the key field for the passphrase prompt in
  place. Neither ever writes a secret.
- Multiple sessions: a saved session can be opened in any tab; `+` opens a new
  tab, where the same list is available. The same saved session may be open in
  several tabs.
- Storage errors are inline in `Bad`, one sentence, no toasts. A missing key
  file is reported when Connect starts, not when the profile is selected.

The visual rules are section 16 of [DESIGNGUIDE.md](DESIGNGUIDE.md).

### 10.4 Security

- The profile file contains hostnames, usernames, auth choice and key paths —
  metadata, but no secret. It inherits `%APPDATA%`'s user ACL.
- A saved key path is not proof the key is safe: the existing file permissions
  and the SSH.NET key loader still apply; the app never copies the key.
- No password or passphrase is ever written, logged or put in `recent.json`.
  The field is cleared after auth exactly as in revision 1.
- Saving is explicit; changing a target or key for a one-off connection never
  silently rewrites a profile.
- A saved session cannot skip the host-key check, the allow-list or
  authentication. It is only a set of form values.

### 10.5 Tests and acceptance

Unit, `SavedSessionStoreTests`:

- round-trip several profiles, `key` and `password`, with and without `~`;
- malformed JSON, unknown version, duplicate names, name/target/path limits;
- missing file is empty; atomic write leaves no temporary file;
- the serialized JSON contains no `password`, `passphrase` or key material;
- `SSH_SESSIONS` isolates the file.

Acceptance, `Saved_sessions_round_trip_and_delete`:

- with a temporary `SSH_SESSIONS`, save two profiles, open both in two tabs,
  close and reopen the app, confirm both are listed and one still connects;
- edit a profile, try a duplicate name, delete with No then Yes;
- verify the JSON has no secret fields and the real profile file was untouched.

Manual: encrypted key prompts every time; password profile leaves the password
box empty; missing key reports inline; corrupt file reports read-only and is
not overwritten.

### 10.6 Phases

- **R2.1** `SavedSession` model and store, env override, unit tests.
- **R2.2** saved-session list in the disconnected card, save and update.
- **R2.3** edit, rename, delete, multiple tabs; acceptance test.
- **R2.4** README, ACCEPTANCE row, manual pass, publish and size note.

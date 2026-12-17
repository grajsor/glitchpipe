# Future ideas and questions

Ideas and open questions that are not planned yet. Each one becomes a plan, or
a decision in PLAN.md, when it is picked up; until then it lives here.

## Ideas

- **Test agent forwarding in real environments and make the setting more
  intuitive.** Today it is proven against the fixture (`LiveTests`
  `A_forwarded_agent_signs_for_the_server`, acceptance
  `Agent_forwarding_needs_the_global_switch` and
  `Agent_forwarding_is_scoped_unless_every_key_is_chosen`). Try it through a
  real jump host and against real servers (git over ssh, a second hop), and
  rework how the global switch, the per-session `forward agent` box and the
  scoped/all-keys choice read together in the form and in settings.

- **Auto-update from Forgejo's releases page.** The app finds a newer release
  there and updates itself. Each release is tagged `YYMMDD.N` and has its exe
  attached as `Ssh.App-<tag>.exe`. To settle when picked up: how the download
  is verified, since the exe is unsigned (signing the releases and checking
  the signature before anything is replaced is the safe way; the unpacked
  folder in `%TEMP%` is also reused without checking its DLLs). Raised by the
  user on 2026-12-03. **Decided 2026-12-14:** signed with the user's own key, kept only
  on their PC in `the keys folder (TOOLING.md, Infra)`; the app carries the public key
  and refuses a release whose signature does not verify. The releases API is
  readable without a token (`/api/v1/repos/bmr/shh/releases/latest`), so the
  app needs none to look. **Done 2026-12-14** (merge `auto-update`; PLAN.md
  Updates); the public key goes in once the user makes it.

- **A faster first start for a new build: measured, left as it is**
  (2026-12-09). Each new build unpacks about 176 MB into `%TEMP%` on its first
  start (`IncludeAllContentForSelfExtract`, needed for dotnet/wpf#11842;
  TOOLING.md). A prototype unpacked only the native DLLs and loaded WPF's
  `DirectWriteForwarder` from a resource. On the build VM, 20 launches each,
  window shown at first start / later starts (median), and the exe:
  today 2.30 s / 0.80 s, 78.6 MiB; the prototype compressed 1.07 s / 0.95 s,
  78.8 MiB (it decompresses its assemblies at every start); the prototype
  uncompressed 1.05 s / 0.80 s, 179.4 MiB. The user chose to stay: 1.2 s once
  per build is not worth a download more than twice the size, nor 0.16 s on
  every start. Worth another look when the WPF bug is fixed and the plain
  in-memory single file works.

- **Nested folders and host certificates**, if asked: the drawer has one
  level of folders, and `@cert-authority` lines in `known_hosts` are ignored
  (PLAN.md 1). Moved from PLAN.md's "Next".

- **A light theme, and Windows' high-contrast mode** (from the 8 and 15
  December code reads, kept 2026-12-17). `Theme.xaml` is one dark palette and
  nothing reads Windows' light/dark choice or `SystemParameters.HighContrast`.
  A second palette with a `theme` setting (`dark`, `light`, `windows`), and
  high contrast mapped to the system colours with the `windowColours` and
  accent overrides off; the terminal keeps its ANSI palette. Large: every
  screen needs a look, and PLAN.md says "dark only" today.

- **One fewer SFTP round trip per small downloaded file** (15 December code
  read, kept 2026-12-17). Downloads of 10,000 small files run at 662 files/s
  against `sftp.exe`'s 723 (documentation/BENCHMARKS.md); `CopyQueue` stats
  the remote file before opening and again after closing. For a plain copy
  with no resumable `.shh-part`, use the listing's size and time as the
  "before" and keep one check after; keep the first stat for resumed parts and
  moves. Measure before and after.

- **Export the whole profile, not just sessions** (15 December code read,
  kept 2026-12-17). `Export…` writes only sessions and their passwords.
  A full export would add the settings, layouts and key bindings under the
  same passphrase, say what it leaves out (`known_hosts`, private keys, local
  paths, `localProgram`, `editor`, `logFolder`, update state), and on import
  show what will be overwritten. The sessions-only export stays as it is.

- **From SecureCRT's menus** (`docs/ideas/securecrt-menus/`, gone through
  2026-12-14), in this order:
  1. **Make a key and put it on the server** (its Create Public Key and
     Public-Key Assistant): a `New key…` beside the key field makes an
     ed25519 key, and a connected session can install its public key in the
     server's `~/.ssh/authorized_keys`, as `ssh-copy-id` does. Done
     2026-12-14 (merge `new-key`; PLAN.md 2.3).
  2. **Reconnect all**: every ended tab connects again in one go from the tab
     menu, after sleep or a network change, when the automatic reconnect has
     given up or was off. Done 2026-12-14 (merge `reconnect-all`; PLAN.md 3.7).
  3. **The agent's keys**: list, add and remove the keys in the Windows
     OpenSSH agent from Settings; goes with the agent-forwarding idea above.
     Done 2026-12-14 (merge `agent-keys`; PLAN.md 3.10).
  4. **Clear the scrollback only**: dropped 2026-12-17 (the user: Reset
     Screen and Scrollback is close enough).
  5. **Keyword highlighting**: words such as `error` and `failed` coloured in
     the output, if the terminal control lets the app colour its text (check
     that first). Done 2026-12-14 (merge `keyword-highlight`; PLAN.md 6).

  Already covered there: connect, quick connect, local shell, duplicate,
  files (SFTP), log to file, find, select all, reset, send to all tabs, saved
  commands, tab groups (its tiling), the keyboard map, saved passwords,
  import and export, full screen and zoom; its update check is the
  auto-update idea above. Left out: Zmodem, Kermit, Xmodem and TFTP (the file
  tab moves files), scripts and recording, hex view, lock session, window
  transparency, always on top, paste as quotation, raw logging, print and
  snapshots (layouts).

## Questions

None open. (An RDP server too old to resize in place was dropped on
2026-12-15: the simulated path, `SSH_RDP_RESIZE=reconnect`, stays tested.)

## Done

- **`keys = fullScreen` works** — Done 2026-12-15 (merge `rdp-full-screen-keys`). In full screen, the Windows key alone or with another key, Alt+Tab, Alt+Shift+Tab, Alt+Esc, Ctrl+Esc and Alt+Space go to the remote desktop; otherwise to this PC. Ctrl+Alt+Del, Win+L and the app's own keys stay here (PLAN.md 3.13).

- **Typed passwords kept encrypted in memory** (nightly-1211, 2026-12-11). A
  tab's typed password and passphrase (and its jump host's) are kept with
  Windows' `CryptProtectMemory` (this process only) and revealed only for the
  moment they are used, so Duplicate and reconnect needn't ask again and a
  crash dump holds no plain text. "Forget them after a set time" is not built:
  it would make Duplicate and reconnect ask again — a question for the user.

- **A cut copy continues** (copy-round, 2026-12-10). A copy cut by a dropped
  connection or a server failure keeps its `.shh-part`; the next copy of the
  same file to the same place continues it when the source's size and time are
  unchanged, and starts over and replaces the part otherwise. A download's
  part carries the source's time, so it continues after a restart; an upload's
  part is remembered by its file tab, so it continues in the same run.

- **A full-screen mode for RDP tabs** (2026-12-09). The window covers the
  monitor with a 520 × 28 strip; Ctrl+Alt+Break raises the control's
  `OnRequestGoFullScreen` and, pressed again, `OnRequestLeaveFullScreen`.
  The control's own `FullScreen` stays off: it brings the control's
  connection bar, whose "connection information" ends the process in this
  host. The app's own key hook gives `keys = fullScreen` its meaning (PLAN.md
  3.13).

- **Faster file tab** (file-tab-speed, merged 2026-12-08). Small files copy
  six at a time with 64 KiB reads; a big folder builds its list once and keeps
  the selection in a set; the local pane watches its folder and the server
  pane re-reads when the tab shows again; the session form's user field says
  which forms work.

- **A checkmark on checked tab-menu items** (menu-ticks, `four-more`,
  2026-12-08). `Send Input to All Tabs` and `Leave This Tab Out` show a
  checkmark while checked; logging is one ticked `Log to File`; menu items that
  can't be used now are greyed instead of hidden.

- **Copy files over a tab's own connection** (raised as "SCP support" on
  2026-12-03). The file tab (`Files (SFTP)` in the tab menu) copies both ways
  over the connection the tab already has, without a new login; SFTP is no
  longer out of scope in PLAN.md.

- **Settings in the tab menu** (quick-wins, 2026-12-07). The ⌄ menu now has
  `Settings` just above `About`, opening the same settings page the drawer's ⚙
  does.

- **Save and connect closes the session form at once** (quick-wins,
  2026-12-07). The form closes when the save succeeds, and the connect's
  progress, questions and failure land in the tab, as the drawer's Open does.

- **Wake a sleeping host (wake-on-LAN)** (wake-on-lan, merged 2026-12-05). A
  session's wake MAC (typed, or Look up from the ARP table) and wait; when its
  port does not answer, connecting runs the wake program setting (gowake) or
  sends the magic packet itself, then waits for the port. Direct sessions only.

- **Latency in the status line, without sending probes** (rdp-card-latency,
  merged in `553b849`, 2026-12-05). SSH tabs show the lowest round trip Windows
  measured on the connection, close to `ping`, with the smoothed one in the
  tooltip. RDP tabs show none: the control sends no network status with xrdp.

- **Reconnect and Edit session in a more convenient place** (rdp-card-latency,
  merged in `553b849`, 2026-12-05). An ended RDP tab shows a card in the middle
  of its area with the real cause, Windows' reasons and both buttons; SSH tabs
  keep `r` in the terminal.

- **A typed tab is titled by its host, not `user@host`** (pill-names-port-check,
  merged in `3dbba07`, 2026-12-05). A saved session already showed its name in
  the default `name` mode; `user@` showed because the setting was `userAtName`.

- **A session that asks for its user name checks the port first**
  (pill-names-port-check, merged in `3dbba07`, 2026-12-05): a 3 s TCP connect,
  direct connections only. The password needed no check: it is asked after the
  server answers.

- **A thinner border around the app** (file-browser-look, merged in `0eceb4d`,
  2026-12-04).

- **A new connection reuses the disconnected tab** (file-browser-look, merged in
  `0eceb4d`, 2026-12-04).

- **Sessions and folders drag to their place in the drawer** (drawer-drag, merged
  in `a6decbd`, 2026-12-03).

- **A key used in one session is offered in every session's key list**
  (keys-and-jump, merged in `cc4b14d`, 2026-12-03).

- **An RDP tab asks its jump host first, an encrypted key's passphrase included**
  (keys-and-jump, merged in `cc4b14d`, 2026-12-03).

- **`check-updates.ps1` checks upstream SSH.NET** (on master in `649cf20`,
  the tab-menu round): the base version in `external/sshnet/build.ps1` against
  the newest stable on nuget.org, with an `[update]` line and the steps.

- **A slimmer header and status line (about 20% each)** (the ui-redo's
  stage 4, 2026-12-01).

- **Duplicate opens a new shell on the tab's own connection** (four-features,
  merged in `01e7eb7`, 2026-12-03).

- **Cursor shape and blink as settings** (four-features, merged in `01e7eb7`,
  2026-12-03).

- **Ctrl+click opens a link in a program that uses the mouse** (terminal-input,
  merged in `c3b0da5`).

- **The taskbar jump list** (four-features, merged in `01e7eb7`; each exe has its
  own list since `19a2394`), 2026-12-03.

- **The link under the pointer is underlined** (link-hover, merged in
  `181470e`).

- **The title bar matches Windows Terminal's tabs** (titlebar, merged in
  `c637784`).

- **A logo of its own**: two linked ends and a chevron on a navy tile;
  About keeps the glitched prompt (new-logo, 2026-12-06).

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

- **A bundled X server, so X11 works without installing one.** Today X11
  forwarding (PLAN.md 3.11) hands remote windows to an X server the user runs
  separately (VcXsrv, X410) at `localhost:0`; with none running, remote X
  programs just fail. Candidate: **VcXsrv**, the native Windows build of the
  X.org server (open source, maintained). Cygwin/X needs the Cygwin runtime,
  the free Xming is old, and X410 is commercial.
  1. **Ship it and run it as a helper process.** VcXsrv lives in the app's
     folder. The app starts it, multiwindow, on a free display number with
     the session's cookie, when a session with X11 connects, and stops it
     when no session needs it. Remote programs open as ordinary Windows
     windows. Together with it: when X11 is on and nothing answers at the
     display, say so plainly (`no X server on this PC …`) instead of the
     remote program failing. About one or two rounds.
  2. **Later, maybe: an X11 desktop in a tab.** VcXsrv runs as one
     fixed-size desktop window that the app puts inside a tab, as the RDP tab
     hosts its control. About three or four rounds, with real risk:
     - moving another process's window into the tab brings focus and
       keyboard quirks, the RDP input-window problem across two processes;
     - resizing the tab means resizing the X screen, which VcXsrv supports
       only in part;
     - remote programs need a window manager inside that desktop.
  - **To settle when picked up:**
    - **VcXsrv's licence first:** it is believed to be GPL as a whole, so it
      stays a separate process, never linked into the app. Ship its licence
      text and a pointer to its source;
    - the download grows by about 30–40 MB; `check-updates.ps1` watches
      for new VcXsrv releases;
    - per-session display numbers, and the X server's own access control
      (today the local server must accept clients without a cookie, 3.11);
    - option 1 first; option 2 only if X sessions as tabs turn out to be
      wanted.

  Raised by the user on 2026-11-30.

- **Auto-update from Forgejo's releases page.** The app finds a newer release
  there and updates itself. Each release is tagged `YYMMDD.N` and has its exe
  attached as `Ssh.App-<tag>.exe`. To settle when picked up: how the download
  is verified, since the exe is unsigned (signing the releases and checking
  the signature before anything is replaced is the safe way; the unpacked
  folder in `%TEMP%` is also reused without checking its DLLs). Raised by the
  user on 2026-12-03.

- **Copy several small files at once, with larger reads.** The copy queue
  sends one file at a time in 32 KiB reads (`CopyQueue.cs`). Large files keep
  the line busy, but a folder of thousands of small files waits on round trips,
  most of all through a jump host. Run 4–8 small files at once and read in
  bigger blocks. From the 2026-12-06 review.

- **Continue an interrupted copy.** A failed copy deletes its `.shh-part`
  file, so a 20 GB copy that drops at 95 % starts again from zero. Keep the
  part file and continue from its length when the source's size and time are
  unchanged; it fits the reconnect. From the 2026-12-06 review.

- **A big folder shows faster in the file panes.** `FilePane` adds rows to its
  `ObservableCollection` one at a time (a change notice each), and restoring
  the selection searches the selected names once per row. A 50,000-entry
  folder with many rows selected is slow after every Ctrl+R and copy. Build
  the list once, and keep the selected names in a hash set. From the
  2026-12-06 review.

- **The file panes notice changes on their own.** A file written by the shell
  in the next tab, or by another program, shows only after Ctrl+R. Watch the
  local folder (`FileSystemWatcher`) and re-read the server pane when the tab
  is shown again. From the 2026-12-06 review.

- **A faster first start for a new build.** Each new build unpacks about
  176 MB into `%TEMP%` on its first start (`IncludeAllContentForSelfExtract`,
  needed for dotnet/wpf#11842; TOOLING.md). If first-start time matters, ship
  the few affected DLLs beside the exe until that bug is fixed. From the
  2026-12-06 review.

- **Typed passwords kept encrypted in memory.** A tab keeps the password and
  passphrase it was given (and its jump host's) as plain strings for its whole
  life, so Duplicate needn't ask again; a crash dump would hold them. Keep them
  with `CryptProtectMemory` and forget them after a set time. From the
  2026-12-06 review.

- **The session form says which user forms work.** `user`, `DOMAIN\user` and
  `user@domain` (RDP; PLAN.md 3.13) are accepted, but the user field has no
  tooltip saying so. From the 2026-12-06 review.

- **Nested folders and host certificates**, if asked: the drawer has one
  level of folders, and `@cert-authority` lines in `known_hosts` are ignored
  (PLAN.md 1). Moved from PLAN.md's "Next".

- **A full-screen mode for RDP tabs**, if asked. Left out of the first RDP
  design on purpose, so it needs its own round through PLAN.md first: how to
  enter and leave it while the remote desktop has the keyboard, the tab bar,
  which monitor, and the control's own full screen and connection bar. It
  would also give `keys = fullScreen` its meaning (PLAN.md 3.13). Moved from
  PLAN.md's "Next".

## Questions

- **An RDP server that can't resize in place** has only been simulated
  (`SSH_RDP_RESIZE=reconnect`): no older Windows host was available on
  2026-11-26. The reconnect-to-resize path is untested against a real one.
  Moved from PLAN.md's "Next".

## Done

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

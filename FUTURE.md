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

- **Order the sessions yourself in the drawer, with auto-sort on/off.** Today
  the drawer always sorts sessions and folders by name, ignoring case
  (`SessionTree.cs:59, 69, 148`); dragging only moves a session between
  folders (`Drawer_drags_sessions_between_folders`). Idea: an `auto-sort`
  switch, on by default (today's behaviour); off, the drawer keeps the order
  you give it: drag a session or a folder up or down to place it, and the
  order is saved in `sessions.json`. Also look at organising more generally
  (moving several sessions at once, folder order, where new and imported
  sessions land). Raised by the user on 2026-11-30.
  - **2026-12-02, the user thinking further:** a switch may be one thing too
    many. Auto-sort plus drag-to-place gets tricky: once you've arranged
    things by hand, where does a new folder or session go? Sorted, it lands
    somewhere you didn't choose. The user's alternative:
    - **no auto-sort at all;**
    - **new sessions and folders go to the bottom** of their folder;
    - **you drag anything to where you want it,** and the place is saved;
    - **a folder's right-click menu sorts its contents** on demand (A–Z,
      Z–A, perhaps more).
  - **To settle when picked up (suggestions wanted):**
    - whether "sort" acts on one folder or on everything under it as well;
    - whether imports (PuTTY, SecureCRT, ssh config, a file) land at the
      bottom in their source order or sorted;
    - what a sort sorts by besides the name (host, last used, protocol);
    - whether folders stay above sessions, or mix;
    - how today's sorted lists move over: keep them in their current sorted
      order as the starting hand-made order;
    - keyboard moves for the locked-desktop tests and for accessibility
      (Alt+Up/Down), since dragging can't be tested there.

- **Duplicate an SSH tab the way OpenSSH multiplexing does: a new shell on the
  same connection, not a new connection.** Today `Duplicate Tab` (PLAN.md
  4.2) opens a brand new connection with the same target, auth, key and
  terminal. That means a new login: a password or 2FA asked again, a jump
  host crossed again, and a new connection's setup time.
  - **Idea:** like OpenSSH's `ControlMaster`, open a second session channel
    with its own pty on the tab's connected `SshClient`. `Session.cs:1716`
    already makes the one shell with `CreateShellStream`, and SSH.NET can
    open more on the same client.
  - **To settle when picked up:**
    - the two tabs share one connection, so ending the connection (or the
      first tab) ends both. Who owns it, and does closing the first tab
      keep the connection while the second lives?
    - a server's `MaxSessions` (OpenSSH default 10) caps it; past that, fall
      back to a new connection, with a word in the status line;
    - the forwards, agent and X11 belong to the connection, not the tab:
      the second tab shares them, and its Forwards card shows the same set;
    - what the tab pill or status line says, so a shared connection is
      visible;
    - RDP tabs keep today's Duplicate.

  Raised by the user on 2026-11-30.

- **Cursor blink and shape as settings.** Today the cursor is always a block:
  blinking, or steady when Windows animation effects are off (reduced
  motion), set in the terminal theme and sent again as DECSCUSR
  (`SessionView.xaml.cs:2936, 2949`) because the control blinks whatever the
  theme says. A program on the server may still change it (`ESC [ n q`).
  Idea: a cursor shape (block, underline, bar) and blink on/off in settings,
  perhaps per session too, with reduced motion still forcing steady.
  - **To settle when picked up:** whether a server program's DECSCUSR wins
    over the setting, and whether a reset (the tab's reset sequence at
    `SessionView.xaml.cs:3947`) goes back to the setting; blink rate (follow
    Windows' caret blink time?); how the cursor looks when the terminal has
    no focus (hollow block?).

  Raised by the user on 2026-11-30.

- **Open links in full-screen programs that use the mouse (weechat, mc,
  htop).** Today `Ctrl`+click opens an `http(s)` link only while no program
  tracks the mouse. That is by design (PLAN.md 6, "Links": "A program
  tracking the mouse keeps its clicks, `Ctrl` included"), and
  `Ctrl_click_opens_a_link_and_nothing_else` asserts it. WeeChat turns on
  mouse tracking, so its links can't be opened at all. `Shift` bypasses
  tracking for selection, but `Shift`+`Ctrl`+click is excluded from the link
  check (`SessionView.xaml.cs`, `FilterTerminalMessage`: tracking is checked
  first, then the link with `!shift`).
  - **Idea:** `Ctrl`+`Shift`+click opens a link even while a program tracks
    the mouse, as `Shift` already means "the terminal's, not the
    program's". This is close to Windows Terminal, where `Shift` overrides
    mouse mode.
  - **To settle when picked up:**
    - whether plain `Ctrl`+click should win over tracking instead, as some
      terminals do, at the cost of programs that use `Ctrl`+click;
    - whether weechat's own URL handling (e.g. buffers that wrap or cut a
      long URL across lines) still gives the terminal a whole URL to detect;
    - the test: a tracking program keeps a plain `Ctrl`+click, and
      `Ctrl`+`Shift`+click opens the link.

  Raised by the user on 2026-11-30.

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

- **A taskbar jump list: the five latest connections, plus Session Manager and
  Quick Connect.** Right-clicking the app's taskbar icon (or its pinned icon,
  with the app not running) shows:
  - **Recent:** the five most recently connected sessions; one click connects
    it in a new tab;
  - **Tasks:** `Saved Sessions` (opens the drawer) and `Quick Connect` (opens
    the connection dialog, empty).
  - **How:** WPF has it built in (`System.Windows.Shell.JumpList`, with
    `JumpTask` items in a custom `Recent` category and in the tasks). Each item
    starts `Ssh.App.exe` with arguments, so the app needs:
    - **a single-instance handoff:** today a second start opens a second
      window. A started copy that finds a running one (a named mutex) hands it
      the arguments over a named pipe and exits, and the running window opens
      the tab and comes to the front. With no copy running it simply starts.
    - **arguments for a saved session and for the two tasks:** the command
      line takes positional connection targets today (PLAN.md 3.6), not a saved
      session by name. Something like `--session "<folder/name>"`,
      `--sessions` and `--new`.
    - **the list itself:** the five latest *connected* sessions, kept in order
      (the app already keeps `recent.json` for the form's target list, which is
      targets, not sessions). It is updated on each connect, and the jump list is
      rebuilt then (`JumpList.Apply`).
  - **To settle when picked up:**
    - saved sessions only, or also quick-connect targets that were never saved
      (they would have no name to show);
    - a renamed or deleted session drops out of the list;
    - a password session from the jump list asks in its tab, as an Open from
      the drawer does;
    - Windows hides `Recent` items the user removes from the list (the
      `JumpItemsRemovedByUser` event): don't add them back;
    - the AppUserModelID and the icon the jump list shows for a single-file exe
      (check that pinning keeps the list);
    - the tests: a unit test for the argument parsing and the recent order;
      the handoff as an acceptance test (start a second copy with
      `--session`, and the first window gains the tab). The jump list's own
      menu is the shell's, so it gets a manual check.

  Raised by the user on 2026-12-01.

- **Underline a link when the pointer moves over it, as Windows Terminal does.**
  Today a link is only found when you Ctrl+click it (PLAN.md 6, "Links": an
  OSC 8 link or a plain-text `http(s)://` URL, through
  `TerminalNative.HyperlinkAt`, our fork's `FkshhGetHyperlinkAt` export). Nothing
  shows that the text under the pointer is a link until you click.
  - **The idea:** while the pointer is over a link, underline the whole link (all
    its cells, across a line wrap) and show the hand pointer. The underline goes
    when the pointer leaves, a key is typed or the screen scrolls. Windows
    Terminal does this in its control core (the hovered hyperlink range the
    renderer underlines).
  - **How:**
    - on a mouse move over the terminal, the app asks for the link at that cell
      (the existing export);
    - the underline itself is drawn by the native renderer, so the fork needs a
      new export to set and clear the hovered range (Windows Terminal's
      renderer already supports one). That is a native terminal rebuild, a
      development-machine round of its own (TOOLING.md, the native build);
    - a mouse-tracking program (weechat with its mouse on) gets its mouse
      moves as today. Whether it gets the underline should follow the queued
      Ctrl+click decision (links open even in mouse-tracking programs).
  - **Decided (the user, 2026-12-01):** underline **always on hover**, as
    Windows Terminal does, not only with `Ctrl` held; a tooltip with the URL
    **only for OSC 8 links** (a plain URL already shows itself).
  - **Picked up 2026-12-01:** the native half (the export) is built on the
    development machine first, then the app half is a WSL round.
  - **To settle when picked up:**
    - cost: a link lookup per mouse move (throttle it to cell changes);
    - tests: a posted mouse move over a printed URL, then the renderer's
      hovered range (through the new export) covers the URL's cells; a move
      away clears it.

  Raised by the user on 2026-12-01.

- **Redo the title bar again: match the user's PowerShell tabs (Windows
  Terminal) in height and font.** Reference screenshot from the user:
  <https://i.safehex.se/raw/SWDQ.png>. Windows Terminal's tab strip is on the
  left, the shh header on the right.
  - **Today:** the ui-redo lowered the header to 32 with the pills at
    padding 3 (`The_bars_are_slim` checks the air). Next to Windows Terminal
    the strips are about the same height, but the shh pills are small chips
    floating in the bar: about 25 px of 31 in the screenshot. Their text is
    smaller than Windows Terminal's tab titles.
  - **The idea:** the tab pills take the strip's height and the same font
    (family, size, weight) as Windows Terminal's tabs, so that a PowerShell
    window and shh side by side look like one family. Windows Terminal's tabs
    have rounded top corners and sit on the content edge; the selected one
    takes the content's colour.
  - **To settle when picked up:**
    - measure Windows Terminal at 100% scaling on this machine: the strip's
      height, the tab height, the font and its size (the screenshot may be
      scaled);
    - whether the pills become tabs in shape (joined to the content), or only
      grow to the height and font;
    - the `ssh` mark, the version, `▾` and `+` follow the same height;
    - update `The_bars_are_slim`'s numbers, DESIGNGUIDE.md, and a pixel or
      geometry test; the user looks before the merge.

  Raised by the user on 2026-12-01.

- **A key file chosen for one session is offered in every session's key
  list.** Today the `key` drop-down holds `default` and the `id_*` files in
  `~/.ssh` (`SessionView.LoadKeys`); a file picked with `Browse…` elsewhere
  (say `D:\keys	estcluster_ed25519`) is added only to that one tab's list
  (`ChooseKey`), so the next session for the same test cluster has to browse
  for it again. Idea: every key path any saved session uses, plus every file
  picked with `Browse…`, shows in every session's drop-down, after the
  `~/.ssh` keys. The user, 2026-12-02: "you often reuse the same keys across
  a test-cluster so that makes sense that if you've already used a key, it
  should be in the dropdown for the other hosts."
  - **To settle when picked up:**
    - where the list comes from: only the keys saved sessions use (read from
      `sessions.json`, nothing new stored), or also every file ever browsed
      to (kept in `settings.json` or a small recent-keys file);
    - whether a key no session uses any more drops out of the list, and
      whether a missing file is shown greyed, hidden or removed;
    - the order (the `~/.ssh` keys first, then the others by name or by
      last use) and a cap on how many;
    - the same list for a jump host's and an imported session's key.

- **An RDP tab through a jump host with an encrypted key.** Since
  login-prompts stage 6 an SSH tab asks a jump host's passphrase in its
  terminal, and an RDP tab asks a jump host's password in its RDP dialog,
  but an RDP tab whose jump host uses an encrypted key still stops with
  `a jump host cannot ask for the passphrase`. Idea: the RDP dialog's login
  page asks for the passphrase too (`Enter passphrase for <comment>`).
  Also from stage 6: when an RDP target and its jump host both have no saved
  password, the target's dialog comes before the jump host's (an SSH tab
  asks the jump host first); reordering means asking the jump before the RDP
  connect starts. Found in the stage 6 review, 2026-12-03.

## Questions

## Done

- **`check-updates.ps1` checks upstream SSH.NET** (on master in `649cf20`,
  the tab-menu round): the base version in `external/sshnet/build.ps1` against
  the newest stable on nuget.org, with an `[update]` line and the steps.

- **A slimmer header and status line (about 20% each)** moved into the
  ui-redo's stage 4 (`docs/superpowers/specs/2026-11-30-ui-redo-design.md`,
  section 9), 2026-11-30.

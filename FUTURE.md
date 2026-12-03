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

- **Drag a session or a folder to its place in the drawer.** The drawer keeps
  your own order, with Alt+Up/Down to move a row and a menu to sort (four-features,
  merged in `01e7eb7`), but dragging only moves a session between folders. Planned
  as the round after real-input, tested with the real mouse. Raised by the user on
  2026-11-30.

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

- **SCP support for the current connection.** Copy files to and from the
  server over the connection a tab already has, without a new login. PLAN.md
  lists SFTP as out of scope, so picking this up changes that line too.
  Raised by the user on 2026-12-03.

- **Auto-update from Forgejo's releases page.** The app finds a newer release
  there and updates itself. Each release is tagged `YYMMDD.N` and has its exe
  attached as `Ssh.App-<tag>.exe`. To settle when picked up: how the download
  is verified, since the exe is unsigned. Raised by the user on 2026-12-03.

## Questions

## Done

- **`check-updates.ps1` checks upstream SSH.NET** (on master in `649cf20`,
  the tab-menu round): the base version in `external/sshnet/build.ps1` against
  the newest stable on nuget.org, with an `[update]` line and the steps.

- **A slimmer header and status line (about 20% each)** moved into the
  ui-redo's stage 4 (`docs/superpowers/specs/2026-11-30-ui-redo-design.md`,
  section 9), 2026-11-30.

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

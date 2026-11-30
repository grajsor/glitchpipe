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

- **A slimmer header and status line: each about 20% lower.** Both bars
  have dead space around their content.
  - **The header:** a 48 DIP row (`MainWindow.xaml` line 41, caption height
    42) plus the content area's 6 DIP top margin (line 329). The pills (12,5
    padding) sit near the top, and the band below them is unused. The
    user's marked screenshot: https://i.safehex.se/raw/uRbD.png (yellow
    lines under the pills show where to reclaim it). Target: about 38 DIP.
  - **The status line:** a row with `MinHeight` 24 and a 4 DIP top margin
    (`SessionView.xaml`, "status line"), plus the content area's 8 DIP
    bottom margin. That is a lot of empty space around one line of
    `Status` text, as in https://i.safehex.se/raw/77x5.png. Target: about
    20% less.
  - **To settle when picked up:**
    - the status row also holds the prompt bar (secret field and buttons),
      the find bar, `Reconnect`/`Edit Session…` and the busy line's
      `Cancel`, all `Button.Small` (`MinHeight` 24, padding 8,2); they must
      still fit, or get a smaller size class;
    - the header must keep enough caption to drag the window, and the
      pills, `▾`, `+` and the window buttons must stay vertically centred;
    - the geometry test (`LayoutTests`) and DESIGNGUIDE get the new heights;
    - this fits the ui-redo's stage 5 (DESIGNGUIDE from the approved
      screens), if that has not shipped yet.

  Raised by the user on 2026-11-30.

## Questions

## Done

- **`check-updates.ps1` checks upstream SSH.NET** (on master in `649cf20`,
  the tab-menu round): the base version in `external/sshnet/build.ps1` against
  the newest stable on nuget.org, with an `[update]` line and the steps.

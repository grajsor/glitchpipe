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

- **SCP support for the current connection.** Copy files to and from the
  server over the connection a tab already has, without a new login. PLAN.md
  lists SFTP as out of scope, so picking this up changes that line too.
  Raised by the user on 2026-12-03.

- **Auto-update from Forgejo's releases page.** The app finds a newer release
  there and updates itself. Each release is tagged `YYMMDD.N` and has its exe
  attached as `Ssh.App-<tag>.exe`. To settle when picked up: how the download
  is verified, since the exe is unsigned. Raised by the user on 2026-12-03.

- **Latency in the status line, without sending probes.** A small `17 ms` for
  the tab in front, updated every few seconds and hidden when there is no
  number.
  - **SSH:** Windows measures the round trip from the connection's own traffic,
    and `Socket.IOControl` with `SIO_TCP_INFO` (`0xD8000027`, version 0) reads it
    without admin rights: `RttUs` at byte 20, `MinRttUs` at 24. Tried on
    2026-12-04 against the test server: 17.1 ms, and a ping gave 17 ms. It needs
    the socket from SSH.NET's `Session`, so a small addition to our patch.
  - **RDP:** the control has an event for it, `OnNetworkStatusChanged`
    (`IMsTscAxEvents`, id 32: quality level, bandwidth, rtt), which `RdpEvents.cs`
    does not handle yet. Not tried: whether it fires in our app, and whether
    xrdp supports it.
  - **Limits for SSH:** it is the network's latency, not how fast the server
    answers a key; through a jump host or proxy it covers only the first hop; on
    an idle tab it is as old as the last traffic.

  Raised by the user on 2026-12-04.

- **Reconnect and Edit session in a more convenient place.** When a tab is
  disconnected or its connection is refused, Reconnect and Edit session sit at
  the bottom right, in the status line's gutter, far from where the eye is.
  Place them where the user is already looking, for example beside the message
  in the terminal area or under the tab's pill. To settle when picked up: the
  place, and how it reads beside the keyboard path (`r` in the terminal).
  Raised by the user on 2026-12-05.

- **Redesign the logo.** The app's icon (`src/Ssh.App/app.ico`) looks like a
  copy of PowerShell's. Give it a look of its own: the icon, the taskbar and
  jump list, and anywhere else it shows. Raised by the user on 2026-12-05.

- **Wake a sleeping host from its tab (wake-on-LAN).** The user's RDP host at
  home sleeps; today they leave the app, run a wake package in PowerShell, then
  come back and press Reconnect. A saved session gets an optional MAC address
  (and, if needed, the broadcast address or port for the magic packet). A tab
  whose host does not answer offers **Wake** beside Reconnect: it sends the
  wake-on-LAN magic packet, waits for the port to answer (the port check from
  `3dbba07`), then reconnects. To settle when picked up: where the MAC comes
  from (typed, or read from the ARP cache while the host is awake), whether
  to wake on every connect or only on demand, and how it works through a
  jump host (the packet must be sent on the host's own network). Raised by the
  user on 2026-12-05.

## Questions

## Done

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

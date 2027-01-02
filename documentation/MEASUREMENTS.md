# Measurements

What was measured of RDP connections, the full-screen key and RD Gateway
failures, against what and when. The rules these measurements support are in
[PLAN.md](../PLAN.md) 3.13.

## RDP reconnect and log-off, against the fixture (xrdp 0.10.1, 2026-11-25)

- **Measured against the fixture (xrdp 0.10.1, 2026-11-25):** the control
  reports `can-auto-reconnect false` and never fires `LoginComplete`; a
  dropped connection ends at once with reason 2308, with no retry sequence. A
  remote log-off gives disconnect reason 2 and extended reason 0, so it ends
  `closed`.

## RDP reconnect, resize and logon reasons, against Windows 11 Enterprise (a VM, 2026-11-26)

- **Measured against Windows 11 Enterprise (a VM, 2026-11-26):** `connected`
  comes about a second before `login-complete`; in-place resizes work; a
  dropped connection fires `auto-reconnecting` and, while the network is back,
  `auto-reconnected` after about 10 s; with the network gone it retries to the
  3-attempt limit (about 70 s), with no
  `disconnected` between attempts, and ends with reason 516; a jumped
  connection whose SSH tunnel is cut ends at once as `jump host {name}:
  {reason}` (see Connection and events), so the long retry is measured on the
  direct drop. A log-off gives reason 2 / extended 12, `tsdiscon` reason 2 /
  extended 11, another connection that takes over 3 / 5, and an account that may
  not log on remotely 3 / 9, before any `connected` (2026-12-26).
  With `SSH_RDP_RESIZE=reconnect` a resize reconnects at the new
  size in about 10 s; the control runs it as an auto-reconnect (what the tab
  shows then: Connection and events).
  `CanAutoReconnect` can still be false at `login-complete` and turn true a few
  seconds later.

## RDP full screen from Ctrl+Alt+Break, against the fixture (2026-12-09, xrdp 0.10.1)

- **Measured against the fixture (2026-12-09, xrdp 0.10.1):** with Ctrl+Alt
  held, a posted Ctrl+Alt+Break (VK_CANCEL, scan 0x46, extended) to
  `IHWindowClass`: **A** the defaults entered the control's own full screen
  (`enter-full-screen`, new `BBarWindowClass` and `UIMainClass`); **B**
  `ContainerHandledFullScreen=1`, `DisplayConnectionBar=false` raised
  `request-go-full-screen` (the key is reachable), with
  a `BBarWindowClass` still made; **C** in B, `FullScreen=true` for two
  seconds then false raised `request-leave-full-screen` and a `fit` line but
  **not** `enter-full-screen`/`leave-full-screen`, made no new window class,
  changed no size and threw nothing.

## RDP full screen from Ctrl+Alt+Break, against Windows 11 (2026-12-09)

- **Measured against Windows 11 (2026-12-09):** the trace shows
  `request-go-full-screen` on the first Ctrl+Alt+Break and
  `request-leave-full-screen` on the second, with the window covering the
  monitor and the remote desktop resized in place to the monitor's size
  (rounded to 4) and back; `ContainerHandledFullScreen` carries the request.

## RD Gateway connection failures, against listeners on 127.0.0.1 (mstscax 10.0.26100.8875, 2026-12-27)

- **Measured** against listeners on 127.0.0.1 (mstscax 10.0.26100.8875, 2026-12-27): a closed port ends with reason 50331656
  after 2.6 s, an unknown name after 0.5 s, a gateway that never answers after 32 s; an untrusted certificate with
  50331653 after 0.6 s, with nothing sent; a refused login (401 after the NTLM login, or 403) opens the login window, and its
  Cancel is 50331677, for which Windows has no words (the refusals and the silence were seen in a trial program that took the
  listener's own certificate for a good one). In none of them was the computer dialled. Not yet
  tried with a real gateway: a login that succeeds, a second factor, reconnects and resizes through it.

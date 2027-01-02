# When the app fails

An unhandled UI or AppDomain exception writes
`crash-<UTC stamp>-exe-<hash of the exe's path>.txt` in the folder of this PC (4.7; `%LOCALAPPDATA%\GlitchPipe` when it fails before that is known, and the next start fetches it): app version, OS, UTC time, exception
type, message and stack (inner exceptions included), **nothing else** — no
session options, environment, command line or window text. One in the app's own
code for an event of the remote desktop control counts too: the control would
swallow it.
The unsent file edits are listed for the next start (7.1). The app
then exits with code 3, with no dialog because the UI may be broken. An
unobserved task writes `fault-<UTC stamp>.txt` in the same
folder and does not end the app; the next start's notice reads crash reports
only. While there are any, About has a row for them, `reports`: `2 fault reports ·
Open Folder` (`1 fault report`), which shows the newest in Explorer.

**An action's own fault ends the action, not the app.** When something the user started (a click, a key, a menu item) or a reconnect fails
in a way nobody foresaw, the other tabs and their connections go on, `fault-<UTC stamp>.txt` is written at once, and a card
says so under the tab: `db-2: opening the files did not work, because of a fault in the app · a report was written` with `Open Folder`.
A page or dialog with a message line says it there; a tab whose connect failed ends with it. Work nobody asked for (a look at the network, a folder's re-read) only writes the report, once for each kind
of error. At most 20 such reports are written in one run. The app still ends, as above, for a fault in the window's own code, and where going on
could lose something: the start, reopening tabs or a layout, closing, and an update. Out of memory always ends it.
Some of what a file tab does (switching a pane's side, say) and a remote desktop's login ends without a word, as before; the report then comes late or not at all.

Nothing a server sends ends the app. A message that cannot be read ends that
connection as any loss does (3.7), with the reason `the server sent a message
that cannot be read`; on the file transfer's channel only what was asked there
fails, and the connection stays. An answer there of more than 1 MiB counts as one
that cannot be read.

The next start shows once, in the header bar,
`the last session ended with an error · report in <path>` with action
`Open Folder`. **Each copy of the exe tells only of its own reports**, since only it has the tabs that were open (3.6), and of one
from an older version, which names no exe. The report name is remembered in `window.json`, for this copy in
`CrashesNoticed` and as the last of all in `CrashNoticed`, and only a later report is told of again. With `reopenTabs` off and tabs recorded in `tabs.json` (read
before the window records its own), the notice says
`the last session ended with an error · 6 tabs were open · report in <path>`
(`1 tab was open` for one) and offers `Reopen 6 Tabs` (`Reopen 1 Tab`, the default),
`Only Startup Tabs` when the start has sessions of its own to open, `Open Folder`, and `Cancel`.
Reopen opens those tabs as the setting would,
to the right of what the start opens itself, each once, and only tabs that can
open (a saved session that still exists, or a typed target) are counted.
`Only Startup Tabs` goes on as a start without the notice would. `Cancel` and Escape open nothing, no startup session either, as one of them
may be what ends the app; a session named on the command line still opens. After both the tabs from before stay offered (3.6).
Every notice whose button does more than close it, such as `Open Folder`, has `OK` beside it, which only closes it. `SSH_TEST_CRASH=ui|task|thread|action` is a test
seam that fails on purpose three seconds after the window appears. Crash and fault
reports older than 30 days, and marks as old whose program is gone, are moved to the Recycle Bin at start, after the
crash notice has read them; the report it tells of stays until the next start.

**An end without a report.** A crash inside the terminal or the remote desktop control, Task Manager or a power cut ends the app
before it can write anything. So `running-<instance>.txt` stands in the folder of this PC (4.7) while the app runs (its process, when it started, how
many runs in a row ended like this) and goes when it ends properly, a Windows logoff included. A start that finds one whose process is gone
says `the last session ended without closing · 6 tabs were open` with the same choices but `Open Folder`, or, with `reopenTabs` on, reopens them by itself and
says nothing. When that run ends without closing as well, the next start asks even with `reopenTabs` on (`the last 2 sessions ended without
closing · …`), so that a tab that ends the app does not do it at every start. An unanswered notice comes again. With no tab to reopen, or local ones only, nothing is said.

`Open Folder` leaves that notice up, so the tabs can still be reopened, and it counts as told only when it was answered, or, without tabs to reopen, shown.

A Windows logoff or restart closes every window as a confirmed close does: no
close question, every window's unsent edits are listed for the next start,
tabs are recorded, `window.json` is saved, and every tab is disposed, so a
running log gets its stop line. The session end is not cancelled. Windows first asks every program, and any of them can stop it: the app only says yes
then, and closes when Windows says that the session ends. It asks to be asked after ordinary programs
(`SetProcessShutdownParameters`), so that an editor's last save of a server file is still seen.

The `SSH_*` test variables (TOOLING.md, "Test isolation and switches")
are same-user test seams: the app trusts them like its own files, and
same-user code can already read or replace those files. There is no code gate.

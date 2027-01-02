# 10. Risks

| Risk | Answer |
|---|---|
| An older `sessions.json` is lost by the upgrade | nothing is written on load; the first save keeps a version 4 file as `sessions.v4.json`; an older one is not read and never written over |
| Two windows overwrite each other's edits | a named mutex serializes writes and the loser is refused if the file changed since it was loaded |
| The native terminal draws over a page (airspace) | whatever shows over a terminal is a window of its own (a popup or the modal dialog); the file viewer hides the command line under it |
| Several default keys trip the server's `MaxAuthTries` | at most three; the message names them |
| The config import disagrees with OpenSSH, or runs code | tests cross-check `ssh.exe -G`; the parser never starts a process |
| The patched SSH.NET drifts from upstream | built from a fixed commit; an upgrade rebases the patch and reruns the Kerberos tests |
| Microsoft has rewritten the terminal's WPF host, which our patch changes most (on its `main` branch, not in 1.26) | the app stays on the last line without it until a port is as good as today; at the first preview that has it, both ways are tried: our changes on the new host, and the old host kept as our own file. What we add until then goes into the core or a function of its own (TOOLING.md, "What the terminal patch changes in the WPF host") |
| A reconnect loop retries into a changed host key or a wrong password | refusals are never retried |
| A forward opens a port to the network by accident | 127.0.0.1 unless an address is typed; any other bind is shown in the status line and the form, and turns the status `Warn` |
| A proxy password leaks through the URL or the file | the URL takes no password; it is typed or in Credential Manager |
| A jump host's tunnel gets trusted in place of the target | the target's host key is checked under the target's own name |
| A web page opens a link nobody meant, or smuggles more than an address into one | links are off by default and hold only user, host and port; a card that typing cannot answer asks before anything is looked up; what follows `--link` is never a switch (3.17) |
| Another program on this PC uses a jump host's tunnel | the tunnel answers only this app's own process |
| An RDP tab keeps the app alive after close | the tunnel and control are disposed before the tab is removed, on tab and window close; only a disposal from inside an RDP event is deferred |
| A per-user registry entry substitutes a different RDP control | its InprocServer32 must be the system mstscax.dll; otherwise the tab refuses before the password |
| A forwarded agent signs for whoever is root on the server | off by default, per session only, and shown in `Warn` in the status line while on |
| Anyone on the server reaches the local X server through the forwarding | only connections with the session's one-time cookie get through; off by default and shown in `Warn` |
| A delegated Kerberos ticket is used by whoever is root on the server | off by default, per session, and shown in `Warn` |
| Kerberos through SSPI cannot be automated here | MIT GSS-API in WSL proves the protocol; SSPI against a domain host is on the manual list |
| The app hung once on close with an RDP and an SSH tab connected (Windows `AppHangB1`, no dump) | not reproduced in 40 rounds (20 with each tab active); no code fix was claimed; if it recurs, dump the hung process (`dotnet-dump collect -p <pid>`) before ending it |
| Closing the RDP control after a reconnect gave up froze the app | the control's display window is moved out of ours before the control is closed; `A_long_drop_ends_the_tab_failed` waits for the close |
| The display window left behind by a closed RDP tab crashed the app when the PC was locked | that window is closed after the control; the same test checks that it is gone |

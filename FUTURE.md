# Future ideas and questions

Ideas and open questions that are not planned yet. Each one becomes a plan, or
a decision in PLAN.md, when it is picked up; once it is built it leaves this
file. Git has the history.

## Ideas

- **A faster first start for a new build: measured, left as it is**
  (2026-12-09). Each new build unpacked about 176 MB (now 162) into `%TEMP%`
  on its first start (`IncludeAllContentForSelfExtract`, needed for dotnet/wpf#11842;
  TOOLING.md). A prototype unpacked only the native DLLs and loaded WPF's
  `DirectWriteForwarder` from a resource. On the build VM, 20 launches each,
  window shown at first start / later starts (median), and the exe:
  today 2.30 s / 0.80 s, 78.6 MiB; the prototype compressed 1.07 s / 0.95 s,
  78.8 MiB (it decompresses its assemblies at every start); the prototype
  uncompressed 1.05 s / 0.80 s, 179.4 MiB. The user chose to stay: 1.2 s once
  per build is not worth a download more than twice the size, nor 0.16 s on
  every start. Worth another look when the WPF bug is fixed and the plain
  in-memory single file works.

- **Stepping into a zip file in the file tab**, as into a folder (2026-12-27).
  To settle first: only a zip on this PC, or one on the server too, which has to
  be fetched or read in parts; copying out only, or also into it; what F3 does
  on a file inside; what Enter on a zip does then, and how it is still opened in
  its own program.
- **Splitting up `ConnectClientAsync`** (2026-12-27): one method of about 500
  lines in `Session.Login.cs`, with the login, the host keys and the proxy in it,
  can be cut into its steps. Only moves, no change in what the app does.
  `SessionView` is larger than `Session.cs` was and is still to be split.

- **The old folders' take-over goes** (2026-12-27), once no copy of 261227.1 or
  older is left to update: `OldFolders.cs`, but for its part that fetches crash
  reports and unsent edits from `%LOCALAPPDATA%\GlitchPipe` (a crash before the
  folders are known) and the clearing of that folder's `edit` and `view`; the
  old names in `AppRoots` and `AppFolders` (`AsBefore`: from then on a file's
  lock has the name of its own path, which a version from before that does not
  hold); step 3 in PLAN.md 4.7.

## Questions

None now.

## Dropped

- **A Mark of the Web on files copied from a server** (the user, 2026-12-18): a
  hassle for files the user fetched on purpose.
- **FIDO2 security keys, and an X server in the app** (the user, 2026-12).
- **A rewrite in Rust** (the user, 2026-12).
- **Forgetting typed passwords after a set time** (the user, 2026-12-20): a tab
  keeps them encrypted in memory, so Duplicate and reconnect needn't ask again.
- **Shorter timeouts in every test** (2026-12-20): only the long RDP drop sat one
  out, and was shortened (75 s to 30 s). Typing sooner into a fresh RDP session
  missed its first try and was slower. The rest of the time is app starts and
  real work.
- **Agent forwarding in real environments** and **nested folders and host
  certificates** (the user, 2026-12-17).
- **Clear the scrollback only** (the user, 2026-12-17: Reset Screen and
  Scrollback is close enough).
- **An RDP server too old to resize in place** (2026-12-15): the simulated path,
  `SSH_RDP_RESIZE=reconnect`, stays tested.
- **From SecureCRT's menus:** Zmodem, Kermit, Xmodem and TFTP (the file tab
  moves files), scripts and recording, hex view, lock session, window
  transparency, always on top, paste as quotation, raw logging, print and
  snapshots (layouts).

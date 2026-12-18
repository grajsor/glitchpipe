# Future ideas and questions

Ideas and open questions that are not planned yet. Each one becomes a plan, or
a decision in PLAN.md, when it is picked up; once it is built it leaves this
file. Git has the history.

## Ideas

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

## Questions

- **Should the app forget typed passwords after a set time?** A tab keeps them
  encrypted in memory so that Duplicate and reconnect needn't ask again;
  forgetting them would make both ask. Not built (2026-12-11).
- **Settings used only by tests, to make them shorter?** Fewer RDP reconnect
  attempts for `A_long_drop_ends_the_tab_failed` (74 s on the build laptop,
  2026-12-18) and a shorter SSH connect timeout. The catch: those tests would no
  longer prove what ships.

## Dropped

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

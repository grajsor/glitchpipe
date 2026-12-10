# Benchmarks

Most of these were measured in November 2026, when the app was still called
`fkshh`; the tables keep that name. GlitchPipe is the same program. The app's
own figures were re-measured on 8 December 2026 (the last two sections before
the caveats); the other clients were not.

How this client compares with **Windows Terminal + Windows' own OpenSSH
(`ssh.exe`)**, and (section [PuTTY and SecureCRT](#putty-and-securecrt-2026-11-20))
with **PuTTY** and **SecureCRT**, on the same server: how fast output reaches the screen, what it
costs in CPU and memory, and where that cost goes.

## Setup

| | |
|---|---|
| Date | 2026-11-20 |
| Machine | AMD Ryzen 7 9800X3D (AES instructions), Windows 11 Enterprise 26300, 125 % DPI |
| Server | the WSL sshd fixture on the same PC (`tests/sshd`, port 2222) |
| fkshh | `Ssh.App.exe` with the `VtModes` plain-text skip, native terminal (Microsoft.Terminal.Wpf 1.25), SSH.NET 2026.0.1 |
| Reference | Windows Terminal 1.25.3131.0 + `OpenSSH_for_Windows_9.5p2` |
| Grid | 152 × 44 for both terminals |
| Terminal modes | the same for every client: `IUTF8` on (see [Terminal modes](#terminal-modes-iutf8)) |

Every test runs each transfer three times and keeps the median. The whole
suite ran three times, in three sessions; each figure below is the median of
those three session medians. Single sessions moved by up to ±5 %.

## Output allocation (2026-11-27)

Machine: the same WSL machine and fixture as above, 125 % DPI. The measured
path is `TerminalBridge.Output`, 16 MiB in 64 KiB chunks, with
`GC.GetTotalAllocatedBytes(precise: true)` around the loop (unit test
`Output_allocates_about_one_string_per_chunk`).

| | Allocated per received MB |
|---|---|
| Before the change (byte[] copy + `char[]` + string) | **4.00×** |
| After the change (borrowed span, pooled `char[]`, one string) | **2.02×** |

The test's budget is 2.5×; the noise between runs was under 0.02×. The
`Terminal_this_app` benchmark also counts allocated bytes, but `GC` there sees
the **test** process while the app is a separate `Ssh.App.exe`; its
`0.2 MB for 96 MB` figure is therefore not an app allocation measurement and
is not used as evidence for this change. A future in-app counter would be
needed for that.

## Our terminal build (2026-11-28)

The app now uses the committed build of Microsoft's terminal at
`v1.25.3131.0` with `fkshh.patch` (`external/terminal/bin`), not the NuGet
package. Machine and fixture: the same WSL machine as above, 125 % DPI.

**History memory** (one fresh test-host process per row, one terminal, 120
columns, private bytes after `GC.Collect`):

| History lines | Empty terminal | After filling the history |
|---|---|---|
| 1,000 | +8.9 MB | +69.1 MB |
| 10,000 | +7.8 MB | +74.2 MB |
| 32,000 | +9.2 MB | +106.8 MB |

The readings are chunked (1,000 lines per write) and each row is a fresh
test-host process after a full GC. The control clamps its buffer at 32,767
rows, visible rows included, so 32,000 is the largest useful setting; a stored
larger value loads as 32,000. The fkshh patch's 1,000,000-line native cap is
not offered.

**Keystroke and throughput against the previous Microsoft package numbers:**

| | Previous package (BENCHMARKS 2026-11-20) | Our build (2026-11-28) |
|---|---|---|
| Keystroke echo, median | 0.50 ms | **0.60 ms** (second run 0.62) |
| Keystroke echo, p90 | 0.62 ms | **0.73 ms** |
| Plain 96 MB | 1.76 s · 54.4 MB/s, CPU 1.72 s | **1.98 s · 48.5 MB/s, CPU 2.14 s** |
| Colour 21 MB | 0.23 s · 90.9 MB/s, CPU 0.47 s | **0.25 s · 85.4 MB/s, CPU 0.44 s** |
| Peak memory | 246 MB | **260 MB plain / 264 MB colour** |

The build is **not** faster than the previous package in this measurement:
keystroke echo is about 0.10–0.12 ms slower and plain throughput about 10 %
lower. The runs were quiet but the difference is larger than the 5 % session
noise noted above, so it is recorded as a loss, not rounded into a win. The
colour CPU is unchanged within noise. The cause is in the native build, not
in the app's output path; no change was made to `external/terminal/`.

## The control linked with Microsoft's PGO profile (2026-11-29)

The 2026-11-28 loss above had one cause: Microsoft links
`Microsoft.Terminal.Control.dll` with profile-guided optimisation (it is a
`PgoTarget` in upstream's `TerminalControl.vcxproj`), and our build did not.
The profile is public: `Microsoft.Internal.Windows.Terminal.PGODatabase` on
the same shine-oss feed the restore uses, one per release branch.
`external/terminal/build.ps1` now pins `1.25.0-2609260059-release-1-25` by
SHA-256 and links the control with its `tools/x64/Microsoft.Terminal.Control.pgd`
(99.3 % of the control's functions optimised with profile data; our patch's
exports are among the few without).

**Native output, in process** (`TerminalNativeTests.Native_output_throughput`,
`SSH_BENCH=1`): the control alone, no ssh, no fixture; 48 MB of plain lines and
16 MB of 256-colour SGR text fed in 64 KiB chunks from a worker thread, as the
reader thread feeds it. The same test DLL with only `Microsoft.Terminal.Control.dll`
swapped, runs alternated, development machine:

| | Without PGO (the 2026-11-28 build) | With PGO | Change |
|---|---|---|---|
| Plain, 5 runs | 155.0–166.7 MB/s, median 159.3; CPU 0.73–0.83 s | 187.4–202.1 MB/s, median 192.6; CPU 0.67–0.73 s | **+21 %** throughput, **−15 %** CPU (median 0.81 → 0.69 s) |
| Colour, 5 runs | 33.8–36.6 MB/s, median 34.0; CPU 1.05–1.14 s | 42.4–45.0 MB/s, median 43.6; CPU 0.97–1.08 s | **+28 %** throughput, **−10 %** CPU (median 1.08 → 0.97 s) |

This measures the native parse and buffer only, so it is larger than what an
end-to-end transfer gains (ssh, decryption and the app's decode take their share).
The end-to-end tables above are re-measured with this build on the WSL box
(`Terminal_this_app`, `Terminal_keystroke_echo_latency`).

## PuTTY and SecureCRT (2026-11-20)

All four clients, measured in one sitting with the same harness (server-timed
`time cat`, median of three runs, CPU and peak memory of the processes each run
started):

| Client | Plain, 96 MB | Colour, 21 MB | CPU, plain | CPU, colour | Peak memory |
|---|---:|---:|---:|---:|---:|
| **fkshh** | **1.76 s** · 54.4 MB/s | **0.23 s** · 90.9 MB/s | **1.72 s** | **0.47 s** | 246 MB |
| Windows Terminal 1.25 + ssh.exe 9.5 | 1.83 s · 52.5 MB/s | 0.28 s · 76.1 MB/s | 2.27 s | 0.55 s | 327 MB (with its other windows) |
| SecureCRT 9.7.1 | 19.51 s · 4.9 MB/s | 2.38 s · 8.8 MB/s | 19.34 s | 2.50 s | 115 MB |
| PuTTY 0.85 | 46.61 s · 2.1 MB/s | 3.33 s · 6.3 MB/s | 41.67 s | 3.14 s | 28 MB |

Runs (plain): app 1.80 / 1.73 / 1.76 s; Windows Terminal 1.83 / 1.75 / 1.83 s;
SecureCRT 19.55 / 19.51 / 19.47 s; PuTTY 46.68 / 45.81 / 46.61 s.

How each was driven (`Benchmarks.cs`, `Terminal_*`):
- **PuTTY:** the official portable `putty.exe` 0.85 (Authenticode: Simon
  Tatham), `SSH_BENCH_PUTTY`. A temporary saved session `ssh-bench` (169×33,
  ChaCha20 first, 10 000 lines of scrollback) under
  `HKCU\Software\SimonTatham`, removed afterwards; password from a file
  (`-pwfile`), host key pinned (`-hostkey`), `run.sh` as the remote command
  (`-m`).
- **SecureCRT:** started with a configuration folder of its own (`/F`), so the
  user's sessions and host keys are never touched; that folder's default
  session is set to 169×33, ChaCha20 first, 10 000 lines. `/SSH2
  /ACCEPTHOSTKEYS /L /PASSWORD`, and a VBScript (`/SCRIPT`) that waits for the
  prompt and sends the `run.sh` command. Only SecureCRT processes the run
  started are measured and closed.
- **Windows Terminal + ssh.exe** and **fkshh** as below. fkshh's window
  gave it 154×48 cells (more to draw than 169×33) and it negotiated
  AES-256-GCM.

### MobaXterm (2026-11-21)

Two ways to run it, very different:

| MobaXterm 26.6 | Plain | Colour, 21 MB | CPU (plain) | Peak memory |
|---|---:|---:|---:|---:|
| **SSH session** (its own SSH engine) | 96 MB in 49.28 s · 1.9 MB/s (runs 49.28 / 48.87 / 49.54) | 3.71 s · 5.7 MB/s | 0.88 s | 115 MB |
| Local terminal + bundled OpenSSH | 5 MB in 55.72 s · 0.09 MB/s (runs 55.72 / 56.29 / 54.42) | not measured | — | 138 MB |

- **SSH session** (`Terminal_mobaxterm_session`): a saved session named
  `bench` (127.0.0.1:2222, sshtest, the test key, X11 off) that the user
  created; MobaXterm's config is theirs, so the test never edits it. It starts
  `MobaXterm.exe -bookmark bench`, sizes the window through UI Automation to
  2050×900 px (169×33 cells at 125 %, checked with `stty size`), waits for the
  login shell on the server, types the `run.sh` command with posted
  `WM_CHAR` messages, and ends the process afterwards, which never rewrites
  the config (its hash is checked before and after).
- **Local terminal** (`Terminal_mobaxterm`): `MobaXterm.exe -newtab` running a
  script with its bundled OpenSSH (`-c chacha20-poly1305`, X11 off, a private
  key copy removed afterwards), 2050×860 px. 96 MB would take about 18
  minutes a run, so a 5 MB slice (`SSH_BENCH_MOBA_FILES=plain5`).
- **CPU:** MobaXterm does everything in one process and uses little CPU: it
  hands output to the screen slowly rather than working flat out (0.83 s over
  49 s). That is less CPU than fkshh's 1.72 s, for 29× less throughput.
- PuTTY (2.1 MB/s) and SecureCRT (4.8 MB/s) re-measured the same day within
  5 % of the table above.

PuTTY and SecureCRT draw every update of a fast stream; Windows Terminal and
fkshh use the same renderer, which coalesces frames. That is the 10–26×.
PuTTY's 28 MB is the smallest footprint by far.

## Summary

| | Windows Terminal + ssh.exe | **fkshh** | |
|---|---:|---:|---|
| Throughput, plain text (96 MB) | 52.9 MB/s | **52.4 MB/s** | level |
| Throughput, colour-heavy (21 MB) | 74.7 MB/s | **91.3 MB/s** | 22 % faster |
| Client CPU, plain text | 2.00 s | **1.81 s** | 10 % less |
| Client CPU, colour-heavy | 0.48 s | **0.48 s** | the same |
| Peak memory, one session | 310 MB¹ | **244 MB** | |
| Memory, five connected tabs running `top` | — | **265 MB** | |
| Processes per window | 3 | **1** | |
| Keystroke echo: key → echo parsed by the terminal | not measurable² | **0.50 ms** median, 0.62 ms p90 | |
| Keystroke echo: key → UI Automation text event | not measurable² | 2.3 ms median, 2.7 ms p90 | |

¹ Upper bound: the Windows Terminal process also hosted another open window,
and its memory grew from session to session (300 → 314 MB plain).
² Measuring it would need real OS keystrokes, which the tests never send.

**In short:** with the same terminal settings on the server, fkshh
- is level with Windows Terminal + ssh.exe on plain text;
- is clearly faster on colour-heavy output;
- uses less CPU and less memory, in one process instead of three;
- turns a keystroke into a parsed echo in half a millisecond on localhost.

## Check after the connection options (2026-11-22)

The same harness, one sitting, after Kerberos, the settings page, reconnect,
the advanced options, forwarding, proxies, jump hosts, certificates and the
agent were added (none of them is on in the benchmark's connection; the
output path is unchanged). Medians of three runs:

| | Windows Terminal + ssh.exe | **fkshh** |
|---|---:|---:|
| Plain, 96 MB | 48.4 MB/s, CPU 2.20 s, peak 219 MB | **49.2 MB/s**, CPU **1.81 s**, peak 289 MB |
| Colour, 21 MB | 73.7 MB/s, CPU **0.55 s**, peak 235 MB | **92.1 MB/s**, CPU 0.63 s, peak 256 MB |
| Keystroke echo, key → parsed by the terminal | not measurable | **0.52 ms** median, 0.68 ms p90 |
| SSH.NET alone, plain (no terminal) | – | 49.5 MB/s, CPU 0.86 s |

Windows Terminal's memory is its process, including its other open window.
Throughput and the plain-text CPU lead hold; on colour fkshh used 0.08 s
more CPU than Windows Terminal this time, where it was level before, and its
memory is the 2026-11-21 figure (the connect screen).

## Throughput

Rows marked *transport only* throw the output away instead of drawing it, so
they show the ceiling of each SSH implementation on this server.

| Client | cipher | plain 96 MB | colour 21 MB | client CPU, plain |
|---|---|---:|---:|---:|
| `ssh.exe` → NUL (transport only) | ChaCha20 | 50.8 MB/s | 79.2 MB/s | 1.64 s |
| SSH.NET → discard (transport only) | ChaCha20 | 51.3 MB/s | — | 1.06 s |
| SSH.NET → discard (transport only) | AES-256-GCM | 51.1 MB/s | — | 0.69 s |
| fkshh's `Session` → discard (transport only) | AES-256-GCM | 51.1 MB/s | 86.8 MB/s | 0.77 s |
| **Windows Terminal + `ssh.exe`** | ChaCha20 (OpenSSH's default) | **52.9 MB/s** | **74.7 MB/s** | 2.00 s |
| **fkshh** | AES-256-GCM (its default with AES instructions) | **52.4 MB/s** | **91.3 MB/s** | 1.81 s |

How to read it:

- **Plain text runs at the server's limit for everyone.** Every row, with or
  without a terminal drawing the output, lands at 51–53 MB/s. That ceiling
  is the server's pseudo-terminal in WSL. Neither client's drawing slows it
  down.
- **Colour-heavy output is faster in fkshh than in Windows Terminal,** and
  faster than `ssh.exe` writing into NUL. Windows Terminal passes the output
  through ConPTY (OpenConsole), which parses it once and re-encodes it, then
  parses it again itself. fkshh hands it to the terminal control once.
- **The cipher doesn't change speed on this CPU, only CPU time.** SSH.NET
  reaches about 51 MB/s with either cipher, but AES-GCM needs about a third
  less CPU (0.69 against 1.06 s). On a CPU without AES instructions ChaCha20
  goes first (`AllowList.Cipher`).

## Terminal modes (IUTF8)

fkshh asks the server's pseudo-terminal for `IUTF8`. With it, the line
editing the terminal itself provides (in `cat > file`, shell `read`, some
password prompts) erases a whole UTF-8 character on Backspace instead of one
byte of it. OpenSSH from a Linux desktop sends `IUTF8` too, because local
terminals there have it on. Windows' `ssh.exe` does not (`stty -a` shows
`-iutf8`).

`IUTF8` makes the Linux pseudo-terminal slower at output. Measured with
`ssh.exe -tt` → NUL and `cat` of 96 MB, switching only `stty iutf8`:

| Server | without `IUTF8` | with `IUTF8` | cost |
|---|---:|---:|---:|
| WSL fixture (this PC) | 60.4 MB/s | 53.3 MB/s | ~12 % |
| Raspberry Pi 5, Linux 6.12, over the LAN | 70.0 MB/s | 67.4 MB/s | ~4 % |

That cost is on the server and does not depend on the client: bare SSH.NET
runs at the same speed as `ssh.exe` once both use the same modes. Earlier
runs of this benchmark left each client's modes as they were. That made
Windows Terminal + ssh.exe look about 9 % faster on plain text, a gap that
came entirely from `IUTF8`. `run.sh` now sets `stty iutf8` for every client.
Correct Backspace is worth the server's cost, so fkshh keeps `IUTF8`.

## Where the CPU and memory go

Client CPU time and peak memory for the 96 MB plain-text transfer, by job.

| Job | Windows Terminal + ssh.exe | fkshh (one process) |
|---|---|---|
| SSH: decrypt, protocol, channel | `ssh.exe` 1.08 s, 14 MB | `Session` (SSH.NET, AES-GCM) ~0.8 s |
| Pseudo-console between SSH and terminal | OpenConsole (ConPTY) 0.38 s, 13 MB | — (output goes straight to the control) |
| Mode tracking for mouse and paste | — (the terminal owns its modes) | `VtModes` < 0.01 s³ |
| UTF-8 decode, VT parse, screen buffer, drawing | WindowsTerminal 0.63 s | Microsoft.Terminal.Wpf: the rest, ~1 s |
| **Total CPU** | **2.00 s** | **1.81 s** |
| **Peak memory** | **310 MB** (WindowsTerminal ~285 MB¹) | **244 MB** |

³ Measured separately: `VtModes.Feed` on 96 MB of the same kind of text in
16 KiB chunks, outside fkshh.

How to read it:

- **Both terminals do the same drawing work.** Microsoft.Terminal.Wpf is the
  control from the Windows Terminal codebase, with the same native VT parser
  and renderer.
- **fkshh saves CPU in two places:**
  - SSH.NET with AES-GCM costs less than OpenSSH with ChaCha20;
  - there is no ConPTY doing a second parse.
- **`VtModes` costs next to nothing on plain text.** fkshh follows the
  program's terminal modes itself, because the control does not expose them.
  Only an escape sequence can change a mode, so `VtModes` jumps over plain
  text with a vectorised `IndexOf('\u001b')`:

  | input, 96 MB | stepping through every character | skipping plain text |
  |---|---:|---:|
  | plain text | 0.18–0.21 s | 0.003–0.008 s |
  | colour-heavy | 0.27–0.38 s | about the same (almost every character is in an escape sequence) |

  End to end, that saving is smaller than the spread between sessions (the
  app's plain-text CPU was 1.73–2.05 s), so the table above can't show it on
  its own.

## Keystroke echo

A character is posted to fkshh's terminal window, as a key would arrive,
and travels through the control, SSH and bash back to the terminal. Two
clocks time each of 60 keys:

| Clock | median | p90 | best |
|---|---:|---:|---:|
| Inside fkshh: key handed to the session → echo parsed into the control's screen buffer (`SSH_ECHO_TRACE`) | **0.50 ms** | 0.62 ms | 0.41 ms |
| In the test: key posted → the terminal's UI Automation text-changed event | 2.3 ms | 2.7 ms | 1.7 ms |

- **The difference is UI Automation.** About 1.8 ms is the event's trip to
  another process, not fkshh.
- **Drawing comes after both clocks.** The control's renderer is native and
  exposes no hook for when a frame is presented. The echo appears on the
  renderer's next frame, as it does in Windows Terminal.
- **This is localhost.** Over a real network the round trip to the server
  dominates: add the ping time.
- **Windows Terminal + ssh.exe can't be timed the same way.** Its keys would
  have to be real OS keystrokes.

## Is Windows Terminal really in the loop?

Yes. For each Windows Terminal row, the benchmark starts
`wt.exe -w new --size 152,44 new-tab --title ssh-bench ssh.exe … bash /tmp/bench/run.sh …`.
That opens a real Windows Terminal window, whose ssh.exe runs the same script
on the same server, and the window closes when the run ends. The per-process
CPU for WindowsTerminal and OpenConsole above is that window's work.

A capture of the window taken mid-run showed it streaming the base64 file.

## What could still improve

1. **A faster server.** WSL's pseudo-terminal on the same PC is the ceiling
   for everyone here. The Pi 5 over the LAN is already faster (67–70 MB/s
   for `ssh.exe` → NUL) and would show client differences this machine
   cannot.
2. **`VtModes` on colour-heavy output (done 2026-11-27).** It used to step
   through every character of a non-private CSI sequence (colours), which can
   never change a mode; a non-private CSI now jumps to its final byte without
   touching the parameter buffer, and a private sequence longer than
   `MaxParameterLength` is dropped whole. A scratch probe feeding the same
   105.5 M colour-sequence characters (`ESC[38;2;…mX`) through
   `VtModes.Feed` fell from **400 ms to 306 ms**; the remaining cost is the
   terminal control's own parse. The bound is what keeps a hostile digit run
   from growing the app's memory.

## How the numbers were measured

`tests/Ssh.Tests/Benchmarks.cs`. It only runs when asked, because it opens
windows and takes about 2½ minutes:

```powershell
wsl.exe -e bash tests/sshd/up.sh
.\build.ps1 -NoTest                     # publishes .\Ssh.App.exe
$env:SSH_BENCH = '1'; $env:SSH_ACCEPTANCE_EXE = "$PWD\Ssh.App.exe"
dotnet test tests/Ssh.Tests -c Release --filter TestCategory=Benchmark --logger "console;verbosity=detailed"
```

Lines starting with `BENCH |` are the results. The five-tab memory figure
comes from the acceptance test `Five_tabs_and_a_server_going_away`.

- **The same work for everyone.** Two files on the server:
  - `plain`: 96 MB of base64 text, 100-character lines;
  - `colour`: 21 MB of lines full of 256-colour and 24-bit colour codes.

  Each client runs the same `run.sh`, which sets `stty iutf8` and then does
  `time cat <file>`. Run labels are unique per session, so a result file
  left over from an earlier run is never read.
- **Timed on the server.** Every client pushes back when it falls behind
  (TCP, the SSH window, the terminal parsing on the reader thread), so `cat`
  finishes only after the client has taken nearly all the data. The few MB
  buffered in between make every client's time a slight overestimate, by
  about the same amount.
- **Ciphers.** `ssh.exe` and Windows Terminal use ChaCha20, OpenSSH's own
  first choice. fkshh uses its default, AES-256-GCM on this CPU. The
  transport rows show both ciphers in SSH.NET.
- **No keystrokes or mouse input.**
  - Windows Terminal is started from its command line.
  - fkshh is driven through UI Automation and window messages posted to
    its own terminal window.
- **The echo clocks.** With `SSH_ECHO_TRACE` set to a file:
  - fkshh timestamps each single key it sends;
  - when the matching echo has gone through the control's synchronous parse,
    it appends the elapsed milliseconds to that file.

  Without the variable fkshh does one null check per output chunk.
- **CPU and memory are sampled from the client processes during the
  transfer:**
  - for Windows Terminal: WindowsTerminal, OpenConsole and ssh.exe;
  - for fkshh: its single process.

  CPU is the process CPU time at the end minus at the start. Memory is the
  peak working set.

## End to end with the PGO build (2026-11-29)

The same machine, WSL fixture and commit (`native-round` at `a6aea5c` after
Tasks 1–4), alternating the **old** control from master `b0e95f1`
(1,662,976 bytes) and the **new** PGO-linked control (1,744,384 bytes) in
`src\Ssh.App\bin\Release\net11.0-windows\win-x64\` and the test output folder.
Three runs each, `Terminal_this_app` and `Terminal_keystroke_echo_latency`.

| DLL | Run | Plain 96 MB | MB/s | CPU | Peak | Colour 21 MB | MB/s | CPU | Peak |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| old | 1 | 1.99 s | 48.3 | 1.45 s | 268 MB | 0.23 s | 91.3 | 0.48 s | 249 MB |
| old | 2 | 1.97 s | 48.8 | 2.67 s | 272 MB | 0.22 s | 95.5 | 0.66 s | 257 MB |
| old | 3 | 1.91 s | 50.2 | 2.58 s | 272 MB | 0.24 s | 87.1 | 0.56 s | 276 MB |
| **old median** | | **1.97 s** | **48.8** | **2.58 s** | **272 MB** | **0.23 s** | **91.3** | **0.56 s** | **257 MB** |
| new | 1 | 1.91 s | 50.2 | 1.22 s | 278 MB | 0.22 s | 93.8 | 0.55 s | 277 MB |
| new | 2 | 1.90 s | 50.4 | 2.36 s | 269 MB | 0.23 s | 91.7 | 0.33 s | 245 MB |
| new | 3 | 1.91 s | 50.2 | 1.42 s | 271 MB | 0.23 s | 93.3 | 0.34 s | 258 MB |
| **new median** | | **1.91 s** | **50.2** | **1.42 s** | **271 MB** | **0.23 s** | **93.3** | **0.34 s** | **258 MB** |

**Read the CPU columns as ranges, not medians.** The client CPU of the runs
spreads from 1.45 to 2.67 s (old) and from 1.22 to 2.36 s (new) on plain text,
and from 0.48 to 0.66 s and 0.33 to 0.55 s on colour. The ranges overlap, so
these three runs cannot rank the two DLLs on CPU, and the medians' 2.58 → 1.42 s
is not a measured saving. Throughput (+3 % plain, +2 % colour) and the echo
are steady. The control's own CPU saving is the in-process measurement above
("The control linked with Microsoft's PGO profile"): 10–15 % less, where
nothing else is in the way.

Keystroke echo, the app's own clock (key sent → echo parsed by the control):

| DLL | Run | Median | p90 |
|---|---|---|---:|
| old | 1 | 0.62 ms | 0.73 ms |
| old | 2 | 0.67 ms | 0.81 ms |
| old | 3 | 0.66 ms | 0.73 ms |
| **old median** | | **0.66 ms** | **0.73 ms** |
| new | 1 | 0.64 ms | 0.75 ms |
| new | 2 | 0.61 ms | 0.72 ms |
| new | 3 | 0.61 ms | 0.75 ms |
| **new median** | | **0.61 ms** | **0.75 ms** |

The control alone parses 21 % faster on plain and 28 % faster on colour
(`Native_output_throughput`), but end to end the gain is small — about 3 % on
plain text and 2 % on colour — because the WSL server's pseudo-terminal, SSH
and the wire are the limit. The new build's median client CPU on plain is
lower (1.42 s against 2.58 s), with a wide run-to-run spread on both.

## End to end, 8 December 2026

This app only, three fresh runs of `Terminal_this_app` and
`Terminal_keystroke_echo_latency`. **The other clients were not re-run this
round**: every comparison row elsewhere in this file is still the November
one.

The conditions, on the same machine and fixture the 29 Nov run used:

- commit `1c422f8` (`bench-rerun`, master `d53e729` plus the plan);
- AMD Ryzen 7 9800X3D (8 cores, 16 threads);
- Windows NT 10.0.26300.0, 26H2, build 26300, display scale 125 %
  (`AppliedDPI` 120), terminal grid 156×50;
- WSL's `tests/sshd/up.sh`, sshd on 127.0.0.1:2222, not the container;
- cipher `aes256-gcm@openssh.com`, the app's default on this CPU;
- nothing else heavy ran: no gate, no other test run, no build;
- the published `Ssh.App.exe` from the same commit (SHA-256 `820dc839…`);
- the control still linked with Microsoft's PGO profile, as on 29 Nov (its
  link record reads `PGU`).

The benchmark's connect step was adapted to the post-29-Nov UI: the host-key
question is now asked in the tab's terminal, not the connect dialog, so the
test answers `Accept and save? (y/n):` there. What is measured and how it is
timed are unchanged.

| | Plain 96 MB | MB/s | CPU | Peak | Colour 21 MB | MB/s | CPU | Peak |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Run 1 | 1.79 s | 53.7 | 2.55 s | 280 MB | 0.27 s | 78.7 | 0.55 s | 280 MB |
| Run 2 | 1.79 s | 53.5 | 1.09 s | 283 MB | 0.26 s | 80.2 | 0.58 s | 259 MB |
| Run 3 | 1.86 s | 51.7 | 2.31 s | 281 MB | 0.28 s | 75.8 | 0.56 s | 284 MB |
| **8 Dec median** | **1.79 s** | **53.5** | **2.31 s** | **281 MB** | **0.27 s** | **78.7** | **0.56 s** | **280 MB** |
| 29 Nov median | 1.91 s | 50.2 | 1.42 s | 271 MB | 0.23 s | 93.3 | 0.34 s | 258 MB |
| **difference** | **−6.3 %** | **+6.6 %** | ranges overlap | **+3.7 %** | **+17.4 %** | **−15.6 %** | touch at 0.55 s | **+8.5 %** |

Keystroke echo, the app's own clock (key sent → echo parsed by the control):

| | Median | p90 |
|---|---:|---:|
| Run 1 | 0.53 ms | 0.68 ms |
| Run 2 | 0.53 ms | 0.66 ms |
| Run 3 | 0.56 ms | 0.70 ms |
| **8 Dec median** | **0.53 ms** | **0.66 ms** |
| 29 Nov median | 0.61 ms | 0.75 ms |
| **difference** | **−13.1 %** | **−12.0 %** |

**Throughput.** Plain text moved from 50.2 to 53.5 MB/s (+6.6 %) and the
96 MB transfer from 1.91 to 1.79 s (−6.3 %). Colour moved the other way:
93.3 → 78.7 MB/s (−15.6 %), 0.23 → 0.27 s (+17.4 %). The A/B below settles
both: the colour drop is the paced shell window changing what the server's
clock sees, not slower drawing, and the plain gain is not a window effect
(the two builds are level on plain), so it is drift between sittings.

**Memory.** The plain peak is 281 MB against 271 (+3.7 %) and colour 280
against 258 (+8.5 %). The app has grown since 29 Nov (file tab, logging,
bell), and the peak moved with it. All six transfers run in one app process,
and the working set the plain runs reached is still there when colour starts,
so colour's 280 MB is the same floor rather than a colour-specific cost; on
29 Nov the colour peak happened to be below the plain one.

**CPU.** Plain text used 1.09–2.55 s against 1.22–2.36 s on 29 Nov: the
ranges overlap, so these three runs cannot rank the two builds, and the
medians (2.31 against 1.42 s) are not a measured change either way. Colour
used 0.55–0.58 s against 0.33–0.55 s: today's range touches the old one only
at 0.55 s. The colour transfer is about a quarter of a second, close to the
~15 ms CPU-time resolution, so that column is rough.

**Echo.** The in-app median is 0.53 ms against 0.61 (−13.1 %) and p90 0.66
against 0.75 (−12.0 %). The three runs agree (0.53, 0.53, 0.56 ms), so the
echo is faster today rather than noisier. The clock covers key sent → echo
parsed by the control; the paced shell window and the UI redo are the changes
since 29 Nov. The UI Automation upper bound (2.2 ms median) is not in the
29 Nov table, so it is not compared here.

## The paced window and the colour figure (A/B, 8 December 2026)

The benchmark's clock is `time cat file` on the server, so a run ends when the
last byte has left the server, not when the client has drawn it. Whatever a
client can hold unread counts as speed. Before `f47fbb9` (fkshh.14) the app
held up to 1 MiB unread and then paused SSH.NET's receive thread, while
SSH.NET's own window stayed open, so a few more MB waited in the network
buffers behind it. Since `f47fbb9` a shell's window is 1 MiB in all, reopened
only as the terminal reads: a slow terminal holds back only its own shell,
and Ctrl+C reaches a screen at most 1 MiB behind.

Two exes that differ only in that commit (`1927161` before, `f47fbb9` after),
four runs, alternating, same machine and fixture as above:

| Run | Plain MB/s | CPU | Colour MB/s | CPU |
|---|---:|---:|---:|---:|
| 1 before | 50.7 | 1.38 s | 85.7 | 0.55 s |
| 2 after | 50.7 | 1.14 s | 80.5 | 0.58 s |
| 3 before | 51.0 | 2.47 s | 96.3 | 0.28 s |
| 4 after | 52.1 | 2.80 s | 79.8 | 0.61 s |
| **before** | **50.85** | 1.38–2.47 s | **91.0** | 0.28–0.55 s |
| **after** | **51.4** | 1.14–2.80 s | **80.15** | 0.58–0.61 s |

Colour is 11.9 % lower after, and the ranges (85.7–96.3 and 79.8–80.5) don't
overlap. Before's colour CPU is lower because more of its drawing happens
after `cat` ends, where the CPU is no longer sampled. Plain text is level:
there the server's pseudo-terminal is the limit, not the client.

Two checks on the development machine agree that the drawing itself did not
slow down: the terminal control alone, 29 Nov build against 8 Dec, measured
42.9 and 46.4 MB/s on colour (within its ±10 % noise), and the app's
`VtModes` parser, 29 Nov against 8 Dec, ran at 760–850 MB/s both, about 3 %
of the end-to-end time.

So today's 78.7 MB/s is the closer figure for what this app draws, and the
earlier ~93 included about 3 MB of buffering. The other clients' November
figures carry their own buffering (ssh.exe's window and the console host's
buffers for Windows Terminal), which this method does not separate out.

## Read size, 64 against 32 KiB (10 December 2026)

The shell read loop's buffer and SSH.NET's shell buffer were both 64 KiB, so
each read became a string of up to 131 KB, over the 85,000-byte large-object
heap threshold. At 32 KiB the strings stay under it.

Measured with `Benchmarks.Terminal_this_app` and `SSH_BENCH_READ_AB=1`: the
same exe started twice, one with `SSH_READ_KIB=64` and one at the default 32,
side by side, their runs alternating (64, 32, 64, 32, …), four runs of each
file for each. Gen 2 collections are the app's own count, from the `gen2=`
field of its `ui-load` trace line, over the four runs of a file.

**The WSL machine, local WSL fixture** (the figure that counts for speed):

| | 64 KiB | 32 KiB |
|---|---|---|
| plain runs | 1.71 / 1.67 / 1.75 / 1.83 s | 1.76 / 1.79 / 1.79 / 1.79 s |
| **plain median** | **54.9 MB/s** | **53.7 MB/s** (−2 %) |
| colour runs | 0.29 / 0.29 / 0.30 / 0.29 s | 0.29 / 0.28 / 0.26 / 0.25 s |
| **colour median** | **71.7 MB/s** | **75.0 MB/s** (+5 %) |
| gen 2 collections, plain / colour | 31 / 42 | 1 / 0 |
| client CPU per run, plain | 1.66 / 1.11 / 1.08 / 1.22 s | 1.52 / 1.00 / 1.03 / 0.95 s |
| client CPU per run, colour | 0.55 / 0.58 / 0.61 / 0.59 s | 0.48 / 0.53 / 0.44 / 0.52 s |
| peak working set per run, plain | 270 / 269 / 268 / 270 MB | 275 / 279 / 280 / 274 MB |
| peak working set per run, colour | 267 / 246 / 247 / 244 MB | 280 / 285 / 281 / 282 MB |

**The build VM, fixture container on the same cluster** (run 405):

| | 64 KiB | 32 KiB |
|---|---|---|
| plain runs | 1.95 / 1.33 / 1.24 / 1.24 s | 1.43 / 1.23 / 1.22 / 1.24 s |
| **plain median** | **72.1 MB/s** | **77.5 MB/s** |
| colour runs | 0.86 / 0.87 / 0.90 / 0.89 s | 0.84 / 0.88 / 0.86 / 0.88 s |
| **colour median** | **23.7 MB/s** | **23.8 MB/s** |
| gen 2 collections, plain / colour | 77 / 40 | 2 / 2 |
| client CPU per run, plain | 4.94 / 3.80 / 3.73 / 3.59 s | 5.08 / 3.80 / 3.63 / 3.47 s |
| client CPU per run, colour | 2.33 / 2.39 / 2.36 / 2.53 s | 2.23 / 2.41 / 2.28 / 2.30 s |
| peak working set, plain / colour | 215–220 / 215–220 MB | 238–257 / 250–253 MB |

**The development PC, the same container over a 250 Mbit line:** both sizes
27.0 MB/s plain and about 26 MB/s colour, which is the line and not the app;
gen 2 collections 10 / 24 against 2 / 1. Not a speed figure.

**Decision: 32 KiB.** Throughput is the same within the spread of the runs
on both machines that can show it (−2 % and +5 % on the WSL machine, level
or ahead on the VM), client CPU is the same, and gen 2 collections fall from
73 to 1 (WSL machine) and from 117 to 4 (VM). The cost is peak working set:
10 to 35 MB higher, because garbage is collected less often.

An earlier measurement the same day (two exes one after the other, three
runs each, counters sampled once a second) gave the same direction with 34
collections against 1, and a plain-run client CPU of 1.19 s against 2.53 s
that did not appear again in any of the alternating runs above.
## Caveats

- **One machine, localhost.** The server runs in WSL on the same PC and
  competes with the client for CPU, so client CPU and throughput are linked.
  Over a real network, latency and bandwidth dominate. These numbers compare
  clients; they don't predict real-world speed.
- **Windows Terminal was already open.** It runs all its windows in one
  process. CPU is counted as the increase during the run; memory includes the
  other window.
- **Short runs are coarse.** The colour-heavy file takes about 0.25 s, close
  to the CPU-time resolution (~15 ms), so its CPU figures are rough.
- **The clock rewards buffering.** A run ends when the server has sent the
  last byte, so a client that holds more unread looks faster, most on the
  short colour file (see [the A/B](#the-paced-window-and-the-colour-figure-ab-8-december-2026)).
- **CPU spread.** Client CPU for the same transfer moves by up to ~15 %
  between sessions, for both clients. Differences smaller than that need a
  separate measurement, like the `VtModes` one above.


## File copies (2026-12-10, WSL box)

Machine: the WSL box (locked desktop), fixture container `FIXTURE_HOST` at port 2222,
key auth `sshtest` with `client_ed25519`. Link: the box's LAN to the container,
unlimited in both cases (no relay); the jump-host rows make the app tunnel
through the container (`FIXTURE_HOST:2222`) to itself, as the live jump test does.
`sftp.exe`'s own `-J` hangs on this box (no bytes, no CPU, over 40 minutes,
whether the jump is the container or the WSL fixture), so its jump cells are
left out and marked so; only the app has jump numbers.
Each cell is the median of 3 runs, the clients alternating: `this app` is
`CopyQueue` over the connection's `RemoteFiles`, `sftp.exe` is
`%SystemRoot%\System32\OpenSSH\sftp.exe -b <batch> -i <key> -P 2222
-o BatchMode=yes -o UserKnownHostsFile=<fixture known_hosts> -o StrictHostKeyChecking=yes`,
with `get`/`put` and `-r` for the folder. The wall
time runs from the first byte asked to the last file closed; the target is
cleaned between runs. A run that ends with a broken pipe under load is made
once more (not a measurement), as one did on the re-run.

case | way | link | this app | sftp.exe
1 GiB file | down | direct | 197.8 MB/s | 163.1 MB/s
1 GiB file | down | jump host | 185.3 MB/s | — (its -J hangs here)
1 GiB file | up | direct | 204.6 MB/s | 194.2 MB/s
1 GiB file | up | jump host | 219.5 MB/s | — (its -J hangs here)
10,000 4 KiB files | down | direct | 661.5 files/s | 722.6 files/s
10,000 4 KiB files | down | jump host | 648.0 files/s | — (its -J hangs here)
10,000 4 KiB files | up | direct | 2356.8 files/s | 763.4 files/s
10,000 4 KiB files | up | jump host | 1938.8 files/s | — (its -J hangs here)


`Lanes = 6` and `ReadBlock = 64 KiB` are what these numbers measure: six small
files at a time and 64 KiB requests. The small-file cases are round-trip bound
(six lanes are where the app wins or loses against sftp.exe's serial loop) and
the 1 GiB cases are bandwidth bound, where a jump host costs a second hop.
Nothing was tuned from this table; the development machine decides.

The table above is the re-run. The first round of it was taken while its VM was
memory-starved and swapping; the VM was given more memory before this run, which
is why the bandwidth-bound 1 GiB rows moved the most (direct up 96.3 → 204.6 MB/s)
and the round-trip-bound small-file rows changed little. Read these numbers.
# Benchmarks

How fast is this client compared with **Windows Terminal + Windows' own
OpenSSH (`ssh.exe`)**, where does the time go, and what changed it? This page
holds the numbers, how they were measured, and what they mean.

Measured 2026-11-20 on one machine (Windows 11, 125 % DPI) against the WSL
sshd fixture. Each figure is the median of three runs. The "now" rows all come
from one session, because results move by about ±5 % between sessions.

## Summary: before and after

| | Windows Terminal + ssh.exe | this app, first version (xterm.js in WebView2) | **this app now** (native terminal) |
|---|---:|---:|---:|
| Throughput, plain text | 54.8 MB/s | 34.1 MB/s | **50.9 MB/s** |
| Throughput, colour-heavy | 77.2 MB/s | 44.3 MB/s | **85.4 MB/s** |
| Client CPU for 96 MB of plain text | 1.94 s | 3.89 s | **1.61 s** |
| Peak memory, one session | ~243 MB¹ | ~714 MB | **~248 MB** |
| Memory, five connected tabs | — | 971 MB | **264 MB** |
| Processes per window | 3 (WindowsTerminal, OpenConsole, ssh.exe) | 7 (app + 6 WebView2) | **1** |
| Keystroke echo round trip | not measurable² | 20.9 ms → 0.7 ms³ | 2.1 ms median, 2.6 ms p90⁴ |

¹ Upper bound: the Windows Terminal process also hosted another open window.
² Measuring it would need real OS keystrokes, which the tests never send.
³ 20.9 ms with the first version's 8 ms flush timer, 0.7 ms after removing it;
measured inside the xterm.js page.
⁴ Measured to the terminal's UI Automation text event, which adds the
cross-process event delivery, so it is an upper bound. Not directly comparable
with the in-page xterm.js figure.

**In short:** against Windows Terminal + ssh.exe on the same server, the app
now
- uses **17 % less client CPU** (1.61 s against 1.94 s for 96 MB);
- streams colour-heavy output **11 % faster** (85.4 against 77.2 MB/s);
- matches its memory (~250 MB, in one process instead of three);
- streams plain text within **7 %** (50.9 against 54.8 MB/s).

The first version was slower on every row and used about 3× the memory.

## Throughput

How fast output from the server reaches the screen. Rows marked *transport
only* throw the output away instead of drawing it, so they show the ceiling
the SSH connection itself allows. All rows below are from the same session.

| Client | cipher | plain 96 MB | colour-heavy 21 MB |
|---|---|---:|---:|
| `ssh.exe` → NUL (transport only) | ChaCha20 | 56.3 MB/s | 79.5 MB/s |
| SSH.NET → discard (transport only) | ChaCha20 | 56.5 MB/s | — |
| SSH.NET → discard (transport only) | AES-256-GCM | 58.2 MB/s | — |
| this app's Session → discard (transport only) | AES-256-GCM | 51.8 MB/s | 82.7 MB/s |
| Windows Terminal 1.25 + `ssh.exe` 9.5 | ChaCha20 (OpenSSH's default) | 54.8 MB/s | 77.2 MB/s |
| **this app** | AES-256-GCM (its default on AES-capable CPUs) | **50.9 MB/s** | **85.4 MB/s** |

How to read it:

- **Plain text is at the connection's ceiling.** In this session the app's
  own SSH session reached 51.8 MB/s with the output thrown away; drawing it
  reached 50.9 MB/s, 98 % of that. The ceiling is the server side (the
  pseudo-terminal in WSL), which moves by a few MB/s from run to run.
- **Colour-heavy output is now faster than Windows Terminal**, and even
  slightly faster than `ssh.exe` writing into NUL. That is the native parser
  doing less work per escape code, plus AES-GCM leaving more CPU for the
  server, which runs on the same machine.

## Where the CPU and memory go

Client-side CPU time and peak memory for the 96 MB plain-text run, split by
process.

| Job | Windows Terminal + ssh.exe | this app, first version | **this app now** |
|---|---|---|---|
| SSH (decrypt, protocol) | `ssh.exe` 1.00 s, 13 MB | in `Ssh.App`: SSH.NET ~1.0 s | in `Ssh.App`: SSH.NET ~0.55 s (AES-GCM) |
| Bridge to the terminal | — (`ssh.exe` writes into the console) | in `Ssh.App`: ~1.0 s (UTF-8 → string → WebView2 message, acks) | in `Ssh.App`: decode and hand over, small |
| VT parsing, screen buffer, drawing | OpenConsole 0.38 s + WindowsTerminal 0.56 s | WebView2 renderer (xterm.js) 1.38 s + GPU 0.11 s | in `Ssh.App`: native control |
| Browser plumbing | — | WebView2 browser 0.13 s, utility, crash handler | — |
| **Total CPU** | **1.94 s** | **3.67 s** | **1.61 s** |
| **Memory** | ~243 MB (3 processes)¹ | ~714 MB (7 processes) | **~248 MB (1 process)** |

How to read it:

- **The first version's cost was WebView2, not JavaScript.** xterm.js alone
  parsed 93 MB/s inside the page, faster than the connection. The ~1 s
  bridge and ~490 MB of browser processes were the problem.
- **The native terminal is Windows Terminal's own.** The app now embeds
  Microsoft.Terminal.Wpf, the WPF control from the Windows Terminal
  codebase, with the same native VT parser and renderer. It skips Windows
  Terminal's extra hop through ConPTY: our SSH output goes straight into the
  control.
- **AES-GCM halved the SSH work** (0.55 s against 1.0–1.2 s with ChaCha20) on
  this CPU, which has AES instructions. The allow-list is unchanged; only the
  order follows the CPU (see `AllowList.Cipher`).

## History: what changed the numbers

| Version | plain | colour | CPU (plain) | memory, 1 tab | memory, 5 tabs | echo |
|---|---:|---:|---:|---:|---:|---:|
| 1. xterm.js/WebView2, 1 MiB flow window, 8 ms flush timer | 34.1 MB/s | 44.3 MB/s | 3.89 s | ~714 MB | 971 MB | 20.9 ms |
| 2. + flow window 4 / 2 MiB, flush on arrival | 49.8 MB/s | 70.2 MB/s | 3.67–3.89 s | 714–783 MB | ~971 MB | 0.7 ms |
| 3. native terminal (Microsoft.Terminal.Wpf), ChaCha20 | 48.7 MB/s | 80.2 MB/s | 1.86 s | 249 MB | 264 MB | — |
| **4. + AES-GCM first on AES-capable CPUs (now)** | **50.9 MB/s** | **85.4 MB/s** | **1.61 s** | **248 MB** | **264 MB** | 2.1 ms⁴ |

- **2: flow window and flush.** WebView2 needed flow control (xterm.js 6
  discards input past 50 MB pending). A 1 MiB window kept running dry; 4 MiB
  kept it full. An 8 ms flush timer added ~21 ms to every echoed key;
  flushing on arrival removed it.
- **3: native terminal.** Replacing xterm.js and WebView2 with the Windows
  Terminal control halved CPU and cut memory to a third. Output now goes from
  the session straight into the control, which parses on the session's reader
  thread; that is also the backpressure, so the acknowledgement and flow
  window machinery is gone.
- **4: cipher order.** AES-GCM first when the CPU has AES instructions.
  ChaCha20 stays first elsewhere, where it is the faster one.
- Tried and rejected: an 8 / 4 MiB flow window in version 2 (no gain on plain
  text, ~150 MB more memory).

## Is Windows Terminal really in the loop?

Yes. For each Windows Terminal row the benchmark starts
`wt.exe -w new --size 152,44 new-tab --title ssh-bench ssh.exe … bash /tmp/bench/run.sh …`.
That opens a real Windows Terminal window, whose ssh.exe runs the same script
on the same server; the window closes when the run ends. The per-process CPU
for WindowsTerminal and OpenConsole above is that window's work.

A capture of the window taken mid-run showed it streaming the base64 file
(server time for that run: 1.654 s for 96 MB).

## What could still improve

1. **Plain-text throughput is at the server's ceiling here.** To see any
   client difference beyond it, the server needs a faster pseudo-terminal:
   a remote Linux box rather than WSL on the same PC.
2. **Memory per extra tab is small now** (five tabs 264 MB in total), so
   sharing anything between tabs is no longer worth it.
3. **Echo latency** is measured only to a UI Automation event. An in-process
   measurement (a timestamp when the control has drawn the echo) would give
   a tighter figure.

## How the numbers were measured

`tests/Ssh.Tests/Benchmarks.cs`. It only runs when asked, because it opens
windows and takes a few minutes:

```powershell
wsl.exe -e bash tests/sshd/up.sh
.\build.ps1 -NoTest                     # publishes .\Ssh.App.exe
$env:SSH_BENCH = '1'; $env:SSH_ACCEPTANCE_EXE = "$PWD\Ssh.App.exe"
dotnet test tests/Ssh.Tests -c Release --filter TestCategory=Benchmark --logger "console;verbosity=detailed"
```

Lines starting with `BENCH |` are the results.

- **Same work for everyone.** Two files on the server:
  - `plain`: 96 MB of base64 text, 100-character lines;
  - `colour`: 21 MB of lines full of 256-colour and 24-bit colour codes.

  Each client runs the same `run.sh`, which does `time cat <file>`. The run
  labels are unique per session, so a result file left from an earlier run
  is never read.
- **Timed on the server.** Every client pushes back when it falls behind
  (TCP, the SSH window, the terminal parsing on the reader thread), so `cat`
  can only finish once the client has taken nearly all the data. A few MB of
  buffers in between make it a slight overestimate for every client alike.
- **Grid:** 152×44 for both terminals.
- **Ciphers:** `ssh.exe` and Windows Terminal use ChaCha20, OpenSSH's own
  first choice. This app uses its default, AES-256-GCM on this CPU. The
  transport rows show both ciphers in SSH.NET.
- **No keystrokes or mouse input.**
  - Windows Terminal is started with its command line.
  - This app is driven through UI Automation and window messages posted to
    its own terminal window.
  - The echo test posts one character at a time and waits for the terminal's
    UI Automation text-changed event.
- **CPU and memory** are sampled from the client processes during the
  transfer:
  - for Windows Terminal: WindowsTerminal, OpenConsole and ssh.exe;
  - for this app: its single process.

  CPU is the difference in process CPU time between start and end; memory is
  the peak working set.

The first version's figures (xterm.js/WebView2) come from the same benchmark
on 2026-11-19; its in-page xterm.js measurements needed the DevTools
protocol, which the native version has no use for.

## Caveats

- **One machine, localhost.** The server runs in WSL on the same PC and
  competes with the client for CPU, so client CPU and throughput are linked.
  Over a real network, latency and bandwidth dominate. These numbers compare
  clients; they don't predict real-world speed.
- **Windows Terminal was already open.** It runs all its windows in one
  process. CPU is counted as the increase during the run; memory includes the
  other window.
- **Short runs are coarse.** The colour-heavy file takes ~0.25 s, close to
  the CPU-time resolution (~15 ms).

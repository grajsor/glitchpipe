# Benchmarks

How this client compares with **Windows Terminal + Windows' own OpenSSH
(`ssh.exe`)** on the same server: how fast output reaches the screen, what it
costs in CPU and memory, and where that cost goes.

## Setup

| | |
|---|---|
| Date | 2026-11-20 |
| Machine | AMD Ryzen 7 9800X3D (AES instructions), Windows 11 Enterprise 26300, 125 % DPI |
| Server | the WSL sshd fixture on the same PC (`tests/sshd`, port 2222) |
| This app | `Ssh.App.exe` at `24b4afd`, native terminal (Microsoft.Terminal.Wpf 1.25), SSH.NET 2026.0.1 |
| Reference | Windows Terminal 1.25.3131.0 + `OpenSSH_for_Windows_9.5p2` |
| Grid | 152 × 44 for both terminals |
| Terminal modes | the same for every client: `IUTF8` on (see [Terminal modes](#terminal-modes-iutf8)) |

Every test runs each transfer three times and keeps the median. The whole
suite ran three times, in three sessions; each figure below is the median of
those three session medians. Single sessions moved by up to ±5 %.

## Summary

| | Windows Terminal + ssh.exe | **this app** | |
|---|---:|---:|---|
| Throughput, plain text (96 MB) | 51.3 MB/s | **52.4 MB/s** | level |
| Throughput, colour-heavy (21 MB) | 75.0 MB/s | **88.2 MB/s** | 18 % faster |
| Client CPU, plain text | 2.03 s | **1.69 s** | 17 % less |
| Client CPU, colour-heavy | 0.48 s | **0.48 s** | the same |
| Peak memory, one session | 288 MB¹ | **239 MB** | |
| Memory, five connected tabs running `top` | — | **265 MB** | |
| Processes per window | 3 | **1** | |
| Keystroke echo round trip | not measurable² | **2.1 ms** median, 2.5 ms p90³ | |

¹ Upper bound: the Windows Terminal process also hosted another open window.
² Measuring it would need real OS keystrokes, which the tests never send.
³ Posted key to the terminal's UI Automation text-changed event, which adds
cross-process event delivery, so it is an upper bound.

**In short:** with the same terminal settings on the server, the app
- is level with Windows Terminal + ssh.exe on plain text;
- is clearly faster on colour-heavy output;
- uses less CPU and less memory, in one process instead of three.

## Throughput

Rows marked *transport only* throw the output away instead of drawing it, so
they show the ceiling of each SSH implementation on this server.

| Client | cipher | plain 96 MB | colour 21 MB | client CPU, plain |
|---|---|---:|---:|---:|
| `ssh.exe` → NUL (transport only) | ChaCha20 | 51.0 MB/s | 81.1 MB/s | 1.53 s |
| SSH.NET → discard (transport only) | ChaCha20 | 50.7 MB/s | — | 1.09 s |
| SSH.NET → discard (transport only) | AES-256-GCM | 49.8 MB/s | — | 0.72 s |
| this app's `Session` → discard (transport only) | AES-256-GCM | 50.2 MB/s | 85.7 MB/s | 0.81 s |
| **Windows Terminal + `ssh.exe`** | ChaCha20 (OpenSSH's default) | **51.3 MB/s** | **75.0 MB/s** | 2.03 s |
| **this app** | AES-256-GCM (its default with AES instructions) | **52.4 MB/s** | **88.2 MB/s** | 1.69 s |

How to read it:

- **Plain text runs at the server's limit for everyone.** Every row, with or
  without a terminal drawing the output, lands at 50–52 MB/s. That ceiling
  is the server's pseudo-terminal in WSL. Neither client's drawing slows it
  down.
- **Colour-heavy output is faster in the app than in Windows Terminal,** and
  faster than `ssh.exe` writing into NUL. Windows Terminal passes the output
  through ConPTY (OpenConsole), which parses it once and re-encodes it, then
  parses it again itself. The app hands it to the terminal control once.
- **The cipher doesn't change speed on this CPU, only CPU time.** SSH.NET
  reaches about 50 MB/s with either cipher, but AES-GCM needs about a third
  less CPU (0.72 against 1.09 s). On a CPU without AES instructions ChaCha20
  goes first (`AllowList.Cipher`).

## Terminal modes (IUTF8)

The app asks the server's pseudo-terminal for `IUTF8`. With it, the line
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
Correct Backspace is worth the server's cost, so the app keeps `IUTF8`.

## Where the CPU and memory go

Client CPU time and peak memory for the 96 MB plain-text transfer, by job.

| Job | Windows Terminal + ssh.exe | this app (one process) |
|---|---|---|
| SSH: decrypt, protocol, channel | `ssh.exe` 1.16 s, 13 MB | `Session` (SSH.NET, AES-GCM) ~0.8 s |
| Pseudo-console between SSH and terminal | OpenConsole (ConPTY) 0.31 s, 13 MB | — (output goes straight to the control) |
| Mode tracking for mouse and paste | — (the terminal owns its modes) | `VtModes` ~0.3–0.45 s⁴ |
| UTF-8 decode, VT parse, screen buffer, drawing | WindowsTerminal 0.56 s | Microsoft.Terminal.Wpf: the rest, ~0.5 s |
| **Total CPU** | **2.03 s** | **1.69 s** |
| **Peak memory** | **288 MB** (WindowsTerminal ~260 MB¹) | **239 MB** |

⁴ Measured separately: `VtModes.Feed` on 96 MB of the same text in 16 KiB
chunks, outside the app.

How to read it:

- **Both terminals do the same drawing work.** Microsoft.Terminal.Wpf is the
  control from the Windows Terminal codebase, with the same native VT parser
  and renderer.
- **The app saves CPU in two places:**
  - SSH.NET with AES-GCM costs less than OpenSSH with ChaCha20;
  - there is no ConPTY doing a second parse.

  It spends some of that on following the program's terminal modes itself
  (`VtModes`), because the control does not expose them.
- **`VtModes` is the obvious next saving.** It reads every character, but
  only an escape sequence can change a mode. Skipping plain text with a
  vectorised `IndexOf('\u001b')` would remove most of its 0.3–0.45 s.

## Is Windows Terminal really in the loop?

Yes. For each Windows Terminal row, the benchmark starts
`wt.exe -w new --size 152,44 new-tab --title ssh-bench ssh.exe … bash /tmp/bench/run.sh …`.
That opens a real Windows Terminal window, whose ssh.exe runs the same script
on the same server, and the window closes when the run ends. The per-process
CPU for WindowsTerminal and OpenConsole above is that window's work.

A capture of the window taken mid-run showed it streaming the base64 file.

## What could still improve

1. **`VtModes`:** skip text without an escape sequence (see above).
2. **A faster server.** WSL's pseudo-terminal on the same PC is the ceiling
   for everyone here. The Pi 5 over the LAN is already faster (67–70 MB/s
   for `ssh.exe` → NUL) and would show client differences this machine
   cannot.
3. **Echo latency** is measured only to a UI Automation event. A timestamp
   from inside the control, taken when it draws the echo, would give a
   tighter figure.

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
  first choice. The app uses its default, AES-256-GCM on this CPU. The
  transport rows show both ciphers in SSH.NET.
- **No keystrokes or mouse input.**
  - Windows Terminal is started from its command line.
  - The app is driven through UI Automation and window messages posted to
    its own terminal window.
  - The echo test posts one character at a time and waits for the terminal's
    UI Automation text-changed event.
- **CPU and memory are sampled from the client processes during the
  transfer:**
  - for Windows Terminal: WindowsTerminal, OpenConsole and ssh.exe;
  - for the app: its single process.

  CPU is the process CPU time at the end minus at the start. Memory is the
  peak working set.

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
- **Single-session spread.** The app's plain-text CPU ranged from 1.63 to
  2.53 s across the three sessions (the 2.53 s session looks like
  interference). The medians above keep that out.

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
| This app | `Ssh.App.exe` at `5e59fa0`, native terminal (Microsoft.Terminal.Wpf 1.25), SSH.NET 2026.0.1 |
| Reference | Windows Terminal 1.25.3131.0 + `OpenSSH_for_Windows_9.5p2` |
| Grid | 152 × 44 for both terminals |

Every test runs each transfer three times and keeps the median. The whole
suite ran three times, in three sessions; each figure below is the median of
those three session medians. Single sessions moved by up to ±5 %.

## Summary

| | Windows Terminal + ssh.exe | **this app** | |
|---|---:|---:|---|
| Throughput, plain text (96 MB) | 57.6 MB/s | **52.3 MB/s** | 9 % slower |
| Throughput, colour-heavy (21 MB) | 76.9 MB/s | **91.7 MB/s** | 19 % faster |
| Client CPU, plain text | 1.89 s | **1.88 s** | the same |
| Client CPU, colour-heavy | 0.53 s | **0.48 s** | 9 % less |
| Peak memory, one session | 275 MB¹ | **249 MB** | |
| Memory, five connected tabs running `top` | — | **265 MB** | |
| Processes per window | 3 | **1** | |
| Keystroke echo round trip | not measurable² | **2.1 ms** median, 2.5 ms p90³ | |

¹ Upper bound: the Windows Terminal process also hosted another open window.
² Measuring it would need real OS keystrokes, which the tests never send.
³ Posted key to the terminal's UI Automation text-changed event, which adds
cross-process event delivery, so it is an upper bound.

**In short:**
- **Colour-heavy output:** the app is clearly faster.
- **Plain text:** the app is a little slower.
- **CPU and memory:** about the same as Windows Terminal + ssh.exe, in one
  process instead of three.

The plain-text gap is in the app's SSH session layer, not in its terminal
(see Throughput).

## Throughput

Rows marked *transport only* throw the output away instead of drawing it, so
they show the ceiling of each SSH implementation on this server.

| Client | cipher | plain 96 MB | colour 21 MB | client CPU, plain |
|---|---|---:|---:|---:|
| `ssh.exe` → NUL (transport only) | ChaCha20 | 57.2 MB/s | 84.7 MB/s | 1.42 s |
| SSH.NET → discard (transport only) | ChaCha20 | 56.4 MB/s | — | 0.78 s |
| SSH.NET → discard (transport only) | AES-256-GCM | 57.1 MB/s | — | 0.69 s |
| this app's `Session` → discard (transport only) | AES-256-GCM | 51.3 MB/s | 85.4 MB/s | 0.70 s |
| **Windows Terminal + `ssh.exe`** | ChaCha20 (OpenSSH's default) | **57.6 MB/s** | **76.9 MB/s** | 1.89 s |
| **this app** | AES-256-GCM (its default with AES instructions) | **52.3 MB/s** | **91.7 MB/s** | 1.88 s |

How to read it:

- **Plain text: drawing costs the app nothing.** The app reaches the speed of
  its own `Session` with the output thrown away (52.3 against 51.3 MB/s,
  within noise). Windows Terminal likewise matches `ssh.exe` into NUL.
- **The 9 % plain-text gap is in `Session`, not in the terminal.**
  `Session` → discard reaches 51.3 MB/s, while bare SSH.NET on the same
  connection reaches 57.1 MB/s. Something between SSH.NET's `ShellStream`
  and the read loop costs about 10 %. That is the next thing to look at.
- **Colour-heavy output is faster than Windows Terminal,** and faster than
  `ssh.exe` writing into NUL. Windows Terminal passes the output through
  ConPTY (OpenConsole), which parses it once and re-encodes it, then parses
  it again itself. The app hands it to the terminal control once.
- **The cipher hardly matters for speed on this CPU.** SSH.NET reaches
  56–57 MB/s with either cipher, but AES-GCM uses about 10 % less CPU (0.69
  against 0.78 s). On a CPU without AES instructions ChaCha20 goes first
  (`AllowList.Cipher`).

## Where the CPU and memory go

Client CPU time and peak memory for the 96 MB plain-text transfer, by job.

| Job | Windows Terminal + ssh.exe | this app (one process) |
|---|---|---|
| SSH: decrypt, protocol, channel | `ssh.exe` 1.05 s, 13 MB | `Session` (SSH.NET, AES-GCM) ~0.70 s |
| Pseudo-console between SSH and terminal | OpenConsole (ConPTY) 0.34 s, 13 MB | — (output goes straight to the control) |
| Mode tracking for mouse and paste | — (the terminal owns its modes) | `VtModes` ~0.3–0.45 s⁴ |
| UTF-8 decode, VT parse, screen buffer, drawing | WindowsTerminal 0.55 s | Microsoft.Terminal.Wpf: the rest, ~0.8 s |
| **Total CPU** | **1.89 s** | **1.88 s** |
| **Peak memory** | **275 MB** (WindowsTerminal 255 MB¹) | **249 MB** |

⁴ Measured separately: `VtModes.Feed` on 96 MB of the same text in 16 KiB
chunks, outside the app. The current parser and the one before it take the
same time.

How to read it:

- **Both terminals do the same drawing work.** Microsoft.Terminal.Wpf is the
  control from the Windows Terminal codebase, with the same native VT parser
  and renderer.
- **The two setups spend CPU in different places:**
  - Windows Terminal + ssh.exe pays for OpenSSH's heavier SSH work and a
    second parse in ConPTY.
  - The app pays for SSH.NET and for following the program's terminal modes
    itself (`VtModes`), because the control does not expose them.

  The two come out equal.
- **`VtModes` is the obvious saving.** It reads every character, but only an
  escape sequence can change a mode. Skipping plain text with a vectorised
  `IndexOf('\u001b')` would remove most of its 0.3–0.45 s, about a fifth of
  the app's CPU.

## Is Windows Terminal really in the loop?

Yes. For each Windows Terminal row, the benchmark starts
`wt.exe -w new --size 152,44 new-tab --title ssh-bench ssh.exe … bash /tmp/bench/run.sh …`.
That opens a real Windows Terminal window, whose ssh.exe runs the same script
on the same server, and the window closes when the run ends. The per-process
CPU for WindowsTerminal and OpenConsole above is that window's work.

A capture of the window taken mid-run showed it streaming the base64 file.

## What could still improve

1. **`Session` throughput:** find the ~10 % between bare SSH.NET and the
   app's read loop. That gap is the whole plain-text difference.
2. **`VtModes`:** skip text without an escape sequence, as described above.
3. **A faster server.** WSL's pseudo-terminal on the same PC is the ceiling
   for everyone here. Client differences beyond it need a remote Linux
   server.
4. **Echo latency** is measured only to a UI Automation event. A timestamp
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

  Each client runs the same `run.sh`, which does `time cat <file>`. Run labels
  are unique per session, so a result file left over from an earlier run is
  never read.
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

# Benchmarks

How fast GlitchPipe gets output to the screen, what that costs in CPU and
memory, how quickly a keystroke comes back, and how fast files copy. Only the
current figures are here; superseded runs are in this file's git history.

| | Current figure | Measured |
|---|---|---|
| Terminal output, plain text | 53.7 MB/s (level with Windows Terminal + `ssh.exe`) | 2026-12-10 |
| Terminal output, colour-heavy | 75.0 MB/s (level with Windows Terminal + `ssh.exe`) | 2026-12-10 |
| Keystroke to parsed echo | 0.53 ms median, 0.66 ms p90 | 2026-12-08 |
| One 1 GiB file, down / up | 198 / 205 MB/s (`sftp.exe`: 163 / 194) | 2026-12-10 |
| 10,000 small files, down / up | 662 / 2,357 files/s (`sftp.exe`: 723 / 763) | 2026-12-10 |
| 180 small files in 60 folders at 25 ms ping, down / up | 4.3 / 3.2 s (in one folder: 4.1 / 3.2 s) | 2026-12-28 |
| Peak memory, one session streaming | about 280 MB | 2026-12-10 |
| Memory for each further idle tab | about 19 MB | 2026-12-28 |

## The machines

- **The workstation** (the other terminal figures): AMD Ryzen 7 9800X3D (AES
  instructions), Windows 11 Enterprise 26300, 125 % DPI. The server is the WSL
  sshd fixture on the same PC (`tests/sshd`, port 2222), so client and server
  share the CPU.
- **The build VM** (file copies, and one terminal cross-check below): the
  fixture container on the same cluster, no network between them. Its colour
  figure is low for every build (about 24 MB/s): the VM has no GPU, so the
  terminal draws in software.
- **The build laptop** (one before-and-after, under Decisions, and the
  side-by-side terminal comparison below): the fixture container
  `FIXTURE_HOST` over Wi-Fi for the before-and-after, a far slower link than
  the build VM's (`sftp.exe` downloads 78.5 small files/s there against
  722.6), so its file figures are compared only with each other; the
  side-by-side comparison used the laptop's own WSL fixture.

## Terminal output

The same two files on the server, streamed through each client's own window,
timed on the server with `time cat`:

- `plain`: 96 MB of base64 text, 100-character lines;
- `colour`: 21 MB of lines full of 256-colour and 24-bit colour codes.

### This app

The shipped build (32 KiB terminal reads, the control linked with Microsoft's
PGO profile), four runs per file, 2026-12-10:

| | Plain, 96 MB | Colour, 21 MB |
|---|---|---|
| Runs | 1.76 / 1.79 / 1.79 / 1.79 s | 0.29 / 0.28 / 0.26 / 0.25 s |
| **Median** | **53.7 MB/s** | **75.0 MB/s** |
| Client CPU per run | 0.95–1.52 s | 0.44–0.53 s |
| Peak working set | 274–280 MB | 280–285 MB |
| Gen 2 collections, four runs | 1 | 0 |

On the build VM the same build measured 77.5 MB/s plain and 23.8 MB/s colour
(run 405).

### Against other clients

The other clients other than Windows Terminal were measured on 2026-11-20 and
2026-11-21 in one sitting on the WSL machine with the same files and harness,
and have not been re-run since. This app's row is the current one above, from
the comparison of two read sizes (under Decisions): a 900×700 window beside a
second copy of the app, where the others ran alone at 169×33. The side-by-side
section below re-ran Windows Terminal and this app together at one size on the
build laptop.

| Client | Plain, 96 MB | Colour, 21 MB | CPU, plain | Peak memory |
|---|---:|---:|---:|---:|
| **GlitchPipe** | **53.7 MB/s** | **75.0 MB/s** | **0.95–1.52 s** | **about 280 MB** |
| Windows Terminal 1.25 + `ssh.exe` 9.5 | 52.5 MB/s | 76.1 MB/s | 2.27 s | 327 MB¹ |
| SecureCRT 9.7.1 | 4.9 MB/s | 8.8 MB/s | 19.34 s | 115 MB |
| PuTTY 0.85 | 2.1 MB/s | 6.3 MB/s | 41.67 s | 28 MB |
| MobaXterm 26.6, its own SSH session | 1.9 MB/s | 5.7 MB/s | 0.88 s² | 115 MB |

¹ The Windows Terminal process also hosted another open window.
² MobaXterm hands output to the screen slowly rather than working flat out:
little CPU, for 28× less throughput.

How to read it:

- **Plain text runs at the server's limit.** Every client that keeps up lands
  at 51–54 MB/s; the WSL server's pseudo-terminal is the ceiling, not the
  drawing.
- **Windows Terminal and GlitchPipe use the same renderer,** which coalesces
  frames under a flood. PuTTY, SecureCRT and MobaXterm draw every update,
  which is the 11–28×.
- **GlitchPipe uses less CPU than Windows Terminal** for the same plain
  transfer: 0.81–0.94 s against 1.28–1.39 s per run in the 2026-12-30
  side-by-side sitting (58–73 % of Windows Terminal's CPU, about two-thirds
  rather than half), and 0.44–0.50 s against 0.63–0.80 s for colour — see
  [Side by side with Windows Terminal](#side-by-side-with-windows-terminal).
  It is one process, with no ConPTY parsing the output a second time, and
  AES-GCM costs less CPU than OpenSSH's ChaCha20 on this CPU.
- **Memory is where it loses:** .NET, WPF and the renderer in one process take
  about 280 MB, where PuTTY needs 28.

Where the CPU goes, for the plain transfer (2026-11-20):

| Job | Windows Terminal + `ssh.exe` | GlitchPipe (one process) |
|---|---|---|
| SSH: decrypt, protocol, channel | `ssh.exe` 1.08 s | SSH.NET with AES-GCM, at most 0.8 s (measured with the test program around it) |
| Pseudo-console between SSH and terminal | OpenConsole (ConPTY) 0.38 s | none: output goes straight to the control |
| Terminal modes for mouse and paste | none (the terminal owns them) | `VtModes`, under 0.01 s (it skips plain text) |
| UTF-8 decode, VT parse, screen buffer, drawing | WindowsTerminal 0.63 s | the terminal control, the rest |

### Side by side with Windows Terminal

On 2026-12-30, on the build laptop with its own WSL fixture, both clients ran
in turns at one size (120×30), five counted runs per file each. The app used
`aes256-gcm@openssh.com` and font 10; Windows Terminal used
`chacha20-poly1305@openssh.com` and font 12 (its settings name no font, so the
default 12). Even rounds ran the app first, odd rounds Windows Terminal. CPU
is the client's process CPU per run as median (range); Windows Terminal's is
`ssh.exe` + OpenConsole + WindowsTerminal. The 169×33 grid did not fit the
laptop's display (Windows Terminal reported 157×33), so this sitting used
`SSH_BENCH_GRID=120x30`.

| Client | Plain, 96 MB | Colour, 21 MB | CPU per run, plain | CPU per run, colour | Peak memory |
|---|---:|---:|---:|---:|---:|
| **GlitchPipe** | **75.3 MB/s** | **65.8 MB/s** | **0.92 s (0.81–0.94)** | **0.48 s (0.44–0.50)** | 262 MB plain (260–267); 266 MB colour (259–267) |
| Windows Terminal + `ssh.exe` | 80.7 MB/s | 46.4 MB/s | 1.39 s (1.28–1.39) | 0.67 s (0.63–0.80) | 130 MB plain (130–130); 136 MB colour (136–136) |

The pre-existing Windows Terminal processes used 0.000 s of CPU in the 5 s
idle sample before the first run. On plain text both were near the server's
limit (80.7 against 75.3 MB/s); on colour the app was faster (65.8 against
46.4 MB/s). The app used 58–73 % of Windows Terminal's CPU on plain text and
55–79 % on colour. Memory went the other way: the app's one process peaked
higher than Windows Terminal's three processes.

## Keystroke echo

A character is posted to the terminal window as a key would arrive, and goes
through the control, SSH and bash back to the screen buffer. Three runs of 60
keys, 2026-12-08:

| Clock | Median | p90 |
|---|---:|---:|
| Key handed to the session → echo parsed by the control (`SSH_ECHO_TRACE`) | **0.53 ms** | 0.66 ms |
| Key posted → the terminal's UI Automation text event | 2.2 ms | |

The difference is UI Automation's trip to another process. Drawing comes on
the renderer's next frame, after both clocks, as in Windows Terminal. This is
localhost: over a network, add the round trip. Windows Terminal + `ssh.exe`
cannot be timed this way without real keystrokes, which the tests never send.

## Many tabs

Startup sessions left alone, one window, on the build laptop (Core i7-13700HX), one run of 30 s for each row, 2026-12-28. The CPU
figure is of one core and moves by a few per cent between rows of the same kind; the graphics figure is Windows' `GPU Engine` counter for the app.

| Tabs | CPU | Graphics | Private memory | Threads |
|---|---:|---:|---:|---:|
| 1, idle | 1.9 % | 0.1 % | 138 MB | 44 |
| 10, idle | 2.7 % | 0.0 % | 304 MB | 217 |
| 20, idle | 4.8 % | 0.1 % | 500 MB | 409 |
| 20, `top -d 0.5` in the visible one | 3.3 % | 1.0 % | 502 MB | 406 |
| 20, `top` in one hidden | 1.7 % | 1.3 % | 502 MB | 406 |
| 20, `top` in five hidden | 2.9 % | 4.9 % | 505 MB | 400 |
| the same, minimised | 3.5 % | 3.6 % | 505 MB | 403 |

Idle tabs cost next to no CPU. A hidden tab whose program keeps writing is drawn all the same: about 1 % of the graphics card for each `top`.

## File copies

This app's copy queue against Windows' `sftp.exe`, on the build VM against the
fixture container on the same cluster, three runs per cell with the clients
alternating, medians, 2026-12-10:

| Case | Way | Link | GlitchPipe | `sftp.exe` |
|---|---|---|---:|---:|
| 1 GiB file | down | direct | 197.8 MB/s | 163.1 MB/s |
| 1 GiB file | down | jump host | 185.3 MB/s | n/a |
| 1 GiB file | up | direct | 204.6 MB/s | 194.2 MB/s |
| 1 GiB file | up | jump host | 219.5 MB/s | n/a |
| 10,000 × 4 KiB | down | direct | 661.5 files/s | 722.6 files/s |
| 10,000 × 4 KiB | down | jump host | 648.0 files/s | n/a |
| 10,000 × 4 KiB | up | direct | 2,356.8 files/s | 763.4 files/s |
| 10,000 × 4 KiB | up | jump host | 1,938.8 files/s | n/a |

- **Big files:** the app is ahead on downloads. Uploads are about level:
  `sftp.exe`'s time holds its start and its login, the app's here does not, and
  each took its own first cipher. The benchmark now counts the login for both
  and gives both the app's cipher; this table is from before that.
- **Small files** are round-trip bound. Uploads go six at a time
  (`CopyQueue.Lanes`), three times `sftp.exe`'s serial loop. Downloads are
  8 % behind it in this table, measured before a small download went from two
  size requests to one (**One stat a small download**, below).
- **Folder trees** (2026-12-28): 180 files of 4 KiB from and to the test server,
  over a relay that delays every byte by 12 ms each way, one run each. The six
  lanes run on over folder borders; before, they were emptied at every folder.

  | Shape | Down before | Down | Up before | Up |
  |---|---:|---:|---:|---:|
  | 1 folder of 180 | 4.1 s | 4.1 s | 3.3 s | 3.2 s |
  | 20 folders of 9 | 6.4 s | 4.0 s | 4.5 s | 3.1 s |
  | 60 folders of 3 | 11.3 s | 4.3 s | 8.0 s | 3.2 s |

  Listing each folder a second time for the total costs nothing that can be
  measured. Reading only the next folder's list ahead gave 7.7 s down and no
  gain up.
- **Jump host:** the app tunnels through the container to itself.
  `sftp.exe -J` hangs on that box (no bytes, no CPU), so it has no jump
  figures.
- `ReadBlock = 64 KiB` and six lanes are the settings measured; nothing has
  been tuned from this table yet.

## Decisions these measurements made

Each line is a choice in the code and the figure that made it.

- **32 KiB terminal reads** (2026-12-10). At 64 KiB each read became a string
  over .NET's large-object threshold. Alternating runs on the WSL machine:
  plain 54.9 against 53.7 MB/s, colour 71.7 against 75.0, the same client CPU,
  gen 2 collections 73 → 1 (117 → 4 on the build VM); peak working set 10 to
  35 MB higher. `SSH_READ_KIB=64` is the switch for measuring it again.
- **The terminal control linked with Microsoft's PGO profile** (2026-11-29).
  `external/terminal/build.ps1` pins the profile by SHA-256. The control
  alone parses 21 % faster on plain text and 28 % faster on colour
  (`TerminalNativeTests.Native_output_throughput`), about 3 % end to end,
  where the server's pseudo-terminal is the limit.
- **Keywords coloured while drawing, scanned only when the screen changed**
  (2026-12-14). A plain-word scan of one screen costs 0.008 ms at 120×30,
  0.025 ms at 200×60 and 0.073 ms at 380×100 whatever the number of words;
  an ICU alternation of ten words costs ten times that, so words are matched
  by hand and regexes by a 100 ms timer. The control alone on the build VM
  (`Native_output_throughput`, one run each, 48 MB of plain text with a
  keyword on every 50th line): master's control 106.8 MB/s, this control
  with keywords off 108.4 and 111.5, with five words on 103.0 and 107.7 at
  the same CPU (1.28 s both); the second pair scanned 11 times in 0.45 s at
  76×26, so the gap is run-to-run spread, not the scan.
- **`IUTF8` on** (2026-11-20). Backspace in the server's line editing erases a
  whole UTF-8 character. It costs the server's pseudo-terminal 12 % of its
  output speed on the WSL fixture and 4 % on a Raspberry Pi 5; every
  client in the comparison runs with it.
- **AES-GCM first where the CPU has AES instructions** (`AllowList.Cipher`).
  SSH.NET reaches the same 51 MB/s with either cipher on this CPU, but AES-GCM
  needs 0.69 s of CPU for 96 MB against ChaCha20's 1.06 s. The test program's
  own work is in both figures, so the difference is what counts.
- **A shell's window is 1 MiB, reopened as the terminal reads** (2026-12-08).
  A slow terminal holds back only its own shell, and Ctrl+C reaches a screen at
  most 1 MiB behind. The server-timed colour figure fell from 91 to 80 MB/s
  with it, because the client no longer buffers a few MB ahead of drawing;
  the drawing itself did not slow down (the control alone and `VtModes`
  measured the same before and after).
- **One string per output chunk** (2026-11-27). `TerminalBridge.Output`
  allocates 2.02 bytes per byte received, down from 4.00
  (`Output_allocates_about_one_string_per_chunk`, budget 2.5).
- **`VtModes` skips plain text** (2026-11-27). It jumps to the next escape
  with a vectorised search, 96 MB of plain text in under 0.01 s instead of
  about 0.2 s, and a colour sequence goes straight to its final byte.
- **Scrollback up to 32,000 lines** (2026-11-28). The control clamps its
  buffer at 32,767 rows. One terminal, 120 columns, filled: about 70 MB at
  1,000 and 10,000 lines, 107 MB at 32,000 (Settings rounds them to 70 and 110 MB).
- **One stat a small download** (2026-12-17). A listed small download is an
  open and one stat instead of three requests
  (`LiveTests.A_small_download_takes_its_start_from_the_listing`). Measured
  before and after on the build laptop the same day, the 10,000 × 4 KiB download
  went from 197.7 to 208.7 files/s direct (+5.6 %) and 179.9 to 188.8 through
  the jump host (+4.9 %), inside that run's spread (−4.3 % to +45.8 % on the
  rows the change does not touch); kept for the request it saves.

## How to measure

`tests/Ssh.Tests/Benchmarks.cs` runs only when asked, because it opens windows:

```powershell
wsl.exe -e bash tests/sshd/up.sh
.\build.ps1 -NoTest                     # publishes .\GlitchPipe.exe
$env:SSH_BENCH = '1'; $env:SSH_ACCEPTANCE_EXE = "$PWD\GlitchPipe.exe"
dotnet test tests/Ssh.Tests -c Release --filter TestCategory=Benchmark --logger "console;verbosity=detailed"
```

Lines starting with `BENCH |` are the results. The switches
(`SSH_BENCH_PUTTY`, `SSH_BENCH_MOBA_FILES`, `SSH_BENCH_READ_AB`) are in
TOOLING.md.

- **Terminal output** is timed on the server. Each client runs the same
  `run.sh`, which sets `stty iutf8` and does `time cat <file>`. Every client
  pushes back when it falls behind, so `cat` ends only once the client has
  taken nearly all of it. Each figure is a median of three, four or five runs.
- **Side by side with Windows Terminal** is
  `Benchmarks.Terminal_windows_terminal_with_openssh`, with
  `SSH_BENCH_GRID=<columns>x<rows>` (default `169x33`) choosing the grid; it
  runs the two clients in turns and reports their CPU and peak memory per
  run, their ciphers and the app's font size. The table above used
  `SSH_BENCH_GRID=120x30` because 169×33 did not fit the laptop's display.
- **Windows Terminal** is started with `wt.exe -w new --size … new-tab … ssh.exe … run.sh`,
  a real window whose `ssh.exe` runs the same script. PuTTY and SecureCRT run
  from their own temporary sessions or configuration folder, never the user's;
  MobaXterm from a saved session the user made.
- **This app** is driven through UI Automation and window messages posted to
  its terminal, never real keystrokes.
- **CPU** is each client process's CPU time at the end minus the start
  (WindowsTerminal, OpenConsole and `ssh.exe` for Windows Terminal); **memory**
  is the peak working set.
- **File copies:** `Benchmarks.Files_this_app_against_sftp`, with
  `SSH_FIXTURE_REMOTE` set to the container. `sftp.exe` runs
  `-b <batch> -i <key> -c <the app's cipher> -o BatchMode=yes` with the
  fixture's known_hosts; wall time from the start of the login to the last file
  closed, for both, the target cleaned between runs. It prints its table; this file is updated by hand.

## Caveats

- **Localhost terminal figures.** The terminal server runs in WSL on the same
  PC and competes with the client for CPU. The figures compare clients; they
  don't predict speed over a real network, where latency and bandwidth decide.
- **The clock rewards buffering.** A run ends when the server has sent the
  last byte, so a client that holds more unread looks faster, most on the
  short colour file. The other clients' November figures include their own
  buffering.
- **Short runs are coarse.** The colour file takes about a quarter of a
  second, close to Windows' ~15 ms CPU-time resolution, so its CPU figures are
  rough.
- **Client CPU moves by up to ~15 % between sessions,** for every client.
  Smaller differences need a separate measurement.

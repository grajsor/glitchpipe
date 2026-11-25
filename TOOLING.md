# TOOLING.md

How to work on cfetch and `cgui-wpf.exe`: the development environment, shell
and toolchain, build/test commands, Windows publish details and the release
checklist. Product behaviour and architecture live in
[AGENTS.md](AGENTS.md); this file is the workshop, not the product.

## Shells and tools

- **Git Bash is the default shell for Unix-style work**:
  `C:\Program Files\Git\bin\bash.exe`. It provides `awk`, `sed`, `grep`,
  `find`, `perl`, `python` and the rest of the usual GNU-ish toolchain.
- `bash` on `PATH` is the WindowsApps WSL launcher, not Git Bash. WSL2 is
  enabled on this machine, but it currently reports **no installed
  distributions**; use Git Bash until one is installed. Then
  `wsl.exe -e bash -lc '…'` works too.
- **PowerShell (`pwsh`) for Windows-specific work**: publishing the WPF
  executable, `icacls`/integrity labels, UI Automation, process and job-object
  handling. The harness's shell tool is PowerShell-only, but it can invoke Git
  Bash as a child process.
- On this machine: Python 3.13.2, `uv`/`uvx` 0.13.9, `jq` 1.8.2. Go is pinned by
  `go.mod`; the GUI uses the installed .NET 11 SDK. `git`, `ssh` and `7z` are
  expected on `PATH`.
- **Never pipe a script into `ssh … bash -s` from Windows.** PowerShell sends
  CR LF, and the remote shell then fails on `fi\r` or hands `head` an argument
  ending in `\r`. Pass the script as ssh's command argument, or base64-encode
  it and decode on the remote side.
- Every text file is LF in the repository and the working copy
  (`.gitattributes`: `* text=auto eol=lf`); the two fixtures are `-text`.
  `gofmt -l` must stay empty.
- Stage files by name, never `git add -A`: releases are often downloaded into
  the repository and `.gitignore` lists them individually.
- In test scripts, stop only the processes the test started. Killing every
  `ssh.exe` on the machine also ends the user's own sessions.

## Version and dirty stamp

The version is `version` in `cli/main.go`. `cfetch` prints it as
`v1.0beta1-<short commit>[-dirty]`; the GUI reads the same number at build time
and shows the same label.

- `build.ps1`/`build.sh` pass the commit as
  `-ldflags "-X main.build=<sha>[.dirty]"`. A plain `go build` falls back to
  Go's own VCS stamp, or just the number.
- The dirty check is `git status --porcelain --untracked-files=no` with
  `gui.conf` and `cfetch.conf` excluded. Those two are local runtime config,
  not source; editing destinations, keys or the watch list must not stamp a
  release build dirty. Every other tracked change still counts.
- `Directory.Build.props` maps a display number like `1.0beta1` to the
  NuGet-compatible `1.0.0-beta1` for assembly metadata, while keeping
  `1.0beta1` as the informational version. Do not set `Version` to a non-NuGet
  string.
- `build.ps1` passes `-p:CguiGit=<git>` because the dirty check runs git
  through `cmd.exe`, which cannot start this machine's scoop shim by name. A
  plain `dotnet build` still gets the number and commit; a git it could not run
  leaves the build unmarked rather than falsely dirty.
- Rebuild after committing so the published exe is stamped with the commit and
  not `-dirty`.

## Build and test

```
./build.sh            # Linux/Git Bash: go vet + go test + ./cfetch
./build.sh --all      # also dist/cfetch-{windows,linux}-{amd64,arm64}
.\build.ps1           # Windows: Go steps + dotnet test/publish + both exes
.\build.ps1 -All      # cross-compile into dist\ (the C# GUI too)
.\build.ps1 -NoTest   # skip go vet/test and dotnet test
```

The C# half on its own:

```
dotnet build cgui-cs/Cgui.slnx -c Release
dotnet test  cgui-cs/Cgui.slnx -c Release
dotnet publish cgui-cs/Cgui.Wpf -c Release -o cgui-cs/artifacts/wpf
```

`go vet ./...` and `go test ./...` cover cfetch; the GUI is C# and is built and
tested by `dotnet`. The C# solution builds on any host, but the executable is
`win-x64`. `build.ps1` skips the C# steps when `dotnet` is not installed.

First checks after a restart: `go vet ./...`, `go test ./...`,
`dotnet test cgui-cs/Cgui.slnx -c Release`, `.\build.ps1`; then
`.\cgui-cs\smoke.ps1` and `.\cgui-wpf.exe`.

### Tests

- `Cgui.Tests.csproj` sets `_MSTestEnableParentProcessQuery=false`, which makes
  the test host skip opening a handle to the vstest process. Without it a
  restricted or elevated shell fails before the first test with
  `Win32Exception (5): Access is denied` in `SetParentProcessExitCallback`.
- `build.ps1` also sets `TMP`/`TEMP` to `cgui-cs/artifacts/test-temp` for the
  test run, because a restricted shell can deny the test host writes to the
  user's TEMP. Both are test-infrastructure concerns, not test behaviour.
- `cgui-cs\smoke.ps1` starts the published exe against stand-ins and checks the
  window through UI Automation: `Cgui.FakeTool` copied as `ssh.exe` first on
  PATH, answering by what each remote command contains (the `match` field of
  its script) with the two real fixtures; config, cache and state in a temp
  folder. It checks the count lines of both tabs, that a first fill announces
  nothing to the watch list (its `WATCH` matches every fixture row) and leaves
  Reload enabled, a `!word` filter, 0DAY's index slot and bundled marker index,
  pause, the Log, the Settings keys, the close and the state file, and that no
  crash was written. Exit code = failures. It does not press keys or click
  (Fetch, the `.nfo` viewer and the row menu stay manual), since the table
  publishes no automation peers. It found the .NET 11 `DirectWriteForwarder`
  crash on its first run.

### Windows publish

- `cgui-wpf.exe` is a self-contained single file for `win-x64`, on .NET 11
  (`CguiTfm` in `Directory.Build.props`, the one place the target framework is
  named; nothing pins the SDK, so the newest installed builds, and the publish
  bundles the newest runtime patch it knows, `TargetLatestRuntimePatch`).
- **.NET 11 single file needs `IncludeAllContentForSelfExtract`.** WPF's
  `DirectWriteForwarder.dll` is C++/CLI and no longer loads from inside the
  bundle: without it the exe dies before `App` runs (`BadImageFormatException`,
  exit 0xE0434352, only in the Application event log). .NET 10 loaded it from
  the bundle. Upstream bug: [dotnet/wpf#11842](https://github.com/dotnet/wpf/issues/11842)
  (open, Priority:1; no fix committed as of 2026-11-25). The whole bundle is extracted to `%TEMP%\.net\cgui-wpf\<hash>` on
  the first start of a build (~120 MB); `BundleCleanup` deletes the other
  builds' folders at startup, skipping any a running `cgui-wpf` loads modules
  from (and deleting nothing when one cannot be inspected).
  Shipping the dll beside the exe instead (`ExcludeFromSingleFile`) was tried:
  it then fails with `FileNotFoundException`, because its native dependencies
  (`vcruntime140_cor3`, `ijwhost`, ...) are still unpacked to `%TEMP%`, where
  the loader does not look; with those beside the exe too it works with no
  `%TEMP%` at all, but as eight files. One file was preferred.
- Each publish directory must hold exactly one `.exe`; `Directory.Build.props`
  turns off Release symbols so the NuGet-fetched PDBs do not follow.
- `build.ps1` raises the published `cgui-wpf.exe` and `cfetch.exe` to Medium
  integrity with `icacls`. A checkout can carry a Low mandatory label (a
  sandboxed/downloaded workspace); a Low-integrity `cgui-wpf.exe` cannot create
  its .NET single-file bundle directory in `%TEMP%`, so the apphost exits
  before the window appears with `Failed to create directory ... Error code:
  5`. Keep that step; copying the exe into another Low folder applies the
  folder's label again.
- The exe is unsigned, so a fresh build can get the SmartScreen "Windows
  protected your PC" prompt. That is reputation for an unsigned local build,
  not an antivirus detection; "More info → Run anyway" is expected.

### Packages

NuGet packages are allowed in every project (the earlier no-package rule was
dropped on 2026-11-15). Pin an exact version, note the published
`cgui-wpf.exe` size before and after (it is one self-contained file), and keep
the build warning-free: `TreatWarningsAsErrors` and `AnalysisLevel=latest` apply
to whatever a package's analyzers add. A package that replaces a hot path we own
(the span parsers, the binary cache) still has to win on `Cgui.Benchmarks`, like
any other performance change.

### Benchmarks

`Cgui.Benchmarks` uses BenchmarkDotNet 0.16.0-preview.2: 0.15.8, the last
stable, throws "GetRuntimeVersion not implemented for NotRecognized" on .NET 11.
Move to a stable 0.16 when there is one (none on NuGet as of 2026-11-16).

### Updates

`check-updates.ps1` reports what has moved since the pins here were chosen: a
newer .NET SDK, a newer WindowsDesktop (WPF) runtime pack on nuget.org, outdated
NuGet packages, a stable BenchmarkDotNet, and the state of dotnet/wpf#11842. It
reads `SshTfm` and the installed SDK, restores into `obj/`, and changes nothing
else. SSH.NET is left out of the package list on purpose: the local `fkshh` build
always sorts below upstream's plain `x.y.z` on nuget.org, so it would look
outdated on every run.

An `[update]` is information, not a failure: the report never fails the build.
`.\build.ps1` runs it quietly at the end, printing the `[update]` lines or one
`dependencies: no updates` line; `-NoUpdateCheck` skips it, and an offline build
reports `not checked` after a five-second probe. Run the script directly for the
full per-section detail. A newer WindowsDesktop pack only reaches the app after a
rebuild and republish, since the exe is self-contained.

## Release checklist

1. `gofmt -l cli/*.go`, `go vet ./...`, `go test ./...`.
2. `./build.sh --all` (Linux/Git Bash) or `.\build.ps1 -All` (Windows).
3. `dotnet test cgui-cs/Cgui.slnx -c Release`; publish `cgui-wpf.exe` and
   confirm the folder has one `.exe`; `.\cgui-cs\smoke.ps1` passes.
4. Smoke-test cfetch: a fresh fetch, a re-run, resume, and `--checksum-verify`.
5. Smoke-test `cgui-wpf.exe`: list both views, filter, fetch with bars, fetch
   several rows selected with ctrl+click (and from the row menu), cancel,
   cancel a queued job, retry a cancelled one, unpack, the taskbar bar and its
   flash with the window in the background, close the window mid-transfer
   (it asks first), a second launch (focuses the first), the *have* badge and
   its menu (Open in Explorer; Delete with Enter keeping the folder, Yes
   removing it; Delete refused while a job runs into the folder), the `.nfo`
   viewer from the menu and with `I` (art solid, Save as…), a filter with
   `!word` and `is:have`, the selection line with several rows, a typed
   destination surviving a tab switch, a restart coming back on the same
   tab, sort and place, a double-click opening the `.nfo`, a paused queue
   starting nothing until resumed (and the pause line naming `next #N`), a
   `WATCH` word badging a new release and flashing the taskbar (also
   minimised, and for the tab not showing; the notice clicked), a finished
   job's line with its time and rate, a long name scrolling under the mouse
   after 0.7 s and resting when it leaves (table and job list), `Down` from the
   filter then `Enter`, the row menu's Filter, Watch and Steam, the job row's
   *Copy output* and *Open cfetch log*, a 0DAY release unpacked to its files in
   one go, a held repaint (`3 new · F5 shows them` with a row selected, then
   `F5`), a transfer that really fails (the row's error and tooltip are
   cfetch's own lines), and the window coming back maximized on a second
   monitor.
6. Bump `version` in `cli/main.go`, README, AGENTS.md and TOOLING.md (where
   version examples appear). The GUI takes its number from `cli/main.go` at
   build time; rebuild after committing so the published `cgui-wpf.exe` is
   stamped with that commit and not `-dirty`.
7. Update README behaviour/config/test rows.
8. Stage files by name; commit; push.

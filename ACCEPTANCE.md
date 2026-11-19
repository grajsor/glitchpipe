# Manual acceptance — revision 1

Everything automatable is already covered by `dotnet test` (45 tests) and
`smoke.ps1`. This file is the human pass from PLAN.md section 7: click through it
with the app in front of you. Do not automate these with foreground keystrokes;
the person at the keyboard drives, the agent only reads results.

## Setup

```powershell
wsl.exe -e bash tests/sshd/up.sh
dotnet build ssh.slnx -c Release
dotnet run --project src/Ssh.App/Ssh.App.csproj -c Release   # or artifacts/publish/Ssh.App.exe
```

The fixture password is in `tests/sshd/out/password`; the encrypted client key's
passphrase is `fixture-passphrase`.

**The fixture client keys are not in the app's key dropdown.** That dropdown
lists only `~/.ssh/id_*`; the test keys live in `tests\sshd\out\` and must be
typed or pasted as absolute Windows paths:

```powershell
$fixture = (Resolve-Path 'tests\sshd\out').Path
$fixture
# C:\Users\bmr\repos\ssh\tests\sshd\out

"$fixture\client_ed25519"       # ED25519
"$fixture\client_ecdsa384"      # ECDSA
"$fixture\client_rsa3072"       # RSA, signs with rsa-sha2-512
"$fixture\client_ed25519_enc"   # encrypted, passphrase fixture-passphrase
```

If you point at your own `~/.ssh/id_ed25519` instead, the server correctly
refuses it (it is only authorized for your own hosts), and the message line now
names the key:

`authentication failed: the server refused the key ~/.ssh/id_ed25519`

To keep your real `~/.ssh/known_hosts` untouched while checking prompts, launch
with a temporary file (this is a diagnostic hook, not a setting):

```powershell
$env:SSH_KNOWN_HOSTS = "$env:TEMP\ssh-acceptance-known_hosts"
Remove-Item $env:SSH_KNOWN_HOSTS -ErrorAction SilentlyContinue
.\artifacts\publish\Ssh.App.exe
```

Delete that file between host-key steps. `wsl.exe -e bash tests/sshd/down.sh`
stops only the fixture processes.

## Automated, already green

- `dotnet build ssh.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test`: 45 passed; with the fixture down the live tests are skipped.
- `pwsh -File smoke.ps1`: all UI Automation checks pass.
- Published exe from a folder containing only `Ssh.App.exe`: connects.

## Manual checklist

### Connect and auth

- [ ] **Key types.** `sshtest@127.0.0.1:2222` with the fixture paths from the
      setup block — `"$fixture\client_ed25519"`, `"$fixture\client_ecdsa384"`,
      `"$fixture\client_rsa3072"` → shell prompt each time. The status line
      shows `connected · mlkem768x25519-sha256 · chacha20-poly1305@openssh.com ·
      ssh-ed25519 SHA256:… · cols×rows`.
- [ ] **Encrypted key.** `"$fixture\client_ed25519_enc"` without a passphrase →
      message `key is encrypted — enter passphrase` in amber and the path field
      swaps to a password box. `fixture-passphrase` → connected; a wrong one →
      `wrong passphrase for the key`.
- [ ] **Password on :2222.** Auth `password`, fixture password → shell.
- [ ] **Keyboard-interactive on :2223.** Same password, auth `password` → shell
      (the server offers only keyboard-interactive).
- [ ] **Wrong password.** On both ports → `authentication failed: the server
      refused the password`, inline, no toast.

### Host keys

- [ ] **First connection asks.** Empty known_hosts → `first connection to
      [127.0.0.1]:2222 · ED25519 SHA256:… · trust and remember?`, **No** is the
      default. No → message `host key for [127.0.0.1]:2222 was not trusted` and
      nothing appended.
- [ ] **Second connection does not ask.** Yes → connected, then connect a new
      tab to the same host/port → no dialog.
- [ ] **Changed key.** Stop the app, replace the stored `ssh-ed25519` blob in the
      temp known_hosts with another base64 key, restart → hard failure
      `host key changed … server sent … stored …` in red, **no prompt**.
- [ ] **Legacy server.** `sshtest@127.0.0.1:2224` → `no common key exchange:
      server offers only diffie-hellman-group14-sha1` before any auth.
- [ ] **One real host of yours.** `user@real-host[:port]`, key or password.
      First connection asks with the host's fingerprint; accepting appends a
      line to `~/.ssh/known_hosts` in the right form (`host` on port 22,
      `[host]:port` otherwise). (Not possible in this workspace; leave unchecked
      if you have no host to try.)

### Terminal (PLAN.md phase 2)

- [ ] `vim` opens, `Esc` reaches it, `:q!` exits, resizing the window reflows
      the file; `htop` and `tmux` render with colour, mouse and the alternate
      screen.
- [ ] `less /tmp/big.txt` scrolls and `q` returns to the shell.
- [ ] `cat` of a 50 MB file stays responsive; UI Automation still answers in
      tens of milliseconds while it streams. (Measured 23 ms, ~349 MB working
      set during the transfer.)
- [ ] 16-colour palette is exactly PLAN section 4:

      for i in 0 1 2 3 4 5 6 7; do printf "\e[4${i}m  "; done; printf "\e[0m\n"
      for i in 0 1 2 3 4 5 6 7; do printf "\e[10${i}m  "; done; printf "\e[0m\n"

      Solid blocks: black, `#CD0000`, `#00CD00`, `#CDCD00`, `#0000EE`,
      `#CD00CD`, `#00CDCD`, `#E5E5E5`; bright black `#7F7F7F`, then
      `#FF0000`, `#00FF00`, `#FFFF00`, `#5C5CFF`, `#FF00FF`, `#00FFFF`,
      `#FFFFFF`.
- [ ] Full 256 cube and grey ramp:

      for i in $(seq 0 255); do printf "\e[48;5;%sm " $i; done; printf "\e[0m\n"

- [ ] Smooth 24-bit gradient (no banding):

      awk 'BEGIN{for(i=0;i<80;i++)printf "\033[48;2;%d;%d;%dm ",i*3,255-i*3,128;print "\033[0m"}'

- [ ] `echo "$TERM $COLORTERM"` → `xterm-256color truecolor`.
- [ ] Emoji and CJK keep their width (`🙂 漢字 終`), and a 24-bit coloured word
      (`printf '\e[38;2;255;100;0mTRUE\e[0m\n'`) is pure orange.
- [ ] `Ctrl+C` interrupts `sleep 30`; multi-line paste is bracketed by bash;
      `exit` closes the tab cleanly and leaves the scrollback readable.
- [ ] tmux TrueColor: `tmux info | grep -i RGB` shows the `setrgbb`/`setrgbf`
      entries. Stock tmux 3.6 also prints `RGB: [missing]` because its default
      `terminal-features` for `xterm*` has no `RGB` flag; this is a remote tmux
      setting, not the client (see README).

### Tabs and lifecycle

- [ ] Five tabs connected at once (mix key and password), `top` running in each.
      Switching tabs keeps scrollback and output; `Ctrl+Tab` cycles even while
      `vim` has focus; `Ctrl+Shift+T` opens and focuses a new tab.
- [ ] Middle-click, `Ctrl+Shift+W` and the pill context menu close a tab;
      `Duplicate tab` opens the same target in a new tab; the trailing `+`
      focuses the new target field.
- [ ] Closing a connected tab asks (`close this session?`); No keeps everything,
      Yes removes only that tab.
- [ ] Closing the window with connected tabs asks once with the count
      (`N sessions open · close all?`); No keeps the window.
- [ ] With tabs connected, run `wsl.exe -e bash tests/sshd/down.sh`: every tab
      shows `disconnected · …` and its `closed` badge; the terminal stays
      readable. Run `up.sh`, reconnect one tab → the others stay closed.
- [ ] Memory with five connected tabs noted in the README (≈219 MB working
      set / 161 MB private here).

### Window and keyboard

- [ ] Window at 900 × 520: connect row, message line, card and status line fit;
      long status text ellipsizes.
- [ ] 150 % DPI and moving between monitors with different scaling keep text and
      borders crisp (PerMonitorV2 is declared; only 125 % was exercised here).
- [ ] `Alt+F4`, Snap (`Win+Left/Right`) and the window's system menu work.
      (Alt+F4 and snap verified; the system-menu check was aborted and remains
      unverified.)
- [ ] Keyboard only: target, auth choice, key/password, Connect, use the shell,
      Disconnect. `Enter` in the connect row connects; focus moves into the
      terminal on connect and back to the target on disconnect; tab switching
      puts focus where it last was.
- [ ] Reduced motion (`Settings → Accessibility → Visual effects → Animation
      effects off`): no busy-line sweep and the xterm cursor does not blink.

# Acceptance — revision 1

PLAN.md section 7, as checks. Almost all of it is now automated: the
acceptance tests start the real `Ssh.App.exe` against the WSL sshd fixture and
drive it through UI Automation (the WPF controls, the native dialogs) and the
WebView2 DevTools protocol (the terminal page). They send **no OS keystrokes or
mouse input**, so they do not fight whoever is at the keyboard, but windows do
open and close on the desktop while they run (about 70 s). They never change
system settings.

## Run

```powershell
.\build.ps1 -Acceptance        # tests, publish .\Ssh.App.exe, then acceptance against that exe
```

or only the acceptance tests:

```powershell
wsl.exe -e bash tests/sshd/up.sh
$env:SSH_ACCEPTANCE = '1'
dotnet test tests/Ssh.Tests -c Release --filter TestCategory=Acceptance --logger "console;verbosity=detailed"
```

Without `SSH_ACCEPTANCE=1` they are skipped, so a plain `dotnet test` or
`.\build.ps1` never opens windows. Each test gets its own WebView2 profile and
temporary `known_hosts` (`SSH_KNOWN_HOSTS`); `%APPDATA%\ssh\recent.json` is
restored afterwards. The tabs test stops and restarts the fixture
(`down.sh`/`up.sh`).

The detailed logger prints the measurements below.

## Automated (`tests/Ssh.Tests/AcceptanceTests.cs`)

Last run 2026-11-19, 125 % DPI, against the published single-file exe
(`build.ps1` sets `SSH_ACCEPTANCE_EXE`; without it the tests use the bin
build): all green, 77 tests in total, 11 of them acceptance.

| Checklist item | Test | Result |
|---|---|---|
| ed25519 / ecdsa / rsa keys → shell; status line shows `mlkem768x25519-sha256 · chacha20-poly1305@openssh.com · ssh-ed25519 SHA256:… · cols×rows` | `Host_key_prompt_and_every_key_type` | ✓ |
| First connection asks; **No** is the default button; No → `host key for [127.0.0.1]:2222 was not trusted`, nothing appended | same | ✓ |
| Second connection and a new tab to the same host do not ask; known_hosts gets one `[127.0.0.1]:2222 ssh-ed25519 …` line | same | ✓ |
| Encrypted key: `key is encrypted — enter passphrase`, path field swaps to a password box; wrong → `wrong passphrase for the key`; right → connected | `Encrypted_key_asks_for_its_passphrase_in_place` | ✓ |
| Password on :2222, keyboard-interactive on :2223; wrong password on both → `authentication failed: the server refused the password`, pill shows `failed` | `Password_keyboard_interactive_and_wrong_passwords` | ✓ |
| Changed key → `host key changed for [127.0.0.1]:2222 — server sent ED25519 SHA256:…, stored SHA256:…`, no prompt | `Changed_key_and_legacy_server_fail_inline_without_a_prompt` | ✓ |
| A new key type for a known host is announced (`known_hosts has ECDSA for [127.0.0.1]:2222, but the server sent a new ED25519 key …`), **No** default, nothing appended | `A_new_key_type_for_a_known_host_is_announced_with_no_as_default` | ✓ |
| Legacy :2224 → `no common key exchange: server offers only diffie-hellman-group14-sha1` | same | ✓ (found and fixed a message bug, see RECOMMENDATIONS.md) |
| 16-colour palette exactly PLAN section 4; full 256 cube and grey ramp; 24-bit gradient without banding; `TRUE` pure orange | `Ansi_256_and_truecolor_render_exactly` | ✓ every cell compared pixel-exact from a screenshot (16 + 256 + 80 cells) |
| `echo "$TERM $COLORTERM"` → `xterm-256color truecolor` | `Programs_keys_paste_and_wide_characters` | ✓ |
| vim: `Esc` reaches it (text typed in insert mode is saved by `:wq`) | same | ✓ |
| less on a 200 000-line file, `G` to the end, `q` back | same | ✓ |
| htop and tmux render (alternate screen) and exit | same | ✓ |
| `Ctrl+C` interrupts `sleep 30` | same | ✓ 63 ms to the next prompt |
| Multi-line paste is bracketed: nothing runs until Enter | same | ✓ |
| Emoji and CJK take two cells (`🙂`, `漢`) | same | ✓ cell widths read from xterm.js |
| Window resize → remote `stty size` and status line follow | same | ✓ |
| `exit` closes the tab: `disconnected · connection closed`, pill `closed`, scrollback readable | same | ✓ |
| `cat` of 50 MB stays responsive | `A_flood_stays_bounded_and_ctrl_c_is_prompt` | ✓ 1.8 s; slowest UI Automation read 92 ms; peak 658 MB (app + all WebView2 processes) |
| Nothing is dropped at full speed: the last 9 000 of 250 000 `seq` lines arrive complete and in order | same | ✓ |
| Endless output (`yes`) does not grow memory; `Ctrl+C` lands at once | same | ✓ 675 → 665 MB between 3 s and 10 s; Ctrl+C → prompt 73 ms |
| Five tabs at once (mix key/password), `top` in each; switching keeps programs and output | `Five_tabs_keys_closing_and_a_server_going_away` | ✓ |
| A hidden tab keeps receiving output | same | ✓ 300 000 lines in 62–325 ms |
| `Ctrl+Tab` cycles while vim has the keyboard (vim does not see it); `Ctrl+Shift+Tab` goes back | same | ✓ |
| `Ctrl+Shift+T` opens a `new` tab and shows it | same | ✓ |
| `Ctrl+Shift+W` on a connected tab asks `close this session?`; No keeps it, Yes removes only that tab | same | ✓ |
| Server goes away (`down.sh`): every tab shows `closed` and `disconnected · …`, terminal readable and back on its normal screen | same | ✓ (found and fixed: a tab left in vim stayed on vim's screen) |
| Reconnect one tab (password asked again) → the others stay closed | same | ✓ |
| Closing the window asks once with the count (`1 session open · close it?`, `N sessions open · close all?`); No keeps the window, Yes closes it | same | ✓ |
| Memory with five connected tabs | same | 971 MB working set / 691 MB private, **app + every WebView2 process** (see RECOMMENDATIONS.md) |
| Window at its minimum is 900 × 520 DIP; connect row and status line inside it | `Minimum_window_fits_the_connect_row_and_status_line` | ✓ |
| Reduced motion: the cursor blinks only when Windows animation effects are on | `Cursor_blink_follows_the_windows_animation_setting` | ✓ for the machine's current setting (off here); the setting is read, never changed |

Also automated elsewhere: `smoke.ps1` (window, names, empty state) and the
live tests in `LiveTests.cs` (all auth paths, host-key states, ML-KEM, TERM and
COLORTERM, rsa-sha2-512, output not retained after delivery).

## Still manual

These need real OS input, a different display setup or your own server. With
the fixture up (`wsl.exe -e bash tests/sshd/up.sh`), the password is in
`tests/sshd/out/password` and the fixture keys are **absolute paths** under
`tests\sshd\out\` (they are not in the `~/.ssh/id_*` dropdown):

```powershell
$fixture = (Resolve-Path 'tests\sshd\out').Path
"$fixture\client_ed25519"; "$fixture\client_ed25519_enc"   # passphrase fixture-passphrase
```

To keep your real `known_hosts` untouched, start the exe with
`$env:SSH_KNOWN_HOSTS = "$env:TEMP\ssh-acceptance-known_hosts"`.

- [ ] **One real host of yours.** `user@host[:port]`, key or password. The
      first connection asks with the host's fingerprint; accepting appends
      `host` (port 22) or `[host]:port` to `~/.ssh/known_hosts`. If that host is
      already in your known_hosts under a different key type, the prompt now
      says so instead of looking like a first connection.
- [ ] **Keyboard only.** Target, auth choice, key or password, `Enter` in the
      connect row connects, focus moves into the terminal; Disconnect returns
      focus to the target; switching tabs puts focus back where it was. (The
      automated tab keys go through the terminal page, not the WPF window.)
- [ ] **Mouse.** Middle-click a pill closes it; the pill's right-click menu
      (`Close tab`, `Duplicate tab`); the `+` pill focuses the new target field;
      `tmux` with `set -g mouse on` and `htop` take mouse clicks.
- [ ] **150 % DPI** and moving the window between monitors with different
      scaling: text and 1 px borders stay crisp (PerMonitorV2 is declared; only
      125 % is exercised by the tests).
- [ ] **Window chrome.** Snap (`Win+Left/Right`), the system menu (`Alt+Space`),
      `Alt+F4` (with connected tabs it asks, like the close button).
- [ ] **Reduced motion, other state.** The test checks the setting as it is.
      Flip `Settings → Accessibility → Visual effects → Animation effects`
      and check the cursor blink and the busy line's sweep follow it.
- [ ] **The look.** Compare a connected window against DESIGNGUIDE.md: header,
      pills and badges, busy line sweeping while connecting (and not sweeping
      with animation effects off).
- [ ] **tmux TrueColor flag.** `tmux info | grep -i RGB` shows `setrgbb`/`setrgbf`;
      stock tmux 3.6 also prints `RGB: [missing]` for `xterm*`. That is a remote
      tmux setting (README), not the client.

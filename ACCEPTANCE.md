# Acceptance — revisions 1 and 2

PLAN.md section 7, as checks. Almost all of it is automated: the acceptance
tests start the real `Ssh.App.exe` against the WSL sshd fixture. They work
through:
- **UI Automation**, for the WPF controls, the native dialogs and the
  terminal's text;
- **window messages posted to the app's own terminal window**, for typing and
  clicks;
- **captures of that window**, for exact colours.

They send **no OS keystrokes or mouse input** (`SendInput`), so they don't
fight whoever is at the keyboard. Windows do open and close on the desktop
while they run (about 60 s). They never change system settings.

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
`.\build.ps1` never opens windows. Each test gets a temporary `known_hosts`
(`SSH_KNOWN_HOSTS`), a temporary `sessions.json` (`SSH_SESSIONS`), and
`%APPDATA%\ssh\recent.json` is restored afterwards; the clipboard is
snapshotted and restored in full around the copy and paste tests. The tabs
test stops and restarts the fixture (`down.sh`/`up.sh`).

The detailed logger prints the measurements below.

## Automated (`tests/Ssh.Tests/AcceptanceTests.cs`)

**Last full acceptance run:** 2026-11-20, 125 % DPI, against the published
single-file exe with the native terminal and saved sessions: all green, 13 of
13 acceptance in one `.uild.ps1 -Acceptance` run (1 min 9 s). Plain
discovery is 117 tests: 97 non-acceptance/non-benchmark pass, 20 skipped
(13 acceptance + 7 benchmark).

| Checklist item | Test | Result |
|---|---|---|
| ed25519 / ecdsa / rsa keys → shell; status line shows `mlkem768x25519-sha256 · <cipher> · ssh-ed25519 SHA256:… · cols×rows` | `Host_key_prompt_and_every_key_type` | ✓ (cipher: AES-256-GCM on AES-capable CPUs, else ChaCha20) |
| First connection asks; **No** is the default button; No → `host key for [127.0.0.1]:2222 was not trusted`, nothing appended | same | ✓ |
| Second connection and a new tab to the same host do not ask; known_hosts gets one `[127.0.0.1]:2222 ssh-ed25519 …` line | same | ✓ |
| Encrypted key: `key is encrypted — enter passphrase`, path field swaps to a password box; wrong → `wrong passphrase for the key`; right → connected | `Encrypted_key_asks_for_its_passphrase_in_place` | ✓ |
| Password on :2222, keyboard-interactive on :2223; wrong password on both → `authentication failed: the server refused the password`, pill shows `failed` | `Password_keyboard_interactive_and_wrong_passwords` | ✓ |
| Save a password profile and a key profile; restart the app; edit one; delete the other with No then Yes. Key profile stores the path, never the key or a passphrase | `Saved_sessions_round_trip_edit_and_delete` | ✓ targeted run 2026-11-20; two profiles in one temporary `sessions.json`, no secret fields |
| Changed key → `host key changed for [127.0.0.1]:2222 — server sent ED25519 SHA256:…, stored SHA256:…`, no prompt | `Changed_key_and_legacy_server_fail_inline_without_a_prompt` | ✓ |
| A new key type for a known host is announced (`known_hosts has ECDSA for [127.0.0.1]:2222, but the server sent a new ED25519 key …`), **No** default, nothing appended | `A_new_key_type_for_a_known_host_is_announced_with_no_as_default` | ✓ |
| Legacy :2224 → `no common key exchange: server offers only diffie-hellman-group14-sha1` | same | ✓ |
| 16-colour palette exactly PLAN section 4; full 256 cube and grey ramp; 24-bit gradient without banding; `TRUE` pure orange | `Ansi_256_and_truecolor_render_exactly` | ✓ every cell compared pixel-exact from a window capture (16 + 256 + 80 cells, plus the glyph colour) |
| `echo "$TERM $COLORTERM"` → `xterm-256color truecolor` | `Programs_keys_paste_and_wide_characters` | ✓ |
| vim: `Esc` reaches it (text typed in insert mode is saved by `:wq`) | same | ✓ |
| less on a 200 000-line file, `G` to the end, `q` back | same | ✓ |
| htop and tmux render (alternate screen) and exit | same | ✓ |
| `Ctrl+C` interrupts `sleep 30` | same | ✓ 94 ms to the next prompt |
| Multi-line right-click paste is bracketed: nothing runs until Enter | same | ✓ |
| Emoji and CJK take two cells (`🙂`, `漢`) | same | ✓ the terminal reports the cursor at column 10 after `W:A🙂B漢C` (DSR 6) |
| Window resize → remote `stty size` and status line follow | same | ✓ |
| `exit` closes the tab: `disconnected · connection closed`, pill `closed`, scrollback readable | same | ✓ |
| `cat` of 50 MB stays responsive | `A_flood_stays_bounded_and_ctrl_c_is_prompt` | ✓ 1.2 s; slowest UI Automation read 59 ms; peak 238 MB (one process) |
| Nothing is dropped at full speed: every numbered line the scrollback holds is there, in order, up to 250 000 | same | ✓ 9 042 lines in order |
| Endless output (`yes`) does not grow memory; `Ctrl+C` lands at once | same | ✓ 241 → 223 MB between 3 s and 10 s; Ctrl+C → prompt 114 ms |
| Five tabs at once (mix key/password), `top` in each; switching keeps programs and output | `Five_tabs_and_a_server_going_away` | ✓ |
| A hidden tab keeps receiving output | same | ✓ 300 000 lines in 74 ms |
| Switching away from vim and back keeps it; the `+` pill opens and shows a `new` tab | same | ✓ |
| Server goes away (`down.sh`): every tab shows `closed` and `disconnected · …`, terminal readable and back on its normal screen | same | ✓ |
| Reconnect one tab (password asked again) → the others stay closed | same | ✓ |
| Closing the window asks once with the count (`1 session open · close it?`, `N sessions open · close all?`); No keeps the window, Yes closes it | same | ✓ |
| Memory with five connected tabs | same | 264 MB working set, one process |
| Double-click and `Shift`+double-click copy the word; `Shift`+drag copies exactly the dragged range even with an earlier selection present (no general copy-on-select) | `Double_click_and_shift_gestures_copy_the_selection` | ✓ `CopyWord`, `delta`, `alpha beta gamma`, `beta` |
| A program that enables mouse reporting (SGR) gets clicks as reports | same | ✓ `^[[<0;7;1M^[[<0;7;1m` for a click on column 7, row 1 |
| Window at its minimum is 900 × 520 DIP; connect row and status line inside it | `Minimum_window_fits_the_connect_row_and_status_line` | ✓ |
| Reduced motion: the cursor blinks only when Windows animation effects are on | `Cursor_blink_follows_the_windows_animation_setting` | ✓ for the machine's current setting (off here: six frames over 1.5 s identical); the setting is read, never changed |

Also automated elsewhere:
- **`smoke.ps1`:** the window, accessible names and the empty state.
- **`LiveTests.cs`:** all auth paths, host-key states, ML-KEM, TERM and
  COLORTERM, rsa-sha2-512, output not retained after delivery.
- **`TerminalBridgeTests.cs`:** mode tracking, mouse report encodings, split
  UTF-8, Microsoft signatures on the terminal binaries.
- **`SavedSessionStoreTests.cs`:** profile round-trip, malformed JSON,
  duplicates, limits, atomic writes and the no-secret property set.

## Still manual

These need real OS input (modifier keys, a physical Shift, the real mouse), a
different display setup or your own server. With the fixture up
(`wsl.exe -e bash tests/sshd/up.sh`), the password is in
`tests/sshd/out/password`. The fixture keys are **absolute paths** under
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
      already in your known_hosts under a different key type, the prompt says
      so instead of looking like a first connection.
- [ ] **Tab keys while the terminal has focus.**
  - `Ctrl+Tab` / `Ctrl+Shift+Tab` cycle tabs, also while vim has the
    keyboard (vim must not see them).
  - `Ctrl+Shift+T` opens a tab.
  - `Ctrl+Shift+W` on a connected tab asks `close this session?`; No keeps
    it.
  - `Ctrl+Shift+C` / `Ctrl+Shift+V` copy and paste.
- [ ] **Closing one tab with the mouse.** Middle-click a pill, or use the
      pill's right-click menu (`Close tab`, `Duplicate tab`); a connected tab
      asks first.
- [ ] **Shift inside a program that takes the mouse.** In
      `tmux -f /dev/null new \; set -g mouse on`, Shift+drag and
      Shift+double-click select and copy instead of going to tmux, and a plain
      click goes to tmux (a pane click or the status bar). The terminal control
      reads the physical Shift key here, which posted messages cannot fake.
- [ ] **Keyboard only.** Target, auth choice, key or password, `Enter` in the
      connect row connects, focus moves into the terminal; Disconnect returns
      focus to the target; switching tabs puts focus back where it was.
- [ ] **150 % DPI** and moving the window between monitors with different
      scaling: text and 1 px borders stay crisp (PerMonitorV2 is declared; only
      125 % is exercised by the tests).
- [ ] **Window chrome.** Snap (`Win+Left/Right`), the system menu (`Alt+Space`),
      `Alt+F4` (with connected tabs it asks, like the close button).
- [ ] **Reduced motion, other state.** The test checks the setting as it is.
      Flip `Settings → Accessibility → Visual effects → Animation effects`,
      then reconnect: the cursor blinks (on) or stays steady (off), and the
      busy line sweeps or not.
- [ ] **The look.** Compare a connected window against DESIGNGUIDE.md: header,
      pills and badges, busy line while connecting, terminal font and padding.
- [ ] **tmux TrueColor flag.** `tmux info | grep -i RGB` shows `setrgbb`/`setrgbf`;
      stock tmux 3.6 also prints `RGB: [missing]` for `xterm*`. That is a remote
      tmux setting (README), not the client.

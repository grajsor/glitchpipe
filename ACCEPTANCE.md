# ACCEPTANCE.md

Every behaviour in [PLAN.md](PLAN.md), and the test that proves it. Almost all
of it is automated; the short list at the end needs a person.

The acceptance tests start the real `Ssh.App.exe` against the sshd fixture
(WSL, or the container with `SSH_FIXTURE_REMOTE`) and work through UI
Automation (the WPF controls, the native dialogs,
the terminal's text), window messages posted to the app's own terminal window
(typing and clicks) and captures of that window (exact colours). They send no
OS keystrokes or mouse input and never change a system setting, so they don't
fight whoever is at the keyboard; but every test window takes focus, so don't
type while they run.

## Run

```powershell
wsl.exe -e bash tests/sshd/up.sh      # the fixture: idempotent
.\build.ps1 -Acceptance               # build, publish, then the 53 release acceptance tests
.\build.ps1 -Acceptance -Full         # all 254, as the nightly's gate runs them

# Against the fixture container:
$env:SSH_FIXTURE_REMOTE = 'root@<container>'
.\build.ps1 -Acceptance -Full
```

The tests that post mouse drags (`Tab_pills_reorder_by_dragging`,
`Drawer_drags_sessions_between_folders`,
`A_live_terminal_tab_moves_to_a_second_window`) give the app's window the mouse
capture a posted press needs and post to the popup the element is in. A drag
that still never starts (a locked desktop, where posted mouse input does not
reach the app) is skipped (Inconclusive, with the reason). Once a drag starts,
it is checked in full. The drags are on the "By hand" list either way.

The whole suite is 1,244 tests (973 unit and live, 254 acceptance, 17 Windows
RDP); `-Full` runs the 254 acceptance ones.

Without `SSH_ACCEPTANCE=1` they are skipped, so a plain `dotnet test` never
opens a window. Each test gets its own `known_hosts`, `sessions.json`,
`settings.json`, recent-target list, `~/.ssh/config`, key folder, Credential
Manager prefix and SSH agent pipe (none, or a `TestAgent`), never yours; the
clipboard is snapshotted and put back in full around the copy and paste tests.
Two tests stop and restart the fixture (`down.sh` / `up.sh`). The label in
the code says which tests a release runs: `[TestCategory("Release")]` marks
the release set (53), and every other acceptance test is nightly-only (the
nightly runs all 254). The release set is listed by
`dotnet test tests\Ssh.Tests\Ssh.Tests.csproj --list-tests --filter "TestCategory=Acceptance&TestCategory=Release"`,
and everything else by the same command with `TestCategory!=Release`.
A new test is nightly-only unless the plan says otherwise; see
[TOOLING.md](TOOLING.md#ci).

**RealInput** tests (`TestCategory=RealInput`) send the real mouse and
keyboard on the build VM only, through `RealInput`; everywhere else they are
Inconclusive with the reason (no marker, a locked desktop, or not the active
console). Run them through the `focus` workflow with
`TestCategory=RealInput`.

How to run one test, the switches, and what to check when the tests cannot
start WSL or write `%TEMP%` (a Low integrity label) are in
[TOOLING.md](TOOLING.md#tests).

## Security

| Item | Test |
|---|---|
| ed25519, ecdsa and rsa keys reach a shell; the status line shows `mlkem768x25519-sha256 · <cipher> · ssh-ed25519 SHA256:… · cols×rows` | `Host_key_prompt_and_every_key_type` |
| The first connection asks in the terminal: `The authenticity of host '[127.0.0.1]:2222' can't be established.`, `ED25519 key fingerprint is SHA256:`, `Accept and save? (y/n):`; empty and `maybe` ask again; `n` → `host key for [127.0.0.1]:2222 was not trusted`, nothing appended; `yes` accepts and later connections and new tabs don't ask; one `[127.0.0.1]:2222` line | same |
| A changed key fails with both fingerprints and no prompt | `Changed_key_and_legacy_server_fail_inline_without_a_prompt` |
| A legacy-only server fails before auth: `no common key exchange: server offers only …` | same |
| A new key type for a known host is announced in the terminal with today's text, an empty answer asks again, **n** declines, and nothing is appended | `A_new_key_type_for_a_known_host_is_announced_with_no_as_default` |
| Key types known_hosts holds are negotiated first; `@revoked` wins (including a tab-separated marker); hashed and wildcard lines match; two parallel first connects write one line | `LiveTests` (`A_tab_separated_revoked_key_fails_hard`), `KnownHostsTests` (`Parallel_appends_write_one_line`) |
| Only allow-listed algorithms are offered; compression only when asked; user keys never sign with SHA-1 | `AllowListTests`, `LiveTests.An_rsa_key_never_offers_sha1` |
| The terminal binaries the app ships are exactly the committed build of microsoft/terminal (`external/terminal/bin/SHA256SUMS`), and the patch's four exports are there | `TerminalBridgeTests.Terminal_binaries_are_our_own_build` |
| No password, passphrase or key material in `sessions.json` | `SavedSessionStoreTests.Serialized_file_has_no_secret_fields`, `Opening_a_session_connects_with_its_settings` |
| A forwarded channel never reads into a buffer the server sized (32 KiB at most); at most 8 agent channels are forwarded at once, the ninth ends at once and a freed slot is reused; no forwarded channel holds a pool thread | `SshNetPatchTests.Forwarded_reads_are_bounded`, `No_channel_reads_into_a_server_sized_buffer`, `Refused_channels_send_the_open_failure`, `ForwardedChannelBudgetTests`, `LiveTests.Forwarded_agent_channels_are_bounded_and_off_the_pool` |

## Authentication

| Item | Test |
|---|---|
| An encrypted key asks for its passphrase in place; wrong → `wrong passphrase for the key`; right → connected | `Encrypted_key_asks_for_its_passphrase_in_place` |
| An encrypted key opened outside the form asks `Enter passphrase for ssh-fixture:` in its terminal; the passphrase is not in the scrollback and is never offered for saving | `An_encrypted_key_asks_its_passphrase_in_the_terminal` |
| A saved password session without a stored password asks in its terminal, not the form: `Please enter login information…`, `Username:`, `Password:`; the terminal has the keyboard; a typed password is not in the scrollback or the key trace; a session with no user asks `Username:` first and the status line says `connecting to <host>:<port>` with no bare `@`; Escape prints `^C` and ends the tab with Reconnect; a form Connect still asks in the form | `A_saved_session_asks_its_password_in_the_terminal`, `A_typed_password_is_not_traced_or_shown`, `A_session_with_no_user_asks_the_user_name_in_the_terminal`, `A_closed_port_asks_no_password` |
| A password typed in the terminal is offered for saving on the status line after the login (`save the password for user@host?`); it sits right of the status text, inside the bar, and the terminal keeps the keyboard; Save writes it, Not now saves nothing, Never writes the target to `settings.json` and saves nothing, and a reconnect after Never is not offered again; a passphrase is never offered | `The_save_offer_saves_only_after_a_login`, `Never_stops_the_save_offer_for_that_user_and_host`, `A_saved_session_asks_its_password_in_the_terminal`, `An_encrypted_key_asks_its_passphrase_in_the_terminal` |
| The never list is case-insensitive and one entry per target; port 22 and :2222 differ; a missing, null or wrong-typed `neverOfferSave` reads empty and the rest of the settings file still loads | `AppSettingsTests.The_never_list_reads_writes_and_ignores_case`, `AppSettingsTests.A_bad_never_list_reads_as_empty` |
| The editor's saved state offers `Forget saved password`, which deletes the stored password at once (before Save), clears `save password`, and clears the saved state for every session with that target (a target also marked never then shows `never offered`); the button stays in the value column below the password field | `The_editor_forgets_a_saved_password_at_once` |
| A never-offered target's editor shows `never offered` and `ask again`, including a saved key session whose password fallback marked it; ask again removes the target from `settings.json`, clears the state, and the next login offers Save again | `Never_stops_the_save_offer_for_that_user_and_host` |
| A failed `settings.json` write from Never reports `settings could not be saved`, keeps the app and the offer, and stores nothing | `A_settings_write_failure_keeps_the_offer_and_the_app` |
| A lost typed-password session asks for the password to reconnect in its terminal and keeps its old output | `Five_tabs_and_a_server_going_away` (rewritten) |
| A closed port fails before any question: no `Password:` before the server answers, the ended tab offers Reconnect, and a later form Connect says `password is empty` with no login attempt | `A_closed_port_asks_no_password` |
| A saved session with a wake MAC whose host does not answer sends the magic packet (or runs the wake program), waits for the port, and only then connects: no SSH connection is made before the port answers, and the tab connects once it does | `A_sleeping_host_is_woken_then_connected` |
| Without a wake program the packet goes to every connected IPv4 network's own broadcast address, from that adapter's address; loopback and single-address networks are skipped and a network used once | `WakeTests.The_packet_goes_to_every_networks_broadcast_address` |
| Password on 2222 and keyboard-interactive on 2223; a wrong one → `authentication failed: the server refused the password`, pill `failed` | `Password_keyboard_interactive_and_wrong_passwords` |
| The password answers the first hidden prompt once; the second is asked in the terminal (`Verification code:`), the code is not in the scrollback, no card asks for it, Escape fails with the exact cancelled text, a reconnect asks again, and no answer ends the tab with the seam's seconds in `no answer within … s` | `A_second_hidden_prompt_is_asked_in_the_terminal`, `A_2fa_prompt_waits_and_times_out_in_the_terminal`, `LiveTests.Two_hidden_prompts_send_the_password_once_and_ask_the_code`, `LiveTests.A_cancelled_second_prompt_fails_the_login`, `KeyboardInteractiveTests` |
| A key or a password the server accepts, then keyboard-interactive (sshd AuthenticationMethods): every prompt of the second step is asked in the terminal, before any password fallback, and the login completes; a refused key asks nothing and still says the server refused it | `LiveTests.A_key_then_a_code_logs_in_and_a_refused_key_asks_nothing`, `LiveTests.A_password_then_a_code_asks_the_code_in_the_terminal` |
| `default` offers the unencrypted `id_*` keys together, asks for the first encrypted one, names every refused key, and says when there are none | `LiveTests` (`Default_key_…`, `Refused_default_keys_are_all_named`) |
| A certificate beside the key logs in a key that is not in authorized_keys (ed25519, and RSA with `rsa-sha2-512-cert-v01`); one for another principal is refused; one for another key is named | `LiveTests` (`A_certificate_next_to_the_key_logs_in`, `A_certificate_for_another_principal_is_refused`, `A_certificate_for_another_key_is_named`) |
| Agent keys log in: ed25519, RSA signing with `rsa-sha2-512`, and a certificate the agent holds; no agent, an empty agent and refused keys each say so; a pipe that accepts but never answers says `the SSH agent did not answer within N s` | `LiveTests` (`Agent_keys_log_in_and_sign_with_sha2`, `No_agent_an_empty_one_and_refused_keys_say_so`), `AgentTimeoutTests.A_pipe_that_never_answers_times_out`, with `TestAgent` |
| A network key path asks `the key is on a network share (…) · open it?` with Cancel the default before anything opens it; a device key path is refused; any mix of `\` and `/` in the leading separators counts, as Windows reads them | `A_network_key_path_asks_before_opening`, `PathKindTests` |
| A font must be a family name: a path or URI is refused in settings and saved sessions; an imported network key path is noted and never probed: `~/.ssh/config` (keys and `Include`), PuTTY and SecureCRT | `AppSettingsTests`, `SessionValidationTests`, `SessionImportTests.A_network_key_path_is_not_probed`, `A_securecrt_network_key_path_is_planned_once`, `SecureCrtImportTests.A_network_key_path_is_never_probed`, `A_device_key_path_is_never_probed`, `SshConfigTests.A_network_or_device_include_is_not_followed` |
| An agent is held to what was asked: a SHA-1 signature for a SHA-2 request is refused, a malformed answer is a message (never a crash), and `SSH_AUTH_SOCK` must be a plain pipe name | `LiveTests.An_agent_is_held_to_what_was_asked` |
| A forwarded agent signs for the server: `ssh-add -l` there lists the agent's key, and an `ssh` there logs in with it (`rsa-sha2-512`) | `LiveTests.A_forwarded_agent_signs_for_the_server` |
| Without forwarding the server has no agent; a server that refuses it is reported; nothing reaches the agent; a forwarding gate starts closed and opens only on acceptance | `LiveTests.Without_forwarding_the_server_has_no_agent_and_a_refusal_is_reported`, `ForwardingGateTests.A_forwarding_gate_starts_closed_and_opens` |
| `agent` in the form needs neither key nor password, connects with the agent's key and is saved; `forward agent` shows `agent forwarded` and the server sees the key | `The_agent_logs_in_without_a_key_file_or_password` |
| Settings' agent keys card lists the agent's keys (type, comment), adds an encrypted key after asking its passphrase (a wrong one refused) with its .pub's comment, and removes it, each at once | `The_agent_logs_in_without_a_key_file_or_password` |
| The agent add message is byte for byte the private section ssh-keygen wrote (ed25519, RSA, ECDSA), the row's type and fingerprint are ssh-keygen -l's; no agent is said at once; a wrong passphrase, a refused removal and a removed key | `AgentKeyringTests` |
| A connected, forwarding tab shows ` · agent used N×` once the server has asked the agent to sign, in both the scoped and "every key" modes (a refused request counts too); a Duplicate shows the same count, and the line is rebuilt at most four times a second | `The_agent_logs_in_without_a_key_file_or_password`, `LiveTests.A_forwarded_agent_signs_for_the_server` |
| X11: `xdpyinfo` on the server reaches the local X server with its cookie stripped; a wrong cookie never reaches it; a server with `X11Forwarding no` is reported | `LiveTests.X11_reaches_the_local_x_server_only_with_the_sessions_cookie`, with `FakeXServer` |
| X11 displays parse; the gate passes only the session's cookie, in either byte order, and strips it | `X11Tests` |
| A refused key switches to password and asks, like ssh(1) | `A_refused_key_asks_for_the_password_like_ssh` |
| A saved password connects without asking; a refused one says `the server refused the saved password` and waits | `Saved_password_connects_and_a_refused_one_asks` |
| A saved password refused on open asks `Access denied` and `Password:` in the terminal; the third refusal ends `disconnected · login failed` with Reconnect, and the right password then connects; its offer replaces the refused saved password on Save | `A_refused_saved_password_on_open_asks_in_the_terminal` |
| A refused key on open falls back to the login lines in the terminal on the same connection and the typed password connects | `A_refused_key_on_open_asks_the_password_in_the_terminal` |
| Three wrong passwords after a refused key end `disconnected · login failed` with Reconnect | `Three_wrong_passwords_after_a_refused_key_end_the_tab` |
| A Shift+right-click paste at `Password:` takes the whole line, a trailing newline submits it, and nothing is echoed | `A_session_with_no_user_asks_the_user_name_in_the_terminal` |
| Edit in the drawer fills the form; an RDP session keeps its `rdp` block and moves its saved password to the new `rdp:` target with its host; an SSH session moves its password with its port; key auth forgets it | `Editing_an_rdp_session_keeps_its_settings_and_moves_its_password` |
| Kerberos logs in with `gssapi-with-mic` and sshd checks the MIC; a principal not allowed for the user is refused; a context error reaches the message; a server without Kerberos says so | `LiveTests.Kerberos_…` (MIT GSS-API in WSL or the container) |
| The form offers `kerberos`, with neither key nor password; against the fixture SSPI's own failure reaches the message line; `delegate kerberos ticket` is saved | `Empty_user_asks_like_putty_and_kerberos_is_offered` |
| A delegated ticket reaches the server (`klist` there shows sshtest's `krbtgt`); without delegation the server has none | `LiveTests.Kerberos_delegation_gives_the_server_a_ticket_only_when_asked` (MIT GSS-API in WSL or the container) |

## Connecting

| Item | Test |
|---|---|
| The form fills from a session, New empties it, `user@host:port` splits; Save and Save & Connect with a saved password; rename, key and startup in one Save | `Connect_screen_saves_and_connects` |
| A connect can be cancelled from the status line (`connect cancelled`, the form back), a black-hole `Session.ConnectAsync` is cancelled, and closing a connecting tab leaves no connection behind | `Connecting_can_be_cancelled`, `LiveTests.A_connect_to_a_black_hole_can_be_cancelled` |
| `~/.ssh/config` forwards become the app's `L/R/D` lines, every occurrence; keepalive (`0` is off), compression, agent, X11 (yes-words in any case) and SetEnv are imported; a forward it cannot express and the un-imitated keywords are noted | `SshConfigTests.Forwards_are_imported_as_the_apps_lines`, `Keepalive_compression_agent_x11_and_setenv_are_imported`, `What_the_app_will_not_imitate_is_noted`, `SessionImportTests.Ssh_config_options_reach_the_session` |
| A saved session named on the command line opens one tab and connects; startup sessions are skipped | `A_saved_session_named_on_the_command_line_connects`, `CommandLineTests` |
| One window per user: a second start with a saved name opens it in the running window and exits 0; `--new` opens the dialog; `--drawer` the drawer; no arguments only brings it forward; still one main window | `A_second_start_opens_its_session_in_the_running_window`, `A_second_start_with_new_opens_the_connection_dialog` |
| A start deletes an unpacked copy of the app in `%TEMP%\.net\Ssh.App` that no one has started for a day | `A_start_deletes_an_old_unpacked_copy_of_the_app` |
| The jump list: `Saved Sessions`, `Quick Connect` and the five latest saved sessions, newest first, their names quoted; a renamed session leaves it | `JumpListTests`, `The_taskbar_jump_list_lists_recent_sessions_and_opens_one`, `A_renamed_session_leaves_the_jump_list` |
| `ssh://user@host:port` on the command line opens an unnamed tab that connects like the form; a password in the target is refused in the message line; unknown options and bare hosts are refused | `A_target_on_the_command_line_connects_unnamed`, `Command_line_errors_end_their_tabs_without_dialogs`, `CommandLineTests` |
| After a refused connect the `Connect` action has the keyboard and retries; an asking field keeps the focus | `A_failed_connect_puts_the_keyboard_on_connect` |
| Closing tabs on frozen sockets stays responsive (each close under 1 s) and the window exits within 3 s; `DisposeAsync` yields before the network teardown | `Closing_tabs_on_dead_connections_stays_responsive`, `LiveTests.Disposing_a_session_on_a_dead_socket_returns_at_once` |
| Closing a tab while the server floods it keeps the app up, three times over (the session's output is unhooked before the terminal goes) | `Closing_a_flooding_tab_keeps_the_app_up` |
| The drawer lists folders and their counts, sessions without a folder first and `⚡` for a startup session; Open connects with the session's terminal type | `Drawer_lists_folders_and_opens_with_terminal` |
| The row menu: Open, Open in New Tab (always a tab), Edit (opens the dialog filled in, adds no tab, does not connect), Duplicate (`NAME (2)`, selected), Delete asked in the drawer's message line with Cancel the default and Escape keeping it | `Drawer_row_menu_acts` |
| Edit, Delete, Duplicate Tab and Close Tab name `F2`, `Delete`, `Ctrl+Shift+D` and `Ctrl+Shift+W`; the `dark shade` setting is saved and a menu opened after Apply is the new shade, with no restart | `Context_menus_use_the_theme_and_name_their_shortcuts` |
| Every brush and gradient in the theme takes its colour from the palette's table, Theme.xaml holds no colour literal, and every theme has every token | `ThemeTests.Every_colour_comes_from_the_palette` |
| High contrast maps every token to one of Windows' five system colours | `ThemeTests.High_contrast_maps_every_token_to_a_system_colour` |
| A press anywhere on a closed list opens it, not only on the chevron; an editable list keeps its text for typing and opens from the chevron | `ThemeTests.A_press_anywhere_on_a_closed_list_opens_it` |
| The window's one `≡` tab menu acts on the active tab: Duplicate duplicates it, Close closes it, and Enter/Escape work the keyboard | `The_tab_menu_acts_on_the_active_tab` |
| The tab menu shows only what applies: Paste and Forwards… on a connected SSH tab, Copy with a selection, Select All on a terminal, Reset Screen and Scrollback on a terminal, the tab items and About on an RDP tab, and only About when there is no tab, with 3 separators on a connected tab and no leading, trailing or doubled separator; About opens a 440-wide box with who made it, the version, the build's local date and time, the exe, the runtime and the running time, and Escape closes it | `The_tab_menu_shows_only_what_applies` |
| A pill's menu key opens the one tab menu (the same items and two separators as ≡); Duplicate Tab acts on the pill's tab without switching to it, and Forwards… makes that tab active and shows its forwards | `The_pill_menu_is_the_tab_menu` |
| The Forwards card closes when the keyboard switches tabs (Ctrl+Tab), so it never acts on a tab the user is not looking at | `The_forwards_card_closes_when_the_tab_changes` |
| The Forwards card updates a row in place when its state changes: with that row's Remove focused, the row turning `target refused` keeps the keyboard on the same Remove. Remove also disables itself while its removal runs (code only: UI Automation cannot order two clicks against the first removal's completion, so no test) | `A_forward_whose_target_refuses_says_so` |
| A saved session whose `forwards` holds a line twice shows two rows in the card (one `listening`, one `failed: …`), and the card still adds and closes after a refresh carrying the pair; opening it no longer closes the app | `A_forward_listed_twice_shows_two_rows` |
| Select All in the tab menu selects the whole buffer, history and prompt, and Ctrl+Shift+C copies it from the first line to the last | `The_tab_menu_selects_all` |
| `Ctrl`+click opens only absolute http(s) links (OSC 8 or plain text), never file/UNC/javascript/ms-*, a plain click selects, a mouse-tracking program gets a `Ctrl`+click off a link, and a `Ctrl`+click on a link opens it even there | `LinkOpenerTests`, `Ctrl_click_opens_a_link_and_nothing_else` |
| Find (`Ctrl+Shift+F` or the tab menu) shows a focused field, searches after the debounce, counts and steps matches with Enter/Shift+Enter, closes on Escape with no selection and gives the terminal the keyboard; the menu item opens it | `Find_highlights_steps_and_gives_the_keyboard_back`, `The_tab_menu_selects_all` |
| Find's keys work from any control in its bar: Tab to `Aa`, Space and Enter press it, Escape closes the bar and gives the terminal the keyboard | `Find_keys_work_from_any_control_in_the_bar` |
| Reset Screen and Scrollback empties the history, resets the character set and cursor mode, keeps the connection, says `screen reset`, and Up reaches the shell normally | `Reset_screen_and_scrollback_repairs_the_terminal`, `TerminalNativeTests.Ris_and_erase_scrollback_empty_the_history`, `TerminalBridgeTests.A_reset_is_never_inside_a_shown_chunk` |
| Field and combo edges are `FieldLine` (`#626B7D` dark, `#7A8494` light; 3.53:1 on `Input`, 3.12:1 on `Panel` — the grey shade's; light 3.78:1 / 3.28:1) when unfocused and keep the focus colour when focused | `ThemeTests.FieldLine_meets_3_to_1` |
| Light's text pairs pass AA (4.5:1; 3:1 for field edges and the scroll bar's thumb) | `ThemeTests.Light_text_pairs_pass_AA` |
| `theme` reads and writes as a word, an unknown one is dark, and resolves against Windows' light/dark, and high contrast wins | `ThemeTests.Theme_setting_reads_writes_and_resolves` |
| `theme` `light`, and `as Windows` with Windows light, paint the header, a menu and the Settings dialog in the light palette; `as Windows` follows Windows going dark with no restart; the Settings `theme` row shows the saved value, greys `dark shade` in light, and Apply of `dark` repaints the open dialog with no restart | `The_light_theme_paints_the_window_menus_and_settings` |
| With Windows in high contrast the header, a menu and the Settings dialog take Windows' colours whatever `theme` says, the theme rows are greyed with a note, and all of it follows high contrast going off and on while Settings is open | `High_contrast_paints_the_app_in_windows_colours` |
| Focus comes back after Yes, Cancel, a notice's action and a drawer answer, without stealing it from a field the action focused | `Focus_returns_after_a_question_or_a_notice` |
| Copy and Paste in the tab menu use the active terminal's selection and clipboard | `The_tab_menu_selects_all` |
| Save by typing a name into the form | `A_new_session_goes_to_the_bottom` |
| A connected tab is all terminal: nothing takes the keyboard, so a Tab key press reaches the shell (bash completes `ech`) and the focus stays in the terminal; the arrow keys, Home, End, Page Up and Page Down reach it (`ESC [ A` …, `ESC O A` in application cursor mode, Up recalls the last command) and the focus stays; the window's close question sits at the header's right end, by the caption buttons; a duplicated tab reuses the typed password from memory, does not ask, and connects | `Connected_tab_is_all_terminal_and_tab_completes` |
| A duplicated key tab shares the connection and does not ask for the passphrase (one `Connection from`, `shared with`); the reuse is never written to disk | `Duplicate_reuses_the_unlocked_key` |
| Duplicate on a connected SSH tab opens a second shell on the same connection: no login, one `Connection from`, `shared with`, and closing the first keeps it | `Duplicate_opens_a_second_shell_on_the_same_connection` |
| A shared tab's `Forwards…` is disabled with `forwards belong to <first title>` | `Duplicate_opens_a_second_shell_on_the_same_connection` |
| A refused extra shell falls back to a new connection with `new connection: …` (two `Connection from`) | `Duplicate_falls_back_to_a_new_connection_when_refused` |
| An ended SSH tab keeps its terminal and scrollback and shows Reconnect and Edit Session…; Reconnect reconnects, Edit Session… opens the dialog for that tab, and an ended background tab opens no dialog | `An_ended_tab_keeps_its_terminal_and_offers_reconnect`, `A_background_tab_ending_opens_no_dialog` |
| Closing the last connected tab leaves the empty state (`no connections`, New Connection, Saved Sessions) and the app does not quit | `Closing_the_last_tab_leaves_the_empty_state` |
| Dragging a pill reorders the tabs and the window's own order (closing picks the new neighbour); past the end it lands first or last; a drag does not select; a press on × that moves reorders nothing; a click and then a hover along the strip drags nothing; a tab closed while a pill is held ends the drag with nothing moved and the app up | `Tab_pills_reorder_by_dragging` |
| Many tabs: the pill titles shrink evenly down to 40 DIP and the strip then scrolls, keeping the active pill in view; `+` stays on screen inside the window and left of the caption buttons at 12 and 13 tabs, at 1278 × 800 and at 900 × 520 | `Many_tabs_keep_the_new_tab_button_reachable` |
| A tab's question hangs in a card under that pill and names the tab; every pill stays visible, the card is below the header and inside the window, the clicked × is not inside it, and it follows a window move; the window's own question hangs at the right under the caption buttons | `A_tab_question_hangs_under_its_pill_and_names_it` |
| Double-click a pill's × fast (build VM only, RealInput): the question opens, the tab stays, the window does not maximize; a moment later Cancel and Close work | `A_real_fast_double_click_on_a_pills_close_only_asks` |
| Double-click the header's empty part (build VM only, RealInput): the window maximizes, then restores | `A_real_double_click_on_the_caption_maximizes_and_restores` |
| Two questions wait their turn: the first stays on the card and its pill says `question open`; the second opens at once, the first shows `question waiting` and a `?` mark; the same question twice does not queue; answering the second brings the first back; cancelling both leaves the tabs and no mark | `Questions_wait_their_turn` |
| A question card hides while Settings' modal disables the window and comes back, with the same question, when Settings closes; no question shows behind the dialog | `A_question_waits_behind_a_modal_dialog` |
| A background SSH tab that prints on its normal screen marks its pill `off · new output` and shows a blue exclamation point; a quiet connected tab shows a green checkmark; the active tab stays `on` and is `off` when it is not the marked one; activating the marked tab clears it; a full-screen program's alternate-screen redraws do not mark it | `A_background_tab_shows_new_output` |
| The drawer opens from the app's icon in the header's corner over the running session (its left edge, below the header, 300 DIP wide, as tall as the content area) and closes with Escape and with the corner; the terminal has the keyboard again; `+` opens the connection dialog and adds no tab; the session keeps its size and the server sees no WINCH | `Drawer_opens_over_a_session_without_resizing_it` |
| A real click on `+` opens the connection dialog (build VM only) | `Real_input_clicks_a_button` |
| An empty user with `ask` says `login as` and waits in the user field; with `Windows user` it is saved empty | `Empty_user_asks_like_putty_and_kerberos_is_offered` |
| `kerberos`, `askUser`, fonts and the advanced options round-trip; the empty user resolves like PuTTY | `SavedSessionStoreTests` |
| Startup sessions open in their own tabs, titled by their sessions' names before they connect; the right-most tab is active and its terminal has the keyboard; Make Active picks the active tab and its terminal has the keyboard after the next start; one without a saved password waits with the `asks` state word, and its terminal takes the keyboard when the tab is shown; a right-most asking tab has the keyboard at `Password:` | `Startup_makes_the_right_most_tab_active`, `Startup_sessions_connect_in_their_own_tabs` |
| A held startup host does not block the next startup tab connecting | `Startup_does_not_wait_for_an_unreachable_host` |
| A startup tab that fails ends `failed` on its own status line with no dialog, and the other startup tabs carry on | `A_failed_startup_tab_opens_no_dialog` |
| The tab title follows the setting (name by default, user@name, host, user@host) on an open tab when saved; a typed connection shows user@host; a condensed tab font makes the title narrower | `Tab_titles_and_the_tab_font_follow_the_settings`, `TabTitlesTests` |
| Every terminal type reaches `$TERM`; `COLORTERM=truecolor` is advertised | `LiveTests` |
| A new default terminal size reaches a connected tab at once; a session's own size wins; the interface font is applied in place; a size of 99 is refused; `Ctrl`+wheel zooms | `Fonts_follow_the_settings_the_session_and_ctrl_wheel` |
| The cursor's shape (block, underline, bar) and blink are settings; Apply changes a connected tab at once: a bar is a thin line at the cell's left, an underline a line at its bottom, steady with blink off; the two rows sit inside the card on the value column; a cursor reset from the server (ESC [ 0 q) brings back the setting's cursor | `The_cursor_follows_its_setting`, `TerminalBridgeTests.A_cursor_reset_brings_back_the_settings_cursor` |
| Keyword highlighting: the four lines parse (plain words, `/…/` with spaces, an unclosed `/` as a word), make the control's list in the scheme's bright colours red/yellow/green/cyan, match whole words case ignored with a regex and a plain hit winning over an overlap, send nothing when off, and a regex .NET cannot parse is refused with `highlight red: /…/ is not a valid regex (…)` | `KeywordHighlightTests` |
| Keyword highlighting colours a whole word in the output red in a Campbell tab and not its substring `errors`, and turning Settings' `highlight` switch off removes the colour at once | `Keywords_are_coloured_in_the_output` |
| A session marked `log`, or `Log to File` ticked on a connected SSH tab, writes one plain-text file per connection in the log folder, with the login header and the stop line; escape sequences and controls are gone, a second log is a second file, an unmarked session writes none | `A_session_logs_its_output_to_a_file`, `LogTextTests.Logs_are_plain_text_with_optional_timestamps` |
| A log that reaches its size ends with `== continued in <file> ==` and continues in a new file whose header is followed by `== continued from <file> ==`; the output lines are whole and in order, and the last file ends with the stop line | `SessionLogTests.A_full_log_continues_in_a_new_file` |
| Only the app's own `.log` files older than `logKeepDays` are old enough to go, never another program's file, a non-`.log`, a subfolder's, or anything on a UNC path; 0 keeps them all | `SessionLogTests.Only_this_apps_old_logs_are_removed` |
| At start an old app log in the configured log folder is moved to the Recycle Bin, and a file the app did not write stays | `Old_logs_are_removed_at_start` |
| With `reopenTabs` on, the tabs left at close come back after the startup sessions in their order, each session once (a duplicate's second shell is not a tab), the right-most is active and all connect; with it off only the startup tabs open | `The_last_tabs_reopen_when_asked` |
| With `Send Input to All Tabs` on, typing in one connected SSH tab reaches every other one not left out (pastes through each tab's own filter), a left-out tab gets nothing, mouse/focus reports and the terminal's own answers stay home, the pills show the input mark and the status ` · input to N tabs`; leaving it out and turning sending off stop it | `Typed_input_goes_to_every_tab_not_left_out`, `TerminalBridgeTests.Only_typed_input_is_user_input` |
| The connected SSH status line leads with the host (and port when not 22) and keeps warnings and details; its HelpText carries the kex, cipher, full fingerprint, terminal type and grid, and trims with `…` at the smallest window | `Host_key_prompt_and_every_key_type`, `Minimum_window_fits_the_connect_row_and_status_line` |
| `Show Advanced`: a bad environment line is refused; zlib, keepalive, a local forward and X11 reach the server; the status line shows `zlib`, the forward, X11 and the refused variable; a Move to then Edit keeps all of it in the form | `Advanced_options_reach_the_server_and_are_kept` |
| A forward bound beyond the default is shown with its bind; the form warns `exposed beyond this machine` for a non-loopback bind, and the status lists it; a loopback alias is shown without the warning | `Forwards_beyond_loopback_are_shown_and_warned`, `PortForwardTests` |
| The session form is on one grid: every value, checkbox and note starts at the value edge, except the inline `if empty` after the user field; fields are one of three widths by what they hold (number 72, choice 200, name 336); the value column is 500, and host with port, font with size, key with `Browse…` and the forwards list end there; `if empty` shares the user field's row, right of it; no form field runs under the form's scroll bar, at 1100 × 900 and at 900 × 520; no label is clipped, also with a wider interface font (Courier New); a 60-character jump host keeps its width; the form fits 900 × 520 without sideways scrolling and with Connect in view | `The_form_fits_the_smallest_window`; the grid itself by eye |
| The connection form is a modal dialog over the window: as wide as the form grid, its scroll bar's gutter and its padding (about 695) and centred, titled like the form, with Connect/Save/Save & Connect/Cancel pinned; the main window does not take input while it is open; it follows the window's move and resize and closes with Escape, Cancel or × | `LayoutTests.The_form_is_a_dialog_over_the_window`, `The_form_is_a_dialog_over_the_window` |
| The dialog centres over the owner's real window rectangle, including a maximized owner, and the title is shown once (the form's own heading is hidden in the dialog) | `LayoutTests.The_form_is_a_dialog_over_the_window` |
| A maximized window stops at the taskbar: its bottom is the work area plus the resize border, not under the taskbar, the close button keeps its gap to the work area's edge, and the window cannot be made smaller than 900 × 520 | `The_maximized_window_stops_at_the_taskbar` |
| Settings is a modal dialog over the window, the connection dialog's width and centred, titled `settings`, with the main window taking no input; Escape closes it without saving; a posted click in the main window leaves it open | `Settings_is_a_dialog_over_the_window` |
| The Settings form is on the same grid: every value starts at the dialog's value edge, the name/choice/number widths hold, the number fields, the tab width and `Default` end at the value edge, the two copy checkboxes are a checkbox row apart and the clipboard checkbox a checkbox row below them, and no label is clipped; the Keyboard page keeps the dialog's size, its list scrolls, it is on the form grid with `Put back every key` at the value edge, and at its top, middle and bottom every label starts in the label column and is whole, and every key box runs the value column from the value edge to its end | by eye |
| The drawer's filter is a form field's height; its actions are one row under the launch card on the card's edges (`New Connection` filling the width, then `⋯`), one height, and `⋯` opens New Folder, Import…, Export… and Settings | by eye |
| Import and Export are on the form's grid: the source (name) and folder (choice) start at the sheet's value edge, the export passwords box, its `passwords` label and the note do too, the two passphrase boxes are choice-wide from that edge, and the table header has no bright pixel (no white resize handle) | by eye |
| On an ended SSH tab the tab menu keeps every item in its order, greys what needs a connection (`Send Command` included) and opens below the header, not over the tabs; the resize grip sizes the window from its bottom-right corner, the status line left of it is the window's own, and it is gone while the window is maximized. The header's sizes (40 high, 32 px tabs, `+` and `≡`) are checked by eye | `An_ended_tab_greys_its_menu_and_the_grip_resizes` |
| More tabs than fit: `‹` `›` appear between the pills and `+`, left of `≡`; the arrows walk the strip to either end, each dimmed there but still enabled (a disabled arrow passed a double-click to the header, which maximized the window), and none of the four buttons moves | `Many_tabs_scroll_with_fixed_arrows` |
| A background startup tab prepares its terminal while selected, then connects while the right-most tab is active; two key-auth startup tabs both connect | `Background_startup_tabs_connect` |
| A saved password or key refused on an opened (drawer) session asks in the terminal, with pill `asks` and no dialog; the typed password connects | `A_refused_saved_password_on_open_asks_in_the_terminal`, `A_refused_key_on_open_asks_the_password_in_the_terminal` |
| An opened session whose jump names a missing session ends `failed` with `jump host … is not a saved session` on the status line and no dialog | `A_jump_that_is_not_saved_says_so_on_open` |
| The dialog's Cancel on a reconnect closes it and keeps the ended tab (links and terminal output); a late login is disposed when it completes and never reconnects | `Cancel_stops_a_reconnect_from_edit_session` |
| `r` after `exit` reconnects in the same tab; `r` for a typed password after exit asks in the terminal, no dialog | `An_ended_tab_keeps_its_terminal_and_offers_reconnect`, `R_after_exit_asks_its_password_in_the_terminal` |
| The drawer's launch card names its program (`Launch Command Prompt (cmd.exe)`); its `Edit…` sets the program in the `local program` box, its ▾ lists the shells with the card's ticked and `Edit…`, one click runs it in a new tab, a paste reaches it, and the tab's Edit Session… shows the box; the tab is named after the program, shows `running · cmd` with ` · bundled ConPTY` in the tooltip, offers no Forwards…, Files, Send Input to All Tabs or Leave This Tab Out, reports `ended · cmd exited with code 3` with **Restart**, and `r` starts it again; typed `ö€` echoes back and Ctrl+C stops a `ping -t`; the box's font row refuses a size of 99 (`font size must be 6–36`), saves 20 and the running tab redraws with fewer columns | `A_local_tab_runs_a_program_and_restarts_after_it_exits` |
| A tab is made by Connect, not by +: Connect adds the tab and closes the dialog; a failed Connect keeps it; Cancel removes a tab that never connected and keeps one with history; with no tabs the window shows `no connections`, New Connection and Saved Sessions | `Connect_from_the_dialog_adds_the_tab_and_closes_it`, `A_failed_connect_keeps_the_dialog_and_cancel_removes_the_tab`, `A_new_tab_opens_the_drawer_as_a_launcher`, `Cancel_stops_a_reconnect_from_edit_session` |
| With agent forwarding off in Settings the form shows only `agent forwarding is off in Settings`; allowing it shows `forward agent` at once, and `every key in the agent` one box in under it, greyed until `forward agent` is on | `Agent_options_hide_with_the_switch_and_grey_under_forward_agent` |
| The rdp options are on the same grid, one form row apart, and switching ssh → rdp → ssh keeps every value at the value edge (the shared user row excepted) with no rows overlapping | by eye |
| Every forward is a row in the form under `ports`, with its sentence and its OpenSSH line (the nine shapes: L/R/D, loopback and exposed bind, loopback and reached target, IPv6); a session without forwards says `none`; an invalid line is refused by the editor, shows the parse error, adds no row, and Cancel keeps the form | `The_form_lists_its_forwards`, `PortForwardTests.Describe_reads_each_forward_in_plain_words` |
| `Edit forwards…` opens the one editor as a page of the dialog on a working copy: the title is `forwards · <session>`, one dialog only, the rows have no Open in browser, Cancel and Escape keep the form's list, Done copies it back, a second forward on the same listen endpoint is refused, and Save writes the three lines | `Edit_forwards_opens_the_editor_in_the_dialog` |
| The editor's rows keep every Remove inside the list, the list never scrolls sideways, each add label fits its column, and the target and the whole line end at the same right edge | by eye |
| The editor keeps its buttons reachable at the smallest window: six forwards make the card taller than the dialog, so the card scrolls, `Done` comes into view and applies all six | `The_forwards_editor_keeps_its_buttons_at_the_smallest_window` |
| A connection through a forward whose target refuses says `fwd L <port>: target refused` once in the status line, however many connections fail, with the reason in the tooltip; a later good connection clears it | `A_forward_whose_target_refuses_says_so`, `LiveTests.A_refused_target_is_named_and_cleared_by_a_good_connection`, `LiveTests.Many_refused_connections_name_the_forward_once` |
| The Forwards card adds a local forward from the direction, port and target fields, shows its line and sentence before Add and `listening` after, carries traffic, opens `http://localhost:<port>/` through the link opener, removes it (the row and listener go, the status line follows) and disables Add when the session ends | `The_forwards_card_adds_removes_and_opens` |
| Save to session replaces only that session's `forwards` in `sessions.json`; an `environment` edited on disk meanwhile and every other session stay as they were, and the card then hides Save and the unsaved note | `Save_to_session_writes_only_the_forwards` |
| A duplicated tab with its own connection starts with the original's live set but still says `changes are for this tab only` against what the saved session holds on disk, and offers Save | `A_duplicated_tab_keeps_its_unsaved_note` |
| A form-typed tab offers no Save to session after a change but says `changes are for this tab only` | `The_forwards_card_adds_removes_and_opens` |
| A reconnect restarts the tab's live set (not the saved one), starts with no refusal, and the new forward carries traffic; the form shows that set after a disconnect, and an edit made there before Connect wins | `A_reconnect_restarts_the_tabs_set`, `LiveTests.A_local_forward_added_while_connected_carries_traffic_and_removing_closes_it`, `LiveTests.A_remote_forward_added_while_connected_reaches_here`, `LiveTests.Adding_a_taken_port_is_refused_and_changes_nothing` |
| A local and a remote forward may use the same port number: L listens here, R on the server, so neither refuses the other | `LiveTests.A_local_and_a_remote_forward_may_use_the_same_port_number` |
| The import sheet opens before scanning; an oversized SecureCRT file is skipped with one note | `SecureCRT_skips_an_oversized_file`; sheet-first timing manual/next round |
| A fatal crash writes one report and exits 3; the next start shows the notice once; no password is in the report; a settings file with a bad value shows the settings notice at the start, is kept as `settings.json.bad`, and the rest of it is in use | `A_crash_writes_a_report_and_the_next_start_says_so`, `CrashReportTests` |
| A session or a folder delete offers `Undo` in the message line; Undo restores the session in its folder and place, or the folder with its sessions; the saved password stays until the offer ends (then it is removed), and hiding the drawer ends it; a file changed since the delete says `saved sessions changed · nothing to undo`; a failed Undo removes the saved password | `A_deleted_session_can_be_brought_back`, `SavedPasswordsTests.A_failed_undo_forgets_the_deleted_sessions_password` |
| The control's full-screen requests (DISPID 8/9) raise their events once and DISPIDs 5/6/8/9 write `enter-full-screen`/`leave-full-screen`/`request-go-full-screen`/`request-leave-full-screen` | `RdpEventsTests.Full_screen_requests_are_delivered` |
| With `viewer` set to `C:\Tools\look.exe`, F3 on a server file copies `note.txt` to a folder under `SSH_VIEW_DIR` and starts the program with that copy as its one argument (the seam line), reads `view-me`, says `viewing note.txt in look.exe`, and opens no internal viewer; F3 on this PC's `run.bat` passes its own path, never runs it | `The_viewer_setting_opens_a_program` |
| F3 on a server file opens it in the same viewer over the tab's own SFTP channel: the 17 B cp437 art shows as `██▓▒░ ──`/`scene`, E cycles 1252/utf-8/cp437, Escape leaves the row selected, a 300-line file's End shows `line-300` and 100 %, Home returns, Q closes, and a 40 MB file with no line break opens at once and reaches 100 % with End | `F3_views_a_file_in_the_file_tab` |
| F3 on a file in this PC's pane opens the viewer over the panes and the command line; the cp437 art is `██▓▒░ ──`/`scene`, the status names the file, 17 B, 100 %, cp437 and wrap off; it covers the panes, stays inside the window and follows a resize and a move; Esc restores the panes, the selection and the pane's keyboard; `local-ok` shows and Q closes; a folder says `only a file can be viewed`; the row menu's View opens it and F3 closes it | `The_viewer_covers_the_panes_and_follows_the_window` |
| The viewer's encoding comes from the first 64 KiB (BOM, valid UTF-8, `.nfo`/`.diz` 437, else 1252); every cp437 byte has its character; wrap defaults off for `.nfo`/`.diz`; `e` cycles UTF-8 → cp437 → 1252; the status names the file, size, per cent, encoding and wrap | `ViewerTextTests.Code_page_437_has_a_character_for_every_byte`, `ViewerTextTests.The_encoding_is_read_from_the_first_bytes` |
| Lines end at CR, LF or CRLF (tabs expand, 0x1A in cp437 is `→`), wrap at the column count or break at 4,096 characters, an unfinished line is not shown, and a line start is looked for in the last 64 KiB | `ViewerTextTests.Lines_break_and_wrap_at_an_offset` |
| The block and box-drawing glyphs reach their cell's edges at 100 %, 125 % and 150 % with whole-pixel shapes, shades carry 0.25/0.5/0.75 opacity, and every U+2500–256C/U+2580–2593 shape stays inside its cell | `BlockGlyphsTests.Blocks_and_lines_reach_their_cells_edges` |
| A sessions file that does not load offers `Use Backup` when the backup loads; it keeps the bad file as `sessions.json.bad`, the backup becomes the file, and the message says so | `A_bad_sessions_file_offers_its_backup` |
| Every save keeps the file before it as `sessions.json.bak`, and a file that did not load is never kept as the backup | `SavedSessionStoreTests.Every_save_keeps_the_file_before_it`, `SavedSessionStoreTests.A_backup_replaces_a_file_that_does_not_load` |
| `sessions.json` is parsed once per path and again only when its size or time changes; every reader that only reads shares the result, while a write through any store is seen at the next read | `SavedSessionStoreTests.Version_2_round_trips_every_field` |
| `auth`, `protocol` and RDP `audio`/`keys` outside their values (a number included) refuse the session; `startupActive` stays on one startup session, the first in startup order | `SessionValidationTests.Enum_values_must_be_named_values`, `SavedSessionStoreTests.Startup_active_is_one_startup_session` |
| Full Screen on a connected RDP tab covers the monitor (window, remote surface, remote size rounded to 4), hides the header and status line, shows the 520 × 28 strip with title/status/pin/exit, exits back to the same bounds and remote size, survives a maximised round trip, is absent for an SSH tab, and closing in full screen saves the normal bounds and `Maximized`/`RdpStripPinned` | `Rdp_full_screen_covers_the_monitor_and_the_strip_leaves_it` |
| Full screen leaves on minimise (back to the same bounds) and on the remote session ending (the ended card and its Reconnect, no strip) | `Rdp_full_screen_ends_with_the_tab` |
| Full Screen on the Windows host resizes the remote desktop in place to the monitor (rounded to 4) and back, with no reconnect; with `keys = fullScreen`, full screen starts `keys hook on`, the seam's Win+R sends `keys sent LWin R` and opens the remote Run dialog (a pixel check of its area), Escape closes it, and leaving full screen says `keys hook off left full screen` and sends nothing from a later seam | `Full_screen_resizes_the_remote_desktop_to_the_monitor` |
| Ctrl+Alt+Break into the remote desktop enters the monitor-sized full screen, and a second press leaves it; the trace has both requests | `The_full_screen_hotkey_asks_the_app` |
| The first start offers what one import source can import, on that source, once (`ImportOffered`), and Escape imports nothing | `Import_from_putty`, `Import_from_securecrt` |
| A session's colour is a 2 × 14 mark before the name on its pill and after the name in its drawer row; it is set in the form and from the row's menu, a folder's from its menu; a folder's colour reaches its sessions and an open tab, and a session's own colour wins | `Edit_from_the_drawer_saves_through_the_form` |
| A saved command is sent from the tab menu with Enter, merges the session's then the app's, follows Send Input to All Tabs and is disabled when the tab is not connected; Edit Commands opens its own Settings page | `Saved_commands_are_sent_from_the_tab_menu` |
| A jump host may have its own jump host: the status line names the chain, there is one connection per hop and the target, the server's key is trusted once, and a loop is refused at open with nothing connected; a `ProxyJump` chain is imported only when each hop names the one before it; a chain of four is the most | `A_jump_host_may_have_its_own_jump_host`, `SshConfigTests.Only_a_single_alias_proxy_jump_is_imported`, `SavedSessionStoreTests.Field_limits_and_rules_are_enforced` |
| With `reopenTabs` off and tabs in `tabs.json`, the crash notice says `N tabs were open` (`1 tab was open`) with `Reopen N Tabs` (`Reopen 1 Tab`) and `Open Folder`, no Cancel; Reopen opens each recorded tab once, to the right of the start's own, and no empty form; the same report is offered once | `A_crash_offers_to_reopen_its_tabs` |
| An export with more than 1,000,000 PBKDF2 iterations is refused before deriving; exactly 1,000,000 still decrypts | `An_iteration_count_over_the_ceiling_is_refused_before_deriving`, `The_ceiling_itself_still_decrypts` |
| Scrollback defaults to 10,000, refuses 999 and 32,001 with the exact message, accepts 1,000/32,000, a stored 50,000 or 100,000 loads as 32,000 with the other settings kept, and a new tab keeps only its 2,000-line tail while an old tab keeps 10,000 | `Scrollback_defaults_to_ten_thousand_and_has_bounds`, `A_stored_scrollback_above_the_cap_loads_as_the_cap`, `Scrollback_round_trips_and_absent_means_ten_thousand`, `The_scrollback_follows_the_setting` |
| A double-click selects at the app's delimiters and the selection stays on screen after copy; a double-click drag snaps word by word; a click that drifts no more than the click drift setting (5 px by default) leaves the clipboard alone, and a larger drift copies; a Shift+drag stays selected; delimiter changes reach open tabs | `A_double_click_leaves_the_word_selected`, `The_click_drift_setting_decides_when_a_move_is_a_drag`, `The_click_drift_setting_decides_when_a_move_is_a_drag`; wide characters manual |
| Pasting from the keyboard or Shift+Insert jumps to the bottom; the position comes from the wrapper's scrollbar; setting it off keeps the view | `Input_scrolls_back_to_the_bottom_unless_turned_off` |
| A paste in the alternate screen is harmless | `Input_scrolls_back_to_the_bottom_unless_turned_off` |
| Agent forwarding needs the global switch; off means the boxes hidden, the warning, and no forwarded agent; on means one scoped key | `Agent_forwarding_needs_the_global_switch`, `Agent_options_hide_with_the_switch_and_grey_under_forward_agent`, `The_agent_logs_in_without_a_key_file_or_password` |
| Compression negotiates `zlib@openssh.com` and 200 000 lines arrive intact; off unless asked | `LiveTests.Compression_negotiates_zlib_and_output_survives` |
| Environment variables are sent after `COLORTERM`; refused names are reported | `LiveTests.Environment_is_sent_and_refusals_are_named` |
| Local and SOCKS5 forwards reach the server side; a remote forward brings a connection back; a taken port is named and the session stays | `LiveTests` (`Local_and_dynamic_…`, `A_remote_forward_…`, `A_forward_that_cannot_listen_…`) |
| Forward lines parse as OpenSSH writes them; bad ones are refused | `PortForwardTests` |
| SOCKS5 and SOCKS4 proxies carry the connection, and known_hosts gets the target's name; an HTTP proxy with Basic auth carries it and a wrong password is named and not retried; an unreachable proxy is named and retryable; with a jump host (one hop or a chain) the proxy and its password carry the nearest hop | `LiveTests` (`A_socks_proxy_carries_the_connection`, `An_http_proxy_with_a_password_…`, `An_unreachable_proxy_is_named_and_retryable`, `A_proxy_with_a_password_carries_the_nearest_jump_host`) |
| Proxy lines parse; a password is never accepted in the URL | `ProxySettingTests` |
| A proxy with a user asks for its password; Save & Connect goes through it, keeps the password only in Credential Manager, and the next connect uses it | `A_proxy_with_a_password_connects_and_keeps_it_in_credential_manager` |
| A jump host carries the connection; both host keys are asked for, each under its own name, and known_hosts gets the target, not the tunnel | `LiveTests.A_jump_host_carries_the_connection_and_both_host_keys_are_checked` |
| A target the jump host cannot reach is named and retried; a refused jump login is named and not retried; a `JumpHost` with no passphrase asker says it cannot ask (the tab sets one, so an SSH tab asks) | `LiveTests` (`A_target_the_jump_host_cannot_reach_…`, `A_refused_jump_host_login_…`, `An_encrypted_jump_key_…`) |
| A jump host is another saved session: a key, Kerberos or a saved password connects without asking; a password jump without one is usable and the tab asks; a jump with no user is refused; never itself | `SavedPasswordsTests.A_jump_host_is_a_session_that_connects_without_asking`, `SavedPasswordsTests.A_password_jump_without_a_saved_password_is_usable` |
| The form lists every other saved session as a jump host; connecting asks once per host key and shows `via jump hop`; `jump` is saved | `A_jump_host_is_another_saved_session` |
| A password jump host without a saved password asks in the tab's terminal first, with its own header and `Password:`; the typed password is not in the scrollback, is never offered for saving, and the tab connects `via jump hop` | `A_jump_host_asks_its_password_in_the_terminal` |
| In a jump chain every hop asks its own login in the terminal, nearest first; the tab connects `via jump outer → mid` | `Every_hop_of_a_jump_chain_asks_its_own_login` |
| A wrong jump password says `Access denied` and asks again; three end the tab `disconnected · login failed` with Reconnect, and the target is never contacted | `A_wrong_jump_password_asks_again_and_three_end_the_tab` |
| Escape at the jump host's question prints `^C` and ends the tab `disconnected · login cancelled` with Reconnect; only the jump asked | `A_jump_host_asks_its_password_in_the_terminal` |
| Duplicate reuses the jump host's typed password; the copy connects without asking for it | `Duplicate_reuses_the_jump_password` |
| `ProxyJump` with one alias is imported as the jump host; chains, `user@host:port` and `none` are not | `SshConfigTests.Only_a_single_alias_proxy_jump_is_imported` |
| A proxy password stays while a session uses that proxy and is forgotten after | `SavedPasswordsTests.A_proxy_password_stays_while_a_session_uses_that_proxy` |
| A cut connection keeps the scrollback and reconnects on the saved schedule (5 s, 15 s, 30 s, then every 60 s; the test sets 1 s and 3 s): the status line counts the attempt and its next delay, the pill says `retrying`, and after the give-up time `[could not reconnect for …]` with Reconnect / Edit Session…; with `reconnect automatically` off a loss says `press r to reconnect` and nothing retries until `r`; `exit` keeps the terminal and shows the same links | `A_lost_connection_retries_then_waits_for_r` |
| A cut connection is a loss and `exit` is not; a terminal handler failure ends the tab and is not retried; an unreachable server is retryable and a refused password is not | `LiveTests` (`Closed_says_whether_…`, `A_terminal_handler_failure_ends_the_session`, `A_refused_port_is_retryable_…`) |
| A password session waits for `r`, which asks for the password in the terminal; the others stay closed | `Five_tabs_and_a_server_going_away` |
| Reconnect All in the tab menu reconnects every tab that shows Reconnect (two typed-password tabs ask again from one click) and is greyed when none does; an ended SSH tab's menu lists it | `Five_tabs_and_a_server_going_away`, `An_ended_tab_greys_its_menu_and_the_grip_resizes` |
| A lost session with a typed passphrase asks for the passphrase in its terminal; a typed proxy password asks `Password for proxy …` there | `Reconnect_asks_for_the_passphrase`, `Reconnect_asks_for_the_proxy_password` |
| An RDP session opened outside the form with no stored password asks in a centred dialog: the target, `User` pre-filled, `Password` focused, `save password`, Connect/Cancel at the bottom right on one row and inside the dialog; an empty Connect says `enter the password` and keeps the dialog; the assumed logon keeps the save pending (`password not saved yet…`), xrdp never confirms and stores nothing even after the tab closes, and on a Windows host the password is stored only after `OnLoginComplete` | `An_rdp_session_asks_its_password_in_a_dialog`, `WindowsRdpTests.A_dialog_password_is_saved_after_the_logon_completes` (Windows VM) |
| Cancel in the RDP dialog ends the tab with `login cancelled` and Reconnect asks again; Escape ends it the same way, and Edit Session… opens the form | `A_background_rdp_tab_asks_when_shown`, `Duplicate_tab_of_an_rdp_tab` |
| RDP from the form: the protocol shows the RDP settings and hides the SSH fields, port 22 becomes 3389 only while it is the default, an empty user asks `login as`, the password is asked and saved under `rdp:user@host:port`, never the SSH target; an unsaved form never uses the stored credential | `Rdp_form_asks_and_an_unsaved_form_keeps_its_credential` |
| An RDP connection to a closed port shows the control's description with a `failed` pill, keeps the dialog and re-enables Connect | `Rdp_a_refused_connection_says_why` |
| RDP clipboard/printers/audio/keys round-trip through the form | `Rdp_settings_are_saved_from_the_form` |
| A resize or disconnect description asked of an RDP control that was never created returns its fallback instead of throwing | `RdpControlTests.A_control_that_is_not_created_does_not_throw_from_resize_or_describe` |
| An RDP tab fits the tab: the status size is even, at least 200 and matches the remote display; a resize changes both; it shows no activity mark; closing it, the only tab, asks and leaves the empty state, the app up | `Rdp_opens_a_saved_session_and_fits_the_tab` |
| A window resized while an RDP tab is still connecting (the certificate question is up) is fitted once the desktop connects, in place, and the remote display matches | `Rdp_a_resize_while_connecting_is_fitted_once_connected` |
| An RDP tab through an SSH jump: the jump's host key is checked first (asked in the tab's RDP host-key page if unknown), then the server's certificate is read through the tunnel and the first one asks `… · trust it?` in the header (pinned in `rdp_known_hosts`; a changed one asks `Replace`, and Cancel ends `certificate changed · not connecting`); the status ends `via modern (:port)` without `certificate not verified`; closing the tab closes the tunnel | `Rdp_through_an_ssh_session` |
| An RDP tab's unknown jump-host key is asked in its own dialog, not a system box: the authenticity line, Cancel the default and focused, `Accept and save`/`Cancel` on one row at the bottom right, declining writes nothing and ends `host key for … was not trusted`, Reconnect asks again, accepting writes one `known_hosts` line | `An_rdp_tab_asks_its_jump_host_key_in_its_dialog` |
| A background RDP tab whose jump host asks waits with `asks` on its pill and opens the key page only when it is shown | `A_background_rdp_tab_waits_with_its_jump_host_key` |
| An RDP tab connected from its own form through a jump host gets the jump host's key and password pages over the form (the form steps aside for each) and connects | `An_rdp_tab_connected_from_its_form_asks_its_jump_host_over_it` |
| A jump host that logs in but refuses the tunnel to the RDP target: the tab says what the jump host said, not the control's `can't connect` | `An_rdp_tab_says_why_its_jump_host_refused_the_tunnel` |
| An RDP tab's jump host with no saved password asks in its dialog first: the target line names the jump, the user is fixed, the password focused, no save box; Connect returns it and the tab connects through the tunnel; Cancel ends the tab `login cancelled` | `An_rdp_tab_asks_its_jump_host_before_itself` |
| An RDP tab through a jump chain asks each hop's password in its dialog, nearest first, then the target; one SSH connection per hop | `An_rdp_tab_asks_every_hop_of_its_jump_chain` |
| A key used in one session is offered in every session's list, and a picked file too, the chosen key staying | `A_key_used_in_one_session_is_offered_in_another`, `KeyChoicesTests.The_list_has_every_key_in_use_once` |
| An RDP tab's jump host with an encrypted key asks its passphrase in the RDP dialog; a wrong one asks again; Cancel ends the tab | `An_rdp_tab_asks_its_jump_hosts_passphrase_in_its_dialog` |
| An RDP tab asks its jump host before its own login; the tunnel is kept for the target's dialog, reused only for the same computer and jump login, and ends when it is cancelled | `An_rdp_tab_asks_its_jump_host_before_itself`, `Cancelling_the_target_login_closes_the_jump_tunnel`, `RdpTunnelForTests` |
| An RDP jump that is not an SSH session is refused before any connect; a password jump asks in the dialog | `An_rdp_jump_must_be_an_ssh_session` |
| A connected SSH tab's `Files (SFTP)` opens `files · <title>` beside it on the same connection (one `Connection from`); the server's folder opens by path, Enter/Backspace work, `Files (SFTP)` again selects the one file tab, closing the terminal keeps the server's pane working, and the file tab closes without a question | `Files_opens_beside_the_terminal` |
| A server without SFTP opens no file tab and shows `<title>: the server does not offer file transfer (SFTP)` as a notice with one action | `A_server_without_sftp_gets_a_notice` |
| At 900 × 520 the panes are equally wide, 8 apart, every list, path field, key button and the name field is inside the window, neither list scrolls sideways, a 60-character name does not push the columns out, and the server's headings are `name`, `size`, `permissions`, `owner`, `group`, `changed` at 1280 wide, with `owner` and `group` gone at 900 | `The_file_panes_line_up` |
| 20,000 files: a re-read while the folder is opening still shows it; a re-read with all 20,000 selected keeps them selected, shows a new file unselected, and every answer the window gives meanwhile takes under 1 s; while `ls big` runs, every answer the window gives takes under 1 s; closing the tab stops a running `rm` (the files stop being removed, no question, the terminal still answers `echo`) | `A_big_folder_stays_usable` |
| A file tab whose terminal drops says `connection lost · waiting for <title> to reconnect` and comes back connected in the same folder; F4 with no editor set opens a server `.txt` as Windows has it and a server `.bat` with its edit action or Notepad, never by running it | `A_file_tab_waits_for_its_terminal` |
| With no editor set, a type Windows would run is edited (its `edit` action, else Notepad) and every other type opens as Windows has it; `.bat`, `.cmd`, `.exe`, `.js`, `.vbs`, `.lnk` and `.msi` count as runnable on this PC, `.txt`, `.log`, `.conf`, `.json` and `.sh` do not | `EditorLauncherTests` |
| F5 copies the selected file both ways (`1 copied`, the bytes, the receiving list shows it); a file another program makes in this PC's folder shows without Ctrl+R, and one the shell makes on the server shows when the file tab is shown again; a copy that would replace a file asks with `Overwrite`, `Skip`, `Overwrite All`, `Skip All`, `Overwrite Older` and `Cancel` on one row under the text; Skip says `1 skipped (already there)`, and Overwrite copies the bytes the server has then; Overwrite Older copies a folder's newer file and skips the older as `1 copied · 1 skipped (not newer)` | `F5_copies_both_ways` |
| `Overwrite Older` replaces a file there only when the one copied is more than 2 s newer; 2 s, the same time, an older file and the same instant in local time are not newer, and the summary counts them as `not newer` | `FileRulesTests.Overwrite_older_replaces_only_a_newer_file` |
| F7 makes a folder and F2 renames it; an existing name says `old: already there`; F8 asks (`delete old and everything in it from <host>? it cannot be undone`) under the file tab's pill; a changed selection says `the selection changed · nothing deleted`; Delete says `1 deleted`; F6 moves (`1 moved`); the right-click menu's New Folder opens the name field; a cancelled Save and Close keeps the file tab open, and the next close question also offers `Close Without Saving`, which closes and lists the edit for the next start; logoff leaves `<N> edits were not saved to the server` with `Open Folder` for the next start; the window's close question asks about an unsent edit and its Save and Close uploads it | `The_file_keys_work` |
| A file deleted here is in the Recycle Bin (`System.Recycle.DeletedFrom`), not gone | `A_deleted_file_is_in_the_recycle_bin` |
| A move leaves a skipped file and a changed original (counted as copied, not moved), and deletes folders and links without following them; a link that replaced a folder is skipped by a move and removed by a delete, and a name Windows cannot hold is skipped for a copy, a move and a delete | `Moving_and_deleting` |
| Dragging two server rows here copies both; Shift moves; a FileDrop from another window with Shift still copies; Ctrl+click adds a row and Shift+click takes the range (`a`, Ctrl+`c` → exactly `a` and `c`; Shift+`e` → exactly `c`, `d`, `e`); dragging rows out to an Explorer window copies the server's files (a folder too) and this PC's, the originals kept, its replace question leaves shh usable, and while an 800 MB file is read the tab says `copying` and closing it asks (Cancel keeps it) | `Files_drag_between_the_panes` (RealInput; not run here) |
| The server's files as Windows' virtual files: before the drop only the dragged rows, after it everything inside the folders (links skipped, Windows names refused, case duplicates skipped, a folder that cannot be read skipped with its contents); the bytes are the server's; a file cut short or a dropped connection fails the read rather than ending it whole | `Dragging_out_gives_the_files` |
| A running copy puts `copying` on the pill, the terminal still echoes while it runs, Ctrl+Shift+W asks `stop the copy and close files · <title>?` (Cancel keeps it), and × ends it `stopped` with the local folder empty | `Closing_during_a_copy_asks` |
| A typed copy from the command line puts `copying` on the pill too, and Ctrl+Shift+W asks `stop the copy and close …?`; Cancel keeps it | `Closing_during_a_typed_copy_asks` |
| The file browser's rules: folders first, Windows names, sizes, time left, the copy pace, what a file tab does next, the window's close question | `FileRulesTests` |
| A copied folder's bytes and changed times both ways, its 60 small files several at once and each whole; a small file takes its start from its listing and is copied again when that listing is old; what is skipped (existing, Windows names, links, pipes); a planted `.shh-part` link is not followed; a cut or stopped copy leaves nothing; typing stays under 600 ms; a copy whose size is unknown reports at most once per 200 ms plus two | `A_folder_copies_both_ways`, `Copying_skips_what_it_must`, `A_planted_part_file_is_not_followed`, `A_cut_copy_leaves_no_whole_file`, `A_stopped_copy_leaves_nothing`, `Typing_stays_quick_during_a_copy`, `A_small_download_takes_its_start_from_the_listing` |
| A batch with a folder counts its whole tree beside the copy and, once the listing ends, shows `file 37 of 412 · 1.2 GB of 3.4 GB · 2 min left`; the total never shows below what is copied (and then no time left), the number never passes the count, and the total arrives mid-copy both ways | `FileRulesTests.The_copy_line_counts_the_whole_batch`, `A_folder_copies_both_ways` |
| Terminal reads are 32 KiB, so each read's string stays under the large-object threshold; measured against 64 KiB with alternating runs, throughput and client CPU are the same within the runs' spread and gen 2 collections fall from 73 to 1 (WSL machine) and 117 to 4 (build VM), for 10 to 35 MB more peak memory | `Benchmarks.Terminal_this_app` (`SSH_BENCH=1` and `SSH_BENCH_READ_AB=1`; measured, not part of the suite) |
| SFTP on the tab's own connection: one `Connection from`, the borrowed client leaves it open, the server's folder lists with kinds and sizes, the files outlive the terminal, a server without SFTP and a full connection are refused, a junction is a link, and the top is the drives | `An_sftp_client_borrows_the_connection`, `The_server_side_lists_a_folder`, `Files_outlive_the_terminal`, `A_server_without_sftp_says_so`, `A_full_connection_refuses_files`, `LocalFilesTests` |
| The command line and the panes agree: `cd` moves the server's pane and the prompt, the pane's folder moves the prompt, `lcd` moves this PC, a typed `put` copies and its row appears, Up+Enter copies again, `rm` removes the row, `exit` closes the tab | `The_command_line_and_the_panes_agree` |
| The command line's keys: Tab completes `cd sub/`, F5 copies from it, Ctrl+Up goes to the pane last used and Ctrl+Down back, Ctrl+C drops the typed line | `The_command_lines_keys` |
| The command line's row: inside the window, at least 108 high, below the keys, above the status, 6 px wider than the panes on each side | `The_file_panes_line_up` |
| A pane is the one in use only after a key or a click; Insert marks and moves down, also from a row the arrows selected; a re-read keeps the row and the arrows go on from it; Shift+Down and Shift+Up extend and shrink the selection, and Down then leaves one row; the window's close question counts terminal tabs | `The_arrows_go_on_from_the_row`, `Closing_during_a_copy_asks` |
| The queue: Stop empties it, a later Add still runs, batches have their own reports, a typed copy overwrites (the server keeps its mode), CloseAsync cleans up, a folder name cannot leave its target, a refused write ends its copy, one failure does not end the folder | `A_stopped_queue_is_empty`, `Two_batches_have_their_own_reports`, `A_typed_copy_replaces`, `Closing_a_queue_cleans_up`, `A_folder_cannot_leave_its_target`, `A_full_disk_ends_the_copy`, `One_failure_does_not_end_the_folder` |
| The commands: listings and moving, safe names, get/put both ways, `rm` never follows a link and refuses the folder you are in, names and rights, Tab completion | `Commands_list_and_move`, `Names_cannot_move_the_cursor`, `Get_and_put`, `Rm_never_follows_a_link`, `Rm_refuses_the_folder_you_are_in`, `Changing_names_and_rights`, `Tab_completes` |
| The command line's words and wildcards, the editor's keys, history, paste and one-row drawing, and a refused upload write | `FileWordsTests`, `LineEditorTests`, `PacedStreamTests` |
| Every typed path keeps its root (`/shh-root-*` stays at the root, `C:\Win*` on C:); `rm` refuses the folder you are in through a link; `get *.log` copies every match; local names ignore case; a slash target must be a folder; the drives are refused | `A_path_keeps_its_root`, `Rm_refuses_the_folder_you_are_in`, `Get_and_put` |
| Options combine and an unknown one is refused; the listings are sorted with aligned details; a link to a folder lists the folder; `rm` goes on after a failure and says `stopped` once; completion keeps the typed folder | `Commands_list_and_move`, `Rm_goes_on_after_a_failure`, `A_stopped_rm_says_so_once`, `Tab_completes` |
| A copy added as the queue ends arrives; a locked file leaves no part; a `put` that may not write keeps its reason | `Copies_added_one_after_another_all_arrive`, `A_locked_file_leaves_no_part` |
| The keyboard is in the server's pane when Files opens and in the command line after Ctrl+Tab there and back; a new folder starts fresh; the arrows keep the marks | `The_keyboard_stays_where_it_was`, `The_arrows_go_on_from_the_row` |
| The editor keeps the command above its output, a print keeps the line, Ctrl+C while busy, two commands typed ahead, nothing printed is obeyed, unknown keys do nothing | `LineEditorTests` |
| A key's action on the command line (V, Tab, the arrows, Enter, F5, with modifiers), and a file command's changed key (copy on F3 leaves F5 to nothing) | `ConsoleKeysTests` |
| A lost connection is said once, not per file | `A_lost_connection_is_said_once` |
| A dropped RDP connection either comes back at `connected · rdp · …` or ends `failed` within the control's budget; it never stays on `reconnecting`, and the app stays up | `Rdp_a_dropped_connection_never_hangs_on_reconnecting` |
| Reconnect on a failed RDP tab makes one attempt: no timed retries and no `reconnecting` wording, and the ended card's cause check connects once and sends nothing | `Rdp_reconnect_tries_once` |
| A remote log-off ends the RDP tab `closed` (grey message), not `failed`, and the terminal stays with Reconnect / Edit Session… | `Rdp_a_remote_log_off_closes_the_tab_quietly` |
| A dropped SSH tunnel ends its RDP tab `failed` within 20 s as `jump host modern: …` (the jump client's last error), with at most one `disconnected reason=` in the trace after the kill, and closes the local port | `Rdp_a_dropped_tunnel_ends_the_tab_and_closes_its_port` |
| An ended RDP tab shows why in a card in the middle of its area, with Reconnect and Edit session; at the smallest window the card, its reason and both buttons stay inside the tab area and the buttons do not overlap; Escape leaves only the card (the status-line buttons stay); reopening the session shows its own card; an SSH tab has none | `The_rdp_ended_card_fits`, `Rdp_a_dropped_tunnel_ends_the_tab_and_closes_its_port`, `A_session_with_no_user_asks_the_user_name_in_the_terminal` |
| A `DOMAIN\user` RDP session finds its saved password (`rdp:DOMAIN\user@host:port`) and connects without asking | `An_rdp_domain_user_uses_its_saved_password` |
| A `DOMAIN\user` RDP startup session connects without asking | `An_rdp_domain_startup_session_connects_without_asking` |
| An unsaved RDP form asks for its password and never uses a stored credential | `Rdp_form_asks_and_an_unsaved_form_keeps_its_credential` |
| Closing an RDP tab while its jump tunnel opens leaves no tunnel or SSH connection, a second Connect starts nothing, and the app stays up | `Closing_an_rdp_tab_while_its_tunnel_opens_leaves_nothing_behind` |
| Closing the app while an RDP tunnel opens exits cleanly and leaves no connection | `Closing_the_app_while_an_rdp_tunnel_opens_exits_cleanly` |
| A server that cannot resize in place reconnects at the new size or says ` · resize blocked by the server`; the status never shows a size the remote desktop does not have, and the tab is not ended | `Rdp_a_server_that_cannot_resize_in_place_reconnects_or_says_so` |
| A local forward through a jump host carries the target's banner and closes with the session; a normal close never raises `TunnelLost` | `LiveTests.A_tunnel_forwards_a_local_port_through_a_jump_host` |
| A tunnel's jump connection dropping raises `TunnelLost` exactly once with a non-empty one-line reason, and the tunnel's local port closes after disposal | `LiveTests.A_dropped_jump_connection_reports_the_tunnel_lost` |

## Saved sessions and the drawer

| Item | Test |
|---|---|
| Version 5 store: every field rule, the folders list (empty ones persist, unlisted/duplicate folders refused), v1–v4 migration with one backup each (a v4 file keeps the order it showed), an RDP round trip, SSH-only fields refused on RDP, create/move/delete folder in one write each, rename in one write, outside-change refusal, the 2,000 limit; an 8 MiB+ file and a `null` session are one-line errors; two stores saving at once leave one winner | `SavedSessionStoreTests`, `SessionValidationTests` |
| A failed write leaves the old file and no temporary; two parallel writers leave one complete file; a lock held by another window gives up after its timeout with `another window is saving …`; a lock whose owner ended is taken over | `SafeFileTests` |
| The drawer's rows and the filter come from the model: sessions without a folder first, the folders in the file's order with their counts, a filter over name, folder, host and user, collapsed folders opened by a match, drop targets | `SessionTreeTests` |
| An RDP startup session connects in its own tab | `An_rdp_startup_session_connects_in_its_own_tab` |
| Duplicating an RDP tab asks for the password in the dialog, which takes the keyboard; Escape ends its login like Cancel, and Edit Session… shows the copied settings | `Duplicate_tab_of_an_rdp_tab` |
| The xrdp fixture listens on 3390 | `LiveTests.The_xrdp_fixture_listens` |
| Save a password and a key session, restart, edit one, delete the other (Cancel, then Delete) | `Saved_sessions_round_trip_edit_and_delete` |
| The drawer over a connected RDP tab opens and closes without the status size changing and never `resizing` | `Rdp_opens_a_saved_session_and_fits_the_tab` |
| Version 1 and 2 files list in the drawer; an unreadable file shows its sentence, hides New Session/New Folder, and Import… and Export… open with their own sentence and action off; the empty state says what to do | `Drawer_lists_version_1_and_2_files` |
| Edit fills the form and Save writes it (folder kept); a bad port is refused and nothing is written; New Session takes the selected folder; an empty host and a taken name say so | `Edit_from_the_drawer_saves_through_the_form` |
| Alt+Up/Alt+Down move a session within its group and keep it selected; the order is written and survives a restart; at the edge it stays; a filter refuses with `clear the filter to move sessions` | `Alt_up_and_down_move_a_session_and_keep_it`, `A_folder_sorts_its_sessions_on_demand` |
| A folder's menu sorts its sessions A–Z and Z–A, ignoring case; the other rows keep their places | `A_folder_sorts_its_sessions_on_demand` |
| A new session goes to the bottom of its folder | `A_new_session_goes_to_the_bottom` |
| The form's key field lists `default` and the `id_*` files (not `.pub`) and `New key…` last; New key… offers the first free name, refuses passphrases that differ and picks the made key; a picked key is saved; password auth forgets it | `Connect_form_key_field_lists_default_and_keys` |
| Settings closed with its × over the new key box: `New key…` opens the box again on the next open | `New_key_opens_again_after_settings_closed_over_it` |
| A new ed25519 key reads back, with and without a passphrase, in SSH.NET and in OpenSSH's `ssh-keygen` as the key its `.pub` names; nothing is written over; the key file is the Windows user's alone | `KeyMakerTests.A_new_key_reads_back_with_its_pub_and_is_kept_to_its_owner` |
| Install Public Key… over a live connection: the `.pub` line is cleaned, added once, a file without a final line break keeps its last line, a missing `~/.ssh` is made 700 with the file 600, and the key then logs in | `LiveTests.An_installed_public_key_logs_in` |
| From a password session's tab menu, a key made in the install box is installed, Use key switches the saved session to it and forgets its unused password, and the session then logs in with the key | `Install_public_key_switches_a_password_session_to_its_key` |
| Duplicate at 2,000 sessions says `2,000 saved sessions is the limit` in the drawer's message line | `Drawer_row_menu_acts` |
| With 2,000 saved sessions in 40 folders the drawer opens within 5 s, keeps at most 300 rows on screen, filters to `s1999` as one session row, refuses a duplicate with `2,000 saved sessions is the limit` without writing, deletes one (1,999), then duplicates again (2,000) | `Two_thousand_saved_sessions_open_and_filter` |
| A click in the drawer's row menu or in the Settings drop-down keeps the drawer or the dialog open (they are popup windows of their own) | `Clicks_in_the_drawers_menus_and_the_cards_drop_downs_keep_them_open` |
| The Forwards card opened right after a terminal double-click stays open (the app's own pick is ignored by origin); a press made after it opened closes it; the last close reason is readable | `A_card_opened_after_a_terminal_double_click_stays_open` |
| The Forwards card opened 2 s after a terminal double-click stays open: the origin filter needs no timing window | `A_card_opened_after_a_terminal_double_click_stays_open` |
| A click in the main window outside the Forwards card closes it with `press in the window`, including a posted press WPF's input provider would ignore | `A_card_opened_after_a_terminal_double_click_stays_open` |
| A drag let go anywhere but a row or the no-folder bar (the empty space below the rows, the footer, the terminal) moves nothing; a session without a folder is now a place in the order; the bar takes a session out of its folder | `SessionTreeTests.Letting_go_outside_the_tree_moves_nothing`, `SessionTreeTests.The_no_folder_bar_takes_a_session_out_of_its_folder`, `Drawer_drags_sessions_between_folders` |
| A session dragged between rows lands there; the line is 2 px `Acc` on the edge it means (10 px inside the row, 26 for a place inside a folder, 8 at the right); onto a folder's header it lands at the folder's bottom | `A_session_drags_to_its_place` |
| While the filter has text a session drag only changes the folder and shows no line | `A_filtered_drag_only_changes_the_folder` |
| A held drag opens a closed folder after 0.7 s and goes on | `A_held_drag_opens_a_closed_folder` |
| A drag held near the list's edge scrolls it and lands where the list has scrolled to | `A_drag_lands_where_the_list_has_scrolled_to` |
| A drop after another program changed sessions.json says why and writes nothing | `A_drop_after_an_outside_change_says_so` |
| A folder dragged by its header lands before or after another folder by the half of that folder's shown rows; a drag opens and closes nothing; a click still closes | `A_folder_drags_to_its_place` |
| While the filter has text a folder drag does not start and says `clear the filter to move folders` | `A_folder_drag_waits_for_the_filter_to_clear` |
| Escape ends a drag and letting go clicks nothing | `A_folder_drags_to_its_place` |
| The drop line stays in the list when its edge is out of view: at the list's bottom, not below it | `The_drop_line_stays_in_the_list_when_its_edge_is_out_of_view`, `SessionRowDragTests.The_drop_line_stays_in_the_list` |
| A press on a folder's arrow starts no drag | `A_folder_drags_to_its_place` |
| A drag held within 40 DIP of the drawer list's top or bottom edge scrolls it a row at a time, faster deeper in (150 ms to 40 ms a row); not between the zones or off the list | `SessionRowDragTests` |
| Dragging in the drawer: a row onto a header moves it; released where it started or below the rows, nothing moves; onto the no-folder bar (shown only during a drag), it leaves its folder. The posted drag captures the drawer's popup; skipped when it still never starts (a locked desktop) | `Drawer_drags_sessions_between_folders` |
| Open uses the session's key, terminal and tab rules; it takes the place of an ended tab in front (which closes with its scrollback) and adds a tab beside a connected one; Open in New Tab always adds; a password is still asked; reconnect keeps the terminal type | `Opening_a_session_connects_with_its_settings` |
| Folders in the drawer: create, collapse, move, rename, merge, ungroup | `Drawer_folders_create_move_rename_and_ungroup` |
| The drawer's filter matches words over name, folder, host and user; a folder without matches hides, a collapsed one with a match opens, clearing restores the collapse state; `no session matches “zzz”` | `Drawer_filter_narrows_the_tree` |
| `+` is a launcher: it opens the drawer with the filter focused when there are saved sessions (typed Enter opens the first match in a new tab); New Session opens the dialog; Enter on no match does nothing; with no saved sessions `+` opens the dialog and no drawer | `A_new_tab_opens_the_drawer_as_a_launcher` |
| Folders: an empty one is created and survives a restart; an existing name selects that folder; a 41-character name is refused; Move to moves a session; rename (F2 and the menu, typed and Enter, as a keyboard does) and merge; Delete Folder ungroups without a question and loses no session or saved password; a collapsed folder stays collapsed when the drawer closes and opens | `Drawer_folders_create_move_rename_and_ungroup` |
| Every control in the drawer, the Settings dialog and both sheets has an accessible name; Up/Down/Left/Right/Enter/F2/Delete work in the tree; the drawer fits at 900 × 520 | `Drawer_keyboard_and_names` |
| A focused checked checkbox shows an `Acc` ring outside its well; a checked one without focus has none | `ThemeTests.A_focused_checked_box_looks_different_from_a_checked_one`; the look by hand |
| The status line, the header question and every message line (connection, drawer, settings, import, export) are polite live regions, announced once per changed text; the forwards card's error is one too; a clear or a routine message lets the same message be announced again; the WPF peer reads `Polite`; a form error reaches the connection message line | `AccessibilityTests.Message_lines_are_polite_live_regions`, `AccessibilityTests.A_routine_message_lets_the_same_message_be_announced_again`, `AccessibilityTests.LiveSetting_polite_is_read_by_the_wpf_peer`, `A_closed_port_asks_no_password`; manual NVDA item |
| Settings, import and export open on first use from a fresh start (lazy overlays) | `Settings_is_a_dialog_over_the_window`, `Import_from_ssh_config` and `Export_and_import_a_file_with_its_passwords` |
| The Settings dialog at 900 × 520 scrolls its fields and keeps Apply, Cancel and the message row on screen; the last row comes into view at the bottom | `Settings_card_keeps_its_actions_in_view` |
| Settings: `OK` saves and closes; `Apply` saves and stays; `Cancel` closes without saving; `Defaults` fills the built-in values without writing; a refused value keeps the card open with its message and the field; Escape closes | `Settings_ok_apply_cancel_and_defaults` |
| `~/.ssh/config` is parsed like OpenSSH (agrees with `ssh -G`); `Match exec` never runs | `SshConfigTests` |
| The import preview: notes, refusals, duplicates, one write, the config untouched | `Import_from_ssh_config` |
| An import clash: same connection is `already saved` (also as its `name (2)` copy), another is renamed `name (2)`, jump hosts follow; a jump host outside the import is noted, an RDP one refused | `SessionImportTests`, `SessionImportTests.A_jump_host_outside_the_import_is_noted`, `Import_from_ssh_config` |
| Import a profile: a sealed file asks for its passphrase first and a wrong one writes nothing; the parts listed with ticks, a part the file lacks unticked and greyed; only ticked parts change (sessions, commands and layouts each left out once); this PC's programs stay; a saved password and a folder colour here win; the running app takes the settings; the result is a message, closed with OK | `Import_a_whole_profile` |
| Export a profile: everything starts ticked and greyed, sessions off takes the passwords and the table, everything ticks them again; every export needs the passphrase and nothing of it is in the clear; a subset holds only its parts; this PC's programs stay here; the result is a message with the file's name, its parts and OK | `Export_a_whole_profile` |
| The export file: every export is sealed under a passphrase (version 3) and nothing of it reads without it; every field and part round-trips; a subset holds only its parts; left-out settings never travel; version 1 and 2 files (plain or with passwords) still read; a wrong passphrase, tampering, a newer version, parts that do not match or over-size parts are refused | `SessionExchangeTests`, `AppSettingsTests`, `Export_and_import_a_file_with_its_passwords` |
| An encrypted key the agent holds signs through the agent, without its passphrase, as ssh(1); only that key, and no agent costs no wait | `AgentKeyMatchTests`, `An_encrypted_key_in_the_agent_connects_without_its_passphrase` |
| PuTTY sessions: every setting mapped, defaults, `user@host`, other protocols refused, notes, escaped names and lists, the registry read | `PuttyImportTests`, `Import_from_putty` |
| SecureCRT sessions: every setting, folders, the global key, `.pub` and `${…}` paths, a missing key's fallback, auth order, session firewall as jump host, RDP sessions with their settings/port/notes, refusals and notes | `SecureCrtImportTests`, `Import_from_securecrt` |
| Export and import through the dialogs: jump note, passphrase rules (always asked), a wrong passphrase writes nothing, passwords land in Credential Manager, a second import is all `already saved`; version 1/2 files, with passwords or plain, still import; the import passwords label sits in the label column; a Save As or Browse dialog opened from a sheet is above it | `Export_and_import_a_file_with_its_passwords` |
| The import's 2,000 limit (the method keeps its old name) | `Import_limit_refuses_over_100` |
| `settings.json` round-trips; a bad value is its default and the rest of the file is kept, a file that is not JSON means the defaults, and either way `LoadNotice` names what was not read and the file is copied to `settings.json.bad`; font, size and keepalive limits; only monospace families; the tab title, tab font and width default, round-trip as words, and an unknown one means the defaults; `keys` round-trips and a clashing `keys` loads the rest of the file with the default keys; `localProgram` defaults to empty, round-trips, and refuses control characters | `AppSettingsTests` |
| Every command's default key (43 commands, unique names; the eight tab-menu commands have none); `keys` read with unknown names and unreadable keys dropped and a clash dropping every change; each rule's message (never, typing, a clash, another place's, a swap allowed, go to tab's modifiers, Backspace alone never); `Plus` and `Backspace` written and read; `none` read in any case and written, allowed for every command and clashing with nothing, never matching (Shift+Tab is no longer everywhere, a digit never goes to a tab) and shown as nothing | `KeyMapTests` |
| The settings message after Save is on its own row: it does not overlap the form and sits above the action row | `Settings_card_keeps_its_actions_in_view` |

## Terminal

| Item | Test |
|---|---|
| The 16 ANSI colours are exact; the 256 cube and grey ramp; a 24-bit gradient without banding | `Ansi_256_and_truecolor_render_exactly` (every cell compared from a window capture) |
| vim gets `Esc`; less on 200 000 lines; htop and tmux; `Ctrl+C` interrupts; a multi-line paste (paste box) is bracketed; the server's OSC 52 sets the clipboard by default, and with `let the server set the clipboard` off it leaves the clipboard alone, leaves nothing on the screen and the status line says `clipboard write blocked`; emoji and CJK take two cells; resize reaches `stty size`; `exit` leaves the scrollback readable | `Programs_keys_paste_and_wide_characters` |
| 50 MB stays responsive; nothing is dropped; endless output does not grow memory and `Ctrl+C` lands at once | `A_flood_stays_bounded_and_ctrl_c_is_prompt` |
| A local program under the bundled ConPTY, with Windows' own as the fallback: the default is pwsh, then powershell, then cmd; the program's name and its exit code (decimal, or `0x` and eight hex digits); the environment and the start folder reach it; a resize reaches it; the last output arrives before the exit; nothing is written to an ended program; a missing program or start folder says why | `Names_the_program_and_its_exit_code`, `Runs_a_program_through_a_pseudo_console` |
| Input is bounded at 8 MiB: a server that stops reading returns promptly, refuses new writes, raises the full message once, and private bytes grow by under 32 MiB | `LiveTests.A_server_that_stops_reading_bounds_the_input`, `InputBacklogTests` |
| Five tabs with `top`; a hidden tab keeps receiving output; vim survives switching; the server going away closes every tab readably; closing the window asks once with the count | `Five_tabs_and_a_server_going_away` |
| Double-click copies the word; a program that takes the mouse gets SGR reports | `Double_click_and_shift_gestures_copy_the_selection` |
| Copy and paste as SecureCRT: `Shift`+click, `Shift`+double-click and `Shift`+drag copy at once, split at the default delimiters (a quick double-click, its release already queued, does not swallow the next drag's release); a right press on the marked text copies it and clears the marker without pasting, a plain right-click pastes by default and not with the setting off, and `Shift`+right-click always pastes once nothing is selected; a multi-line paste opens the paste box, edited text is sent bracketed, Cancel sends nothing; the three settings are saved and apply at once (a space-only delimiter, plain right-click paste after the selection is cleared, multi-line sent straight) | `Copy_and_paste_work_like_securecrt` |
| `Ctrl+Shift+V` with two lines opens the paste box with the keyboard: its window has the focus, `Paste` is pre-selected, Enter pastes once, and in the text Enter adds a line while `Ctrl+Enter` pastes the edited text | `The_paste_box_takes_the_keyboard` |
| Escape closes the paste box by keyboard, sends nothing, and the terminal has the keyboard again | `The_paste_box_takes_the_keyboard` |
| The link under the pointer is underlined across the whole link and the pointer becomes a hand; moving off restores every cell; an OSC 8 link behaves the same | `Hovering_a_link_underlines_it_and_shows_the_hand` |
| The underline survives Ctrl but goes on `WM_MOUSELEAVE`, on a key, and when the view scrolls | `Hovering_a_link_underlines_it_and_shows_the_hand` |
| An OSC 8 link shows its address after half a second, inside the terminal and not over the link; a detected URL shows no tip, nor a link that cannot open (`file:`), which gets no hand either; moving off, leaving or a tab change hides it | `An_osc8_link_says_where_it_goes` |
| Words end at the delimiters (whitespace always) | `TerminalBridgeTests.Words_split_at_the_delimiters` |
| The server's OSC 52 gets CAN in place of its `;` and the rest of it is dropped (BEL, ST, CAN or another escape ends it; a leading zero or a stray character in the number is still 52); every other text and sequence passes as the same string; a sequence split anywhere is cut the same; `Reset` goes back to ground; the bridge lets the sequence through by default (the setting's default), cancels it with the setting off and says so, and a new connection starts the guard over | `ClipboardGuardTests.An_osc_52_is_cancelled_and_the_rest_passes` |
| `Ctrl`+wheel zooms the font (a plain wheel does not) and the server gets the new grid | `Fonts_follow_the_settings_the_session_and_ctrl_wheel` |
| The cursor blinks only when Windows animation effects are on (the setting is read, never changed) | `Cursor_blink_follows_the_windows_animation_setting` |
| The window's minimum is 900 × 520 and the form and status line fit; warnings come first, the visible fingerprint is short, and the full line with the full fingerprint is in `HelpText` | `Minimum_window_fits_the_connect_row_and_status_line` |
| The window opens at its saved `window.json` bounds, writes a resize on close, and the second start uses it; an off-screen or tiny rectangle falls back/clamps; a rectangle bigger than its monitor's work area, and the default on a small one, are fitted into it | `The_window_comes_back_where_it_was`, `WindowPlacementTests` |
| A window that starts maximized keeps its edges on screen: its caption's Close button and its left edge lie inside the monitor's work area, and it offers Restore | `A_window_that_starts_maximized_keeps_its_edges_on_screen` |
| Closing the window with a connected RDP tab exits within 3 s, three times | `Closing_the_window_with_an_rdp_tab_exits_promptly` |
| The RDP control is only the system `%SystemRoot%\System32\mstscax.dll`; a foreign, network or normalised-away path is refused | `RdpControlTests` |
| An RDP session names `clipboard shared`, warns once in the header, and a tunneled one whose certificate the app could not read says `certificate not verified` in `Warn`; the notice has one action and Escape dismisses it | `An_rdp_session_says_the_clipboard_is_shared_and_warns_once`, `An_rdp_startup_session_connects_in_its_own_tab`, `The_clipboard_notice_stays_answered_after_a_run_without_rdp`, `Rdp_through_an_ssh_session` |
| A question asked while another app is in front stays behind that app | `A_question_stays_behind_another_app_in_front` |
| The crash notice and the settings notice have no Cancel and Escape dismisses them | `A_crash_writes_a_report_and_the_next_start_says_so` |
| At most 16 X11 channels; the 17th ends at once and a disposed slot can be reused | `Seventeen_x11_channels_and_the_last_is_refused` |
| A full 9,001- and 32,000-line history scrolls to its exact oldest line (`w{L+2-(H+R)}` ± 2) and back to its exact newest row; a 40,000-line request keeps exactly 32,767 rows | `The_top_of_a_full_history_scrolls_and_selects`, `The_controls_buffer_stops_at_32767_rows` |
| Clicking a tab shows that tab's terminal and hides the other's | `Clicking_a_tab_shows_its_terminal`, `The_scrollback_follows_the_setting` |
| A terminal `ESC[6n` report leaves a scrolled-back view where it was, while a posted typed key snaps | `Input_scrolls_back_to_the_bottom_unless_turned_off` |
| With mouse reporting on, a plain double-click goes to the program, Shift+double-click selects `gamma` without a report, and the held Shift is released | `Mouse_reporting_double_click_goes_to_the_program_and_shift_selects` |
| A paste over 1 MiB or 100,000 lines needs confirmation; the size and lines are reported, Cancel sends nothing, and Paste delivers all 2 MiB to the shell's `wc -c` | `A_huge_paste_asks_first`, `PasteFilterTests` |
| The driver can press modifier chords without OS input, targeting the focused terminal; `Ctrl+Shift+PageDown/PageUp` moves the active tab from the terminal; a chord that does nothing names its attach/state/focus/key evidence; `Shift+Tab` opens and closes the drawer from the window and from a connected terminal; on Settings → Keyboard a field takes `Ctrl+Shift+Q` for close tab and marks the row with its `↺`; a clash is named at once and OK refuses it, showing the Keyboard page; `↺` puts a key back; OK saves only the changed key in `keys`; then from the terminal Ctrl+Shift+W no longer asks while Ctrl+Shift+Q does; Cancel saves nothing and the next open shows the saved keys; `Put back every key` and OK save no key and Ctrl+Shift+W asks again; Backspace in the sessions box sets `none` (marked), settings takes Ctrl+Shift+S, OK saves exactly those two in `keys`; from the terminal Shift+Tab no longer opens the drawer, Ctrl+Shift+S opens Settings, and the tab menu's Settings names Ctrl+Shift+S | `A_chord_reaches_the_app_without_os_input`, `Tabs_move_with_ctrl_shift_page_keys` |
| Agent forwarding is scoped to the session key by default; `every key in the agent` needs forwarding and is saved; the server sees one key or none; a slow agent never holds up the connection (the proxy answers off SSH.NET's receive thread) | `Agent_options_hide_with_the_switch_and_grey_under_forward_agent`, `LiveTests.A_scoped_agent_offers_only_the_sessions_key`, `A_key_file_login_scoped_offers_nothing_the_agent_lacks`, `ScopedAgentTests` |
| Mode tracking (mouse, SGR, bracketed paste, alternate screen), mouse encodings, UTF-8 split across reads, the paste filter; a bounded parameter buffer and a colour fast path | `TerminalBridgeTests` (`A_long_parameter_run_is_bounded`, `A_colour_sequence_is_not_buffered`, `A_long_DECSET_is_dropped_whole`) |
| Activity is signalled once per transition, for text printed on the normal screen only: a flood raises one event, alternate-screen redraws and the app's own text raise none, a chunk that switches screens counts only its normal-screen text, and a tab being watched raises nothing until it is left | `TerminalBridgeTests` (`Normal_screen_output_signals_activity_once`, `A_tab_being_watched_raises_nothing_until_it_is_left`, `Alternate_screen_output_is_not_activity`, `A_chunk_that_switches_screens_counts_only_text_on_the_normal_one`, `The_apps_own_text_is_not_activity`) |
| A truncated title's scroll (with Windows' animation effects on or off), in a real window laid out like the pill: it survives its own layout change, lays the title out at its full drawn width, travels exactly the hidden part (Display text), and stops when the slot width changes | `TitleScrollerTests` |
| Delivered output is not retained | `LiveTests.Delivered_output_is_not_retained_by_the_session` |

### Tab groups (PLAN.md 7)

| Item | Test |
|---|---|
| The layout's rules: splits and groups, reading order, a split left with one child, `Remove` of a last tab, the ready-made shapes, the rectangles and the 6 px gap, dividers stopping at the minimum, neighbours, drop zones, and the record's round trip (JSON, camelCase) with a missing index falling back to one strip, and a `null` child skipped | `TabLayoutTests.Groups_split_join_and_take_presets`, `Rectangles_neighbours_and_drop_zones`, `The_layout_round_trips_through_its_record`, `A_null_child_in_a_recorded_layout_is_skipped` |
| `tabs.json`/`layouts.json` with `null` entries: a null layout is skipped, a null tab keeps its place as an entry that names nothing, nothing crashes | `SavedLayoutsTests.Null_layouts_and_null_tabs_are_skipped_or_kept_in_place`, `TabLayoutTests.A_null_child_in_a_recorded_layout_is_skipped` |
| Keys make a group: the keyboard tab moves to a group of its own, both groups' front terminals are on screen and do not overlap, `Ctrl+Alt` with an arrow gives the other group the keyboard, the shown tab takes no new-output mark, sending to all tabs reaches every group, closing a group's last tab leaves no empty group and gives the keyboard to the next, and `Join All Tabs` puts them back in reading order, and a split on group 1's left keeps each strip's own tabs; each group's `+` follows its last pill and opens the new tab in that group, and the empty title bar beyond it drags the window (HTCAPTION); the drawer opens inside the keyboard group's content rectangle by default, under that group's `+`, or full height with the group marked | `Tabs_split_into_groups_and_join_again`, `DrawerPlacingTests.The_drawer_goes_where_its_setting_says` |
| A shown tab is watched: output that lands while it is the group's front, without the keyboard, raises no mark, and the output is there when it takes the keyboard | `A_background_tab_shows_new_output` |
| A shown RDP tab keeps its login question waiting (`shown · asks`) and opens nothing; the question opens when it has the keyboard | `A_background_rdp_tab_asks_when_shown` |
| An RDP tab that ends in a group without the keyboard leaves the keyboard in the other group; its Reconnect gets it when its group does | `An_ended_background_rdp_tab_leaves_the_keyboard_alone` |
| At 900 × 520 with three groups, the top row's strips are title-bar segments and each strip brings its last pill into view with its own `‹ ›`; `+` and `≡` stay inside the window, left of the caption buttons | `Many_tabs_scroll_with_fixed_arrows` |
| **Arrange Tabs…** arranges four open tabs into a 2 × 2 (four strips, the keyboard tab alone in the top-left) and back into one strip with the keyboard tab on | `Tabs_split_into_groups_and_join_again` |
| RDP full screen from a split window still covers the monitor, and the other group's terminal is hidden | `Rdp_full_screen_covers_the_monitor_and_the_strip_leaves_it` |
| The restart brings every terminal tab back: a Duplicate where it sat (`b\|a\|a\|c`, the second marked), `c` in its own group, the recorded keyboard tab, and the duplicate sharing `a`'s connection | `The_last_tabs_reopen_when_asked` |

### Windows (PLAN.md 7.2)

| Item | Test |
|---|---|
| `New Window` (≡, Ctrl+Shift+N) opens an empty window on its launcher; a pill dragged onto another window lands there live: same terminal window, scrollback, connection, forward, the keyboard and the window in front; its Duplicate left behind still works | `A_live_terminal_tab_moves_to_a_second_window` |
| An RDP tab dragged onto another window moves live: the server's display follows it, a posted move reaches the remote pointer, the remote screen repaints, it has the keyboard, and closing it does not freeze | `A_live_rdp_tab_moves_to_a_second_window` |
| Settings is one dialog for every window: opening it in a second window brings the one dialog there (the first window takes input again, the second is under it), Apply saves, Escape closes, and the Save reaches both windows' tab titles; shown in one window, `Edit Commands…` from the other brings it there on the Commands page | `Settings_is_one_dialog_for_every_window` |
| A second start (a saved name, and `--new`) goes to the window activated last, opens no new window, and the dialog is owned by that window; a tab connecting in the window behind does not take the front | `A_second_start_goes_to_the_window_used_last` |
| The update pill shows in every window, including a window opened after the update was found | `A_signed_update_is_offered_and_restarts_into_it` |
| Closing a window that still has tabs asks about that window's own tabs, closes them with it and leaves the other window open; a window whose last tab closes or moves away closes while another is open; `Exit` is the tab menu's last item, asks once counting every window's tabs, and closes every window and the app | `Closing_a_window_closes_its_tabs_and_exit_asks_once`, `A_live_terminal_tab_moves_to_a_second_window`, `A_live_rdp_tab_moves_to_a_second_window` |
| Closing the only window saves its place in `window.json` and its tabs in `tabs.json`, leaves no crash report and exits | `Closing_the_only_window_saves_its_place_and_tabs` |
| A moved tab's Edit Session form is owned by its new window | `A_live_terminal_tab_moves_to_a_second_window` |
| A question card moves with its tab: after the move the new window asks `close a?` and the old window no longer asks it; Cancel there leaves that window in front with the keyboard on the moved tab; answering Yes in the new window closes the tab and its emptied window | `A_question_moves_with_its_tab` |
| A window under a modal dialog takes no tab: the drag over it drops with the trace `tab drop window=2 target=modal` and the tab returns to its place | `A_window_under_a_dialog_takes_no_tab` |
| A file tab dragged to another window keeps its folder, loads in its new window (its `files loaded` trace twice), `Files (SFTP)` again brings the file tab's window forward without a second tab, and closing its terminal, by its × or by its window's ×, tells the file tab across windows (its `files terminal closed` trace) while the file tab keeps working | `A_file_tab_in_another_window_follows_its_terminal` |
| A pill dropped on another program's window in front of an app window opens a new window holding the tab; the window behind takes nothing | `A_pill_dropped_on_another_program_over_a_window_opens_a_window` |
| A window still showing a start notice stays, empty, when its last tab closes while another window is open, and the notice is still there to answer | `A_window_with_a_notice_stays_when_its_last_tab_closes` |
| A pill dropped outside every app window shows the tear-off outline while held, opens a window there holding the live tab with the keyboard, inside the drop point's work area with its left/top at the pointer shifted only as far as needed; the outline goes with the drop; dragging the tab back closes the torn-off window and lands it where dropped | `A_pill_dropped_outside_every_window_opens_a_window_there` |

| `tabs.json` version 3 keeps every window (tabs, layout, keyboard, placement) and the last-active index, with the first window copied into the version 2 fields; version 2 reads as one window with no placement; an active index past the windows is the first | `LastTabsTests.Version_3_keeps_every_window_and_the_version_2_fields` |
| Every recorded window comes back at the next start at its recorded placement with its tabs, a cross-window Duplicate after its original sharing that original's connection across windows (two connections for three tabs), and Exit records every window once; the crash notice counts every window's tabs, Reopen brings every window back as one strip without its own notice, closing a non-last window records only the other and leaves `window.json` and its flags alone, and logoff with two windows records both; every window is built before the first connect starts (`restore-built` before `restore-connects`) | `Every_window_comes_back_at_the_next_start` |
| A record whose first window has no tab that can open restores its next window into the first window at that record's place, normal over a stale maximised `window.json`, and opens no other window | `An_unused_first_window_in_the_record_is_not_restored` |

### Saved layouts (PLAN.md 4.5)

| Item | Test |
|---|---|
| A layout saved from the tab menu (its row, tab count and tooltip) opens into an empty window in its places; opened with tabs open it asks once (`2 sessions open · close them and open pair?`) and replaces them; a lower group's close question hangs under its pill; saving over it, renaming it and deleting it show their questions, and deleting the last one hides the drawer's `layouts` section | `A_saved_layout_opens_its_sessions_in_their_places` |

### Updates (PLAN.md Updates)

| Item | Test |
|---|---|
| `new-update-key.ps1` makes an encrypted key pair and refuses an existing key; `sign-release.ps1 -NoUpload` signs a file and the signature verifies with the public key; a changed byte and an empty key do not verify | `UpdateTests.A_release_signed_by_the_scripts_verifies_and_a_changed_byte_does_not` |
| Only a newer `YYMMDD.N` release with both `Ssh.App-<tag>.exe` and its `.sig` is offered, compared date then number (10 newer than 9); the same or an older tag is `up to date`; an unsigned release says `<tag> is not signed` and keeps its tag; a non-tag name and `{}` are `no release` with no release kind; the version note says `(checking…)`, `click to update` (a link), `(up to date)`, `(update 261299.1 not signed yet)`, `(update 261299.1 refused: bad signature)` with `261299.1 not offered: its signature does not verify` as its tooltip, `(couldn't check for updates)` with the failure as its tooltip, and nothing for a dev build | `UpdateTests.Only_a_newer_signed_release_is_offered` |
| A signed newer release shows the title-bar pill `update 261299.1`; About's `click to update` link on the version row closes About and opens the update card with title `GlitchPipe 261299.1 is ready`, and Escape closes it; Restart Now exits the old process, leaves then loses `<exe>.old`, and a process runs from the copy's path; a bad signature shows no pill, About's version row reads `(update 261299.1 refused: bad signature)`, and the `updates` row (`AboutUpdate`) is gone | `A_signed_update_is_offered_and_restarts_into_it` |

## Against a real Windows host

`WindowsRdpTests` (`TestCategory=WindowsRdp`) check what only a real Windows
RDP host shows. **Nightly only since 2026-12-01:** slow, and the fixture's xrdp tests cover RDP, so only the nightly gate runs them (`build.ps1 -WindowsRdp`); they are skipped unless a host is named; how to run them is in
[TOOLING.md](TOOLING.md#windows-host-tests). Last run: 2026-12-01, Windows 11
Enterprise (`wintest`), through a Raspberry Pi as the jump host.

| Behaviour | Test |
|---|---|
| Connects, Windows reports the logon (`login-complete`), resizes in place | `Connects_logs_on_and_resizes_in_place` |
| A window resized under the certificate question is fitted after the logon, never reported blocked | `A_resize_while_connecting_waits_for_the_logon` |
| A short drop shows the tab's own `reconnecting · attempt N of 3` line with a cancel (not Windows' box), the control reconnects (`auto-reconnected`), and resizing works again | `A_short_drop_reconnects_and_resizes_again` |
| A long drop: the control retries at most 3 times, never disconnects between attempts, and the tab ends `failed` with its message on the status line and `Reconnect` | `A_long_drop_ends_the_tab_failed` |
| Cancel on the reconnecting line ends the tab `closed` with `you stopped reconnecting` on the status line and `Reconnect` | `Cancelling_a_reconnect_closes_the_tab` |
| A wrong password or an unknown user, saved or typed, puts `login failed` on the status line and asks again in the app's dialog, and Windows' credential prompt stays closed | `Wrong_credentials_say_login_failed_with_no_prompt` |
| A refused target password asks for that password again in the dialog, never for the jump host's, and the confirmed logon completes through the kept tunnel | `A_refused_password_does_not_ask_the_jump_host_again` |
| Switching to a connected RDP tab gives the remote desktop the keyboard (its input window has the focus), twice in a row, the second tab being a saved session's | `Switching_to_an_rdp_tab_gives_the_remote_desktop_the_keyboard` |
| A `DOMAIN\user` session finds its saved password | `A_domain_user_finds_its_saved_password` |
| `logoff` and `tsdiscon` inside the session end the tab `closed`, worded by the app on the status line, with `Reconnect` | `Ending_the_session_from_inside_closes_the_tab` |
| Resizing by reconnecting (forced with `SSH_RDP_RESIZE=reconnect`) shows `resizing to {W}×{H} by reconnecting` and never starts with `reconnecting`, and lands at the new size | `A_resize_by_reconnecting_lands_at_the_new_size` |
| Through a jump host, cutting the SSH connection ends the tab `failed` within 15 s as `jump host jump: …` on the status line, with `Reconnect`, even after the control started reconnecting, and closes the tunnel port within 10 s | `Through_a_jump_host_a_dropped_tunnel_ends_the_tab_and_closes_its_port` |

## By hand

These need real OS input (modifier keys, a physical Shift, the file dialog),
a different display or network setup, or your own servers. With the fixture
up, its password is in `tests/sshd/out/password` and its keys are absolute
paths under `tests\sshd\out\` (they are not in the `~/.ssh/id_*` list). To
keep your own `known_hosts` untouched, start the exe with
`$env:SSH_KNOWN_HOSTS = "$env:TEMP\ssh-manual-known_hosts"`.

- [ ] **Follow Windows live:** Settings → Personalization → Colors → app mode (Light/Dark) with `theme` `as Windows`: the app follows within a second; with `theme` `dark` or `light` it keeps the setting.
- [ ] **High contrast live:** Left Alt + Left Shift + Print Screen on and off, and a switch between two contrast themes (Aquatic ↔ Desert): the app follows each time, the active pill has a 1 px `Acc` outline, and a highlighted menu item with a check, `New key…`, a selected file row, a drawer row and folder, a focused launch card part, a drag over a folder and the no-folder bar, and a file viewer selection all read; the launch card's `▶` may not, it is decoration.
- [ ] **The light look:** every screen once in light: the drawer, Settings' pages, the connection form, a file tab and its viewer's selection, the forwards card, a question card, the build-age label of a dev build, an RDP and a local tab; the update pill shows only on a release build — a dev build shows `built … ago` instead — so it is looked at when the next release is installed.
- [ ] **Drag a tab to another group (7.12):** with two groups, drag a pill onto the other group's strip (a title-bar segment too): a 2 px `Acc` bar in that strip marks the slot under the pointer (between two pills, or after the last), no group box shows, and the tab lands there; onto the middle of a group it lands at the strip's end; onto a side the highlight covers that half and the group splits there; onto a side too small for the minimum nothing shows and the tab goes back.
- [ ] **Drag a tab to another window (7.2):** with two windows, drag a pill onto the other window's strip (a 2 px `Acc` bar at the slot), its group box (the tab lands at the end), or a side (the half is highlighted and the group splits); an empty window takes it anywhere as its group box; Escape or a lost capture puts the tab back.
- [ ] **A pill under a dialog does not drag:** with a modal dialog (Settings, the connection form) open over a window, a pill in that window does not start a drag and a pill dragged from another window onto it shows no target and goes back.
- [ ] **Type and click in a moved RDP tab:** with an RDP tab dragged to a second window, typing and clicking reach the remote desktop, the window keeps the keyboard, and closing the tab does not freeze the app.
- [ ] **A session's colour changed in one window's drawer recolours its tab in the other window.**
- [ ] **A file tab with its viewer open, moved: the viewer follows the new window and hides with it.**
- [ ] **A Duplicate and its original in two windows both type and close independently.**
- [ ] **Find bar open with text in a moved tab stays open with its text.**
- [ ] **A tab's colour mark and badges move with its pill.**
- [ ] **Tear off by hand:** drag a pill off the window (a 1 px `Acc` outline the window's size at the pointer), release: the window opens there; drag it back: it closes.
- [ ] **Tear off near a large monitor's right edge** (larger than 1280 × 840 DIP): the window's top-left is at the pointer, shifted left just enough to fit, not centred.
- [ ] **Two monitors with different scaling:** a tear-off on the second monitor opens at the right size and place.
- [ ] **New Window's cascade:** `New Window` opens 32 DIP right and down from the opening window's normal bounds, on that window's monitor's work area, also from a window near the screen's bottom-right corner, and never maximised.
- [ ] **Escape during a drag:** the tab goes back where it was, and no group changes.
- [ ] **A divider drag with an RDP tab beside it:** the surfaces re-fit live and the remote screen resizes once, on release.
- [ ] **A double-click on a divider:** both sides become equal, and the tab in each keeps its own size.
- [ ] **A double-click on `‹` or `›` at its end** (a small window, many tabs): the window does not maximize. Posted clicks do not reach WPF's buttons, so this is checked by hand; the test checks the arrow stays enabled.
- [ ] **+ twice fast** (about 0.2 s apart) with saved sessions: the drawer stays open against the window's left edge, never halfway across the window. A posted press does not reproduce the old fault (a reopen during the slide-out), so this is checked by hand.
- [ ] **The drawer's placement** (PLAN.md 7, `drawerPlacement`): two groups stacked: the lower `+` opens the drawer inside the lower group; under the `+` and full height with the mark from Appearance's `sessions drawer` row; the look of all three.
- [ ] **A layout opened while full screen** (PLAN.md 4.5): save one, enter full screen, then open it from the drawer: full screen ends first and the layout opens in the window, never a blank surface; with tabs open it asks once and replaces them.
- [ ] **The drawer's `layouts` section** (SCREENS.md 7.6): the heading, the dimmed tab count and the tooltip read right, five rows fit and the sixth scrolls, and the separator sits between the list and the sessions tree.
- [ ] **An RDP jump host's unknown key up while another tab asks:** the question opens after the dialog is answered.
- [ ] **The RDP host-key page on a real jump host:** an RDP session through a jump host whose key is unknown opens the page in the RDP tab with the authenticity line, Cancel the default, and `Accept and save` appends one `known_hosts` line for the jump host.
- [ ] **Wake MAC Look up on the same LAN:** a saved session for a host on this LAN that is awake: `Look up` fills the wake MAC from Windows' ARP table; a host on another subnet (or asleep) leaves the field and says `not in the ARP table; connect once while it is awake`. Needs a real LAN, which the fixture does not have.
- [ ] **A PC with a VPN or Hyper-V adapter wakes a host on the LAN:** the magic packet leaves on every connected IPv4 network, so the LAN's adapter wakes the host whichever adapter Windows would have picked. Needs several real adapters, which the fixture does not have.
- [ ] **The save offer on a real host:** after a password typed at `Password:`, the offer sits right of the status text with `Save`, `Not now` and `Never`; Save writes it, Not now hides it for this login, Never stops it for that user@host, and the terminal keeps the keyboard throughout.
- [ ] **The Cylon busy line's look:** while connecting, the 2 px `Acc` sweep runs back and forth at the card's top edge and stops when the tab connects or fails; it is smooth at 100 % and 150 % DPI and stops with Windows' animation effects off.
- [ ] **A colour scheme change:** with a connected terminal tab and a file tab's command line open, changing Settings → `terminal colours` and pressing OK repaints both at once, without reconnecting; the 16-swatch strip under the row already shows the chosen palette before Save.
- [ ] **Settings → Startup with real sessions:** move one up or Make Active, OK, restart: the tabs open in the new order and the chosen one is active (the last if none is chosen).
- [ ] **The first real update:** make the key with `new-update-key.ps1`, commit the public key, release, sign with `sign-release.ps1`, and see an installed older release offer it.
- [ ] **The Settings → Connections `reconnect` section** (SCREENS.md 7.5): `reconnect automatically` is ticked by default, `retry after` reads `5, 15, 30, 60` with `seconds; the last repeats` after it, `give up after` reads `10` with `minutes, 0 for never`, both greyed while the switch is off, and the Connections page is no taller than the dialog.
- [ ] **Settings in section cards** (SCREENS.md 7.5): the category list is one card with a line down its right; every section is a card with its name in a bar; no field runs into a card's right padding on any page; Tab from the category list goes to the page's first field; the three window themes repaint the cards on Apply.
- [ ] **The connection form in section cards** (SCREENS.md 7.3, 7.4): every section is a card with its name in a bar, ssh and rdp (rdp shows `rdp` in place of `terminal`, and `network` only with the jump host and wake rows); Show Advanced sits between the cards; the user row's `if empty` choice ends inside the card; the password row's `save password` is not cut; the Forwards editor's `add` card in the dialog and on a live tab.
- [ ] **A reopened typed tab** (reopen on, a typed user@host tab open at close): it comes back as its filled-in form, and Connect asks for what it needs. The fixture has no key for a typed target, so this is checked by hand.
- [ ] **The viewer and Alt+Tab:** with a file viewed, Alt+Tab to another app: the viewer is not above it, it still covers the panes where the window shows, and is in front again with the window.
- [ ] **The full-screen strip:** it is the only bar (the remote desktop control's own blue bar never shows); the strip appears from the top edge's middle on entering and hides again; full screen covers the taskbar; on a second monitor with another scale the strip is centred on that monitor.
- [ ] **An RDP session with keys full screen only:** in full screen, Alt+Tab and the Windows key act on the remote; out of it, on this PC; the full-screen key still leaves full screen; Win+L locks this PC once, and after unlocking the remote desktop shows no Start menu and no `l` was typed there, and the first Windows key and the first `l` pressed after unlocking reach the remote desktop (a lock that did not deactivate the window would leave the hook holding them and swallow both).
- [ ] **A scene `.nfo` in the viewer:** its block art shows with no gaps at 100 %, 125 % and 150 %, and the block and box characters reach their cells' edges (the tests cover the geometry, the drawing needs the eye).
- [ ] **`printf '\a'` in the active tab:** the tab flashes white over the terminal for about 120 ms, and a background tab that rings shows the bell mark on its pill.
- [ ] **`beep` (or `flash and beep`) in Settings:** a bell sounds a short generated tone, not a Windows sound; `off` does neither the flash nor the tone. The tone follows `tone` and `length`, and `Play` sounds them before saving.
- [ ] **A bell while the app is behind another window:** its taskbar button flashes until the window comes forward.
- [ ] **Paste a password at `Password:`** (a password manager): the whole line is taken, Enter submits it, it logs on, and nothing of it is shown in the terminal.
- [ ] **F4 with an empty `editor` setting:** on a server `.txt` the copy opens in Windows' app for the type, and a file type Windows has no app for opens in Notepad; a save reaches the server. F4 on a server `.bat` opens it in Notepad (its edit action) and nothing runs; F4 on an `.exe` opens Notepad.
- [ ] **F4 with a real editor** (Notepad, or vim): the save goes back to the server, `saved to <host>` appears, and a file changed on the server meanwhile asks before the copy replaces it.
- [ ] **A real host of yours,** key or password: the first connection asks
      with its fingerprint and appends one line; a host known under another
      key type is announced as such.
- [ ] **A drag of a deep server folder to Explorer:** while it lists the tree the progress row says `reading …` until Explorer starts copying, and the line goes once the listing is done.
- [ ] **Kerberos through Windows** on a domain-joined logon against a domain
      host: `kerberos` connects without typing; a short name the domain does
      not know says to use the full name; `klist` on Windows shows a
      `host/<host>` ticket afterwards, and none was forwarded (`klist` on the
      server is empty). With `delegate kerberos ticket`, `klist` on the
      server shows your `krbtgt`.
- [ ] **Reconnect for real:** pull the network (or sleep the laptop) on a
      connected key session; the tab says `connection lost`, retries every
      15 s, and reconnects when the network is back.
- [ ] **X11 for real:** with VcXsrv (access control off) or X410 running,
      `X11 display` `localhost:0` and `xeyes` on the server opens a window here.
- [ ] **A forward to the outside:** `L 0.0.0.0:8080:…` listens on the LAN
      (Windows Firewall asks), `L 8080:…` does not.
- [ ] **Browse…** opens the native file dialog in the key folder and the file
      chosen lands in the key list.
- [ ] **Tab keys while the terminal has focus:** `Ctrl+Tab` /
      `Ctrl+Shift+Tab` cycle tabs and `Alt+1` … `Alt+9` pick one (vim
      must not see them; `Alt+` a number past the last tab does nothing),
      `Ctrl+Shift+T`
      opens one, `Ctrl+Shift+W` on a connected tab asks in the question card,
      `Ctrl+Shift+D` duplicates the tab, once however long it is held,
      `Ctrl+Shift+C` / `Ctrl+Shift+V` copy and paste. `Shift+Tab` reaches
      the server as `ESC [ Z` (in bash, `cat -v` then `Shift+Tab` shows
      `^[[Z`) and the focus stays in the terminal. `Ctrl`, `Shift` and
      `Alt` with the arrows reach the server (in bash, `cat -v` shows
      `^[[1;5A`, `^[[1;2A`, `^[[1;3A`) and the focus stays in the terminal.
- [ ] **Zoom keys while the terminal has focus:** `Ctrl` with numpad `+`/`-`
      and with the main-row plus/minus grow and shrink the font a point at a
      time (the shell sees nothing); `Ctrl+0` goes back to the tab's size.
- [ ] **Duplicate a tab on a 2FA server:** no code is asked; the copy is a second shell on the same connection.
- [ ] **The taskbar jump list:** right-click the taskbar icon: the five latest saved sessions and the two tasks; each opens in the running window; with the app closed, it starts and opens it; remove one from the list and it stays away until connected again.
- [ ] **A checked checkbox's focus:** Tab through Settings and the session form with some boxes checked: only the focused checked box has a thin accent ring outside its well, not clipped at a card or scroll edge; an unchecked focused box keeps its accent border.
- [ ] **The drawer's drag by hand:** exactly one target lights up (the folder header or the no-folder bar), and no row shows a hover colour; a real drag is smooth, and Escape or losing the mouse mid-drag puts everything back.
- [ ] **The drawer's motion and light dismiss:** a click outside the drawer (the terminal, the form, a tab pill) closes it and the click still acts; moving, resizing, minimizing or Alt+Tab away from the window closes it at once; the slide in and out is smooth, and instant with Windows' animation effects off; renaming a folder from its menu looks like one slim field where the name was, and Enter saves it; `Shift+Tab` from a connected terminal opens and closes it; a click on the drawer while it slides out does nothing; a double-click on the app's icon does not maximize the window.
- [ ] **A wheel over the tab strip:** with more tabs than fit (their titles at 40 DIP), the wheel scrolls the strip sideways with no scroll bar drawn; selecting a tab (a click, `Ctrl+Tab`, `Alt+1`) scrolls its pill into view; a drag still reorders while the strip is scrolled and does not scroll it by itself.
- [ ] **The mouse on tabs:** middle-click a pill closes it, and its
      right-click opens the tab menu; a connected tab asks first. A drag reorders the tabs:
      the pill follows the pointer and the others slide aside; with Windows'
      animation effects off they jump instead; `Alt+Tab` mid-drag puts every
      pill back; after a drop `Alt+1` picks the new first tab. A 3 px move is
      a click (the tab is selected and the order unchanged), and a press on
      the pill's × that moves closes nothing.
- [ ] **Shift inside a program that takes the mouse:** in
      `tmux -f /dev/null new \; set -g mouse on`, `Shift`+drag,
      `Shift`+click and `Shift`+double-click copy instead of going to tmux.
      The first `Shift`+right-click with the marker still on screen clears
      it (the text is already copied) and sends nothing; the next pastes.
- [ ] **Link hover with a real pointer:** resting on a plain URL or an OSC 8
      link underlines the whole link and shows a hand; an OSC 8 link shows its
      address tip after half a second; moving the pointer off the terminal
      (onto the tab strip or out of the window), a non-modifier key or a
      scroll takes both away.
- [ ] **Keyboard only:** Tab order through the form and the drawer (filter,
      tree, footer buttons), the Settings dialog and both sheets, Enter
      connects, focus goes into the terminal and back to the host field after
      `exit`; `Ctrl+F` in the drawer focuses its filter, `Shift+Tab` opens
      it from a terminal, and a real keystroke typed into the open drawer
      reaches it rather than the shell.
- [ ] **150 % DPI** and moving between monitors with different scaling: text
      and 1 px borders stay crisp, fonts from the Settings dialog included.
- [ ] **The activity mark's look at 100 % and 150 %:** 10 px, an `Ok` checkmark while quiet, an `Acc` exclamation point for new output, 4 px from the pill's left edge and 4 px before the title; both shapes are legible against a quiet and the active pill.
- [ ] **A truncated tab title's hover scroll:** after 0.7 s it runs left at 60 px/s to the end, pauses 1 s, runs back, pauses, and repeats while the pointer stays; leaving the pill or pressing or dragging it stops at once and restores the `…`; a title that fits never moves; after a tab is dragged to a new place its title still scrolls; it scrolls the same with Windows' animation effects off (as in a Remote Desktop session), and the pill has no tooltip.
- [ ] **A screen reader** reads the folder, row and field names.
- [ ] **Window placement:** at 150 % DPI and on a second monitor, move and
      maximize the window, close and restart; it comes back there. Unplug the
      monitor while it is away and restart: the window is visible on the
      remaining screen.
- [ ] **NVDA announcements:** an asking tab, a lost connection, the
      question card and every message line are each announced once; a flood in the
      terminal and routine drawer status do not announce per chunk. (The
      managed UI Automation client on this .NET
      throws for the `LiveSetting` property itself; the XAML sets `Polite` and
      the WPF peer test covers the mapping.)
- [ ] **Window chrome:** snap (`Win+Left/Right`), the system menu
      (`Alt+Space`), `Alt+F4` with connected tabs asks.
- [ ] **Reduced motion, the other state:** flip Windows' animation effects and
      reconnect: the cursor blinks or stays steady, the busy line sweeps or
      not.
- [ ] **The file tab's look:** two cards equally wide, `this PC` and the server's host in `Dim`, a `BarField` path, `changed`/`size`/`name` headings, 24-high rows with folders first and `..` on top, the active card's `Acc` border, the `F2 Rename`/`F4 Edit`/`F5 Copy`/`F6 Move`/`F7 New Folder`/`F8 Delete` row, the name row, the row menu, the `copying`/`moving`/`deleting`/`asks` badge and the progress line with its ×.
- [ ] **Dragging in from a real Explorer window:** a file dropped on the server's pane copies; with Shift it still copies, and the original stays.
- [ ] **Dragging a folder out to the desktop:** it arrives whole; Cancel in Explorer's progress window stops it and leaves no half file.
- [ ] **Dropping on a folder that already has the file:** Explorer asks its own overwrite question.
- [ ] **Maximizing on a second monitor:** the window stops at that monitor's taskbar, the close button keeps its place, and restoring then shrinking stops at 900 × 520.
- [ ] **Deleting on a USB stick:** F8 says `move <name> to the Recycle Bin?`; Windows warns that the item will be deleted for good, and Cancel leaves it.
- [ ] **A server folder with thousands of files:** the window stays responsive while the pane opens.
- [ ] **Selecting, copying and pasting with the mouse in the command line:** a drag marks text, a right press copies it, and the next right press pastes; the paste stays on one line.
- [ ] **`ls` in a folder with thousands of files:** the command line prints the names and the window stays responsive.
- [ ] **A copy over a slow link:** the progress line's percent, speed and time left track it, and typing in the terminal stays quick.
- [ ] **A real `~/.ssh/config`:** copy yours, point `SSH_CONFIG` at the copy
      and import; the preview matches `ssh -G`.
- [x] **A real Windows host over RDP:** the certificate warning can be read and
      answered; `keys` `here`, `on the remote` and `full screen only` behave as
      named. *2026-11-26, Windows 11, by the user: Alt+Tab and the Windows key
      act locally with `here`, on the remote with `on the remote`; `full screen
      only` then acted like `here`, as the app had no full screen (PLAN.md
      3.13); its full-screen meaning is now the unchecked item above.*
- [x] **RDP wrong password:** the control's message shows, and the tab opens
      the connection dialog with the message. *2026-11-26, Windows 11: Windows' credential
      prompt opened at first; it is now switched off and
      `Wrong_credentials_say_login_failed_with_no_prompt` covers it.*
- [x] **RDP short drop:** disable the network adapter for ~10 s, then re-enable
      it. The status shows `reconnecting · attempt N`, then `connected · rdp ·
      …` again; a window resize afterwards still resizes the remote desktop.
      With `SSH_RDP_TRACE` set, the trace shows `auto-reconnecting …` then
      `auto-reconnected`. *2026-11-26, Windows 11 VM: passed, with the drop
      made by a TCP relay in front of the host rather than the adapter.*
- [x] **RDP long drop:** keep the network off until the control gives up. The
      tab ends with a `failed` pill and Windows' message, and is not stuck on
      `reconnecting`. Through a jump host, cutting its SSH connection now ends
      the tab at once as `jump host jump: …` and closes the tunnel port
      (`Get-NetTCPConnection -State Listen -LocalPort <port>` returns
      nothing); the long control retry is then only on the direct drop.
      *2026-11-26, Windows 11 VM: the direct drop passed (3 attempts, about
      70 s, reason 516); the jump-host cut is now covered by
      `Through_a_jump_host_a_dropped_tunnel_ends_the_tab_and_closes_its_port`
      (ends the tab 0.8 s after the drop, tunnel port closed).*
- [x] **RDP log-off and disconnect:** log off from the remote Start menu →
      `closed` pill, grey message; disconnect from the remote Start menu →
      `closed`. *2026-11-26, Windows 11 VM: passed with `logoff` and
      `tsdiscon` typed into Win+R (not the Start menu).*
- [x] **RDP domain user:** a `DOMAIN\user` session with its saved password
      connects without asking. *2026-11-26: `COMPUTER\user` on the Windows 11
      VM.*
- [ ] **RDP in-place resize:** dragging the window edge never shows `resized by
      reconnecting`; on an older server (no display-control channel) the
      reconnect path's first attempt shows `resizing to {W}×{H} by reconnecting`
      without a cancel, then `resized by reconnecting`; a second attempt shows
      `reconnecting · attempt n of 3` with the cancel, or the status says
      ` · resize blocked by the server` when the server reports it cannot
      auto-reconnect. *2026-11-26, Windows 11 VM: in place passed (window
      resized through UI Automation, not dragged); the reconnect path, forced
      with `SSH_RDP_RESIZE=reconnect`, shows `resizing to … by reconnecting` on
      its first attempt and lands at the new size; the attempt-2 state is
      covered by `A_resize_reconnect_can_become_an_auto_reconnect`, and the
      line itself by `A_short_drop_reconnects_and_resizes_again`. No older
      host was available (2026-11-26, the user confirmed none).*
- [ ] **RDP 125 % and 150 % monitors,** including moving the window between
      them: the size and scale in the status line follow.
- [ ] **RDP keyboard focus:** click into the remote desktop, then click another
      tab pill → the app switches and the keyboard is the app's. Switch back to
      the RDP tab with its pill or `Ctrl+Tab` from another tab and type at once:
      the keys reach the remote desktop without a click. There is no key that
      releases the keyboard from the remote desktop (PLAN.md 3.13).
      *2026-11-26: the pill click passed; `Ctrl+Alt+Home` did nothing, which
      led to the no-release-key decision; the switch now gives the remote
      desktop the keyboard
      (`Switching_to_an_rdp_tab_gives_the_remote_desktop_the_keyboard`).*
- [ ] **RDP through SSH against a real host:** the first connection asks in
      the tab's card to trust the certificate the app read through the tunnel,
      and Windows shows no warning after `Trust`; a changed certificate asks
      to replace it; the tunnel closes with the tab (`netstat -ano | findstr`).
- [ ] **The highlight card's look:** four 10×10 swatches in the scheme's bright red, yellow, green and cyan at the label column, the four rows greyed while the switch is off, and the three-line preview in the scheme's colours and terminal font; changing the Appearance colour scheme recolours the swatches and preview before Save.
- [ ] **The look** against DESIGNGUIDE.md and SCREENS.md: header, pills and
      badges, the connection dialog, the empty state, the drawer, the Settings dialog and the sheets, the busy line.
- [ ] **A folder copy of a real tree** of a few thousand files in each
      direction: the progress line says `file N · <size> so far · <speed>` at
      first, then `file N of M · <size> of <size> · <time> left` once the
      listing ends, and the total never goes backwards.
- [ ] **The drawer with a few hundred real sessions:** opening it, scrolling
      to the end and typing a filter stay instant, and the rows under
      `DrawerTree` stay bounded (the acceptance test checks 2,000).
- [ ] **`agent used` during a real workload:** on a server with a forwarded
      agent, run `git fetch` through the hop and watch the status line count
      its signatures.
- [ ] **A local tab running vim and htop in `wsl.exe`** (the drawer's `local`,
      Edit…, program `wsl.exe`): the terminal's colours, mouse reporting,
      alternate screen and a window resize behave as they do over SSH, and
      leaving vim restores the scrollback.
- [ ] **A local tab with the program empty (pwsh):** PSReadLine's colours and
      `Ctrl+R` (history search) work, and a `Ctrl+Space` chord reaches the
      prompt.
- [ ] **Closing a local tab with a running `ping -t`:** the tab closes at
      once, the window stays responsive, and the `ping` ends.
- [ ] **Quitting the app with two local tabs running:** the close question
      lists them like connected tabs, both programs end, and the app exits
      within a few seconds.

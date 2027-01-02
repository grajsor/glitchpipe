# PLAN.md

What GlitchPipe (GLPi) is and how it behaves: the decisions every change is
held to. **This file is only the index; the text is in [PLANS/](PLANS), one file
a section.** Find the section here and open only its file.

- "PLAN.md 7.1.18" in the code and the documents means section 7.1.18: it is in the
  file whose name begins with `7.1-`. "PLAN.md 7" means the files under chapter 7,
  and a bare `(3.6)` inside the plan means that section. A name instead of a
  number ("PLAN.md Updates") is a heading or a word in this index.
- Changing what the app does means changing its section's file first, and the
  line here when it is no longer true. A new section gets a file and a line here.
  Numbers and headings stay as they are, since the code cites them.

The look is [DESIGNGUIDE.md](DESIGNGUIDE.md) (the design system) and
[SCREENS.md](SCREENS.md) (this app's screens), the tests that prove
each item are in [ACCEPTANCE.md](ACCEPTANCE.md), how it is built and tested is
[TOOLING.md](TOOLING.md), and ideas not planned yet are in
[FUTURE.md](FUTURE.md). The plan has the behaviour and the words, SCREENS.md has
pixels, tokens and automation ids. (`fkshh` is the name the patches and their
exports still carry.)

## 1. Scope

- [1](PLANS/1-scope.md): what the app is, what is in it and what is not

## 2. Security

- [2.1](PLANS/2.1-host-keys.md): `known_hosts`; unknown, changed, new-type and revoked keys; Replace, Add, Forget
- [2.2](PLANS/2.2-allow-list.md): the algorithms offered, in order, and the older ones a session can allow
- [2.3](PLANS/2.3-authentication.md): key, agent, password, keyboard-interactive and Kerberos logins, their questions and messages; `default` keys; New Key…, Install Public Key…; our SSH.NET patch
- [2.4](PLANS/2.4-secrets.md): passwords in Credential Manager, the offer to save, when a saved one is sent; paste filter; where Windows' libraries and outside programs are taken from (passwords in memory are in 7.0)

## 3. Connecting

- [3.1](PLANS/3.1-connection-form.md): the form's fields, Connect, Save, Cancel and failures; editing a connected tab; targets on the command line
- [3.2](PLANS/3.2-user.md): the user field, and what an empty one means
- [3.3](PLANS/3.3-terminal-type-font-colours.md): `TERM`; a session's own font and colours
- [3.4](PLANS/3.4-advanced-options.md): `Show Advanced`: keepalive, compression, older algorithms, environment, commands after login, files command
- [3.5](PLANS/3.5-port-forwarding.md): `L`, `R` and `D` lines, bind addresses, refused ports, the Forwards editor
- [3.6](PLANS/3.6-connect-at-startup.md): startup sessions; eight logins at a time at one server; `tabs.json` and reopening the last tabs
- [3.7](PLANS/3.7-connection-drops.md): loss or ending, a silent server, automatic reconnect and what it never retries, Reconnect All
- [3.8](PLANS/3.8-proxy.md): SOCKS and HTTP proxies, their password and messages
- [3.9](PLANS/3.9-jump-host.md): jump hosts, chains of them, their logins and messages
- [3.10](PLANS/3.10-agent-forwarding.md): agent forwarding: which keys, limits, the global switch, asking before each signature; the `agent keys` card
- [3.11](PLANS/3.11-x11-forwarding.md): X11 forwarding: the one-time cookie and the limits
- [3.12](PLANS/3.12-kerberos-delegation.md): handing the Kerberos ticket to the server
- [3.13](PLANS/3.13-rdp-sessions.md) (3.13.1–3.13.7): RDP: login dialog, Windows' control, fields, password, size, keyboard, full screen, certificates, jump host, RD Gateway
- [3.14](PLANS/3.14-wake-host.md): wake-on-LAN and the wake program
- [3.15](PLANS/3.15-local-programs.md): a local shell in a tab: the program, ConPTY, its end and restart
- [3.16](PLANS/3.16-reaching-the-server.md): trying every address, network errors in words, servers that need older algorithms, accounts without a shell
- [3.17](PLANS/3.17-ssh-links.md): `ssh://` links: what one may hold, the question, `--link`, the registry

## 4. Saved sessions

- [4.1](PLANS/4.1-sessions-json.md): `sessions.json`: every field's rule, loading, saving, backup; also session logs, colours and saved commands
- [4.2](PLANS/4.2-drawer.md): the drawer: launch card, filter, tree, menus, what Open does, sorting, dragging, Undo; the window's title
- [4.3](PLANS/4.3-import.md): the import sheet; `~/.ssh/config`, the export file's format, PuTTY, KiTTY, SecureCRT, WinSCP, `.rdp`
- [4.4](PLANS/4.4-export.md): the export sheet, and what a profile holds and never holds
- [4.5](PLANS/4.5-saved-layouts.md): saving, opening and renaming layouts; `layouts.json`
- [4.6](PLANS/4.6-app-files.md): how the app's own files are read, locked, written and kept when damaged
- [4.7](PLANS/4.7-two-folders.md): the settings folder and this PC's folder: what is in each, where a start looks, the move, older versions' folders

## 5. Settings

- [5.1](PLANS/5.1-settings-dialog.md): the dialog, its pages and what is on each
- [5.2](PLANS/5.2-keyboard.md): every command and its default key (the table `tools/print-keys.ps1` writes), changing a key, which keys are refused
- [5.3](PLANS/5.3-startup-and-settings-folder.md): the Startup page's session list; the settings folder's box and its question
- [5.4](PLANS/5.4-settings-json.md): `settings.json`: every setting, its default and rule; unreadable values, saving; `window.json`
- [5.5](PLANS/5.5-opening-and-apply.md): what is made on first open; Apply, OK, Defaults, Cancel

## 6. Terminal

- [6.1](PLANS/6.1-colours-and-highlighting.md): the palettes, colours a program changes, keyword highlighting
- [6.2](PLANS/6.2-keys-find-scrolling.md): which keys reach the server, the find bar, history in a narrower terminal, scrolling by keys
- [6.3](PLANS/6.3-reset.md): Reset Screen and Scrollback; what is put back when a connection ends
- [6.4](PLANS/6.4-links-zoom-wheel.md): `Ctrl`+click on links, zoom, wheel and touchpad
- [6.5](PLANS/6.5-copy-mark-paste.md): selecting and copying, Mark Text, right-click, paste and the paste box
- [6.6](PLANS/6.6-program-limits.md): limits on macros and repeats; a server that sets the clipboard (OSC 52)
- [6.7](PLANS/6.7-drawing-mouse-status-line.md): drawing failures, input methods, mouse reports, the status line and latency, scroll position
- [6.8](PLANS/6.8-how-it-is-built.md): our terminal build, the output and input paths and their buffers, the mode parser

## 7. Tabs and questions

- [7.0](PLANS/7.0-tabs.md) (7.0.1–7.0.5): tab groups; pills, Duplicate, passwords kept in memory, the tab menu, Send Input to All Tabs, Reopen Closed, Search Commands…, Go to Tab…; activity marks; the question card; one running copy, the taskbar's jump list and the start
- [7.1](PLANS/7.1-file-tab.md) (7.1.1–7.1.19): the SFTP file tab: panes, marking, filter, favourite folders, compare, permissions, search, rename many, synchronise, copying and resuming, editing, viewing, deleting, drag and drop, files as root, command line
- [7.2](PLANS/7.2-windows.md): several windows: a session's own window, closing and Exit, moving and tearing off tabs, who gets the keyboard, what is app-wide

## Updates

- [Updates](PLANS/updates.md): when and where it checks, signatures, the update card, Restart Now and going back, About's notes, how releases are signed

## 8. Look

- [8](PLANS/8-look.md): what DESIGNGUIDE.md and SCREENS.md each hold, and the look in short

## 9. Tests

- [9](PLANS/9-tests.md): the kinds of test and how they are kept apart from the user's files; deleting old unpacked copies of the exe

## When the app fails

- [When the app fails](PLANS/app-fails.md): crash and fault reports, the next start's notice, an end without a report, Windows' logoff

## 10. Risks

- [10](PLANS/10-risks.md): the known risks, each with its answer

## 11. Next

- [11](PLANS/11-next.md): nothing planned; where the ideas are

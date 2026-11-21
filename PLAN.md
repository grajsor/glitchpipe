# PLAN.md

A Windows SSH client in .NET 11 / WPF, built to this plan. The look is
[DESIGNGUIDE.md](DESIGNGUIDE.md); how the project is kept is
[AGENTS.md](AGENTS.md).

Revisions 1 and 2 are done and shipped:
- **Revision 1:** connect, host keys, key and password auth, terminal, tabs.
- **Revision 2:** saved sessions in the disconnected card.

Their full specification is in git history (`git show d5b2ce4:PLAN.md`).
Section 1 keeps what still binds every change. Sections 2–8 are
**revision 3: the host editor**; section 10 is **revision 4: the console
list** (saved connections in the console, their menu and Properties, and
saved passwords); section 11 is **revision 5: the connect screen**; section
12 is **revision 6: Kerberos and the empty user**.

## 1. Standing decisions

### 1.1 What the app is, and is not

- One SSH session per tab, in a native terminal (Microsoft.Terminal.Wpf).
- **Host keys:**
  - verified against OpenSSH `known_hosts` before any authentication;
  - unknown keys ask with **No** as the default;
  - a changed key is a hard failure with no override.
- **Authentication:** OpenSSH private keys (ed25519, ecdsa, rsa with
  `rsa-sha2-*`), a password sent as `password` or `keyboard-interactive`, or
  Kerberos as `gssapi-with-mic` (section 12).
- **Secrets:**
  - passphrases and key material are never stored;
  - a saved session's password may be saved, only in Windows Credential
    Manager (section 10.3): never in a file, log or message.
- **Not in the app:** agent / Pageant, SFTP, jump hosts, certificates, a
  light theme. Adding one is a plan change first. (Port forwarding came in
  with section 13.)

### 1.2 “Modern only”: the allow-list

Anything not listed is never offered (`AllowList.cs`). Adding an algorithm is
a change to this table first.

| Kind | Allowed, in preference order |
|---|---|
| Key exchange | `mlkem768x25519-sha256`, `sntrup761x25519-sha512`, `sntrup761x25519-sha512@openssh.com`, `curve25519-sha256`, `curve25519-sha256@libssh.org`, `ecdh-sha2-nistp256/384/521` |
| Host key | `ssh-ed25519`, `ecdsa-sha2-nistp256/384/521`, `rsa-sha2-512`, `rsa-sha2-256` |
| Cipher | `aes256-gcm@openssh.com`, `aes128-gcm@openssh.com`, `chacha20-poly1305@openssh.com` on CPUs with AES instructions; ChaCha20 first otherwise |
| MAC | `hmac-sha2-512-etm@openssh.com`, `hmac-sha2-256-etm@openssh.com` (only for a non-AEAD cipher; none is allowed) |
| Compression | `none`; a session that asks for compression (section 13.2): `zlib@openssh.com`, then `none` |
| User key | ed25519, ecdsa, rsa (signed with `rsa-sha2-*`) |

### 1.3 Terminal colours

The terminal uses the real xterm palette (`SessionView.MakeTheme`), never
design tokens:

| ANSI | normal | bright |
|---|---|---|
| black | `#000000` | `#7F7F7F` |
| red | `#CD0000` | `#FF0000` |
| green | `#00CD00` | `#00FF00` |
| yellow | `#CDCD00` | `#FFFF00` |
| blue | `#0000EE` | `#5C5CFF` |
| magenta | `#CD00CD` | `#FF00FF` |
| cyan | `#00CDCD` | `#00FFFF` |
| white | `#E5E5E5` | `#FFFFFF` |

Colours 16–255 are the standard xterm cube and grey ramp, and 24-bit colour
passes through exactly. The default background is `#000000` and the default
foreground `#E5E5E5`.

## 2. Revision 3: the host editor

A **`Sessions`** button in the header opens a page that lists saved hosts,
grouped in folders, with a filter. On that page you select a host and edit it
in place: name, folder, host, port, user, authentication, key and terminal
type. You open a host in a tab from there, and you can import hosts from
`~/.ssh/config`.

Revision 3 does:

- **A host list:** every saved session, with host, port, user, auth, key and
  terminal type.
- **Folders:** one level. A session is in one folder or in none. Folder
  headers show the count, collapse, and can be renamed in place.
- **A filter box:** narrows the list by name, host, user or folder as you
  type.
- **An editor** for the selected session, or a new one:
  - name, folder, host, port (default 22) and user;
  - auth `key` or `password`;
  - the key: `default` or a specific file;
  - the terminal type.
- **`default` key** means what `ssh` does without `-i` (section 4.1).
- **Terminal type** is chosen from a short fixed list (section 4.2).
- **Actions:** New, Duplicate, Delete (asking first, section 10.7), Save,
  Revert, and Open in a tab.
- **Import from `~/.ssh/config`:** shows a preview of the concrete `Host`
  entries with `HostName`, `User`, `Port` and `IdentityFile` resolved the way
  OpenSSH resolves them. You pick which to import and into which folder. The
  import is a one-time copy; the config file is only read.
- **The disconnected card keeps its saved-session list** for quick connects.
  Its Edit takes you to the host editor, and editing happens only there.
- **Old `sessions.json` files keep working:** version 1 files are read and
  upgraded on the first save, with a backup copy kept.

Revision 3 does **not**:

- store a password, a passphrase or key material (section 1.1; revision 4
  adds saved passwords in Credential Manager, section 10.3);
- write to `~/.ssh/config`, or keep saved sessions in sync with it. Import
  copies once; importing again skips names that already exist;
- import `Match` blocks, `ProxyJump` / `ProxyCommand`, forwarding or any other
  option the app does not have. The preview names what each host leaves
  behind;
- nest folders, or add tags, import/export of `sessions.json`, or sync;
- change how a connection is made: host keys, the allow-list and auth stay
  as they are;
- add a keyboard shortcut that the terminal would lose. `Ctrl+F` works only
  while the page has focus, where no terminal is listening.

## 3. Data: `sessions.json` version 2

File: `%APPDATA%\ssh\sessions.json`. As today, `SSH_SESSIONS` overrides the
path so tests never touch the real file.

```json
{
  "version": 2,
  "sessions": [
    {
      "name": "nas",
      "folder": "home",
      "host": "nas.lan",
      "port": 22,
      "user": "bmr",
      "auth": "key",
      "keyPath": "",
      "terminal": "xterm-256color"
    }
  ]
}
```

| Field | Rule |
|---|---|
| `name` | trimmed, 1–60 characters, no control characters, unique ignoring case (across all folders); display only, never a path |
| `folder` | trimmed, 0–40 characters, no control characters; empty = no folder. Folders compare ignoring case, and the first spelling saved is kept |
| `host` | 1–253 characters; the same characters `Session.ParseTarget` accepts. An IPv6 literal is stored without brackets |
| `port` | 1–65535, default 22 |
| `user` | 1–64 characters; no whitespace, `@`, `:` or control characters |
| `auth` | `key` or `password` |
| `keyPath` | for `key`: empty = `default` (section 4.1), or a path of at most 1024 characters, stored as typed (`~` stays `~`) and expanded at connect time. For `password`: always empty |
| `terminal` | one of the values in section 4.2; a missing value means `xterm-256color` |

**Folders have no settings and no entry of their own.** A folder exists while
at least one session is in it. Renaming a folder rewrites every session in it,
in one save.

**Loading and saving:**

- **Version 1** files (`target`, `auth`, `keyPath`) are read:
  - `target` is split with `Session.ParseTarget`;
  - `folder` is empty;
  - `terminal` becomes `xterm-256color`;
  - a stored key path is kept as it is.
- **Nothing is written on load.** The first save over a version 1 file first
  copies it to `sessions.v1.json`, once, and then writes version 2.
- **Malformed file or unknown version:** one `Bad` sentence; the file is not
  changed, and saving stays off until it is fixed (as in revision 2). An
  older build of the app that meets a version 2 file shows that same error
  and does not overwrite it.
- **Writes** are atomic (temporary file, then replace) and happen only on an
  explicit Save, Duplicate, Delete, folder rename or Import.
- **Another window changed the file:** every write first checks that the file
  is unchanged since this page loaded it (last write time and length). If it
  changed, the write is refused with
  `sessions.json changed outside this window · reload to see it` instead of
  overwriting.
- At most 100 sessions.

The connect row, `recent.json` and one-off connections stay as they are.

## 4. Behaviour

### 4.1 The default key

`default` follows OpenSSH without `-i`. It considers, in this order, the
files that exist among `id_rsa`, `id_ecdsa` and `id_ed25519` in the key folder
(`%USERPROFILE%\.ssh`, or `SSH_KEY_DIR` for tests):

1. Every one that loads without a passphrase is offered to the server, in
   that order, in one connection (SSH.NET accepts several key files).
2. If none loads without a passphrase, the first encrypted one asks for its
   passphrase in place, through the existing prompt, which names the file.
3. If the folder has none of them, Connect fails inline with
   `no default key in ~/.ssh (id_rsa, id_ecdsa, id_ed25519)`.
4. If the server refuses them all, the message names every key offered.

The editor shows what `default` resolves to on this machine as a `Dim` note
under the field, for example `tries ~/.ssh/id_ed25519`. The key dropdown
lists `default`, then each `id_*` file in the key folder (without `.pub`),
and accepts a typed path. `Browse…` opens the native file dialog in the key
folder.

The key-folder dropdown in the connect row also reads `SSH_KEY_DIR`, so no
test reads the real `~/.ssh`.

### 4.2 Terminal type

The terminal itself is always the Windows Terminal control. The terminal type
is the name the server is told (`TERM`), which decides which escape codes
programs send:

| Value | Use |
|---|---|
| `xterm-256color` (default) | every modern server |
| `xterm-direct` | programs that read 24-bit colour from terminfo; needs that terminfo entry on the server (`ncurses-term` on Debian/Ubuntu) |
| `xterm` | old servers without an `xterm-256color` entry |

`COLORTERM=truecolor` is sent for all three, because the control renders
24-bit colour whatever `TERM` says. Nothing outside this list is accepted. In
particular there is no `vt100`, `linux` or `screen`, because the emulator is
not those terminals.

`Session.ConnectAsync` takes the terminal type as a parameter. The PTY
request and the status line use it, and one-off connections from the connect
row keep `xterm-256color`.

### 4.3 Opening a session

- **`Open`** on the page (or double-click / Enter on a row) has two cases:
  - If the active tab is a `new` tab, the session fills that tab's connect
    row and connects in it.
  - Otherwise a new tab opens and connects.

  Either way the page closes and the tab shows.
- **What still asks:** a password session asks for its password in the
  tab's connect row, and an encrypted key asks for its passphrase in place.
  Both work exactly as they do for a typed connection.
- **Linked tabs:** a tab opened from a session remembers it, including its
  terminal type, for reconnects. Editing the tab's connect row target unlinks
  it, and the tab then connects with `xterm-256color` like any one-off.
- **Edits affect only future connections.** Editing a saved session never
  touches a tab that is already open.
- **The disconnected card's list:**
  - it stays flat, sorted by folder and then name, with names shown as
    `home / nas`;
  - `Connect` works as today, and now carries the terminal type;
  - `Edit` opens the host editor with that row selected;
  - `Delete` moves to the editor;
  - `Save current connection` stays, and saves version 2 with no folder and
    `xterm-256color`.

### 4.4 Folders

- **The table** groups sessions under folder header rows, sorted by name,
  ignoring case. Sessions without a folder come first, with no header.
- **A header row** shows a chevron, the folder name and the count, for
  example `home  3`.
  - Click, Enter, or Left/Right collapse and expand it.
  - Collapse state lives only in this window; every folder starts expanded.
- **Moving a session:** the editor's `folder` field is an editable combo of
  the existing folders. Typing a new name creates the folder on Save, and
  clearing it moves the session out.
- **Rename:** `F2` or `Rename` on a header opens an inline field in place.
  - Enter saves every session in that folder, in one write.
  - Renaming onto an existing folder merges the two, without asking; the
    sessions keep their own names.
  - Escape cancels.
- **No Delete Folder action.** A folder disappears when its last session
  leaves it, or is deleted.
- **New Session** while a folder header or a session in a folder is selected
  starts with that folder filled in.

### 4.5 Filter

- **A filter box** sits at the start of the page's action row:
  - placeholder `filter`;
  - `Ctrl+F` focuses it while the page has focus;
  - `Escape` in it clears it.
- **Matching:** the filter matches as you type, by case-insensitive
  substring, against name, folder, host and user. A space separates words,
  and every word must match.
- **Folders:** a folder with no matching session hides. A collapsed folder
  that has matches opens while the filter is set, and collapses again when
  it is cleared.
- **Count line:** `3 of 12 sessions` while filtering, `12 sessions`
  otherwise.
- **Hidden selection:** if the selected session is filtered out, the editor
  keeps showing it, so unsaved edits are never lost, and the table shows no
  selection.
- **Not remembered:** the filter text isn't kept when the page closes.

### 4.6 Import from `~/.ssh/config`

The file is `%USERPROFILE%\.ssh\config`, or `SSH_CONFIG` for tests. It is only
read, never written, and nothing in it is executed.

**Parser (`SshConfig.cs`)**, following `ssh_config(5)` for what it reads:

- One directive per line: `keyword value` or `keyword=value`.
  - Keywords match ignoring case.
  - Values may be double-quoted.
  - `#` starts a comment.
  - CRLF line endings and a UTF-8 BOM are fine.
- `Host` lines take several patterns, with `*`, `?` and `!` negation.
- **For each concrete alias**, every `Host` block is evaluated in file order
  against it, as `ssh -G` does:
  - a block applies if any pattern matches and no negated one does;
  - the **first** value seen for a keyword wins, so `Host *` defaults at the
    end fill only what is still unset.
- **Concrete aliases** are `Host` patterns without `*`, `?` or `!`. Those are
  what the preview lists.
- **Keywords read:** `HostName`, `User`, `Port` and `IdentityFile`; for
  `IdentityFile`, the first one. More than one becomes a note, for example
  `2 more IdentityFile lines not imported`.
- **Tokens:**
  - in `HostName`: `%h` (the alias) and `%%`;
  - in `IdentityFile`: `~`, `%d` (home), `%u` (local user), `%h`, `%r` (the
    remote user) and `%%`;
  - a value with any other token is skipped, with a note.
- **`Include`:**
  - followed, with globs;
  - a relative path resolves against `~/.ssh`;
  - nesting is limited to 16 levels (OpenSSH's limit);
  - a missing file is ignored, as OpenSSH does.
- **`Match` blocks** are skipped up to the next `Host` or `Match` line and
  reported once: `Match blocks are not imported`. This means
  `Match exec … ` never runs.
- **Keywords the app has no use for** are listed per host as notes: for
  example, `ProxyJump` → `needs a jump host (not supported)`, and
  `LocalForward` → `forwarding not imported`.
- **Values the app would refuse** make the row unselectable, with the reason:
  - a host that fails the section 3 host rule;
  - a port out of range;
  - a user with `@`.
- **Defaults:** missing `User` → the Windows user name (what `ssh` uses);
  missing `Port` → 22; missing `IdentityFile` → `default`.

**Preview** (inline on the page; no dialog):

- **Opening it:** `Import from ~/.ssh/config` in the action row replaces the
  table and editor with the import card. If the file is missing:
  `no ~/.ssh/config found`.
- **One row per concrete alias**, in file order. Columns:
  - a checkbox;
  - name (the alias);
  - host, port and user;
  - key (`default` or the path);
  - notes, in `Warn` for left-behind options and `Bad` for refusals.
- **Which rows start checked:** valid rows whose name is not saved yet. A
  name that already exists is unchecked, with the note `already saved`.
  Refused rows can't be checked.
- **Destination:** a `folder` field, default `ssh config`; empty imports
  without a folder.
- **Terminal type:** `xterm-256color` for every imported session.
- **Buttons:** `Import N sessions` (disabled at 0, and when N would pass 100)
  and `Cancel`.
- **Import:** writes the checked rows in one save, closes the preview, and
  selects the first imported session in the table.

### 4.7 The page

- **The page replaces the content area; the header stays.** Tab pills stay
  visible and every terminal keeps running behind the page. While the page
  is shown:
  - the `Sessions` button is the active pill (data-driven, DESIGNGUIDE 6.2);
  - no tab pill shows as active.
- **Leaving the page:** the `Sessions` button again, a tab pill, `+`, or
  `Escape` when focus isn't in a field.
- **Unsaved changes:** switching rows, New, Duplicate, Rename folder, an
  import, leaving the page, or closing the window with unsaved edits asks in
  the page, not in a system dialog: a bar over the button row says
  `unsaved changes to nas` with `Save`, `Discard Changes` and `Keep Editing`
  (the default; `Escape` too). Save or Discard Changes then carries on with
  what was asked.
- **Validation is inline:** one `Bad` sentence above the editor, and the
  field in error gets an `Acc` focus border. Save stays enabled, so pressing
  it shows the reason.

## 5. Look

Header, right cluster (DESIGNGUIDE 6.1): `Sessions` sits before the caption
buttons, as a header pill (6.2), Title Case like `Log` and `Settings` in the
guide. Accessible name `Sessions`, AutomationId `SessionsButton`.

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ [▣] ssh v0.1  [bmr@nas] [new] [+]                          [Sessions]  – □ × │
├──────────────────────────────────────────────────────────────────────────────┤
│ [ filter            ] [New Session] [Import from ~/.ssh/config]              │ action row, 10 px below header
│ ┌ card ───────────────────────────────────────────────────────────────────┐  │
│ │ name       host            port  user   auth   key             terminal │  │ 26 px header strip
│ │ scratch    10.0.0.9          22  root   pass…  —               xterm    │  │ no folder: first, no header
│ │ ▾ home  2                                                               │  │ folder header row
│ │   nas      nas.lan           22  bmr    key    default         xterm-256color │
│ │   pi       SIGNER_HOST       22  bmr    key    ~/.ssh/id_ed2…  xterm-256color │
│ │ ▸ work  5                                                               │  │ collapsed
│ └─────────────────────────────────────────────────────────────────────────┘  │
│ 8 sessions                                                                   │ count line, Dim
│ SESSION                                                                      │ H2 eyebrow
│ ┌ card ───────────────────────────────────────────────────────────────────┐  │
│ │ name       [ nas                         ]                               │  │
│ │ folder     [ home                      ▾ ]                               │  │
│ │ host       [ nas.lan                     ]   port [ 22    ]              │  │
│ │ user       [ bmr                         ]                               │  │
│ │ auth       [ key ▾ ]                                                     │  │
│ │ key        [ default                   ▾ ] [Browse…]                     │  │
│ │            tries ~/.ssh/id_ed25519                                       │  │ Dim note
│ │ terminal   [ xterm-256color ▾ ]                                          │  │
│ └─────────────────────────────────────────────────────────────────────────┘  │
│ message line                      [Delete] [Duplicate] [Revert] [Save] [Open] │ right-aligned
└──────────────────────────────────────────────────────────────────────────────┘
```

Import preview, in place of the table and editor:

```
│ IMPORT FROM ~/.ssh/config                                                    │ H2 eyebrow
│ ┌ card ───────────────────────────────────────────────────────────────────┐  │
│ │ [ ] name     host           port user  key              notes            │  │
│ │ [x] nas      nas.lan          22 bmr   default                           │  │
│ │ [ ] pi       SIGNER_HOST      22 bmr   ~/.ssh/id_ed2…   already saved    │  │
│ │ [x] build    build.corp     2200 ci    ~/.ssh/ci_key    needs a jump host (not supported) │
│ │ [ ] old      old.corp         22 root  default          user root@x is not valid │
│ └─────────────────────────────────────────────────────────────────────────┘  │
│ Match blocks are not imported                                                │ Dim
│ folder [ ssh config        ]                        [Cancel] [Import 2 sessions] │
```

- **Host table:** DESIGNGUIDE 7.7, with 28 px rows and the `RowSel` selection.
  - Column widths: name 1.2*, host 2*, port 60 (right-aligned), user 120,
    auth 92 (neutral badge), key 160, terminal 130.
  - Below 1100 px window width, the key and terminal columns hide (6.3).
  - The table takes the remaining height and scrolls.
- **Folder header rows:** 28 px, `Bg` background (like the table header
  strip), name in `Fg`, count in 11 px `Dim`, and an 8 × 4 chevron in `Dim`
  (`Fg` on hover). Sessions in a folder indent 16 px in the name column.
- **Filter box:** DESIGNGUIDE 7.3, 240 px wide.
- **Editor card:** the settings table of 7.14. Key column 120, value column
  flexible; the port field is 80 px. Labels lowercase, actions Title Case.
- **Buttons:** `Delete` is neutral, with `Bad` text only on hover, never
  filled red. `Save` is the default button, not `Open`.
- **Import card:** the same table rules, with a checkbox column (7.4) of
  32 px and a flexible notes column.
- **Empty states**, one `Dim` sentence each:
  - no sessions: `no saved sessions yet · New Session or Import from ~/.ssh/config`;
  - filter without matches: `no session matches “xyz”`.
- **At 900 × 520:** the action row, table header, two rows, the editor card
  and the button row fit, and the table scrolls. In the action row, the
  import button's label shortens to `Import…` below 1000 px.
- **New tokens:** none. Any new colour would be a token in `Theme.xaml`
  first, documented in DESIGNGUIDE.md.

DESIGNGUIDE.md gets a section 17 for this page. Its section 16 is updated:
the card's list keeps Connect and Edit, and editing moves to the page.

## 6. Steps

Work on a branch, in order. **A step is done only when its check passes,
with the result quoted in the change description:**
- the listed tests, new and existing;
- `.\build.ps1` at 0 warnings.

Steps that change anything visible also run `.\build.ps1 -Acceptance` with
the fixture up (`wsl.exe -e bash tests/sshd/up.sh`). Each new test must fail
before its step's change and pass after it. Docs (README, ACCEPTANCE.md)
change in the step that changes behaviour. Commit per step when asked.

Test isolation, for every new test:
- **Driver variables:** `AppDriver` sets `SSH_SESSIONS`, `SSH_KNOWN_HOSTS`,
  `SSH_KEY_DIR` and `SSH_CONFIG` to the test's own folder.
- **Never the real files:** no test reads or writes the real `~/.ssh`, the
  real `~/.ssh/config` or the real `sessions.json`.
- **Fixture keys:** they are copied into that folder under `id_*` names when
  a test needs default keys.

### Step 0: baseline

Branch from `master`. Run everything once so later failures are new
failures.

**Check:**
- `.\build.ps1 -Acceptance`: all unit, live and acceptance tests pass;
- `pwsh -File smoke.ps1 -Exe .\Ssh.App.exe` passes.

### Step 1: data model and store, version 2

- **`SavedSession`:** becomes `Name`, `Folder`, `Host`, `Port`, `User`,
  `Auth`, `KeyPath` and `Terminal`, with validation per section 3. `Target`
  becomes a computed `user@host[:port]`, so the card list and the connect row
  keep working.
- **`SavedSessionStore`:**
  - reads version 1 and 2 and writes version 2;
  - makes the one-time `sessions.v1.json` backup;
  - detects that the file changed since it was loaded (section 3);
  - has one `RenameFolder` operation that rewrites every session in a folder
    in one write.
- **Rest of the app:** builds unchanged, and the card list shows the same
  rows.

**Check:** new tests in `SavedSessionStoreTests`:
- every field rule in section 3, at its limits and one past;
- folder comparison ignores case and keeps the first spelling;
- `RenameFolder`: in one write, merging into an existing folder, and a name
  clash between sessions is impossible (names are unique across folders);
- version 1 file → load → identical rows, file bytes unchanged;
- first save over version 1 → `sessions.v1.json` equals the original and the
  new file is version 2; a second save does not touch the backup;
- an unknown version, or a version 2 file with an unknown `terminal`, is an
  error and the file is unchanged;
- any write after an outside change is refused; a write after a reload works;
- the JSON still holds no `password`, `passphrase` or key material
  (existing test, extended to version 2).

The existing acceptance test `Saved_sessions_round_trip_edit_and_delete`
must still pass.

### Step 2: terminal type and default key in `Session`

- **Terminal type:** `ConnectAsync` takes it, validated against section 4.2.
  The PTY request and the status line use it.
- **Default key:** an `AuthRequest` with `Kind = Key` and an empty `KeyPath`
  means the default key (section 4.1), from `SSH_KEY_DIR` or `~/.ssh`. The
  messages are the ones in section 4.1.
- **`SessionView.LoadKeys`:** also reads `SSH_KEY_DIR`.

**Check:**
- **`LiveTests`, against the fixture:**
  - `$TERM` matches each of the three terminal types;
  - `COLORTERM` is still `truecolor`.
- **`LiveTests`, `SSH_KEY_DIR` with fixture keys:**
  - only `id_ed25519` present → connects;
  - an unauthorised `id_rsa` plus an authorised `id_ed25519` → connects;
  - only an encrypted `id_ed25519` → the passphrase is asked for that file;
  - an empty folder → the `no default key` message;
  - only unauthorised keys → the message names each one.
- **Unit:** an unknown terminal type is rejected before any network I/O.
- **The output path is unchanged:** the benchmark echo test (`SSH_BENCH=1`,
  `Terminal_keystroke_echo_latency`) stays within 10 % of 0.50 ms.

### Step 3: the `Sessions` button and an empty page

- **Header:** the `Sessions` pill (section 5) toggles a page that replaces
  `TabHostsGrid`, using section 4.7's rules for active state and leaving the
  page.
- **Page:** only the action row and the empty table card for now.
- **Terminals:** hidden, not destroyed, while the page is shown, so the
  native window cannot draw over the page.

**Check:** new acceptance test `Sessions_button_opens_the_page_and_tabs_keep_running`:
- **Setup:** connect a tab, start `seq 1 300000` slowly (`sleep 0.01`
  between lines).
- **Page shows:** open the page; it shows, the `Sessions` pill is active and
  no tab pill is.
- **Terminal keeps running:** a capture of the window shows the page, not
  terminal pixels.
- **Back:** after 2 s, go back with the tab pill; the terminal shows output
  later than when the page opened.
- **Other ways out:** `Escape` and `+` also leave the page (`+` opens a tab).

Manual: the page at 900 × 520 and at 150 % DPI.

### Step 4: the host table

- **Table:** section 5's table bound to the store, with the count line and
  the empty state. Folder grouping comes in step 10; until then the table is
  flat.
- **Read errors:** a read error shows section 3's sentence.
- **Narrow windows:** the column hiding below 1100 px.

**Check:** new acceptance test `Host_table_lists_version_1_and_2_files`:
- **Version 2:** with a seeded version 2 file of three sessions, the UIA rows
  show every column's text, and the count line reads `3 sessions`.
- **Version 1:** with a seeded version 1 file, its rows show as version 2
  would, and the file is unchanged.
- **Malformed file:** the error sentence shows, there is no table, and New
  Session is disabled.
- **Empty or missing file:** the empty-state sentence.
- **Narrow window:** at 1000 px width, the key and terminal headers are
  absent.

### Step 5: the editor (new, edit, save, revert)

- **Editor card:** section 5's card for the selected row, with `New Session`
  starting a blank one: no folder, port 22, auth `key`, key `default`,
  terminal `xterm-256color`.
- **Save:**
  - validates (section 3);
  - writes the file and keeps the row selected;
  - the table updates in place.
- **Revert:** restores the last saved values.
- **Unsaved changes:** section 4.7's question when switching rows or leaving
  the page.
- **Folder field:** a plain text field for now; it becomes a combo in
  step 10.

**Check:**
- **Unit:** the editor's validation produces the right message for each
  field rule, so the step-1 rules aren't duplicated in the view.
- **New acceptance test `Host_editor_creates_edits_and_validates`:**
  - **Create:** New Session, fill all fields, Save → the row appears and the
    file holds exactly those values.
  - **Edit:** change the port and Save → the file changes; Revert after an
    edit → the field returns to the saved value.
  - **Validation:** an empty host, port `0`, port `65536`, a user with `@`,
    or a duplicate name (any case) → one `Bad` sentence each, and nothing is
    written.
  - **Unsaved changes:** an edit, then a click on another row → the page's
    unsaved-changes bar (section 4.7). Keep Editing keeps the edit, Discard
    Changes drops it.
  - **Outside change:** the file changed under the page → Save is refused
    with the reload sentence.

### Step 6: the key field

- **Dropdown:** `default` plus `SSH_KEY_DIR`'s `id_*` files, an editable
  path, the resolved-default note, and `Browse…`.
- **Password auth:** switching auth to `password` hides the key field and
  clears `keyPath` on save.

**Check:** extend `Host_editor_creates_edits_and_validates`:
- **Dropdown items:** with `SSH_KEY_DIR` holding `id_ed25519`, `id_rsa` and
  `id_rsa.pub`, the dropdown lists `default`, `~/.ssh/id_ed25519` and
  `~/.ssh/id_rsa`, and no `.pub` file.
- **The note:** reads `tries ~/.ssh/id_rsa, ~/.ssh/id_ed25519`.
- **A typed path** is saved as typed.
- **`password`, then Save** → the file has `keyPath: ""`.

Manual: `Browse…` opens in the key folder, and the chosen file lands in the
field. A file dialog can't be driven without OS input.

### Step 7: the terminal field

**Change:** the terminal dropdown, with section 4.2's three values and a
`Dim` one-line note per value.

**Check:** extend `Host_editor_creates_edits_and_validates`. Only those three
values are offered, and the saved file holds the chosen one.

### Step 8: Delete and Duplicate

- **Delete:** asks `delete saved session nas?` in the header bar (section
  10.7), with Cancel as the default.
- **Duplicate:** creates `nas (2)` (then `(3)`) with the same values,
  selected and saved.

**Check:** new acceptance test `Delete_and_duplicate_ask_and_act`:
- **Delete, No:** the row and the file are unchanged.
- **Delete, Yes:** the row is gone, the file has no entry, and the selection
  moves to the next row.
- **Duplicate twice:** `nas (2)` and `nas (3)` exist with identical fields.
- **Limit:** at 100 sessions, Duplicate and New Session are disabled and say
  why.

### Step 9: Open from the page

**Change:** section 4.3. `Open`, double-click or Enter opens the session in
the active `new` tab or in a new tab, connects, and the tab is linked.

**Check:** new acceptance test `Opening_a_session_connects_with_its_settings`:
- **Key and terminal:** a key session with terminal `xterm`, opened from a
  `new` tab, connects in that same tab, and `echo $TERM` prints `xterm`.
- **New tab:** opening a second session while the first is connected adds a
  tab, and the first is untouched.
- **Password session:** the tab shows the password box empty and connects
  after the password is typed. Nothing new appears in `sessions.json` or
  `recent.json`.
- **Default key:** with `SSH_KEY_DIR` holding the fixture key as
  `id_ed25519`, the session connects.
- **Reconnect:** after `exit`, Connect in the same tab still uses the
  session's terminal type.
- **Edits don't reach open tabs:** editing the session while its tab is open
  doesn't change that tab.

### Step 10: folders

- **Change:** section 4.4:
  - folder header rows with count and collapse;
  - sessions without a folder first;
  - the editor's folder combo;
  - New Session inherits the selected folder;
  - in-place rename with `F2` / `Rename` (one write, merge allowed).
- **Grouping:** use WPF's own grouping on the table's collection view, not a
  hand-made tree, so the table keeps its row and header automation for UIA.

**Check:** new acceptance test `Folders_group_collapse_and_rename`:
- **Grouping:** with a seeded file of sessions in `home` (2), `work` (3) and
  none (1), the table shows the folderless session first, then `home  2` and
  `work  3`, sorted, with UIA group items.
- **Collapse:** collapsing `work` hides its three rows. Expanding shows them,
  and a reopened page starts expanded.
- **Moving:** setting a session's folder to `lab` and saving creates `lab  1`.
  Clearing it moves the session to the top, and `lab` disappears.
- **Rename:** renaming `home` to `Home Lab` gives one write, and both sessions
  are in `Home Lab`. Renaming `Home Lab` to `work` merges into `work  5`.
  Escape in the rename field changes nothing.
- **New Session:** with a session in `work` selected, New Session starts with
  folder `work`.

### Step 11: filter

**Change:** section 4.5: the filter box, `Ctrl+F`, the count line, hiding of
empty folders and auto-expand, and the editor keeping a filtered-out
selection.

**Check:**
- **Unit:** the match function, for words, case, every field, an empty
  filter and leading or trailing spaces.
- **New acceptance test `Filter_narrows_the_table`:** with 12 seeded sessions
  across folders:
  - **Matching:** typing `pi` shows the matching rows and `n of 12 sessions`;
    folders without matches are hidden.
  - **Words:** `bmr home` must match both words.
  - **Collapsed folder:** with a match inside, it opens while the filter is
    set, and is collapsed again after `Escape` clears it.
  - **Hidden selection:** the selected session filtered out still shows in
    the editor, with an unsaved edit intact.
  - **No match:** the `no session matches` sentence.
  - **`Ctrl+F`:** posted to the page window, it focuses the filter. A real
    `Ctrl` can't be posted, so the test calls the same command through its
    UIA invoke, and the real chord is on the manual list.

### Step 12: the `~/.ssh/config` parser

**Change:** `SshConfig.cs` per section 4.6: no UI, no writes, no process
started.

**Check:** new `SshConfigTests` (unit):
- **Syntax:** `keyword value`, `keyword=value`, quoted values, comments,
  CRLF, BOM, mixed-case keywords.
- **Patterns:** several patterns on one `Host` line; `*` and `?`; `!` negation
  vetoing a block; only concrete aliases listed.
- **First value wins:** a later `Host *` fills only unset keywords; an earlier
  `Host *` wins over a specific block (OpenSSH order).
- **Tokens:** `HostName %h.lan`, `IdentityFile ~/.ssh/%h_ed25519`, `%%`; an
  unknown token gets a skip note.
- **`Include`:** relative to `~/.ssh`, globs, a missing file ignored,
  recursion stopped at 16 with a note.
- **`Match`:** blocks skipped and reported once. A `Match exec` line is
  parsed, never run: the test points it at a command that would create a
  file, and the file must not exist.
- **Notes:** `ProxyJump` and `LocalForward`; refused rows (a port out of
  range, a host with a space, a user with `@`); defaults (`User` → Windows
  user, `Port` → 22, no `IdentityFile` → `default`).
- **Cross-check against OpenSSH:** where `ssh.exe` exists, `ssh.exe -G
  <alias> -F <config>` agrees with the parser on `hostname`, `user`, `port`
  and the first `identityfile`, for every alias in the test configs.
  - The configs have no `Match exec`, so `ssh -G` runs nothing either.
  - Without `ssh.exe`, this check is Inconclusive, not passed.

### Step 13: import preview

**Change:** section 4.6's preview card, the folder field, `Import N sessions`
and `Cancel`.

**Check:** new acceptance test `Import_from_ssh_config`. `SSH_CONFIG` points
at a test config with five aliases:
- **Rows:** the preview shows five rows with their resolved values and notes.
  - The existing name is unchecked with `already saved`.
  - The `ProxyJump` host is checked, with its note.
  - The invalid one can't be checked.
  - `Match blocks are not imported` shows.
- **Import:** with folder `ssh config`, `Import 3 sessions` adds three rows
  under `ssh config  3` in one write.
- **Unchanged files:** the config file's bytes are unchanged.
- **Importing again:** all rows show `already saved`, and the button reads
  `Import 0 sessions`, disabled.
- **Cancel:** changes nothing.
- **Limit:** at 98 saved sessions, checking three rows disables Import and
  says why.
- **No config:** a missing `SSH_CONFIG` file shows `no ~/.ssh/config found`.
- **It connects:** one imported session opens and connects to the fixture
  (the config names `127.0.0.1`, port 2222, `sshtest` and the fixture key).

### Step 14: the disconnected card follows

- **Card list:**
  - flat, sorted by folder then name, shown as `folder / name`;
  - `Connect` carries the terminal type;
  - `Edit` opens the page with that row selected;
  - `Delete` is removed from the card.
- **`Save current connection`:** writes version 2.

**Check:**
- **`Saved_sessions_round_trip_edit_and_delete`:** updated to the new card,
  with editing through the page.
- **Card Edit:** a new assertion that `Edit` on a card row opens the page
  with that row selected, its folder expanded and the filter cleared.
- **Everything else:** all other acceptance tests still pass.

### Step 15: keyboard, accessibility, small windows

- **Keyboard:**
  - Tab order: filter → action buttons → table (one stop) → editor fields →
    buttons;
  - in the table, Up/Down move across sessions and folder headers;
    Left/Right collapse and expand; Enter opens a session or toggles a
    folder; `F2` renames a folder; `Delete` asks;
  - in a field, `Escape` reverts that field.
- **Accessible names:** every control has one; rows expose their cells, and
  folder headers expose their expand/collapse state.

**Check:**
- **New acceptance test `Host_editor_keyboard_and_names`, with UIA only:**
  - every control on the page, the editor and the import card has a
    non-empty name;
  - the table exposes rows, groups with the ExpandCollapse pattern, and
    header items;
  - the window at 900 × 520 shows the action row, two rows, the whole editor
    and the button row inside the window bounds.
- **Manual:** Tab order and `Ctrl+F` with a real keyboard; 150 % DPI; a
  screen reader reads the folder, row and field names.

### Step 16: docs, publish, full run

- **README:**
  - what the app does;
  - `sessions.json` version 2 with folders, and the backup;
  - the import, and what it leaves behind;
  - `SSH_KEY_DIR` and `SSH_CONFIG`;
  - the test counts.
- **ACCEPTANCE.md:** a row per new test, plus the manual items from steps 3,
  6, 11 and 15.
- **DESIGNGUIDE.md:** section 17 (page, folders, filter, import card), and
  the section 16 update.
- **AGENTS.md:** layout (`SshConfig.cs`, new tests) and the key-folder and
  config rules for tests.

**Check:**
- `.\build.ps1 -Acceptance`: all green, with the counts quoted;
- `smoke.ps1` passes;
- the published exe's size before and after, in the change description;
- the manual list walked once against the fixture and the Pi 5
  (`bmr@SIGNER_HOST`) as the real host, including an import from a real
  `~/.ssh/config` copy pointed at with `SSH_CONFIG`.

## 7. Acceptance (revision 3 is done when all pass)

| Item | Test |
|---|---|
| Version 2 store with folders, migration with a backup, folder rename, outside-change refusal, no secrets | `SavedSessionStoreTests` (step 1) |
| Terminal type reaches `$TERM`; default key follows OpenSSH order and messages | `LiveTests` (step 2) |
| `Sessions` opens and leaves the page; terminals keep running | `Sessions_button_opens_the_page_and_tabs_keep_running` |
| Table lists version 1 and 2 files; errors; empty state; narrow columns | `Host_table_lists_version_1_and_2_files` |
| Create, edit, revert, validate, key field, terminal field, unsaved-changes question | `Host_editor_creates_edits_and_validates` |
| Delete asks (No default); Duplicate; 100 limit | `Delete_and_duplicate_ask_and_act` |
| Open uses the session's key, terminal and tab rules; password still asked; nothing secret written | `Opening_a_session_connects_with_its_settings` |
| Folders group, collapse, move, rename and merge | `Folders_group_collapse_and_rename` |
| Filter by words over name, folder, host and user; auto-expand; selection kept | `Filter_narrows_the_table` and its unit tests |
| `~/.ssh/config` parsed like OpenSSH (agrees with `ssh -G`); nothing executed | `SshConfigTests` (step 12) |
| Import preview, notes, refusals, duplicates, limit, one write, config untouched; an import connects | `Import_from_ssh_config` |
| Card list: folder / name; Connect/Edit; Save current connection writes version 2 | `Saved_sessions_round_trip_edit_and_delete` (updated) |
| Names, groups, table structure, fit at 900 × 520 | `Host_editor_keyboard_and_names` |
| Browse dialog, real `Ctrl+F` and Tab order, 150 % DPI, screen reader, a real host, a real config | manual (ACCEPTANCE.md) |

## 8. Risks

| Risk | Plan |
|---|---|
| A version 1 file is lost or garbled by the upgrade | nothing is written on load; the first save keeps `sessions.v1.json`; step 1 tests both |
| Two app windows overwrite each other's edits | every write is refused if the file changed since load (step 1, step 5) |
| The native terminal window draws over the page (airspace) | terminals are hidden while the page is shown; step 3 checks the pixels |
| Offering several default keys trips the server's `MaxAuthTries` (default 6) | at most three default keys; the message names them |
| `xterm-direct` is missing on a server | the note says so; `xterm-256color` stays the default |
| The config parser disagrees with OpenSSH | step 12 cross-checks against `ssh.exe -G`; the preview shows every resolved value before anything is saved |
| A config runs code (`Match exec`, `ProxyCommand`) | the parser never starts a process; step 12 proves `Match exec` does not run |
| WPF grouping breaks the table's UIA structure or keyboard paging | step 10 tests UIA groups; step 15 tests keys; a hand-made list is the fallback, kept to one control |
| A rename merges folders by accident | merging only moves sessions between folders; names stay unique, and nothing is lost or overwritten |
| `Browse…` can't be automated | it's on the manual list; typed paths, the same code path after the dialog, are automated |
| Header crowding at 900 px with many tabs | `Sessions` sits in the fixed right cluster; tab pills clip first (as today) |

## 9. Later revisions

1. Windows OpenSSH agent for keys.
2. Port forwarding and jump hosts, per saved session; the import would then
   carry `ProxyJump` and `LocalForward` instead of noting them.
3. Nested folders, if one level stops being enough.
4. SFTP as a second view.

## 10. Revision 4: the console list

Asked for after revision 3: the console is where saved connections live.

### 10.1 What a new tab shows

- A tab that is not connected shows its saved connections in the console
  area, as revision 3's card does, from the first window on.
- Each row keeps its `Connect` button; `Properties` replaces `Edit`.
- The connect row keeps `Save` (before connecting) and the status line keeps
  `Save` and `Disconnect` (while connected).

### 10.2 The row menu

Right-click on a row (or the Menu key, or `Shift+F10`) opens:

| Item | Does |
|---|---|
| `Connect` | fills this tab and connects, as the row's button |
| `Connect in New Tab` | a new tab connects with this session |
| `Properties` | the properties form for this row (10.4) |
| `Duplicate` | `NAME (2)`, with every field; it shares the target's saved password (one per `user@host[:port]`) |
| `Delete` | asks `delete saved session NAME?` (section 10.7), Cancel default; removes its saved password when no other password session uses the same target |
| `Show in Sessions` | the Sessions page with this row selected |

`Enter` connects, `Delete` deletes (asking), `F2`/`Alt+Enter` opens Properties.

### 10.3 Saved passwords

- **Where:** Windows Credential Manager, one generic credential per target,
  named `ssh:user@host[:port]`, persisted on this machine for this Windows
  user (DPAPI-encrypted by Windows). `SSH_CREDENTIAL_PREFIX` replaces `ssh:`
  for tests, which delete what they write.
- **Never:** in `sessions.json`, `recent.json`, a log, a message, an
  accessible name, or the clipboard. The password box is cleared after use.
- **Use:** connecting a password session (from the list, the page, a
  duplicate tab or a reconnect) uses the saved password when the password box
  is empty. A refused saved password says
  `authentication failed: the server refused the saved password` and the box
  waits for a typed one; the saved one stays until Properties changes it.
- **Not saved:** passphrases, and passwords of one-off connections.

### 10.4 Properties

An in-place form in the console area, replacing the list until Save or
Cancel:

| Field | Notes |
|---|---|
| name, folder, host, port, user | validated as on the page (section 3) |
| auth | `key` or `password` |
| password | for `password` auth: a password box. Empty keeps the saved one; `saved` / `not saved` beside it; `Forget saved password` removes it |
| key | for `key` auth: `default`, the `id_*` files, any path, `Browse…` |
| terminal | `xterm-256color`, `xterm-direct`, `xterm` |

- Save writes `sessions.json` once (refusing an outside change, as the page
  does), then the password: a typed one is saved; changing the target moves
  a saved one to the new target; switching to `key` forgets it if no other
  password session uses that target.
- Cancel and `Escape` change nothing. Errors are inline under the form.
- **The Sessions page editor follows the same rule:** saving a changed target
  moves the saved password, switching to `key` forgets it (unless another
  password session uses that target), and Delete forgets it the same way.

### 10.5 Steps (each step's tests pass before the next)

1. **`SavedPasswords`** (Credential Manager read/write/delete) with a unit
   test that round-trips a password under a test prefix and deletes it.
2. **Connect uses a saved password**, and a refused one says so. Acceptance:
   `Saved_password_connects_and_a_refused_one_asks`.
3. **The row menu** (10.2). Acceptance: `Console_list_menu_acts`.
4. **Properties** (10.4), including the password. Acceptance:
   `Properties_edit_a_saved_connection_in_place`.
5. **Docs:** README, AGENTS.md security invariant, and this section.

### 10.6 Acceptance

| Item | Test |
|---|---|
| A saved password connects without asking; nothing secret in `sessions.json` | `Saved_password_connects_and_a_refused_one_asks` |
| A wrong saved password is refused by name and the box waits | same |
| Menu: Connect, Connect in New Tab, Duplicate, Delete (No default), Show in Sessions | `Console_list_menu_acts` |
| Properties changes user, auth, password, key, terminal; Cancel changes nothing | `Properties_edit_a_saved_connection_in_place` |
| The page editor moves a saved password with the target and forgets it for key auth | `Page_editor_moves_and_forgets_a_saved_password` |

### 10.7 Questions in the app, not in system dialogs

- Deleting a saved session (page or console), closing a connected tab and
  closing the window with connected tabs ask in the **header bar**, over the
  tab pills: the question in `Warn`, an action button (`Delete`, `Close`,
  `Close All`) and `Cancel`, which is the default (`Escape` too). Not over
  the terminal: WPF cannot draw on the native terminal window, and the
  terminal never resizes for a question.
- Unsaved edits on the Sessions page use the page's own bar (section 4.7).
- **The unknown host-key prompt stays a native dialog** with **No** as the
  default: it is a security decision and must not be missed.
- Acceptance: every test that deletes or closes answers the header bar and
  asserts no system dialog appeared (`AppDriver.WaitConfirmAsync`).

### 10.8 A refused key falls back to the password

Like ssh(1): when the server refuses the key but lists `password` or
`keyboard-interactive` as still possible, the tab switches to password auth,
says `authentication failed: the server refused the key … · enter the password`
and focuses the password box. Enter connects with it. Live:
`Refused_default_keys_are_all_named` (`PasswordAllowed`); acceptance:
`A_refused_key_asks_for_the_password_like_ssh`.

### 10.9 The copy box

`Shift`+click, `Shift`+double-click and `Shift`+drag no longer copy straight
away. A box opens at the pointer with what the gesture picked (the word for a
click, the selection otherwise), editable; `Copy` (or Enter) puts the edited
text on the clipboard; `Cancel`, Escape, a click in the terminal, another tab
or the window losing focus close it without copying. It is a popup (its own
window), so it can sit over the native terminal. Plain double-click still
copies the word at once; right-click still pastes. Acceptance:
`Shift_gestures_open_an_editable_copy_box`.

## 11. Revision 5: the connect screen and startup sessions

Asked for after using it: connecting should be as easy as in SecureCRT or PuTTY,
with every connection option on the first screen, and chosen sessions should
connect when the app starts.

### 11.1 The connect screen

A tab that is not connected shows the **connect screen** in place of the
terminal (the connect row, the message line and the console list of revision
4 are gone):

- **Left:** a filter box, the saved sessions grouped under folder headers
  (sessions without a folder first), `New`, `Duplicate`, `Delete`. A session
  marked to connect at startup shows `⚡`. The row menu (right-click, Menu
  key) keeps `Connect`, `Connect in New Tab`, `Duplicate`, `Delete`,
  `Show in Sessions`; double-click or Enter connects.
- **Right:** every option of the connection, always visible: name, folder,
  host and port, user, auth, password (with `save password`), key (picked, never
  typed: `default`, the `~/.ssh/id_*` files or `Browse…`), terminal type, `connect at startup`; then `Connect`, `Save`,
  `Save & Connect`, and the message line.
- Selecting a session fills the form; `New` empties it. The host field also
  takes `user@host[:port]` (and the recent targets): leaving it, or
  connecting, splits that into host, user and port.
- **Connect** uses the form as it stands; unsaved edits are a one-off. A
  saved password is used when the form still has the session's target.
- **Save** writes the form as that session (renaming it if the name changed)
  or, after `New`, as a new one. `save password` ticked with a typed password
  saves it in Credential Manager; unticked forgets it; ticked and empty keeps
  it. **Save & Connect** saves, then connects with what was typed.
- While connected, the status line keeps `Save` and `Disconnect` (revision 4).
  Properties (10.4) is replaced by the form.

### 11.2 Connect at startup

- `connect at startup` is a session field (`startup` in `sessions.json`
  version 2, false when missing; the Sessions page and import keep it).
- When the app starts, each such session opens in its own tab, in folder and
  name order, and connects. A tab that needs the user (no saved password, an
  encrypted key's passphrase, an unknown host key) asks in that tab and waits;
  the others carry on. With none ticked, one new tab opens as before.

### 11.3 Acceptance

| Item | Test |
|---|---|
| The form fills from a session, New empties it, `user@host:port` splits; Save, Save & Connect with a saved password | `Connect_screen_saves_and_connects` |
| Startup sessions open in their own tabs; a password session without a saved password waits in its tab | `Startup_sessions_connect_in_their_own_tabs` |

## 12. Revision 6: Kerberos and the empty user

Asked for: Kerberos as in PuTTY, and the user name as PuTTY handles it.

### 12.1 Kerberos

- **What:** `gssapi-with-mic` (RFC 4462 section 3) with the Kerberos V5
  mechanism only, through Windows SSPI (`SspiKerberosContext`): the
  logged-on user's ticket for `host/<host as typed>`, no password typed.
- **Not:** `gssapi-keyex` (it would replace the host-key check, which must
  come before any authentication), credential delegation (ticket
  forwarding), other GSS mechanisms, SPNEGO.
- **SSH.NET** has no GSS-API support and cannot be extended from outside
  (`Session.SendMessage` and message registration are internal). It is
  built from upstream's 2026.0.1 tag with `external/sshnet/gssapi.patch`
  (`IGssapiContext`, `GssapiWithMicAuthenticationMethod`, messages 60–66) by
  `external/sshnet/build.ps1`, as package `SSH.NET 2026.0.1-gssapi.1`, the
  only source for SSH.NET (`nuget.config`). The patch is written to be
  offered upstream; when upstream has it, the patch goes.
- **Messages:** an SSPI failure says what to fix
  (`kerberos: the domain does not know host/x · use the host's full name`,
  `kerberos: this Windows logon has no Kerberos ticket · …`); a server that
  refuses says `authentication failed: the server refused kerberos`; one
  without it says `the server does not offer kerberos (gssapi-with-mic)`.
  No automatic fallback to a password.
- **Data:** `auth` `kerberos` in `sessions.json` version 2; no key path.

### 12.2 The empty user

PuTTY's "when username is not specified", per session:

| `if empty` | Connect with an empty user |
|---|---|
| `Windows user (name)` (default, as ssh) | logs in as the Windows user name |
| `ask (login as)` | the message line says `login as: enter the user name` and the user field takes focus; Enter connects |

- `askUser` in `sessions.json` (false when missing); the user is saved as
  typed, so an empty one stays empty. The Sessions page shows it as
  `name (windows)` or `ask`.
- A saved password needs a user: saving one for an asking session with an
  empty user says `a saved password needs a user`.
- A startup session that asks waits in its tab (section 11.2).

### 12.3 Tests

- **Fixture:** a private MIT realm `SSHTEST.TEST` (KDC on 127.0.0.1:8888,
  everything in `tests/sshd/out/krb5`, the distro's `/etc/krb5.conf`
  untouched) and sshd `kerberos` on 2225 (gssapi-with-mic or password, no
  keys). Windows cannot reach that KDC without changing system settings, so
  LiveTests make the tokens with MIT GSS-API in WSL
  (`tests/sshd/gss_client.sh`, `WslKerberosContext`), through
  `AuthRequest.KerberosContext`.
- **Manual:** a domain-joined Windows logon against a domain host (SSPI).

| Item | Test |
|---|---|
| Kerberos logs in; sshd checks the MIC | `LiveTests.Kerberos_logs_in_with_gssapi_with_mic` |
| A principal not allowed for the user is refused by name | `Kerberos_for_another_user_is_refused` |
| A context error reaches the message line | `Kerberos_context_errors_reach_the_message` |
| A server without Kerberos says so | `Kerberos_against_a_server_without_it_says_so` |
| `kerberos` and `askUser` round-trip; the empty user resolves like PuTTY | `Kerberos_and_an_empty_user_round_trip_and_resolve_like_putty` |
| `login as` in the form; Kerberos hides key and password; saved as typed | `Empty_user_asks_like_putty_and_kerberos_is_offered` |
| Kerberos against a domain host with the Windows logon's ticket | manual |

## 13. Revision 7: settings, fonts and connection features (planned)

Asked for after revision 6: the features SSH clients such as PuTTY have and
fkshh lacks, set app-wide in a settings page and toggled per connection, plus
fonts. This section changes section 1.1's "Not in the app" list (port
forwarding, jump hosts, agent and certificates move in) and section 1.2
(compression and certificate algorithms, opt-in). Every risky option is off
by default and shows in the status line while on.

### 13.1 Where settings live

- **`Settings`** in the header opens an in-app page (like `Sessions`, no
  system dialog), written to `%APPDATA%\ssh\settings.json`:
  - **app font:** a monospace family and size for the interface (DESIGNGUIDE
    4.1: monospace only; the `Mono` resource becomes dynamic);
  - **session defaults:** every per-connection option below, used by every
    session that says `default`.
- **Per connection:** the connect form gains an `advanced` section (folded by
  default). Each option is `default` (the settings page's value), or set
  here; lists (forwards, environment) are per session. Saved in
  `sessions.json` version 2 as optional fields; missing means `default`.

### 13.2 Options

| Option | Values | SSH.NET |
|---|---|---|
| terminal font | family (monospace) and size; default Cascadia Mono 10 pt | `TerminalControl.SetTheme` |
| keepalive | seconds, 0 off; default 30 | `KeepAliveInterval` |
| compression | off / `zlib@openssh.com`; default off | has it; allow-list gains it as opt-in |
| environment | `NAME=value` list; the server must `AcceptEnv` | generalises `OpenShellWithEnvironment` |
| port forwards | local, remote, dynamic (SOCKS); bind `127.0.0.1` unless `0.0.0.0` is typed | `ForwardedPortLocal/Remote/Dynamic` |
| proxy | none / HTTP / SOCKS4 / SOCKS5, host, port, user; password in Credential Manager (`ssh-proxy:`) | `ConnectionInfo` proxy arguments |
| jump host | none / a saved session; one hop | jump session + local forward; the target's host key is checked against the target's name |
| certificate | none / `<key>-cert.pub` next to the key / a file | `PrivateKeyFile(key, passphrase, certificate)`; allow-list gains the `*-cert-v01@openssh.com` user-key types |
| agent | off / Windows OpenSSH agent / Pageant | new: an agent-backed `IPrivateKeySource` (public `Key`/`DigitalSignature`) |
| agent forwarding | off / on | patch: `auth-agent@openssh.com` channels |
| X11 forwarding | off / on, display (default `localhost:0`) | patch: `x11` channels to the local X server |
| Kerberos delegation | off / on | `NegotiateAuthentication` delegation flag |

### 13.3 Steps (each step's tests pass before the next)

1. **Done.** Settings store and page; app font; terminal font per session and
   default. The interface font is one monospace family (Theme.xaml's
   fallbacks stay behind it); the terminal font is a family and a size
   (6–36 pt). A new default reaches every connected tab whose session has no
   font of its own, at once. `font` / `fontSize` in `sessions.json` (empty /
   0 = default). Unsaved changes on the page are dropped when it is left.
   Acceptance: `Fonts_follow_the_settings_and_the_session`; unit:
   `AppSettingsTests`.
2. **Done.** Keepalive, compression, environment, under `Show Advanced` in
   the connect form; keepalive and compression defaults on the settings page
   (30 s, off). `keepAlive` (null = default, 0 = off, up to 3600),
   `compression` (null = default) and `environment` (`NAME=value` lines; at
   most 32; names `[A-Za-z_][A-Za-z0-9_]*`, values without control
   characters) in `sessions.json`. Variables the server refuses are named
   in the status line (`env not accepted: …`); `zlib` shows there when
   negotiated. The Sessions page editor keeps fields it has no control for.
   Live: `Compression_negotiates_zlib_and_output_survives`,
   `Environment_is_sent_and_refusals_are_named`; acceptance:
   `Advanced_options_reach_the_server_and_are_kept`.
3. **Done.** Port forwarding: a `forwards` box under `Show Advanced`, one
   per line, `L [bind:]port:host:hostport`, `R [bind:]port:host:hostport`,
   `D [bind:]port` (SOCKS4/5); IPv6 in brackets; at most 32. Every forward
   binds 127.0.0.1 (this machine's for L and D, the server's for R) unless
   a bind address is typed. They start after login, off the UI thread; one
   that cannot listen (port taken, server refuses) is named in the status
   line (`fwd failed: L 8080 (…)`) and the session stays. A connection
   through a forward that fails (target down) only closes that connection.
   `forwards` in `sessions.json`. Unit: `PortForwardTests`; live:
   `Local_and_dynamic_forwards_reach_the_server_side`,
   `A_remote_forward_brings_a_server_connection_back_here`,
   `A_forward_that_cannot_listen_is_named_and_the_session_stays`;
   acceptance: `Advanced_options_reach_the_server_and_are_kept`.
4. Proxy (live: a SOCKS5 proxy in the test process).
5. Jump host (live: 2222 as the jump to 2225; known_hosts gets the target's name).
6. Certificates (fixture: a user CA and `TrustedUserCAKeys` on a new instance).
7. Agent (tests: an in-process agent on a test pipe, `SSH_AGENT_PIPE`; never
   the user's agent).
8. Agent forwarding (patch; live: `ssh-add -l` on the server lists the test agent's key).
9. X11 forwarding (patch; live: `xauth` in WSL, a fake X server in the test).
10. Kerberos delegation (manual against a domain host).
11. Docs, benchmarks (compression off must not move the numbers), full run.

## 14. Revision 8: reconnect

Asked for: when a connection drops, say so and retry; every 15 s, and after
5 minutes of failures wait for the user to press `r`.

- **A loss, not an ending:** the connection broke (killed, network gone,
  server gone) without the server closing the shell. `exit`, logout and
  `Disconnect` are endings: the connect screen, as before. SSH.NET raises
  `ShellStream.Closed` only for the server's channel close, so
  `Session.ConnectionLost` is "no channel close within 500 ms of the end".
- **The tab keeps its terminal and scrollback** and writes
  `[connection lost: reason · reconnecting every 15 s · r retries now]`.
  Every 15 s it connects again with the tab's settings; success writes
  `[reconnected after N attempts]` below the old output.
- **After 5 minutes** of failures:
  `[could not reconnect for 5 minutes: reason · press r to retry]`, and the
  tab waits. `r` tries at once and starts another 5 minutes; Escape gives up
  and shows the connect screen.
- **Only what can be retried is retried:** an unreachable server, a timeout
  or a cut connection (`SshConnectException.Retryable`). A refusal (auth,
  host key, algorithms) stops at once and shows the connect screen with the
  reason; a changed host key is never retried into.
- **Secrets stay unkept:** a session that needed a typed password or
  passphrase does not retry on its own; it says `press r to reconnect`, and
  `r` opens the connect screen with the password box (`enter the password
  to reconnect`). Key, Kerberos and saved-password sessions retry alone.
- **Tests:** `SSH_RECONNECT_INTERVAL` and `SSH_RECONNECT_GIVEUP` (seconds)
  shorten the times.

| Item | Test |
|---|---|
| A cut connection is a loss; `exit` is not | `LiveTests.Closed_says_whether_the_connection_was_lost` |
| An unreachable server is retryable; a refused password is not | `A_refused_port_is_retryable_and_a_wrong_password_is_not` |
| Lost → message, scrollback kept → reconnected; server gone → gives up → `r` reconnects; `exit` → connect screen | `A_lost_connection_retries_then_waits_for_r` |
| A password session waits for `r`, which asks for the password | `Five_tabs_and_a_server_going_away` |

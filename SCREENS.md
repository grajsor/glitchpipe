# SCREENS.md

GlitchPipe's screens and the design facts only this app has: its window and
chrome, its own components, the words it uses, and every screen. The design
system they are built from (the rules, colour, type, metrics, grid and
components any app can use) is [DESIGNGUIDE.md](DESIGNGUIDE.md); what the app
does is [PLAN.md](PLAN.md). It describes what is built and approved. Sections
are numbered after the guide's (section 3 here is this app's side of the
guide's section 3); section 7 is the screens.

**Sources.** [`src/Ssh.App/Theme.xaml`](src/Ssh.App/Theme.xaml) (every colour,
font, metric and control template), the views' XAML, and the geometry tests in
[`tests/Ssh.Tests/LayoutTests.cs`](tests/Ssh.Tests/LayoutTests.cs). Every number
here and in the guide (a width, a height, a margin, a hex) is copied from one of
those; the code wins, and a disagreement is fixed here. The window, bar and
content numbers are `MainWindow.xaml`, `SessionView.xaml`, `ModalDialog.xaml`
and `WindowPlacement.cs`; the grid is `FormMetrics.cs` and the `Form*` styles.
The screens are checked by the geometry tests and the screen catalogue
([TOOLING.md](TOOLING.md), The screen catalogue and the layout tests).

---

## 1. The look here

A dense, monospaced terminal client, dark by default (light and high contrast:
DESIGNGUIDE 2). The terminal is the product: a tab is its terminal. The header,
the status line and the drawer are chrome: they must not take space from the
terminal, and nothing is drawn over the native terminal window (WPF cannot, so
a card is a popup of its own).

---

## 2. Colour

### What each token paints here

| Token | What uses it |
|---|---|
| `Bg` | the window behind everything, the active pill's fill, the modal dialog's background, a card of sessions in the drawer, Settings' category card and section cards |
| `Panel` | the header, cards, the drawer, the sheets, menus, tooltips, the dialog frame, popups |
| `Line` | every 1 px border and divider: cards, rows, the drawer's edge, the table header |
| `Fg` | body text, field text, forward sentences, table rows |
| `Dim` | labels, notes, hints, status text, table headers, inactive pills, metadata |
| `Bright` | form and dialog titles, the brand, an active pill's text, button text |
| `Acc` | focus borders, the border of the file pane in use, the checked checkbox, the selection brush, the busy line, the activity mark, the drop marks (the drawer's line, a strip's bar, the group and tear-off highlights), a folder's name in a file pane, `New Key…` in the key list, the update pill's text and border, the version row's `(up to date)` |
| `Input` | text, password and combo fields; the checkbox well; the “no folder” bar |
| `BtnBg` | a button's fill, a hovered caption button, the brand button while the drawer is open |
| `BtnHover` | a hovered button or pill close, a folder toggle under the pointer |
| `BtnDown` | a pressed button, a pressed pill close |
| `BtnLine` | button borders, popup and tooltip borders, the drag ghost, the no-folder bar |
| `RowHover` | a hovered table or drawer row, a hovered pill, the brand under the pointer |
| `RowSel` | a selected row or combo item, the drag ghost, the drop target, the update pill's fill |
| `Bar` | a folder's header in the drawer, a section card's head in Settings |
| `Ok` | success text, the quiet activity checkmark, the version row's `click to update` link |
| `Warn` | warnings, the mark of a tab whose server does not answer, the finds' marks at the viewer's scroll bar, the question card's questions and the border of the pill one is about, a forward target that refused, the version row's `(update <tag> refused: bad signature)` |
| `Bad` | errors, a failed pill, a failed forward, a refused saved password |

`AccCore`, `OnFill`, `FieldLine`, `HotBg`, `HotAcc`, `SelFg`, `TextSel`, `Thumb`,
`ThumbHover`, `CloseHover` and `CloseDown` paint what DESIGNGUIDE 2 lists.

The saved sessions' colours (7.15) add `Violet` (`#B58CFF`).

### Terminal content

The terminal is the Windows Terminal control: its own surface, painted black,
never a design token: it keeps its colour scheme in the dark, light and
high-contrast themes alike. Its colours are the ANSI palette of its session's
scheme, else of the colour scheme setting, xterm by default (`SessionView.MakeTheme`); 256-colour and
24-bit escapes pass through exactly. Messages the app writes into it
(`[connection lost: …]`) are plain bracketed text, not styled.

---

## 3. Type

### Fonts

The interface font can be changed in Settings to any installed monospace
family; the terminal font is chosen separately, per connection or as a
default.

The one deliberate exception to monospace everywhere: a tab's title uses
`TabFont` (Segoe UI at 12 px by default, Windows Terminal's tab font, so
GlitchPipe and a PowerShell window side by side look alike); any installed
family can be chosen, a narrow one fitting more of a shrinking title. The rest
of the pill (badge, close) stays in the interface font.

The sizes outside the guide's 11, 12 and 13 px, all deliberate:

| Size | Where |
|---|---|
| 20 px bold | the app's name in About, beside its 64 px mark |
| 15 px | the title of the update card and of the card an ended RDP tab shows |
| 11.5 px | the update pill |
| 10 px | a drawer folder's chevron |

### Where the scale's roles are used

Beyond the guide's scale: 12 px is the tooltip, the busy line's title and the
paste box's title; 11 px is labels, notes, hints, the status line, badges, the
table header and the version; a tab title is 12 px in the tab font, `Dim` /
`Fg` / `Bright`.

### The words

- **Labels:** `host`, `port`, `user`, `if empty`, `method`, `key`, `type`,
  `font`, `size`, `name`, `folder`, `keepalive`, `compression`, `proxy`,
  `jump host`, `gateway`, `allow older algorithms`, `ports`, `variables`, `direction`, `passwords`.
- **Actions:** `Connect`, `Save`, `Save & Connect`, `Cancel`,
  `Show Advanced`, `Edit Forwards…`, `New Connection…`, `New Folder…`, `Import…`,
  `Export…`, `Reconnect`, `Edit Session…`, `Stop`, `Add`, `Done`, `Remove`,
  `Open in Browser`, `Save to Session`, `Defaults`, `Apply`, `OK`.
- **Section card names:** `import`, `export`, `connection`, `authentication`, `terminal`, `rdp`,
  `saved session`, `network`, `forwarding`, `environment`, `after login`, `files`,
  `saved commands`, `add` (the Forwards editor), `copy and paste`,
  `scrollback`, `bell`, `highlight`, `logs`, `defaults`, `reconnect`, `wake`,
  `ssh:// links`, `agent forwarding`, `agent keys`, `connect at startup`, `everywhere`, `sessions drawer`,
  `file tab`, `find bar`, `paste box`, `commands`.
- **Glyphs that are controls:** `×` close, `≡` the tab menu (and in the file tab a pane's menu), `▾` a drop-down, `+` new tab, `⚡` connect
  at startup, `★` a favourite mark (not a control; in the file tab, with `☆`, the button of the favourite folders), `⤒` no folder, `↑`/`↓` find, `·` separators, `…` for something
  that opens or truncates.
- **Status parts joined by `·`:** `pi · closed`, `connected · 192.0.2.12`.
- **Items that open something:** `Find…`, `Forwards…`, `Import…`, `Export…`,
  `Edit Session…`, `Edit Forwards…`, `Settings…`, `New Connection…`, `Copy…`, `Rename…`.
- **An error:** `connection refused by 127.0.0.1:1`.
- **State words:** a pill says `connecting`, `reconnecting` (RDP),
  `retrying`, `closed` or `failed`, and shows the `Warn` `!` while its tab asks; a forward says `listening`, `not connected` or `failed: …`; the
  status line says the reason.

---

## 4. Metrics

### Window

- Default **1280 × 840**; minimum **900 × 520**. At 125 % the 1280 × 840
  window is 1600 × 1050 device pixels.
- Maximized: a 6 px inset around the root (the resize border).
- The header is a **40 px** row (Windows Terminal's tab strip); the caption
  area is **34 px** (the 6 px difference is the window's resize edge).
- The content area sits below the header with a 2 px margin: a thin border
  around every tab, while the window's outer 6 px stays free for resizing
  (the RDP card adds 3 px inside it for the same reason).
- The **resize grip** is a 14 × 14 square in the window's bottom-right corner,
  over the content area: three parallel diagonal 1 px lines in `Dim`, 1 px in
  from the window's right and bottom edges, spanning 10, 6 and 2 px (Path
  `M13,3 L3,13 M13,7 L7,13 M13,11 L11,13`). It is the bottom-right sizing border to the system
  (`WindowChrome.ResizeGripDirection`), with no tooltip. Hidden while
  maximized.
- The status line is a **20 px** row with a **3 px** top margin and a **14 px**
  right margin for the resize grip, inside each tab's surface.

### Spacing in the chrome

| Situation | Value |
|---|---|
| Header padding | `4, 0, 8, 0` |
| Header brand gaps | 2 (icon to the strip) |
| Between tab pills | 2 |
| Drawer edges | 14 |

### The busy line

**2 px** `Acc` at the top of the terminal card, swept like a Cylon eye: a
160 px glow (a light core in dark, none in light, fading to nothing on both
sides) runs from the left edge to the right and back, easing at each end, about
0.9 s per 600 DIP each way. It runs the whole time the tab connects, including
while a login question waits for an answer, but only in a tab that is shown.

### The modal dialog and the sheets

The connection form and Settings share one modal window (`ModalDialog`), the
guide's modal dialog (DESIGNGUIDE 4).

Import and Export are not dialogs: they are `Overlay` popups over the content
area, a 1 px `Line` frame with 16 px padding, that follow the window (7.7,
7.8).

---

## 5. The grid

Every form-like surface here uses the guide's one grid: the connection form,
Settings, the Forwards editor, Import and Export.

- The label column is 144 for the longest labels, `scrollback lines` and
  `gateway password`.
- The value column is 500 for the `user` row: a 200 choice, 12, the inline
  `if empty` label, 8, a 200 choice, with room for a wider font.

### What each width class holds

| Class | Holds |
|---|---|
| number (72) | port, font size, keepalive, click drift, scrollback lines, a forward's port |
| choice (200) | protocol, if empty (inside the form's card it fills the user row's rest), gateway user, method, type, compression, audio, keys, tab title, tab width, a forward's direction, folder, colour, terminal colours, passwords |
| name (336) | jump host, gateway, font, a saved session's name, password, proxy password, gateway password, environment |
| value (500) | host, key path, forwards list, word delimiters, notes |

The rows with two fields (ending at the value edge, the second label 12 px
after the first field): host and port, font and size, terminal font and size,
tab font and width.

The one exception to "everything starts at the value edge" is the inline
`if empty` label and its choice, which follow the user field on its row.

Inside a section card (the connection form, Settings) the value column is **478**
(`SectionValueWidth`): the card's 1 px frame and 10 px padding on each side
come out of the 644, so the value edge is 11 px further right and a value
that spans the column ends 11 px sooner. In the form's user row the `if empty` choice fills what is left
after the user field, 12, the label and 8 (about 196 at 13 px Cascadia Mono).

---

## 6. Components

### Buttons

**`Button.Small`** is used for `Edit Forwards…`, the drawer's actions, the
dialog's `×`, and the question card's answers.

**`Button.Bar`** is everything that shares the 20 px status line: `FindPrev`,
`FindNext`, `FindClose`, the save offer's `Save`/`Not Now`/`Never`,
`StatusReconnect`, `StatusEditSession`, `Cancel` (the busy line's).

**`BarField`** is the status line's `TextBox`; **`Toggle.Bar`** is the find
bar's `Aa` and `^$`; **`Button.BarOn`** is `Button.Bar` with a checked `Toggle.Bar`'s look, for the
find bar's arrow of the direction Enter goes on in.

**Brand button** (`BrandButton`) — the app's icon in the header's corner. 32
high and centred in the header; transparent, padding `5,3`, margin right 2,
radius 5; hover `RowHover`; while the drawer is open, `BtnBg` fill and
`BtnLine` border; no focus border. The mark is `AppMark` at 24 × 24, no text.

**Header tab** (`HeaderTab`), a session's tab, shaped like Windows Terminal's: 32 px
tall on the header's bottom edge (the header has no bottom line), rounded 8 on
top only, no border, transparent, `Dim` text at 12 px, padding `10,0,8,0`,
margin right 2. Hover `RowHover` + `Fg`; active `Bg` (the content's colour, so
it joins the terminal below) + `Bright`. No focus outline on anything in the
header (the user: no box around what is clicked in the bar).

**Header button** (`HeaderButton`), `‹` `›`, `+` and the `≡` tab menu: 32 × 32
(the arrows 24 wide) on the header's bottom edge, a tab's height, so the glyphs
line up with the tab titles and the menu opens below the header. The visible
box is 26 high (inset 3 top and bottom), radius 5, a subtle 1 px `Line` border,
`Dim` 13 px glyph; hover `RowHover` + `Fg`; no focus border;
disabled opacity 0.45. 2 px apart; 4 px after the last tab. An arrow is `Acc` while a pill that is out of sight on its side
has a bell, and `Warn` while one asks, has no answer or has an unsaved edit, also under the pointer; its tooltip then has a line for each: `db-2 · asks`.

A connected SSH tab's 10 px activity mark
sits at the pill's 10 px padding and 4 px before the title: an `Ok` checkmark while
quiet, an `Acc` exclamation point when the tab is not active and new output
arrived, or a bell in `Acc` in the same slot when it rang; while the server does not
answer, a `Warn` question mark in their place (PLAN.md 7). A tab receiving
`Send Input to All Tabs` shows the 10 px `TabInput`
mark (two `Acc` chevrons, 1.5 px round-cap strokes) after it, 4 px before the
title; a tab left out, by the user or because it connected while sending was on, shows the same mark at 35 % opacity. The mark is a
borderless button (`TabInputToggle`, hand cursor) that leaves the tab out or
takes it back.

**Tab close** (`TabClose`) — 18 × 18, transparent, `Dim` `×`, margin
`8,0,-6,0`; hover `BtnHover` + `Bright`; pressed `BtnDown`.

**Caption buttons** (`CaptionButton`, `CaptionButtonClose`) — 46 wide × 40
high, transparent, a 10 × 10 glyph with a 1 px stroke in `Dim`; hover `BtnBg` +
`Bright`; pressed `BtnDown`. Close is the one red control: hover
`CloseHover`, pressed `CloseDown`. They are out of the tab order.

### Cards

The terminal and RDP surfaces are cards; the Forwards editor is a card in its
live mode and drops its own card frame when it is the form's editor inside the
dialog. The update card is a `Card` in a popup of its own, 480 wide, over the
content area.

### The modal dialog

One window for the connection form, Settings and About. The connection dialog's
content is the form's `ConnectScreen`; Settings' content is `SettingsPage`; About
is `AboutPage`, 440 wide, with `AppMark` (the glitched prompt), the name, the build and facts about
the exe; it has no `updates` row. Under `running` stands `contains` (`AboutParts`) with the link `licences` (`AboutLicences`, as the update link but in `Acc`), and, only while one is set, `switches`
(`AboutSwitches`, `Warn`; PLAN.md, Updates). Last, and only while there are fault reports, `reports` (`AboutFaults`): `2 fault reports ·` and the link `Open Folder` (`AboutFaultsFolder`, in `Acc`); the
row comes once the folder has been read. The link `licences` shows `NoticesPage` in the same window, 680 wide meanwhile, title `licences`: a read-only text (`NoticesText`), 12 px, at most 420 high, that scrolls,
and `Back` (`NoticesBack`) under it. On the version row, 8 px after
`AboutVersion`, same font and size, `AboutVersionNote` says:

| State | Note after `v261214.2` | Colour | Tooltip |
|---|---|---|---|
| checking | `(checking…)` | `Dim` | none |
| up to date | `(up to date)` | `Acc` | none |
| a newer signed release is ready | `click to update` (the link) | `Ok` | none |
| a newer signed release is out, both settings are off | `click to download <tag>` (the link) | `Ok` | none |
| that click's download | `(downloading <tag>…)` | `Dim` | none |
| that download failed | `(download failed)` | `Dim` | the failure's message |
| the check failed (network, disk) | `(couldn't check for updates)` | `Dim` | the failure's message |
| the newest release has no `.sig` yet | `(update <tag> not signed yet)` | `Dim` | none |
| the `.sig` does not verify, or the signed file is another version | `(update <tag> refused: bad signature)` | `Warn` | `<tag> not offered: its signature does not verify`, or `… the signed file is another version` |
| dev build, no key built in, no `YYMMDD.N` release | nothing | | |

The note's tooltip is also its automation `HelpText`; a long note wraps before
the dialog's edge. The link is a `Hyperlink` (`AboutUpdateLink`), underlined on
hover only, Enter and Space work, and clicking closes About and opens the
update card; `click to download` leaves About open. The dialogs' automation ids are `ConnectDialog`, `SettingsDialog`
and `AboutDialog`; their title and close ids are the caller's.

### Menus

The tab menu is one `ContextMenu` (`TabMenu`, `x:Shared="False"`) opened by
`≡` and by a pill's right-click or menu key, in scope order (PLAN.md 7). An
SSH tab's items: `Copy` (`Ctrl+Shift+C`), `Paste` (`Ctrl+Shift+V`), `Select
All`, `Mark Text` (`Ctrl+Shift+M`), `Find…` (`Ctrl+Shift+F`); a separator; `Files (SFTP)`, `Forwards…`,
`Send Command ▸`, `Install Public Key…`, `Save Password` (only while the save
offer stands, 7.9); a separator; `Duplicate Tab`
(`Ctrl+Shift+D`), `Reconnect`, `Edit Session…`, `Full Screen` (a connected RDP
tab only), `Close Tab` (`Ctrl+Shift+W`); a separator;
`Terminal ▸` (`Log to File`, `Scroll Page Up` (`Shift+PageUp`), `Scroll Page
Down` (`Shift+PageDown`), `Reset Screen and Scrollback`), `All Tabs ▸`
(`Send Input to All Tabs`, `Leave This Tab Out`, a separator, `Reconnect
All`, `Join All Tabs`, `Arrange Tabs…`), `Layouts ▸` (`Save Layout…`, a
separator, the saved layouts or a greyed `no saved layouts`), `Sessions ▸`
(`Import…`, `Export…`); a separator; `Search Commands…` (`Ctrl+Shift+P`), `Go to Tab…` (`Ctrl+Shift+A`), `New Window` (`Ctrl+Shift+N`),
`Reopen Closed ▸` (what was closed, the first with `Ctrl+Shift+Z` and the others with their time, a separator, `20 tabs from last time`; greyed with
nothing in it), `Settings…`, `About`; a separator; `Exit`. With no tab the menu reads
`Layouts ▸`, `Sessions ▸`, `Search Commands…`, `Go to Tab…`, `New Window`, `Reopen Closed ▸`, `Settings…`, `About`, `Exit`.
`Sessions ▸`, `Search Commands…`, `Go to Tab…`, `New Window`, `Reopen Closed ▸`, `Settings…`, `About` and `Exit` are on `≡` only,
never a pill's menu. With a file tab in front `≡` has them after `Close Tab`,
`All Tabs ▸` (`Reconnect All`, `Join All Tabs`, `Arrange Tabs…`) and `Layouts ▸`. A separator shows only between two shown items. Greyed and
hidden items follow DESIGNGUIDE 6, Menus.

The drawer's row menus are the same kind; their items are PLAN.md 4.2's (a
session's and a folder's menus, `Move To`'s submenu of `no folder` and the
folders, and `Colour`).

### Access keys

The rule is DESIGNGUIDE 8, what has none PLAN.md 7. The letters:

| Where | Letters |
|---|---|
| the tab menu | **C** Copy, **P** Paste, **A** Select All, **M** Mark Text, **F** Find…, **I** Files (SFTP), **W** Forwards…, **D** Send Command, **K** Install Public Key…, **V** Save Password, **U** Duplicate Tab, **R** Reconnect, **E** Edit Session…, **F** Full Screen (a remote desktop has no Find…), **L** Close Tab, **T** Terminal, **B** All Tabs, **Y** Layouts, **S** Sessions, **H** Search Commands…, **N** New Window, **G** Settings…, **O** About, **X** Exit; none for Go to Tab… and Reopen Closed, whose letters are all taken |
| its submenus | Send Command: **E** Edit Commands…; Terminal: **L** Log to File, **U** Scroll Page Up, **D** Scroll Page Down, **R** Reset Screen and Scrollback; All Tabs: **S** Send Input to All Tabs, **L** Leave This Tab Out, **R** Reconnect All, **J** Join All Tabs, **A** Arrange Tabs…; Layouts: **S** Save Layout…; Sessions: **I** Import…, **E** Export… |
| a session's menu | **O** Open, **T** Open in New Tab, **E** Edit…, **U** Duplicate, **F** Favourite, **C** Colour, **M** Move To (**N** no folder), **A** Sort A–Z, **Z** Sort Z–A, **D** Delete |
| a folder's, a layout's | **R** Rename…, **C** Colour, **A** Sort A–Z, **Z** Sort Z–A, **F** Sort Folders A–Z, **D** Delete Folder; **O** Open, **R** Rename…, **D** Delete |
| Colour | **N** none, **R** red, **A** amber, **G** green, **B** blue, **V** violet |
| the drawer's `⋯` and `▾` | **F** New Folder…, **I** Import…, **E** Export…, **G** Settings…; **P** PowerShell, **W** Windows PowerShell, **C** Command Prompt, **E** Edit… |
| a pane's `≡` | **F** Filter…, **S** Search…, **C** Compare With the Other Side, **Y** Synchronise…, **M** Mark by Pattern…, **U** Unmark by Pattern…, **T** Turn the Marks Around, **B** Back, **W** Forward, **A** Same Folder on Both Sides, **P** Swap the Sides, **R** Read Again, **O** Open Terminal Here |
| a row's menu | **V** View, **E** Edit, **C** Copy…, **M** Move…, **R** Rename…, **D** Delete, **N** Copy Name, **A** Copy Path, **L** Name to Command Line, **P** Permissions…, **F** New Folder…, **I** New File… |
| the star's, the drives', the viewer's | **A** Add, **R** Remove; each drive's letter; **C** Copy, **A** Select All |
| the connection form | **C** Connect, **S** Save, **V** Save & Connect, **A** Show and Hide Advanced, **B** Browse…, **G** Forget Host Keys and Forget Certificate, **P** Forget Saved Password, **K** Ask Again, **L** Look Up, **F** Forget (the proxy's password), **W** Edit Forwards… |
| the forwards card and its page | **D** Add, **S** Save to Session, **C** Close, **N** Done |
| Settings | **A** Apply, **T** Defaults, on their pages **F** Default (delimiters), **P** Play, **B** Browse… (**R** the viewer's), **W** Choose in Windows…, **D** Add, **U** Up, **W** Down, **M** Make Active, **R** Remove, **B** Put Back Every Key |
| import, export | **I** Import …, **B** Browse…, **D** Decrypt; **E** Export …, then **O** Open Folder |
| rename, search | **R** Rename, **U** Undo, **S** Save, **D** Delete, **C** Close; **S** Search, **G** Go There, **V** View, **C** Close; in both **T** Stop |
| synchronise | **S** Start; asked: **C** Copy, **D** Delete or Copy and Delete, **B** Back |
| the other dialogs | **C** Copy or **M** Move; **M** Mark or **U** Unmark; **C** Change (permissions); **M** Make Key; **I** Install, **U** Use Key for …; **S** Save (local program); **C** Close (About), **B** Back (licences) |

### Badges

`Badge` / `BadgeText` is used for a pill's state word.

### The session table (Import and Export)

`SessionsList` (a `ListView`) with `SheetRowItem` rows and the quiet
`SessionsGridViewHeader`: the guide's table (DESIGNGUIDE 6, Tables). The first
column is 32 wide with a box in each row and one in the header, which is on when
all are ticked, off when none is and else neither. What there is to say about a session stands on a
second line under its columns, from the name's edge over the whole width, 12 px, and wraps:
in `Warn` what the session does by itself or hands over, then the rest in `Dim`, a
refusal in `Bad`. A row with nothing to say is 28 high.

### Empty state

See 7.2.

---

## 7. The screens

Each subsection names the catalogue PNG that shows it. The catalogue is
`TestCategory=Catalogue` ([TOOLING.md](TOOLING.md), The screen catalogue and
the layout tests).

### 7.1 The header, the tab strip and the tab menu

A pill dragged outside every app window shows the tear-off outline: the drop
highlight's look (1 px `Acc` border and 20% `Acc` fill) at the new window's
default size and place.

Catalogue: `08-tab-menu.png`, `09-pill-menu.png`, `14-ended-tab.png`.

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ [▣] [bmr@nas ×] [pi · closed ×] [new ×] [+]                [≡]  – □ ×      │
└──────────────────────────────────────────────────────────────────────────────┘
```

- A **40 px** row, `Panel`, no bottom line, padding `4,0,8,0`; the app's icon is
  centred, and the tabs and the buttons are 32 high on its bottom edge.
- Left: the brand button, then the tabs right beside it, then `‹` `›` (only
  while the tabs overflow) and `+` right after the last tab; fixed at the bar's
  right end, `⊟` (join all tabs, only while there are groups) and then the `≡`
  tab menu, which never moves. The buttons never scroll away. In a split window
  each strip has its own `+` after its tabs.
- **Tab groups (PLAN.md 7):** the title bar holds one strip segment per group in the
  top row — each over its group's columns, 4 px short of its right edge, the
  right-most one ending before the fixed buttons — and each segment scrolls its
  own pills with its own `‹` `›`. A group lower down has a 32 px strip of its
  own at the top of its rectangle. A group's front tab that does not have the
  keyboard is the active pill's shape in `Fg` instead of `Bright`; the group
  with the keyboard is `Bright`.
- Pills: a title (at most 120 px, 200 with `name, shell title`, shrinking to 40 with the strip), an optional
  activity mark (a `Warn` `!` in its place while the tab asks), a badge, and
  on the active pill only a `×`; active `Bg`/`Bright` (joined to the
  content), others transparent/`Dim`; the pill whose question is on the card
  has a `Warn` border, and a waiting question shows a small `?` in `Warn`
  before the title. The strip scrolls sideways once the titles are at
  40 px: the wheel, `‹` `›` (120 px a press, each dimmed to 0.45 at its end but still enabled, so its clicks never fall through to the header's double-click maximize) and a
  selection.
- A truncated title scrolls on hover: 0.7 s delay, 60 px/s, a 1 s pause at each
  end, stopping when the pointer leaves or the pill is pressed.
- With `tab title` at `name, shell title` a connected SSH pill reads
  `web-01 · ~/app` (PLAN.md 7), and its tooltip has two lines:
  `web-01 · alice@web-01.example.com`, then the shell's whole title.
- Right: the caption buttons (minimize, maximize, close). Double-clicking the
  header, outside a button, maximizes; right-clicking it opens the tab menu at
  the pointer, the build-age badge included; a right-click on the logo opens
  Windows' window menu under it (as does Alt+Space).
- **Arrange Tabs…** (the tab menu's item, or its key): a `Card` strip of six
  44 × 30 `Button.Small` buttons under `≡`, 4 px apart, each drawing its shape
  in 1 px `Dim` lines (one strip, two columns, three columns, two rows, 2 × 2,
  one big and two small), tooltip and accessible name equal to the shape's.
  Escape, a pick or a click outside closes it.
- **Save Layout…** (the tab menu's `Layouts ▸`, first): opens the
  drawer with its `layouts` name field filled, selected and focused (7.6), and
  is greyed while no open tab of any window could be recorded, and on `≡` it
  is there with no tab or a file tab in front too.
- **The update pill** (`UpdatePill`): right before `≡` and 8 px from it, a
  `Button` 22 high, `Acc` text at 11.5 px on a `RowSel` fill with a 1 px `Acc`
  border, corner radius 10, padding `10,2`; hidden until a newer signed
  release is ready. It reads `update <tag>` and its accessible name is
  `GlitchPipe <tag> is ready: open the update card`. Clicking it opens the
  update card `UpdateCard` over the content area: title `GlitchPipe <tag> is
  ready` (15 px `Bright`), detail `downloaded and signature checked · you
  have <current> · your tabs reconnect after the restart` (`Fg`), with file copies running also
  ` · 1 copy is running: the restart stops it`, an error
  line in `Bad` when a step fails, and `What's New`, `Later` and `Restart Now`
  (the default, `UpdateRestartButton`). When the exe's folder is not writable,
  the detail reads `can't replace <exe path>: no write access · download it
  from the releases page` and `Restart Now` is hidden. Escape, a click outside
  or `Later` closes it; `Later` hides the pill until the next start.
- Questions hang in a card below this row, under the pill they are about; the
  window's hangs at the right, under the caption buttons (7.10).

The `≡` and a pill's right-click open the same tab menu (section 6); `≡` acts
on the active tab, a pill's menu on that pill's tab. `Log to File` is ticked
while a log runs.

### 7.1a The full-screen strip

A `Popup` at the monitor's top centre, 520 × 28 DIPs on `Panel` with a 1 px
`Line` border on its left, right and bottom: the tab's title (`Fg`, trimmed)
in the `*` column, its status (`Dim`, at most 220 wide), `Pin`/`Unpin` as a
`Button.Bar` and `Exit Full Screen` as a `Button.Small`, 8–12 px apart, all
vertically centred. It shows 3 s after entering, after 300 ms on the middle
third of the top edge, and for 1 s after the pointer leaves; pinned it stays;
it hides when the window is not active.

### 7.2 The empty state

Catalogue: `13-empty-state.png`.

With no tabs (and no startup sessions), the content area shows `no connections`
in `Dim`, centred, with two neutral buttons under it (`New Connection…`,
`Saved Sessions…`), and under them, while the tabs from last time are offered (PLAN.md 3.6), a third: `Reopen 20 Tabs`.

### 7.3 The connection dialog and form

Catalogue: `01-new-form.png`, `02-new-advanced-a/b.png`, `03-ssh-edit-a/b.png`,
`05-rdp-edit-a/b.png`, `12-smallest-window-a/b.png`, `15-form-forwards.png`.

```
┌─ new connection ─────────────────────────────────────── × ─┐
│ ╭─────────────────────────────────────────────────────╮    │
│ │▓ connection                                        ▓│    │
│ ├─────────────────────────────────────────────────────┤    │
│ │ protocol    [ ssh ▾ ]                               │    │
│ │ host        [ nas.lan               ] port [ 22 ]   │    │
│ │ user        [ bmr      ] if empty [ Windows user ▾ ]│    │
│ ╰─────────────────────────────────────────────────────╯    │
│ ╭─────────────────────────────────────────────────────╮    │
│ │▓ authentication                                    ▓│    │
│ ├─────────────────────────────────────────────────────┤    │
│ │ method      [ key ▾ ]                               │    │
│ │ key         [ default ▾             ] [Browse…]     │    │
│ ╰─────────────────────────────────────────────────────╯    │
│   … terminal (or rdp), saved session                       │
│ [Show Advanced]                                            │
│   … network, forwarding, environment, after login,         │
│     files, saved commands                                  │
├────────────────────────────────────────────────────────────┤
│ [ Connect ] [Save] [Save & Connect] [Cancel]               │
│ message line                                               │
└────────────────────────────────────────────────────────────┘
```

- The dialog's caption is the form's title (`new connection`, or the saved
  session's `folder / name`); the form shows no title of its own inside it.
- The drawing has a default key file in `~/.ssh`. Without one a new form opens on `password`, with the
  password row and its save box in place of the `key` row.
- The form is a **modal dialog** over the main window, 34 + 644 + the scroll
  bar's gutter wide (about 695), centred, as tall as the form up to the
  window's height less 48; the fields scroll inside, and the actions are pinned at the
  bottom above a 1 px `Line`.
- Every section is a **section card** (DESIGNGUIDE, Cards; Settings' style):
  `connection`, `authentication`, `terminal`, `rdp` (rdp only, in place of
  `terminal`), `saved session`, then `Show Advanced` (a button at the cards'
  left edge, 10 px under the card above) and `network`, `forwarding`,
  `environment`, `after login`, `files`, `saved commands`. Inside a card the value
  column is 478 (section 5); the first card is 12 px under the dialog's top.
- Every row is a `FormRow`: a `FormLabel` in the 144 column, then its value at
  the card's value edge in a 72 / 200 / 336 / 478 field. Host + port, font +
  size and the user row's inline `if empty` end at the value column's end.
- The `terminal` card has `type`, `font` with `size`, and `terminal colours`: a list
  whose first entry is `default (xterm)`, with the name of Settings' scheme, then the schemes.
  Before each name stands a chip (`SchemeCombo`): the scheme's background with a 1 px
  `FieldLine` border, corner radius 2 and padding 3,2, on it red, green, yellow, blue,
  magenta and cyan, 4×8 each; then 8 px. A name too long for the closed box ends in `…`.
- The `saved session` card has `name`, `folder` and `colour`, then the
  checkboxes `connect at startup`, `open in its
  own window` (shown for SSH and RDP) and `log to file`.
- The `files` card has one row, `command`: a drop-down one can type in, as wide as the value column (478), with the tooltip `runs on
  the server; empty is the server's own SFTP`; its list has `sudo /usr/lib/openssh/sftp-server`, `sudo /usr/libexec/openssh/sftp-server`
  and `sudo /usr/lib/ssh/sftp-server`, each with its systems as the tooltip. The wheel over it scrolls the form and never changes the command. Under it, in `FieldNote`: `serves the Files tab in place of the server's own
  SFTP · it must not ask for a password`.
- Under `host`, when `known_hosts` has keys for it: `host keys known ·
  ED25519, RSA` (`Status`) and `Forget Host Keys` (`Button.Small`), at the
  value edge. For rdp, when a certificate is pinned for it and its jump host:
  `certificate known` and `Forget Certificate`.
- The password row's state line is a `Status` sentence in a horizontal
  `PasswordStateRow` (margin `144,3,0,0`, below the password row): `saved · leave empty to use it` with
  `Forget Saved Password`, or `never offered` with `Ask Again`, both
  `Button.Small`, 8 px apart, inside the value column. Both show
  when a password is saved and its target is also marked never. The row is
  also shown for a key session whose target has a never mark, and an ssh session
  with another method than password shows `a password is saved for this address` with
  `Forget Saved Password` when one is. As soon as a password session with a saved one gets another
  method in the form the line is `the saved password is forgotten on Save`, or `a password is saved
  for this address` when another password session keeps it, with the same button; with another address
  in the form as well there is neither. A small
  button, not a link: the app has no link style.
- An empty `proxy password` box whose proxy has a saved password holds
  `saved · leave empty to use it`, `Dim` 12 px, as the drawer's empty filter holds its
  words, with `Forget` (`Button.Small`) 8 px beside the box.
- The last row of `network`, for ssh, is the `FormCheck` `allow older algorithms`
  (`OlderAlgorithmsCheck`); while it is ticked a `FieldNote` stands under it, `used only
  when the server has nothing newer`. After a refusal that it would end the form opens
  with the advanced options shown, scrolled to the box, which has the keyboard.
- `Show Advanced` reveals the network, forwarding, environment, after-login
  and saved-commands cards; the button then reads `Hide Advanced`.
- RDP shows the `rdp` card instead of `terminal` (four `FormCheck` boxes 26
  apart, then `audio` and `keys` as choice fields, then the `FormCheck` `leave with
  Ctrl+Alt+arrows`), and in `network` only the
  jump host, gateway and wake rows. `gateway` is under `jump host`; once something is typed in it `gateway user`
  (with the hint `empty: the same login`) and `gateway password` (as `proxy password`, with its `Forget`) come up
  under it. With a jump host chosen the `gateway` row holds the hint `not with a jump host` in place of its box.
- Fields that do not apply are hidden, not disabled (DESIGNGUIDE 1, rule 11).
- The actions: `Connect` (wider, `MinWidth` 96, padding `18,5`), `Save`,
  `Save & Connect`, `Cancel`; then the message line, 13 px, `Bad` for an error
  and `Warn` for a question. `Connect` is always in view at 900 × 520. Enter
  is `Connect` (`Save` in the drawer's `Edit…` until `Connect` is pressed;
  PLAN.md 3.1), with no different look. While a connect from the form runs,
  its fields and `Save` are greyed.

### 7.3a New Key… and Install Public Key…

Catalogue: `19-new-key.png`. PLAN.md 2.3.

- The key list (the form's `key`, the install box's `key`) ends with
  `New Key…` under a 1 px `Line` rule, in `Acc`, and in `HotAcc` while it is highlighted (`KeyListItem` in Theme.xaml).
- `new key` is a page of the dialog it was opened from (title
  `new key · <form title>`): `name`, `passphrase`, `again` on the form's
  144 + 500 grid, the message line above them (`Bad`), `Make Key` (wider) and
  `Cancel` at the right. Escape goes back.
- `install public key · <tab>` is a dialog over the window: the message line
  (`Dim` while it explains, `Ok` after an install, `Bad` for a refusal), `key`,
  then `Install` and `Cancel`; after an install `Use Key for <name>` (when it
  applies) and `Close`.

### 7.4 The forwards list in the form and the one editor

Catalogue: `15-form-forwards.png`, `16-forwards-editor.png`.

In the form, in the `forwarding` card, the `ports` row lists the saved forwards:

```
│ ports       localhost:4096 here → 127.0.0.1:4096 on 192.0.2.12   │
│             L 4096:127.0.0.1:4096                                  │
│             [Edit Forwards…]                                       │
```

The sentence is 13 px `Fg`; the OpenSSH line is 11 px `Dim`, with no state
(the form lists the saved set, not a connection); `Edit Forwards…`
is a `Button.Small` at the value edge. With none, the list says `none` in
`FieldNote`. The `exposed beyond this machine: …` warning is `FieldWarning`
under the list.

`Edit Forwards…` opens the one editor on the saved list, in the dialog (the
card's frame drops, its title hides, and its value edge is the form's). The
same control is the live tab's Forwards card:

```
┌─ Forwards ───────────────────────────────────────────────────────────┐
│ localhost:4096 here → 127.0.0.1:4096 on 192.0.2.12                  │
│ L 4096:127.0.0.1:4096 · listening          [Open in Browser] [Remove]│
│ ▓ add ▓                                                               │
│ direction  [ local → server ▾ ]                                       │
│ port       [ 4096 ] to [ 127.0.0.1:4096                    ]  [Add]   │
│ or a line  [                                                       ]   │
│            OpenSSH notation: L 8080:host:80 · R 9000:localhost:22 · D 1080 │
│            [preview or error]                                         │
│ [changes are for this tab only] [Save to Session]          [Close] [Add] │
└───────────────────────────────────────────────────────────────────────┘
```

- Rows: the sentence in 13 px `Fg`, the OpenSSH line in 11 px `Dim`, then ` · `
  and the state in its colour (`Dim` listening, `Bad` failed, `Warn` a target
  that refused); a 1 px `Line` between rows; `Open in Browser` (L forwards
  only) and `Remove` on the right.
- The add part is a section card `add` 10 px under the list; its grid uses
  the 144 label column: `direction` (choice), `port` (number) `to` the target
  (fills), `or a line` (fills). The notation note is a
  `FieldNote`; a preview or a refusal is a `FieldNote` in `Dim` or `Bad`.
- The footer, live (the card): `changes are for this tab only` in `Dim` and
  `Save to Session` on the left (a tab opened from a saved session, while its
  set differs), then `Close` and `Add` on the right (`Add` is the default).
- The footer, saved (the dialog's page): `Cancel`, `Done` and `Add` on the
  right; no `Save to Session` and no unsaved note.
- In the dialog the editor edits a working copy of the form's list: no state,
  no `Open in Browser`. `Done` adds what is typed and not added yet, then copies
  the list back to the form; `Cancel` and Escape
  go back to the form with the list unchanged (Escape never closes the
  dialog). The keyboard starts on `port` and comes back on `Edit Forwards…`.
- In the card it edits the live tab: Escape or a click outside closes the card
  and returns the keyboard to the terminal, and switching tabs closes it.

### 7.5 The Settings dialog

Catalogue: `06-settings-appearance.png`, `06-settings-terminal.png`,
`06-settings-highlight.png` (the highlight card, switched on),
`20-update-pill.png`, `20-update-card.png` and `20-update-about.png` (a release offered by a
loopback server in the catalogue), `06-settings-connections.png`,
`06-settings-agent-keys.png` (the agent keys
card, a test agent's two keys), `06-settings-files.png`,
`06-settings-startup.png`.

```
┌─ settings ─────────────────────────────────────────────────────────── × ─┐
│ ╭────────────╮ │ ╭──────────────────────────────────────────────────╮    │
│ │ Appearance │ │ │▓ copy and paste                                 ▓│    │
│ ├────────────┤ │ ├──────────────────────────────────────────────────┤    │
│ │▒Terminal  ▒│ │ │ word delimiters [ !"#$%&'()*+,-./:;<= ] [Default]│    │
│ ├────────────┤ │ │ click drift     [ 5 ] pixels                     │    │
│ │ Connections│ │ │                 [x] right-click pastes (…)       │    │
│ ├────────────┤ │ │                 [x] edit a paste with line …     │    │
│ │ Files      │ │ │                   [ ] not when the program …     │    │
│ ├────────────┤ │ │                 [ ] let the server set the …     │    │
│ │ Startup    │ │ ╰──────────────────────────────────────────────────╯    │
│ ├────────────┤ │ ╭──────────────────────────────────────────────────╮    │
│ │ Keyboard   │ │ │▓ scrollback                                     ▓│    │
│ ├────────────┤ │ ├──────────────────────────────────────────────────┤    │
│ │ Commands   │ │ │ scrollback lines [ 10000 ]                       │    │
│ ╰────────────╯ │ │                  applies to new tabs …           │    │
│                │ │                  [x] scroll to the bottom …      │    │
│                │ ╰──────────────────────────────────────────────────╯    │
│                │   … bell, logs, highlight                               │
├──────────────────────────────────────────────────────────────────────────┤
│ [Defaults]                                     [Cancel] [Apply] [  OK  ] │
└──────────────────────────────────────────────────────────────────────────┘
```

The category list is one card in a 152 px column: `Bg`, a 1 px `Line` frame,
radius 6, a 1 px `Line` between its 28 px rows, the name 10 px in; hover
`RowHover`, selected `RowSel`, the keyboard's `Acc` border, drawn inside the
card. The column has the drawer's edge, a 1 px `Line` down its right side, 12
px after the card; then a 12 px gap. So the dialog is 164 px wider than the
connection form, and the page keeps the form's 144 + 500 grid and its styles.
Every section is a **section card** (DESIGNGUIDE 6, Cards) on `Bg`; the value
column is 478 (section 5). A page without sections is one card with no head.
Only the chosen page shows: Appearance (one card: `interface font`,
`terminal font` and `size`, `tab title`, `sessions drawer`, `theme`, `dark
shade`, `terminal colours` with its swatches under it, `tab font` and `width`,
`cursor`, `blink`; `tab title` is a `ChoiceWidth` combo: `user@host`, `user@name`,
`name`, `host`, `name, shell title`; `sessions drawer` is a `ChoiceWidth` combo after `tab title` with `in the tab group`,
`under the +`, `full height, marked`;
`theme` is a `ChoiceWidth` combo after `sessions drawer`: `dark`, `light`,
`as Windows`, with, under it only in high contrast, a `FieldNote`
`high contrast is on in Windows: the app uses its colours`;
`dark shade` is a `ChoiceWidth` combo above `terminal colours`: `grey`,
`blue-grey`, `dark blue`, greyed while `theme` is `light` and in high
contrast; the list of `terminal colours` has the chips of the connection form's, 7.3), Terminal (`copy and paste`, `scrollback`, `bell`,
`logs`, `highlight`; `bell` is `bell`, then `tone` (72 px, `Hz`) with a `Play` button 8 px
after the hint, then `length` (72 px, `ms`); `logs` is the log folder with its
note, `timestamp each line`, then `keep logs` (60 px, `days · 0 keeps them
all` 8 px after it); `highlight` is the card described below),
Connections (`defaults`, `reconnect` —
`reconnect automatically` as a `FormCheck`, then `retry after` (the delays
field at `ChoiceWidth`, `seconds; the last repeats` 8 px after it) and
`give up after` (`NumberWidth`, `minutes, 0 for never`), both greyed while the
switch is off — `wake`, `ssh:// links`: the `FormCheck` `open ssh:// links with GlitchPipe`, the
`FieldNote` `a link shows where it goes and asks before anything connects` and, under it in the note's size, how it stands: nothing while the box
is off or not applied yet, `Windows does not open them here yet` in `Warn` with `Choose in Windows…` (`Button.Small`) 8 px after it,
`Windows opens them here` in `Dim`, or `they open <exe>` in `Dim` when another copy has them — `agent forwarding`, `agent keys`: a 12 px message
line (the agent and its count, or `no SSH agent …` in `Warn`), a row a key in
`Mono` 12 px — type 80 px, short fingerprint (the whole one its tooltip),
the comment in `Dim` in what is left with an ellipsis, `Remove` at the right —
then `add` (the key list
at `SectionValueWidth` with `Add` 8 px after it) and, for an encrypted key,
`passphrase`), Files (one card: the editor, then
the viewer), Startup (`connect at startup`: the hint `these open left to right
when the app starts; the active one has the keyboard (the last if none is
chosen)`, then the `order` list in the drawer's row look, each 28 px row its
name or `folder / name` and, 8 px from the right edge, an 11 px `active` mark
on the chosen row in `Acc`, or on the last row in `Dim` when none is chosen;
as tall as its sessions — one row high when empty, with
`no session connects at startup` (or why the sessions file does not load,
wrapped) where a name would be, at most ten rows, then it scrolls — with `Up`,
`Down`, `Make Active` and `Remove` under it (`Make Active` greyed with no
selection and on the chosen row), then the `add` row, then
`reopen the tabs from last time` as a `FormCheck`; under it the card `updates`:
the `FormCheck` `check when the app starts`, then `while it runs` with a list at
`ChoiceWidth` (`every hour`, `every 12 hours`, `every day`, `every week`, `never`)
and the hint `from github.com, else scm.safehex.se`; under that the card `settings folder`: the `FormCheck`
`settings follow me to other PCs (%APPDATA%)` and, under it, a `FieldNote` `now: {folder} · updates and other large files always stay there`,
`now: {folder} · updates and other large files stay in {folder}`, or, when nothing can be saved beside the exe, `now: {folder} · {why}`, a ticked box greyed), Keyboard and Commands
(`commands`: the note, the examples and the box; the box is as tall as its
lines, one line when empty, and grows up to the page's height, then scrolls;
the card ends under it).

The `highlight` card is the last card on Terminal, under `logs`: the
`FormCheck` `HighlightCheck` reads `colour these words in the output`; four
`FormRow`s (`red`, `yellow`, `green`, `cyan`) put in the 144 px label column a
10×10 `Border` swatch, corner radius 2, filled with the scheme's bright colour
(red 9, yellow 11, green 10, cyan 14; in Solarized Dark and Light the normal 1, 3, 2 and 6) and, 6 px after it, the colour's name;
the field is a `TextBox` at `SectionValueWidth` in `Mono`, one line, no wrap;
the labels and the four fields are greyed while the switch is off (`IsEnabled`
bound to `HighlightCheck`). The `FieldNote` reads `words split by spaces,
whole words, case ignored; /…/ is a regex, coloured within a tenth of a second
while output streams`. The preview `HighlightPreview` is a `Border` at the
value column's left edge (`Margin="144,4,0,4"`), `SectionValueWidth` wide, the
scheme's background, a 1 px `FieldLine` border, corner radius 4, padding 8,6;
three `TextBlock`s in the terminal font at 12 px, foreground the scheme's
foreground, no wrap, `TextTrimming="CharacterEllipsis"` show
`13:15:54 WARN  disk /var at 91% used`,
`13:15:55 ERROR connect to db-02 failed: timeout` and
`[  OK  ] Started Daily apt download activities.`; each line is rebuilt as
`Run`s from `KeywordHighlight.Match` on each field's `TextChanged`, when
`HighlightCheck` changes, and when the Appearance page's colour scheme combo
changes, and the swatches and preview use the scheme chosen in the form, not
the saved one; off shows no colours. A regex that is too slow is not tried,
and a `FieldWarning` (`HighlightWarning`) between the note and the preview says
`highlight <colour>: /…/ is too slow and is left out` until it is gone. A refused Save shows its
`highlight <colour>:` message and focuses that field.

Only the shown page is laid out; the form area is as tall as the tallest
form page, or as the window allows, so a page scrolls only when it is itself
taller than the area (in a small window, Terminal does; Files never does).

The Keyboard page is on the form grid like every page, but as tall as the
form area, so the dialog keeps its size: its list scrolls inside it,
its scroll bar in the dialog's gutter so the boxes end where every page's
values end, with `Put Back Every Key` under the list at the value edge. Its
section cards are the places (`everywhere`, `sessions drawer`, `file tab`,
`find bar`, `paste box`). A row is a form row: the label in the 144 label
column (130 for the text, one line in the interface font, so labels stay
short: `second paste`, `to command line`; one that does not fit ends in `…` and
is its own tooltip), the changed row's 6 px round `Acc`
dot 4 px before the value edge, then the key in a read-only box across the
whole value column, the key left in it (`Ctrl+Alt+Shift+Key`; `Alt+1…9` for
go to tab, `Ctrl+Alt+arrows` for the two group commands; `none` for a command
with no key). Inside the box at its right end:
`press the new key` (11 px, `Dim`) while the box has the keyboard, and `↺`
(`Button.Small`, 20 high) on a changed row; Backspace alone in the box sets
`none` (its tooltip says so). The key is `Fg`, `Dim` for an unchanged `none`,
`Acc` when changed and `Bad` on the row whose key breaks a rule; the reason is
the footer's message line.

```
▓ everywhere ▓
sessions        [ Shift+Tab                                        ]
close tab     • [ Alt+W                                          ↺ ]
find            [ Ctrl+Shift+F               press the new key     ]
…
                [Put Back Every Key]
```
`Apply` saves and stays, `OK` saves and closes, `Cancel`/Escape/`×` close
without saving, `Defaults` fills the built-in values without writing them, and leaves the commands as they are.

### 7.6 The drawer

Catalogue: `07-drawer.png`.

```
┌────────────────────────────┐
│ ╭────────────────────┬───╮ │
│ │ ▶ Launch PowerSh…  │ ▾ │ │
│ ╰────────────────────┴───╯ │
│ [ New Connection…    ] [⋯] │
│ [ filter                 ] │
│ ╭────────────────────────╮ │
│ │ scratch                │ │
│ ╰────────────────────────╯ │
│ ▓ ▸ work              5 ▓  │
│ ▓ ▾ home              2 ▓  │
│ ╭────────────────────────╮ │
│ │   nas              ★ ⚡ │ │
│ │   pi                   │ │
│ ╰────────────────────────╯ │
│ message line               │
└────────────────────────────┘
```

- A popup **300 px** wide, `Panel`. The drawer button (and every opening but
  a new tab's) puts it at the content area's left edge over its full height.
  A new tab's launcher (`+`, `Ctrl+Shift+T`) opens at the keyboard
  tab group (PLAN.md 7, `drawerPlacement`): by default `group` (`in the tab group`) fills the
  group's content rectangle — under its strip, to its bottom edge, at its left
  edge — sliding in from the group's left edge; `plus` (`under the +`) hangs
  under that group's `+`, its left at the `+`'s left, its top at the group's
  content top, sizes to its list and is capped at the content area's bottom
  (over the groups below it) with the
  list scrolling inside (the launch card, filter and buttons stay in view),
  no slide, a 1 px `Line` border all round; `window` (`full height, marked`)
  is the content area's left edge over its full height, and
  while it is open the keyboard group's content rectangle is marked with the
  drop-landing look. In every mode the drawer is never past the content area's
  right edge (its left moves left to keep 300 on screen); it has a 1 px `Line`
  on its right edge (outside `plus`), slides in over 150 ms (at once with
  animations off) and puts the keyboard in its filter. With one group `group`
  and `window` draw no mark.
- No heading: the filter is a
  full-width text box at `6,4,6,8`, its sides on the launch card's and 10 px
  above the tree's first row; a folder header is a 28 px `Bar` strip,
  radius 6, with a chevron, its name and a count; the sessions shown under it
  are one card (`Bg` fill, 1 px `Line` frame, radius 6, a 1 px `Line` between
  rows), and so are the sessions without a folder; a row's content is 28 px, a
  session in a folder sitting 16 px further in (26 vs 10); 4 px between a bar and
  a card; hover `RowHover`, selected `RowSel`; `★` marks a favourite and, after
  it, `⚡` a session that connects at startup.
- The actions are one row under the launch card, on its 6 px edges, 6 px
  below it and 8 px above the filter: `New Connection…` filling
  the width, then a 30 px `⋯`, both `Button.Small`, 28 high and 6 apart. `⋯` opens a menu under it: `New Folder…`, `Import…`, `Export…`,
  a line, `Settings…`. The empty filter shows `filter, or user@host to
  connect` in `Dim` 12 px. Nothing sits under the list but the message line.
  An empty list says `no saved sessions yet · New Connection… or Import…`, `no
  session matches “<filter>”` or, for a typed target, `no session matches ·
  Enter connects to <target>`.
- The message line under the list carries `Undo` and `Use Backup`
  (`Button.Small`, 8 px apart, one at a time, never beside a question), right
  of its text. A question's words have the whole width; its two `Button.Small`s, 6 px apart, stand 6 px under
  them at the right.
- Rename is in place (a field in the row); the row menus are section 6's.
- **The launch card (PLAN.md 3.15):** at the very top, 6 px from the drawer's
  top and sides, above the filter: a card as the session rows' (`Bg`, a
  1 px `Line`, radius 6), 30 px tall, with no rule under it. Its left part is a 6 × 8 `Acc` ▶, 8 px, then
  `Launch <title>` in 13 px `Bright`, cut with … (`Launch PowerShell
  (pwsh.exe)`, `Launch Windows PowerShell (powershell.exe)`, `Launch Command
  Prompt (cmd.exe)`, or `Launch <name>` for another program); a 1 px `Line`
  divider; then a 30 px part with the 8 × 4 `Dim` chevron. Each part has the
  rows' `RowHover` and, with the keyboard, `RowSel` with an `Acc` line. The
  tooltip is `local · <program>` or `local · default shell`. ▾ opens the list
  under the card and as wide; a right-click opens it at the pointer: the
  installed shells by title, the card's one ticked, a separator, `Edit…`.
  `Edit…` opens the **`local program` box**: the connection dialog's
  frame, title `local program`, two `FormRow`s (`program` in the 144 column
  with a 500 field at the value edge; `font`, a font combo filling the value
  width with `size` and a `NumberWidth` field at its right, as the connection
  form's font row), and `Save` and `Cancel` at the bottom right.
- **`layouts` (above the tree):** a `layouts` heading (`Dim`, 11 px, margin
  `8,2,8,4`), the inline name field while saving or renaming (margin
  `8,0,8,6`; the field fills the row, then `Save` — `Rename` while renaming —
  and `Cancel`, `Button.Small`, 6 px apart), the section's own message line under it (margin `8,0,8,6`: the
  text wraps, `Warn` for a question with its `Button.Small` answers 6 px under it at the right,
  `Bad` for an error, `Dim` otherwise), then the list: 28 px rows, `RowHover`/`RowSel`, the name in `Fg`
  trimmed, its tab count (`7 in 2 windows` with more than one) in `Dim` (`SelFg` while selected) at 11 px at the row's right; `MaxHeight` 140
  (five rows, then it scrolls), and a 1 px `Line` under it. The section shows
  only while a layout shows, the name field is open or its line has text.
- A dragged row shows a `RowSel` ghost; the drop target is lit `RowSel`. A
  `Between` drop shows a 2 px `Acc` line on the edge it means: 10 px inside
  the row at the left (26 px for a place inside a folder) and 8 px at the
  right; an edge scrolled out of view puts it at the tree's nearest visible
  edge.

### 7.7 Import

Catalogue: `10-import.png`.

```
╭ import ─────────────────────────────────────────────────────────╮
│ from      [ ssh config ▾ ]  [Browse…] path                      │
│ ┌ table ──────────────────────────────────────────────────────┐ │
│ │ ☑  name    folder  host        port  user  auth  key        │ │
│ │ ☑  nas     home    nas.lan     22    bmr   key   ~/.ssh/nas │ │
│ │    connects at every start · key not found here             │ │
│ └─────────────────────────────────────────────────────────────┘ │
│ notes at the value edge                                         │
│ passphrase [••••••••]  [Decrypt]                                │
│ include    [x] everything [x] sessions [x] passwords [x] settings … │
│ settings: terminalFontSize, colorScheme change · keys: 1 added · … │
│ passwords  [x] import saved passwords  passphrase [••••••••]    │
│ folder     [ home ]                                             │
╰─────────────────────────────────────────────────────────────────╯
message                                   [Import 3 Sessions] [Cancel]
```

- A sheet (section 4) over the whole content area, not light-dismissed. Its
  rows are in one section card, `import`, which fills the sheet down to the action row (DESIGNGUIDE,
  Cards); the message and the two buttons are under the card.
- `from` is a `FormRow`: the 336 name combo (`~/.ssh/config`, `GlitchPipe export file`, `PuTTY`, `KiTTY`,
  `SecureCRT`, `WinSCP`, `.rdp files`), `Browse…` 8 after it (for a file
  source, and for `KiTTY`, `SecureCRT` and `WinSCP` to read another place), the path 8 after that, or `3 files in C:\rdp` for several `.rdp` files
  (`3 files` when their folders differ).
- The table is section 6's, in a 1 px `Line` frame with radius 4 (not a
  card: a card is not nested in the section card): the checkbox column, then name, folder, host, port,
  user, auth and key, which share its width: 56 for the port, 80 for auth, and of the
  rest 20 % name, 14 % folder, 28 % host, 16 % user, the key what is left. A cell that is
  cut ends in `…` and has its whole text as a tooltip. The table is at least 140 high: the header and
  four rows.
- The box in the header, `ImportAllCheck` (`all sessions`), is about the new sessions
  only and is off and greyed when there are none. Tab stops at it, then at one row
  and at that row's box.
- `ImportEmpty` is the `EmptyState` sentence where the first row's name would be, while
  there are no rows: the source's note, `choose a file with Browse…` (`choose one or more files with Browse…`
  for `.rdp` files), or `no sessions in the file`.
- `ImportGlobalNotes` is a `FieldNote` at the value edge. It and `ImportProfileNotes` scroll
  when they are longer than the sheet has room for, six lines in the smallest window.
- `ImportDecryptRow` is a `FormRow` shown only for a sealed file (version 3 or 4),
  until it is decrypted: the `passphrase` label, the choice `ImportFilePassphraseField`
  (`File passphrase`) and the `Decrypt` button 8 after it; Enter in the field
  decrypts. A wrong passphrase says `wrong passphrase (or the file is damaged) ·
  nothing was imported` and selects the field again.
- `ImportPartsRow` is the export sheet's include row for a decrypted version 3 or 4
  file: `FormRow` with the `include` label and a `WrapPanel` of `FormCheck`s —
  `everything`, `sessions`, `passwords`, `settings`, `keys`, `commands`,
  `layouts`. `everything` starts ticked, ticks every held part and greys every
  box; unticking it keeps the ticks and frees the held parts; a part the file
  does not hold is unticked and greyed whatever `everything` says; `passwords`
  is unavailable while `sessions` is unticked.
- `ImportProfileNotes` is a `FieldNote` at the value edge, shown while the
  file holds a profile part: one joined line per ticked part (`settings: …`,
  `keys: …`, `commands: …`, `layouts: adds … · replaces …`). Its tooltip has every
  name, one a line, in columns at most 400 high: `settings:`, `layouts added:`, `layouts replaced:`.
- The `passwords` row is a `FormRow` with the `passwords` label, the
  `FormCheck` at the value edge, then the inline `passphrase` label and the
  choice password box. It shows only for a version 2 export file that has
  passwords; version 3 and 4 files use `ImportDecryptRow` and `ImportPartsRow`.
- `folder` is the card's last `FormRow`: the choice field at the value edge.
  It is disabled while the sessions part is unticked.
- Under the card, 8 px down: the message (`Bad` for an error, `Warn` for something to do first,
  `Dim` otherwise), then the action (Enter) and `Cancel`:
  `Import N Sessions` (`Import N Sessions · 1 replaced`, `Import 2 Passwords`, `Import
  passwords`, or `Import Profile` and `Import Profile · 1 replaced` while a profile part is ticked) at
  the right.

### 7.8 Export

Catalogue: `11-export.png`.

```
╭ export ─────────────────────────────────────────────────────────╮
│ ┌ table ──────────────────────────────────────────────────────┐ │
│ │ ☑  name       folder   host             port  user  auth    │ │
│ │ ☑  nas        home     nas.lan          22    bmr   password│ │
│ │    has saved password                                       │ │
│ └─────────────────────────────────────────────────────────────┘ │
│ include    [x] everything [x] sessions [x] passwords [x] settings … │
│ in the file 1 session · 1 saved password · your settings · …    │
│ passphrase [••••••••]  again [••••••••]                         │
│ the file is encrypted with the passphrase · tell it to whoever … │
│ never in a profile: known_hosts, rdp_known_hosts, key files, …  │
╰─────────────────────────────────────────────────────────────────╯
message                                 [Export Profile…] [Cancel]
```

- The same sheet frame, one section card (`export`) and framed table. `port`
  is 60 and `auth` 80 wide; `name`, `folder`, `host` and `user` share the rest. A cell
  that is cut ends in `…` and has its text as the tooltip. The text of an unticked row is
  `Dim`, on a selected row `SelFg`. On the second line `jump host … not exported`
  is `Warn`, `has saved password`, `has saved proxy password` and `has saved gateway password` are `Dim`.
- Tab stops at the header's box (`ExportAllCheck`, `all sessions`), at one row and
  at that row's box; the arrow keys go from row to row.
- `ExportPartsRow` is a `FormRow` with the `include` label and a
  `WrapPanel` of `FormCheck`s: `everything`, `sessions`, `passwords`,
  `settings`, `keys`, `commands`, `layouts`. `everything` starts ticked,
  ticks every available part and greys every box; unticking it frees the
  available parts and keeps their ticks; ticking a part by hand never ticks
  `everything`. A part is unavailable (unticked and greyed) when: `sessions`
  or `passwords` has no saved session, `passwords` has `sessions` unticked,
  `settings`/`keys`/`commands` when `AppSettings.LoadNotice` is not null, or
  `layouts` when `SavedLayouts.TryRead()` is null. `sessions` unticked or
  unavailable disables the table. Unticking a session under `everything` leaves
  only `sessions` and `passwords` ticked.
- `in the file` is a `FormRow` whose value (`ExportHolds`) takes the rest of the
  width, 13 px, and wraps: at 900 wide it is two lines. The number of sessions and
  `your settings and keys` are `Fg`; saved passwords, environment and after-login
  lines, saved commands and layouts are `Warn`. It is a polite live region,
  announced when unticking a session takes `everything` off.
- The `passphrase` row is always shown: two choice password boxes with the
  inline `again` 12 after the first. Every export requires 8 or more
  characters typed twice; the action stays off until the rule holds.
- `ExportNote` is a `FieldNote` at the value edge: the file-is-encrypted line
  always, then `no saved passwords in it …` while `sessions` is ticked and
  `passwords` is not, and the settings/layouts left-out notes when those files
  could not be read.
- `ExportLeftOutNote` is a `FieldNote` at the value edge, shown while a profile
  part (`settings`, `keys`, `commands` or `layouts`) is ticked: `never in a
  profile: known_hosts, rdp_known_hosts, key files, agent keys, the local program,
  editor, viewer, wake program and log folder, the save offer's never list, window,
  tabs, recent lists and update downloads`.
- The action reads `Export Profile…` while a profile part is ticked, else
  `Export N Sessions…` / `Export 1 Session…`; the Save dialog names a profile
  `glitchpipe-profile-YYYY-MM-DD.json`, else `glitchpipe-sessions-YYYY-MM-DD.json`. The
  message and the two buttons are under the card.

### 7.9 The status line

Catalogue: `14-ended-tab.png`, `12-smallest-window-a/b.png`.

```
connected · 192.0.2.12                                   latency · 12 ms
```

The visible line leads with the host (and a non-default port): `connected ·
192.0.2.12`, then warnings and details; a running log adds ` · logging`, a
tab receiving `Send Input to All Tabs` adds ` · input to N tabs` in `Warn`, one left out of it
` · left out of the input to all tabs`, and
a forwarded agent the server has used adds ` · agent used N×` once N is above
zero. Older algorithms are the first warning: `connected · 192.0.2.12 · older algorithms`,
or `· older algorithms to bastion` when only the jump host needs them. A tab whose account has no shell says `connected · no shell · 192.0.2.12`
(PLAN.md 3.16), and its tooltip has no terminal type and grid. The latency is a
text of its own right of it, in the same style, 8 px
away: `latency · 12 ms`, `<1 ms` or `no answer`, with the lowest in its tooltip;
hidden until there is a figure (PLAN.md 6). A server that has been silent for 10 s has
`no answer for 12 s` there, in `Warn`.
While text is marked with the keyboard, `marking · Enter copies · Escape ends ·
Shift+arrows mark` stands in the line's place, in `Acc`. What the line says in
passing then stands at its right end, as beside the find bar.
The tooltip and the UI Automation `HelpText` carry the algorithms, the full
fingerprint, the terminal type, the grid and ` · logging to <path>`:
`connected · 192.0.2.12 · mlkem768x25519-sha256 · … · ssh-ed25519
SHA256:… · xterm-256color · 120×40`.

A **20 px** row (section 4) at the bottom of every tab, 11 px `Dim`. A normal
close is `Dim`; a failure is `Bad`; a warning is `Warn`. The line stays one row
with `…` on screen; its full text is the tooltip and `HelpText`.

A **local program** (PLAN.md 3.15) leads with `running · <program>` (the
program's file name) and its tooltip and `HelpText` add the command line, the
folder, the grid and which pseudo console runs it:
`running · pwsh · pwsh.exe -NoLogo · in C:\Users\you · 120×40 · bundled
ConPTY`, plus ` · logging to <path>` when logging. When it ends the line reads
`ended · <name> exited with code <code>` with **Restart** and `Edit Session…`
on the right, and the terminal carries
`[<name> exited with code <code> · press r to restart]`.

Its other states share the row:

- **Ended:** `connection refused by …` (or the reason) with `Reconnect` and
  `Edit Session…` on the right, both `Button.Bar`.
- **Waiting for its next reconnect:** the same two and `Stop` after them, 6 px
  apart, at the right end, where `Cancel` stands while it tries. In a tab too narrow
  for them, and for an open find bar, `Edit Session…` goes first, then `Reconnect`.
- **Busy:** `connecting to …` with `Cancel` on the right, `Button.Bar`; `waiting · 8 other tabs
  are logging in to …` while the login waits for its turn (PLAN.md 3.6).
- **Find bar:** a 220 px `BarField` (down to 80 in a narrow tab, and less in the narrowest, where the count has gone), the `Aa` match-case toggle 4 px after it
  (`Toggle.Bar`: `Button.Bar`'s look; checked takes `Acc` text and the `Acc` border on the
  `RowSel` fill, also under the pointer), the `^$` pattern toggle, `↑`/`↓` (the one Enter goes on with looks checked:
  `Button.BarOn`), a `Dim` count (`1 of 3`) or `Bad` `no match`, `invalid` or `too slow`, and
  `×`; each row with a match has a 6 × 2 px mark in the terminal's own yellow over the right third of the terminal's scroll bar; the status text is hidden while it is open, and what a copy or a paste could not
  do, or `clipboard set by the server`, stands at the right of the row for its five seconds, in `Warn` on `Bg`, over the bar in a narrow tab.
- **Ended RDP tab:** also a card in the middle of the tab, at most 480 wide,
  padded 16: a 15 px title, the cause, a `Dim` detail, then `Reconnect` and
  `Edit Session…` (`Button.Small`, 8 px apart).
- **Reconnecting RDP tab:** the same card with its one line in `Fg`
  (`reconnecting · attempt 1 of 3`) and `Cancel` (`Button.Small`) under it; a
  resize by reconnecting has the line only.
- **RDP login dialog:** the connection dialog's frame, title `rdp login`, with
  the target in `Dim` 12 px, `user` and `password` rows, `save password` in the
  value column when the session can keep one (greyed while another user than the
  session's is typed), and `Connect`/`Cancel` at the
  bottom right. It centres over the window; Cancel, Escape and × all end
  the tab the same way. The message line is above the target, 12 px, and gone when
  empty: what went wrong in `Bad`, `saved only for <user>` alone in `Dim`, after
  a problem joined to it by ` · `. A screen reader hears the target with the field that
  has the keyboard, and the message line when it changes. What a jump host's server asks besides a password (a code)
  comes on the same page: its instruction and its question stand in `Fg` 12 px over the
  full width between `user` and the box, at most 154 high (11 lines); longer ones scroll
  and open at the end, where the question is. The box's label is `answer`, and the box is
  a plain one when the server wants the answer shown. An RD Gateway with a user of its own asks on the same page, before the
  computer's: the target line is `gateway gw.example.com · for pc-07.example.com`.
  Catalogue: `18-rdp-login.png`.
- **Message:** the same frame, 480 wide, with the message page (DESIGNGUIDE.md
  6, The message page): the information icon, a heading and one fact a line, buttons at the
  bottom right. Import's result: title `import`, `imported N session(s)` and
  what else changed, last what the first start found in other sources
  (`also found: 2 in ~/.ssh/config`), `OK`. Export's result: title `export`, `exported the
  profile` (or `exported N session(s) with M saved password(s)`), the file's
  name and its parts, `Open Folder` and `OK`. OK, Escape and × close it and
  the drawer opens.
- **RDP host-key page:** the same frame and the message page with no icon,
  title `rdp host key`, for a jump host
  whose key is unknown: the SSH terminal's own words in `Fg` 12 px, wrapping
  at the form width (`The authenticity of host '[host]:port' can't be
  established.` and `ED25519 key fingerprint is SHA256:…`, or the
  `known_hosts` sentence and `This is expected only if the server's keys were
  changed on purpose.`), one more line when PuTTY has a key for that host (PLAN.md 2.1), as in the
  terminal, then `Accept and Save` (`Accept` under one more line
  when `known_hosts` is UTF-16 and the key is not saved) and `Cancel` at the bottom
  right, 8 px apart. **Cancel is the default** and has the keyboard; Accept,
  Cancel, Escape and × close the page, and only Accept trusts the key.
- **Save offer:** after an SSH login with a password typed in the terminal,
  `save the password for user@host?` in `Warn` 12 px, `CharacterEllipsis`, at
  most 320 px, less in a narrow tab (cut, it is its own tooltip), then `Save`, `Not Now` and `Never` (`Button.Bar`, 8 px before
  Save and 6 px between). The offer sits right of the status text, inside the
  bar; it never takes the keyboard and the terminal keeps it, so the tab menu has
  `Save Password` too while the offer stands. It stays until
  Save, Not Now, Never, the tab ending or reconnecting.

### 7.10 The question card

Catalogue: the header shots (`08-tab-menu.png`, `14-ended-tab.png`); the
login question in a tab's terminal is `17-terminal-question.png`; the
question state itself is not in the catalogue (it needs a connected tab).

A question hangs in a card, its own `Popup` window 4 px below the header: the
question in `Warn`, the action (`Close`, `Close All`, `Close Window`, `Paste`, `OK`, …) and
`Cancel` (the default; Escape too; when a connected tab, a window or the app closes, the action is the default),
all `Button.Small`, 8 px apart. A notice whose action does more than close it has a second button in `Cancel`'s place that does what
Escape does, the action staying the default: `OK` beside `Open Folder`, `Not Now` beside `Import…`, and `Cancel` with `Reopen 6 Tabs` (between them `Only Startup Tabs`, when there are any, and `Open Folder`). With extra
choices (`Question.More`) the action, the extra buttons and `Cancel` share one
row 8 px under the text, left-aligned and 8 px apart, in that order
(`ConfirmMore1`…`ConfirmMore3`); without them the action and `Cancel` stand
beside the text, but for the two cards about links, whose buttons are under it too: `Choose in Windows…` and `Cancel` for
`Windows does not open ssh:// links with GlitchPipe yet`, when OK closed Settings (PLAN.md 3.17), and `Connect` and `Cancel` for `a link wants to connect to {user}@{host}, port {port}` and
`a link wants to open {session} ({user}@{host})`, `OK` for `the link holds a password · not opened` and
`the link holds more than user, host and port · not opened` when a link was clicked. The card
is the `Card` border (padded 10 px), its text wrapping at 560 px. The question about two settings folders (PLAN.md 5) has a table 8 px under
its text, a row for each place, 24 px between the columns, the place in `Fg` and the rest in `Dim`, and 8 px under it a `FieldNote`, then the row of buttons:

```
There are settings in both places · which ones do you want?
beside the app   changed 27 December 14:02   41 sessions   newer
in %APPDATA%     changed 19 December 09:30   38 sessions
the others are kept as a backup, in the folder “GlitchPipe before 2026-12-27”
[Use the Newer Ones] [Use the Older Ones] [Cancel]
```

The year is there when it is not this one. A screen reader reads the rows and the note with the question. A tab's
question hangs under that tab's pill, its left edge at the pill's left edge
(clamped inside the window), and names the tab: `close db-2?`, `paste 1.2 MB
(34,000 lines) into db-2?`, `db-2: the key is on a network share (…) · open
it?`. No app question has an answer field; a login prompt is asked in its
tab's terminal. The window's own question (`2 sessions open ·
close all?`; while other windows are open `2 sessions open in this window · close it?`, with `Close Window`, `Close All 2 Windows` and `Cancel` in the row under it; Exit's with more windows, `2 sessions open in 2 windows · exit?`) and questions with no tab hang at the right, 10 px inside the
window's right edge, under the caption buttons. The card follows the window
when it moves or resizes and hides while the window is minimized. It stays
until answered: a click elsewhere does not cancel it (a tab's `close {tab}?`
is cancelled by a press anywhere but its card and its own pill, or by switching
to another program), and only one question is
on screen, the next waiting its turn. Behind a modal dialog (the connection
form, Settings, an RDP tab's login or host-key page) the card hides and questions wait
until it closes (for its own question Settings steps aside, and comes back unless the answer closes it); an app's question, but for a link's, waits while an overlay is being typed in,
and the card sits above the overlays, but never above another app in front of
GlitchPipe. For the system double-click time after
the card appears it ignores mouse presses (its buttons see nothing), and a question
the app asks by itself is not answered by what is being typed (PLAN.md 7). Never over the terminal: WPF cannot draw on the
native window, but the card is a `Popup`; the terminal never resizes for a
question.

### 7.11 The paste box

Catalogue: not in it (it needs a connected tab); the paste box is
its own popup over the terminal.

A paste with a line break, of under 10,000 lines and at most 1 MiB (with the setting for it on, only where the program
does not take it as one block), opens a 560 px card at the pointer (top left for a
keyboard paste): `paste 3 lines · Enter pastes · click the text to edit` in
12 px `Dim`, the text in a multi-line field (3 to about 12 lines), then `Paste`
(pre-selected) and `Cancel`. Enter pastes and Escape cancels; in the text Enter
adds a line and `Ctrl+Enter` pastes. It is its own window, so it can sit over
the native terminal; Escape, a click in the terminal, another tab or the window
losing focus cancel it. With the connection gone, `Paste` leaves it open and the
status line says `not connected · nothing was pasted` in `Warn`.

### 7.12 The link tip

An OSC 8 link's text may not say where it goes, so after half a second under
the pointer it shows `<address> · Ctrl+click to open` in a card like the paste
box's (`Panel` fill, `Line` edge, the same corner radius): 12 px `Fg`, its
text at most 560 wide, 20 px below the pointer, or 8 px above it when the
bottom edge would be crossed, and in both cases clear of the link's own row.
It stays there while the pointer moves along the link. A detected plain URL gets no tip: its text is
its address. A link that cannot open (`file:`, `mailto:`) is underlined but
gets neither the hand nor the tip, which would promise an open.

### 7.13 The file tab

Two `Card`s side by side (`Margin="6,4,6,0"`), 8 apart and equally wide, `3*` of
the height (at least 150), above a 40 px key row, then the command line, `1*`
(at least 108): black, 6 px wider than the panes on each side, a 1 px `Line`
border on top and 12/8 px inside, the terminal control filling it. The border is
held 4 px above to 7 px below it (cursor `SizeNS`, no look of its
own, as between groups) and moves the two rows' shares. Its prompt is
`<host>:<folder>>` in `Acc` (`root@<host>:<folder>>` with a files command for root), the line in the default foreground; the line stays
on one row and scrolls sideways. The 24 px status is below, `Margin="12,0"`,
in `Warn` with ` · older algorithms` after the host while the connection uses them.
Either pane may show `this PC` or the server (at start left is `this PC`, right
the server): its 31 px heading has a side drop-down `Button.Bar` at 12 px, at
most 160 wide, 4 px before the path, not a tab stop — the side's name (`this PC`
or the host) ellipsized, then ` ▾` never clipped — opening a `ContextMenu` under
it, at least 340 wide: a row per drive (its letter `C:` in 32 px, its name in
`MenuNote` — `Dim`, `SelFg` while highlighted — at most 220 with an ellipsis, its
free space where a menu's shortcut stands), a separator and the host, the current
one ticked (and highlighted when Alt+F1 or Alt+F2 opened it); Escape closes it and the list keeps the keyboard. The drop-down's
tooltip is `drives and server · Alt+F1` (`Alt+F2` on the right). With a files command the server's side has `as root` (`as www-data`, `own
command`) in `Warn` after it, 2 px more before it and 6 after, the command as its tooltip. 4 px on, a star `Button.Bar`
at 12 px, not a tab stop: `☆`, or `★` in `Warn` in a folder that is a favourite, tooltip `favourite
folders · Ctrl+D`. It opens a `ContextMenu` under it, at least 340 wide: `this PC` and the
host as headings in `MenuNote` (not selectable, not faded), each over its folders, 16 px
in, with `1` to `9` where a shortcut stands; a separator between the two and before the last
item, `Add <folder>` (`A`) or `Remove <folder>` (`R`); under that, while there is a favourite, the line
`Del removes the line you are on` in `MenuNote`, not selectable. A path over 48 characters is cut in its
middle with `…`, the whole one in its tooltip. At the heading's right end a `≡` `Button.Bar` at 12 px, not a
tab stop, tooltip `filter, compare, marks and more` (`LocalMenu`, `RemoteMenu`), opens a `ContextMenu` under it, their
right edges in line: `Filter…`, `Search…`, `Compare With the Other Side`, `Synchronise…`, a separator, `Mark by Pattern…`, `Unmark by
Pattern…`, `Turn the Marks Around`, a separator, `Back`, `Forward`, `Same Folder on Both Sides`, `Swap the Sides`,
`Read Again`, `Open Terminal Here`, each with its key. Between the star and it a `FilePath` path fills the rest — text on
the card's top
line, a `Line` border on hover, `Input` behind it while it has the keyboard —
above a 1 px `Line`; then a `ListView` on the `FileRow` style (24 high, no
`SheetRowItem`, the selected row in `RowSel` and its name in `Bright`, a
folder or `..` in `Acc`, a hidden name in `Dim` (`SelFg` on a selected row), the keyboard's 1 px `Acc`
frame laid over the row so it moves nothing) with `FileHeading`s (24 high, on
the card's colour, with a gripper but for `name`'s). Columns, in this order: `name` the rest less
the scroll bar, `size` 68 right-aligned in `Dim`, `permissions` 100, `owner` 76,
`group` 76 (the last three on a pane showing the server only; the name keeps at least
180 px: as the window narrows, `owner` and `group` go first, then
`permissions`), `changed` 72 right-aligned in `Dim` (its tooltip is the whole
time); the sorted heading has ` ↑` or ` ↓` in `Fg` after its word; a cut `name`, `owner` or `group` has its whole text as the tooltip; a dragged width stays while the tab is open and `name`
takes the rest; nothing scrolls
sideways. A folder's row that a drop would go into has `RowHover`. The filter (Ctrl+S) is a 31 px strip at the card's bottom under a 1 px `Line`, collapsed until
opened, inset as the heading (`8,0,4,0`): `filter` in `Status`, a `BarField` filling the rest
(`LocalFilterField`, `RemoteFilterField`), the count `3 of 14` in `Status` (`…FilterCount`; `Warn` when
nothing fits) and `×` (`Button.Bar`, `…FilterClose`, not a tab stop), 8 px apart; it takes its height from
the list. A folder ends with `\` here and `/` on the server, a link with ` →`;
the first row is `..` except at the top. The pane in use has its card's border
in `Acc`. The key row holds `Button.FileKey`s (`F2 Rename…`, `F3 View`, `F4 Edit`, `F5 Copy…`, `F6 Move…`, `F7 New Folder…`, `F8 Delete`) in a `FileKeyRow`: 8 px apart, together as wide as the two cards, equally wide while every text fits, else each its own width and an equal share of the rest; where that does not fit, on two rows 4 px apart, spread evenly; F2/F7 and a new file replace it with the
24 px name row: a `Status` label (`rename <name> to`, at most 300 with an
ellipsis, `new folder in
<folder>`, `new file in <folder>`) and a `BarField` at most 400 (`FilesName`). The right button held for
half a second (or the menu key) opens `View`, `Edit`, `Copy…`, `Move…`, `Rename…`, `Delete`, a separator,
`Copy Name`, `Copy Path`, `Name to Command Line`, `Permissions…`, a separator, `New Folder…` and `New File…`; over them, when it is
not just for the keyboard's row, for what it is (`for 5 marked files`), in `MenuNote`, at most 320 wide, and a separator. Three rows can stand between
the cards and the key row, inside the cards' `3*` so the command line never
moves: `NotSavedNotice` over `ProgressNotice` over `ComparedNotice`, each a `Card` (`Margin="6,6,6,0"`,
at least 32 high, 10 px before the text and 6 after the last button, buttons
`Button.Bar` 8 apart), collapsed until needed. The progress row: the name in `Bright`, ` → <folder>`
and the right part (11 px) in `Dim` with the percentage in `Fg`, a 3 px `Acc` line on the
card's bottom edge as long as the share done; while it waits only `waiting for the server · 12 s`; while files dropped from a mail or a zip folder are read, `reading <name> · 12 MB` in `Fg`; done, a `✓` in `Ok` or, when a file
failed, `!`, the words and the card's border in `Bad`, then `Try Again` (`FilesProgressRetry`) when a copy or move failed, and `Show`/`Hide` when there are names; while a copy that the connection cut waits to go on by itself, `!` in `Bad`, then in `Fg` the result and ` · goes on when <tab> is connected again`, no `Try Again` and the card's own border; when it goes on, `went on after a lost connection · ` in `Dim` before the percentage, and after the result. The not-saved row: the border
in `Bad`, a bold `!`, the file name in `Bright`, the reason in `Bad`, wrapping to a second
line when the tab is narrow (under 560 px without `Open Folder`). The compared row: `compared` in
`Bright`, then three spaces apart `+ 2 on one side only`, `› 1 newer` and `≠ 1 differs, same time`, each
sign in its colour and the words in `Fg`, and `1 the same` in `Dim`; or `compared · the files are the
same`; on one line with an ellipsis, all of it in the tooltip; `Synchronise…` (`FilesComparedSynchronise`) and `×` at its right. With all three rows the cards' part is
at least 188 high. A row's list
opens under its text, 11 px, scrolling, at most a third of the cards' height.
`FilesProgress` carries the name part while a copy runs and the summary after it (`FilesProgressDetail` the right
part), `FilesNotSaved` the not-saved line. The tab's pill is
`files · <title>` (`root files · <title>` with a files command for root); its badge says `copying` (`copying 61 %` once the share is known), `moving` or `deleting`,
and its mark is the `Warn` `!` while a question waits, else the same in `Bad` while a save is not done.
While the panes are compared every name starts 14 px further in, behind a bold sign: `+` in
`Ok`, `›` in `Warn`, `≠` in `Bad` (`SelFg` on a selected row in high contrast); a name that is
the same is in `Dim` (`SelFg` when selected), and a hidden name only then. The row's HelpText says
it in words.

**The synchronise window.** `Synchronise…` opens the modal `SynchroniseDialog` with page
`SynchronisePage`, 960 wide (at most the main window's width less 48) and 480 high inside, whatever is in
it; its title has both folders, a long one with `…` in its middle: `which way` with the combo `SynchroniseWay` (336 to 500 wide, as its longest text needs; it has the
keyboard first) and 24 px on the box `also the folders inside` (`SynchroniseInside`); under it `skip` with its field (`SynchroniseSkip`, what is wrong with it beside it in `Bad`); a `Card` with the
list `SynchroniseList` on the `FileRow` style, 12 px, its `FileHeadingPlain`s the two sides' names; and
the line that counts (`SynchroniseCounts`, wrapping; three spaces between its parts, the signs in their
colours, `the same` and what is left out in `Dim`, what could not be read in `Warn`, a reading that
stopped in `Bad`) beside `Start` (`SynchroniseStart`, default) and `Cancel` (`SynchroniseCancel`). While it asks (7.1) the
question stands in that line in `Warn`, and in the two buttons' place are `Copy and Delete`, `Copy` or `Delete` (`SynchroniseYes`) and `Back` (`SynchroniseBack`, with the keyboard). The
columns are the left name, `4.2 KB · 20:14` in `Dim` (as wide as the longest needs, right-aligned, ` · newer` in `Warn` behind the one that an older file is to replace, the whole time with its seconds in the
tooltip), the arrow (44), the right name and its size and time; the two names share the rest. A side that
has nothing there shows `–` in `Dim`, a folder is in `Acc`, a line that is always left alone is in
`Dim`, and `could not be read` stands where the size would. The arrow is a bold `RowArrow` button
(`SynchroniseArrow`, no tab stop, `BtnHover` under the pointer): `→` in `Ok`, `←` in `Warn`, `?` in
`Bad`, `–` in `Dim`, and `×` in `Bad`, moved towards the side where the file is deleted (`SelFg` on a selected row
in high contrast). Its tooltip, its name and the row's name say it in words: `index.html, newer here,
goes to web-01`.

**The copy dialog.** F5, F6, their buttons and the row menu's `Copy…`/`Move…` (and F5/F6 on the
command line) open the modal `CopyDialog` with page `CopyDialogPage`, on the
same `144 + 500` form grid: title `copy <name>` or `copy 3 files and 2
folders` (a move says `move`), a `CopyDialogTo` path field (500) labeled `to`
for one item or `to folder` for several, with `CopyDialogProblem` in
`FieldWarning` under it; for several items or a folder a row with the `only`
(`CopyDialogOnly`) and `skip` (`CopyDialogSkip`) fields sharing the 500
equally beside their tooltips; `if it exists` with the `CopyDialogExisting`
combo (`ask`, `overwrite`, `skip`, `overwrite older`); an information
`FieldNote` (`CopyDialogInfo`); and right-aligned `Copy`/`Move`
(`CopyDialogStart`, default) and `Cancel` (`CopyDialogCancel`). Enter starts
with the path as shown; Escape, Cancel and the dialog's × leave every file
alone.

**The permissions dialog.** Alt+Enter or the row menu's `Permissions…` opens the modal
`PermissionsDialog` with page `PermissionsPage` on the same `144 + 500` form grid: title `permissions
of <name>` or `permissions of 3 files and 2 folders`; the rows `owner · <name>`, `group · <name>`
(ellipsized, the whole in a tooltip) and `everyone else`, each with the check boxes `read`, `write` and
`run` 112 px apart (`PermissionsOwnerRead` … `PermissionsElseRun`, named `owner read` and so on), a line
in the box where the selected names differ; `as a number` with a 72 px field (`PermissionsNumber`),
which has the keyboard first, and `rwxr-xr-x · was rw-r--r--` beside it (`PermissionsLetters`, `?` where
they differ), under it `PermissionsProblem` in `FieldWarning`, its line always kept free; with a folder
selected the row `folders` with `also everything inside` (`PermissionsInside`) and a `FieldNote`;
right-aligned `Change` (`PermissionsChange`, default, off while the number is wrong or nothing would
change) and `Cancel` (`PermissionsCancel`).

**The search window.** Alt+F7 or the `≡` menu's `Search…` opens the modal `SearchDialog` with page
`SearchPage` on the same `144 + 500` form grid, titled `search`: `in` with the folder in `Fg` (`SearchIn`,
ellipsized, the whole in a tooltip); `name` (`SearchName`, 336, the keyboard first), under it the `FieldNote` `any part of it, or *.log;*.bak`, and `with this text`
(`SearchText`, 336), the hint `may be left empty` beside it, in whose place `type a name or a text`
stands in `Warn` (`SearchProblem`); the box `also in the folders inside` (`SearchInside`) and, right-aligned
on its row, `Search` (`SearchStart`, at least 96 wide, `Stop` while it runs). Under them the list
(`SearchFound`) in a 1 px `Line` frame, radius 5, with the file panes' headings and 24 px rows: `name` 206,
`folder` 284 in `Dim` (a long one with `…` in its middle), `size` 68, `changed` 68, long ones with a tooltip. It is 264 high from the
start, less only where the main window is low, and its first row is selected when it comes. Last the line
`4 found · looked at 1,240 files` in `Status` (`SearchCount`), what went wrong in `Warn`, as is ` · waiting for the server · 40 s` while it is silent, a file that does not open in
`Bad`, on two lines when it is long, said to a screen reader when the search ends; and right-aligned `Go There`
(`SearchGoThere`), `F3 View` (`SearchView`), both off while they have no row, and `Close` (`SearchClose`).

**The rename window.** F2, `F2 Rename…` or the row menu's `Rename…` with several files marked opens the modal
`RenameDialog` with page `RenamePage`, 860 wide, titled `rename 4 files in <folder>`. Two rows of `Card`s 8 px apart, padding
`10,6,10,4`, each with its name in `Status` and, beside that, what is wrong in its fields in `Warn` (`RenameNewNameProblem`,
`RenameEndingProblem`, `RenameNumberProblem`, `RenameSearchProblem`): `new name` (`RenameNewName`, the keyboard first) and `ending`
(`RenameEnding`, 232), under each its codes as `Button.Bar`s with the code in `Acc` (`RenameCode…`); `number [C]` (150) with three
`BarField`s 56 wide (`RenameNumberStart`, `…Step`, `…Digits`); `search and replace` (`RenameSearch`, `RenameReplace`, and the boxes
`RenameExpression`, `RenameOnlyFirst`, `RenameMatchCase`, `RenameInEnding` in 11 px); `letters` (210, `RenameLetters`); `saved` (150, `RenameSaved`,
in its place `RenameSaveName` while a name is typed, `RenameSave`, which says `Save…` and then `Save`, `RenameDelete`, and the reason under them,
`RenameSaveProblem`). Then the list (`RenameList`), framed and as high as the search window's: `old name` 242 in `Dim`, `new name` 364 with its new parts in `Acc`
(`RowNewName`) and the reason 14 px behind it in `Bad` (`RowProblem`, at most 250), `size` 68 and `changed` 136 with the whole time. Last the line
(`RenameCount`, `Status`, what is wrong in `Bad`), said to a screen reader when a renaming ends or Enter cannot start one, and right-aligned `Undo` (`RenameUndo`), `Rename`
(`RenameStart`, at least 96 wide, `Stop` while it runs, when the fields are greyed) and `Close` (`RenameClose`).

**The pattern's window.** `+` and `-` on the number pad open the modal `PatternDialog` with page
`PatternPage`, 320 wide and centred over the pane in use, kept inside the main window: the title `mark by
pattern` or `unmark by pattern`, a field (`PatternDialogField`), a `FieldWarning` 2 px under it
when there is a problem, a `FieldNote` 6 px under that, the last patterns (at most five, `PatternDialogLast`)
8 px lower in a 1 px `Line` frame, radius 5, rows 24 high (`RowHover`, the one stepped to in `RowSel`), no
tab stop, left out while there are none; `Mark` or `Unmark` (at least 96 wide) and `Cancel` 12 px
below, right-aligned.

### 7.14 The viewer

`F3 View` (or `View` in a row menu) covers grid rows 0–2, the
tab's width less 12 px: a `Grid` on `Bg`, a `*` row for the `FileViewer` and a
24 px row of `Button.FileKey`s (`Esc Close`, `F Find…`, `W Wrap`, `E Encoding`, 8 px
apart, at the tab's left), which the find bar replaces while it is open: the terminal's
(PLAN.md 6: a 220 px field, `Aa`, `↑`, `↓`, the result, `×`), its field shrinking to 80 px in a
narrow tab. The buttons and their names for a screen reader say what they would do or have: `W Wrap` or `W Unwrap`, `E utf8`.
The right-click menu has `Copy` and `Select All` with their keys. The current find is on `Acc` with its letters in `Bg`, the others on `TextSel`; a
find's tick is 9 × 2 px in `Warn` under the scroll bar. The command line is hidden
meanwhile, keeping its place: its terminal is a native window WPF cannot draw
over (and a `Popup` over it is cut at 75 % of the screen's area). A 11 px
`ScrollBar` lies over its right edge, with 12 px of the text area kept free
for it; `Esc`, `q` or F3 closes it and the panes come back as they were,
with the selection and the pane's keyboard. The text is the terminal's font
and size on whole device-pixel cells (the advance of `0` rounded up, the line
height rounded up); the forty box characters and the blocks are drawn by the
app as `BlockGlyphs` rectangles in the text colour, everything else as
glyphs; the status line reads `<name> · <size> · 37 % · cp437 · wrap off`.

### 7.15 Saved commands and colours

The five colour names `red`, `amber`, `green`, `blue` and `violet` paint
`Bad`, `Warn`, `Ok`, `Acc` and `Violet` (section 2); a saved session's colour is a 2 × 14 vertical mark, 6 px before
everything else in its tab pill and last in its drawer row, after the `⚡`,
and a folder's colour is the same mark last on its row, after the count, so
every mark in the drawer is in one column at the rows' right edge. Settings → **Commands** (the seventh page) holds
the app's `commands` box; the form's Advanced area has the session's own
`saved commands` card. The import notice reads `<N> sessions found in
<source> · import them?`, with more than one source `<N> sessions found in <source> · <N> in <source> ·
import them?`, the one with the most first, with one `Import…` action.

### 7.16 Search Commands

A `Card` 660 wide (less in a narrower window), centred over the content area
and 6 px below its top, a popup as the forwards card is: the field (6 px from
the card's edges, empty it shows `search commands` in `Dim` 12 px), a 1 px
`Line`, then 28 px rows, twelve in sight, and the list scrolls. A row, 10 px from the sides:
the name (256 wide), the submenu it stands in (`Dim`; `Files` for the file
tab's commands), the reason or `on` (`Dim`, 11 px) and the key (`Dim`), both at the
right. The marked row is `RowSel` with its `Dim` words in `SelFg`, a row under
the pointer `RowHover`; on a greyed row all but the reason is at half strength.
The reasons are a few lowercase words: `nothing selected`, `not connected`,
`it is the first`, `press its key`, `in a file tab`. A row whose menu item is ticked says `on` in the
reason's place, `on · not sending to all tabs` when it is greyed too. Nothing found: `no command
matches “<text>”` in `Dim`.

**Go to Tab…** is the same card; the empty field shows `go to tab · 27 open`. A row: the pill's 10 px mark in a
18 px slot, the title (220 wide), the address (`Dim`), the window and group (`Dim`; nothing with one window
of one group) and the state (`Dim`, 11 px, 110 wide, at the right). Nothing found: `no tab matches “<text>”`.

---

## 8. Accessibility here

- The terminal itself is the focus target when a tab is active.
- The primary workflow without a mouse: open the drawer, filter, select, open,
  connect; the app keys (PLAN.md 5); every question has Cancel and Escape.
- The header's tabs, buttons and icon are the one exception to the guide's focus
  border: they show none (the user: no box around what is clicked in the bar).
- A pill's accessible name is its title, a shell's part included, plus `tab`; its `ItemStatus` is the
  state word.
- The `Polite` message lines: the connection line, the drawer, Settings, both
  sheets, the status line and the form's message.
- Targets and the table's header and row roles: DESIGNGUIDE 8.

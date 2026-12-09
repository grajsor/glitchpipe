# DESIGNGUIDE.md

The interface of this application, a Windows SSH client: what it looks like,
what it is made of, and how it is kept that way. It describes what is built and
approved, not an idea of what might be.

**Sources.** [`src/Ssh.App/Theme.xaml`](src/Ssh.App/Theme.xaml) (every colour,
font, metric and control template), the views' XAML, and the geometry tests in
[`tests/Ssh.Tests/LayoutTests.cs`](tests/Ssh.Tests/LayoutTests.cs). Every number
here (a width, a height, a margin, a hex) is copied from one of those; the code
wins, and a disagreement is fixed here.

**Where the numbers come from:** the palette, type and control states are
`Theme.xaml`'s resource values; the window, bar and content numbers are
`MainWindow.xaml`, `SessionView.xaml`, `ModalDialog.xaml` and
`WindowPlacement.cs`; the grid is `FormMetrics.cs` and the `Form*` styles. The
screens are checked by the geometry tests and the catalogue below.

---

## 1. The look

**A dark, dense, monospaced terminal client: near-black blue-grey surfaces,
thin 1 px lines, compact rows, one blue accent, and colour used only to say what
state something is in.**

It should feel quiet, fast and precise — a tool you keep open all day, not a
marketing page. There are no gradients, shadows, glass panels, oversized
headings or decorative illustrations. The terminal is the product; everything
else is a thin frame around it.

### The rules

1. **The terminal first.** A tab is its terminal. The header, the status line
   and the drawer are chrome: they must not take space from the terminal, and
   nothing is drawn over the native terminal window (WPF cannot, so a card is a
   popup of its own).
2. **One accent.** Blue (`Acc`, `#6EA8FE`) means focus, active, running, new,
   selected or progress. It is not the default button colour and never a fill
   for a whole surface.
3. **Colour is semantic.** Green means success/positive, amber means
   warning/watch or a question, red means failure/negative. Nothing is coloured
   “for variety”.
4. **Structure is a 1 px line.** Cards, rows, inputs, pills and the header are
   defined by borders, not shadows.
5. **Small type.** 11, 12 and 13 px only. Hierarchy comes from contrast,
   spacing and case — not from 24 px headings.
6. **Monospace everywhere.** `Cascadia Mono` first, then `Consolas`, then
   `Courier New`. It is what makes columns, ports, versions and messages line
   up. The one exception is a tab pill's title font (section 3).
7. **Compact but not cramped.** The header is a 40 px row (Windows Terminal's tab strip), the status line 20;
   a form row is about 27 px with 6 px between rows, a checkbox row 26 px
   apart, a table row 28 px, and the content area's margin is `2` (6 px of it is the window's resize edge).
8. **Quiet motion.** Almost none: a 2 px busy line, a 150 ms drawer slide and
   pill reorder, a 0.7 s hover delay before a truncated tab title scrolls. No
   fades, bounces or page transitions.
9. **Every state has text.** A pill says `connecting`, `asks`, `retrying`,
   `closed` or `failed`; a forward says `listening`, `not connected` or
   `failed: …`; the status line says the reason. Colour reinforces the word,
   never replaces it.
10. **Custom skin, native behaviour.** The title bar is drawn by the app, but
    resizing, snapping, the system menu, keyboard navigation and native dialogs
    remain the platform's.
11. **Hidden when it never applies, greyed when it can't act now.** A form row
    that does not apply is hidden: the password row for key auth, the key row
    for password and Kerberos, `every key in the agent` until `forward agent`
    is on, and both agent boxes while Settings forbids agent forwarding (one
    `Dim` note says why). A menu keeps its items in place: one that applies to
    the tab's kind but can't be used right now (Paste on an ended tab) is shown
    greyed, so the menu never changes shape (section 6, Menus).

### Implementation discipline

Keep every colour, font, radius and control template in `Theme.xaml`. Views
carry layout and semantic resource keys only — no hex literals, no per-screen
fonts, no one-off button styles, and no literal width or left margin where a
theme class exists. If a screen needs a new colour, add a named token, document
it here, and use it everywhere. That is what keeps the screens looking like one
application instead of eleven.

---

## 2. Colour

Every brush this application paints, its hex, and what uses it. All of them are
`Theme.xaml` resources; no view carries a hex of its own. (The terminal surface
is the exception: it is its own native control, painted black, with the ANSI
palette below.)

### Core

| Token | Hex | What uses it |
|---|---|---|
| `Bg` | `#14161A` | the window behind everything, the modal dialog's background |
| `Panel` | `#1B1E24` | the header, cards, the drawer, the sheets, menus, tooltips, the dialog frame, popups |
| `Line` | `#2B303A` | every 1 px border and divider: the header's bottom, cards, rows, the drawer's edge, the table header |
| `Fg` | `#D7DBE3` | body text, field text, forward sentences, table rows |
| `Dim` | `#8A93A3` | labels, notes, hints, status text, table headers, inactive pills, metadata |
| `Bright` | `#FFFFFF` | form and dialog titles, the brand, an active pill's text, button text, the check mark |
| `Acc` | `#6EA8FE` | focus borders, an active tab's border, the checked checkbox, the selection brush, the busy line, the activity mark, the drawer's drop line |
| `Input` | `#0F1115` | text, password and combo fields; the checkbox well; the “no folder” bar |
| `BtnBg` | `#2A3140` | a button's fill, an active pill's fill |
| `BtnHover` | `#323A4C` | a hovered button or pill, a folder toggle under the pointer |
| `BtnDown` | `#242A37` | a pressed button, a pressed pill close |
| `BtnLine` | `#3B4457` | button and active-pill borders, popup and tooltip borders, the drag ghost, the no-folder bar |
| `FieldLine` | `#626B7D` | an unfocused input, combo or checkbox border |
| `RowHover` | `#1E2229` | a hovered table or drawer row, a hovered pill, the brand under the pointer |
| `RowSel` | `#263043` | a selected row or combo item, the drag ghost, the drop target |
| `Thumb` | `#3A414E` | a scrollbar thumb |
| `ThumbHover` | `#4D5667` | a hovered or dragged scrollbar thumb |

### Semantic

| Token | Hex | What uses it |
|---|---|---|
| `Ok` | `#4CC38A` | success text, the quiet activity checkmark |
| `Warn` | `#E3B341` | warnings, the question card's questions, a forward target that refused |
| `Bad` | `#EF6B73` | errors, a failed pill, a failed forward, a refused saved password |
| `CloseHover` | `#C42B1C` | the close caption button under the pointer |
| `CloseDown` | `#9F2318` | the close caption button pressed |

The theme still defines a few tokens this application does not paint (the
category badges and the filter-hit marks of the application the palette came
from, and a few unused line and success shades). They are not part of this
guide: a token enters it when a screen uses it.

### The semantic rules

- **Accent is not decoration.** It marks focus, the active tab, the checked
  state, a selection, a running connect and new output. If two things on a
  screen are blue, one of them is probably wrong.
- **Green, amber and red are state words first.** `Ok` for a saved value or a
  quiet connection; `Warn` for a question or something the user should know;
  `Bad` for a failure. Never use them to make a button stand out.
- **Neutral for actions.** Buttons are `BtnBg`/`BtnLine`/`Bright`; the close
  caption is the one control that turns red, under the pointer, following the
  platform's close-button convention.
- **No fills for messages.** An error or warning is coloured text on the normal
  surface, not a red or amber block.
- **Dark only.** There is no light theme, and no token changes with the system
  theme.

### Contrast

WCAG ratios, computed from the palette (not estimated):

| Pair | Ratio |
|---|---|
| `Fg` on `Bg` | 13.05:1 |
| `Fg` on `Panel` | 12.03:1 |
| `Fg` on `Input` | 13.62:1 |
| `Dim` on `Bg` | 5.85:1 |
| `Dim` on `Panel` | 5.39:1 |
| `Acc` on `Bg` | 7.50:1 |
| `Ok` on `Bg` | 8.18:1 |
| `Warn` on `Bg` | 9.31:1 |
| `Bad` on `Bg` | 6.06:1 |
| `Bright` on `BtnBg` | 13.03:1 |
| `Fg` on `RowSel` | 9.54:1 |
| `Dim` on `RowSel` | 4.28:1 |

Every body pair passes AA. The one that does not is `Dim` on a selected row
(4.28:1); a selected row's labels are still readable, and no body copy uses it.
Re-check any new pair before shipping.

### Terminal content

The terminal is the Windows Terminal control: its own surface, painted black,
never a design token and never a light theme. Its colours are the
ANSI palette of the colour scheme setting, xterm by default
(`SessionView.MakeTheme`); 256-colour and 24-bit escapes pass
through exactly. Messages the app writes into it (`[connection lost: …]`) are
plain bracketed text, not styled.

---

## 3. Type

### Family

```text
Cascadia Mono, Consolas, Courier New
```

Always monospace, for the same reason as a terminal: names, ports, numbers and
columns align. The interface font can be changed in Settings to any installed
monospace family; the terminal font is chosen separately, per connection or as
a default.

The one deliberate exception: a tab's title uses `TabFont` (Segoe UI at 12 px
by default, Windows Terminal's tab font, so GlitchPipe and a PowerShell window side by
side look alike); any installed family can be chosen, a narrow one fitting
more of a shrinking title. The rest of the pill (badge, close)
stays in the interface font.

### Scale

| Role | Size | Weight | Colour |
|---|---|---|---|
| Window / body / fields / table cells | 13 px | normal | `Fg` |
| Form title, dialog title, brand | 13 px | bold | `Bright` |
| Section heading (`CONNECTION`, `ADD`) | 12 px | normal | `Dim` |
| Tooltip, busy-line title, paste-box title | 12 px | normal | `Fg` / `Dim` |
| Labels, notes, hints, status line, badges, table header, version | 11 px | normal | `Dim`, or the state colour |
| Tab title | 12 px (the tab font) | normal | `Dim` / `Fg` / `Bright` |

There are no 16, 18, 20 or 24 px headings. If something needs emphasis, use
`Bright`, bold or spacing — not scale. Line height is WPF's normal line box at
13 px (about 1.35).

### Case and voice

- **Labels are lowercase:** `host`, `port`, `user`, `if empty`, `method`, `key`,
  `type`, `font`, `size`, `name`, `folder`, `keepalive`, `compression`, `proxy`,
  `jump host`, `ports`, `variables`, `direction`, `passwords`.
- **Actions are Title Case:** `Connect`, `Save`, `Save & Connect`, `Cancel`,
  `Show Advanced`, `Edit forwards…`, `New Session`, `New Folder`, `Import…`,
  `Export…`, `Reconnect`, `Edit Session…`, `Add`, `Done`, `Remove`,
  `Open in browser`, `Save to session`, `Defaults`, `Apply`, `OK`.
- **Section eyebrows are uppercase:** `CONNECTION`, `AUTHENTICATION`,
  `TERMINAL`, `RDP`, `SAVED SESSION`, `NETWORK`, `FORWARDING`, `ENVIRONMENT`,
  `AFTER LOGIN`, `COPY AND PASTE`, `SCROLLBACK`, `BELL`, `LOGS`, `DEFAULTS`,
  `WAKE`, `AGENT FORWARDING`, `CONNECT AT STARTUP`, `EVERYWHERE`,
  `SESSIONS DRAWER`, `FILE TAB`, `FIND BAR`, `PASTE BOX`, `IMPORT`, `EXPORT`, `ADD`.
- **No exclamation marks and no emoji.** Unicode glyphs are controls: `×`
  close, `▾` menu, `+` new tab, `⚡` connect at startup, `⤒` no folder, `↑`/`↓`
  find, `·` separators, `…` for something that opens or truncates.
- **A `·` joins status parts:** `pi · closed`, `connected · BUILD_VM_HOST`.
- **An item that opens something ends in `…`:** `Find…`, `Forwards…`,
  `Import…`, `Export…`, `Edit Session…`, `Edit forwards…`.
- Errors are short sentences: `connection refused by 127.0.0.1:1`. Warnings
  explain the next step; they do not blame the user.
- Empty states are one quiet sentence in `Dim`, not an illustration.

### Text rendering

```xml
FontFamily="{StaticResource Mono}"
FontSize="13"
TextOptions.TextFormattingMode="Display"
UseLayoutRounding="True"
SnapsToDevicePixels="True"
```

`Display` rounds monospace advances to whole pixels, which keeps columns crisp
but makes measured widths slightly wider than the ideal. At 13 px a character
is about 8 px, so widths are written as characters plus padding: the label
column is 144 (16 characters), a number field 72 (5–6), a choice 200, a name
336.

---

## 4. Metrics

### Units

Every number is a device-independent pixel (WPF's DIP, 1/96 inch). The system's
scale factor turns it into device pixels; at 125 % a 40 px header is 50 device
pixels and the 1280 × 840 window 1600 × 1050. Fixed logical sizes are
deliberate: a bigger window shows more rows, not bigger rows. The layout is
relative; the components are not.

### Spacing

Use these values, or sums of them: `2, 3, 4, 6, 8, 10, 12, 14, 16, 18, 24`.

| Situation | Value |
|---|---|
| Window content margin | 2 |
| Header padding | `4, 0, 8, 0` |
| Header brand gaps | 2 (icon to the strip) |
| Between tab pills | 4 |
| Form row | margin `0, 3` (about 27 px high, 6 px between) |
| Checkbox row | `FormCheck` margin `144, 2, 0, 2`, 26 px apart |
| Section heading | 18 above, 8 below (`0, 18, 0, 8`) |
| First heading in the form | 12 above, 8 below |
| Note under a field | 11 px, at the value edge, 2 above / 4 below |
| Hint right of a short field | 8 after the field |
| Dialog content | `16, 12, 16, 16` |
| Dialog caption | 36 |
| Drawer edges | 14 |
| Status line | 20 row, `0, 3, 0, 0` |
| Buttons in a row | 8 apart |

### Window

- Default **1280 × 840**; minimum **900 × 520**.
- Maximized: an 8 px inset around the root.
- The header is a **40 px** row; the caption area is **34 px** (the 6 px
  difference is the window's resize edge).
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
  right margin for the resize grip, inside each
  tab's surface. A shared tab's status adds ` · shared with <first tab's
  title>`; the first tab's adds ` · shared with N more`.

### Radii

| Element | Radius |
|---|---|
| Checkbox well, tab close, folder toggle | 3 |
| Badge, tooltip, drag ghost | 4 |
| Button, input, combo box, tab pill, popup | 5 |
| Card | 6 |

The largest radius in the system is 6. No 12–16 px “friendly” cards.

### Borders and elevation

- Every bordered element: **1 px**. No 2 px borders for emphasis.
- Focus: **1 px `Acc`** on the control's own border; never a glow.
- The busy line: **2 px** `Acc` at the top of the terminal card, swept like a
  Cylon eye: a 160 px glow (a light core fading to nothing on both sides)
  runs from the left edge to the right and back, easing at each end, about
  0.9 s per 600 DIP each way. It runs the whole time the tab connects,
  including while a login question waits for an answer.
- There is no elevation system. A card is a slightly lighter surface with a
  1 px border; a popup is `Panel` with a `BtnLine` border; no shadows.

### The modal dialog

The connection form and Settings share one modal window (`ModalDialog`):

- a **36 px** caption row (`TitleText` in `Bright`, a `×` button);
- content margin `16,12,16,16`;
- width `FormMetrics.Width` = 34 (16 padding and a 1 px border each side) +
  644 (the form grid) + the scroll bar's gutter;
- height as tall as its content, capped at the owner's height − 48, with the
  content's own `MaxHeight` following;
- centred over the main window, no resize, no taskbar entry, the main window
  disabled while it shows.

Import and Export are not dialogs: they are popups over the content area, a
1 px `Line` frame with 16 px padding, that follow the window (7.7, 7.8).

---

## 5. The grid and the width classes

Every form-like surface — the connection form, Settings, the Forwards editor,
Import and Export — uses one grid.

### Columns

| Part | Value |
|---|---|
| Label column | **144** (`LabelColumnWidth`, 16 characters; the longest labels are `scrollback lines` and `proxy password`) |
| Value column | **500** (`FormValueWidth`; the `user` row: a 200 choice, 12, the inline `if empty` label, 8, a 200 choice, with room for a wider font) |
| Form grid | **644** (`FormGridWidth`: 144 + 500) |
| Dialog width | 34 + 644 + the scroll bar's gutter (`FormMetrics.Width`, about 695 at 96 dpi) |

Labels are `Dim`, lowercase, and top-aligned with the first line of their
value. Every value control, checkbox, note, hint, sentence and warning starts
at the **value edge**: the label column's right edge.

### Width classes

| Class | Size | Holds |
|---|---|---|
| number | **72** (`NumberWidth`) | port, font size, keepalive, click drift, scrollback lines, a forward's port |
| choice | **200** (`ChoiceWidth`) | protocol, if empty, method, type, compression, audio, keys, tab title, tab width, a forward's direction, folder, passwords |
| name | **336** (`NameWidth`) | jump host, font, a saved session's name, password, proxy password, key, environment |
| value | **500** (`FormValueWidth`) | a field that fills the value column: host, key path, forwards list, word delimiters, notes |

A field that fills to the value edge uses the value column, not a literal
width. Two fields on one row (host and port, font and size, terminal font and
size, tab font and width) end at the value edge; the second label sits 12 px
after the first field.

The one exception to "everything starts at the value edge" is the inline
`if empty` label and its choice, which follow the user field on its row.

### Row rhythm

- A field row is one control height (about 27 px) with 6 px between rows
  (`FormRow` margin `0,3`).
- A checkbox-only row is the same height, and a group of checkboxes is 26 px
  apart (`FormCheck`), tighter than a field row so the group reads as one.
- A section heading has 18 px above and 8 px below.
- A note under a field is 11 px, starts at the value edge and wraps at the
  value column (`FieldNote` margin `144,2,0,4`, `MaxWidth` 500).
- A hint to the right of a short field is 11 px `Dim`, 8 px after it, worded
  `<unit>, <what empty means>` (`FieldHint`).
- Information is `Dim`; a warning is `Warn` (`FieldWarning`); an error is
  `Bad`. All three sit at the value edge.

### The rule

No view carries a literal width or left margin where a theme class exists.
`git grep -n 'Margin="144' src` finds nothing; widths are
`{StaticResource NumberWidth}`, `ChoiceWidth`, `NameWidth` or
`FormValueWidth`. The geometry tests below are what keeps it true.

---

## 6. Components

Only what this application uses. States are the templates' own.

### Buttons

**Default** (`Button`)

- `BtnBg` fill, 1 px `BtnLine` border, `Bright` text, 13 px, padding `12,5`,
  radius 5, about 27 px high.
- Hover `BtnHover`; pressed `BtnDown`; keyboard focus `Acc` border; disabled
  opacity 0.45 and an arrow cursor.
- Actions are neutral: there is no filled accent button.

**`Button.Small`** — 11 px, padding `8,2`, `MinHeight` 24. Used for
`Edit forwards…`, the drawer's footer, the dialog's `×`, and the question
card's answers.

**`Button.Bar`** — based on `Button.Small`, `MinHeight` 20, padding `8,0`,
11 px. Everything that shares the 20 px status line: `FindPrev`, `FindNext`,
`FindClose`, the save offer's `Save`/`Not now`/`Never`, `StatusReconnect`,
`StatusEditSession`, `Cancel` (the busy line's).

**`BarField`** — the status line's `TextBox`: height 20, font 12, padding
`4,0`, centred.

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

**Header button** (`HeaderButton`), `‹` `›`, `+` and the `▾` tab menu: 32 × 32
(the arrows 24 wide) on the header's bottom edge, a tab's height, so the glyphs
line up with the tab titles and the menu opens below the header. The visible
box is 26 high (inset 3 top and bottom), radius 5, a subtle 1 px `Line` border,
`Dim` 13 px glyph; hover `RowHover` + `Fg`; no focus border;
disabled opacity 0.45. 2 px apart; 4 px after the last tab. The app's icon is
32 high and centred in the header.

A connected SSH tab's 10 px activity mark
sits 4 px from the left edge and 4 px before the title: an `Ok` checkmark while
quiet, an `Acc` exclamation point when the tab is not active and new output
arrived, or a bell in `Acc` in the same slot when it rang. A tab receiving
`Send Input to All Tabs` shows the 10 px `TabInput`
mark (two `Acc` chevrons, 1.5 px round-cap strokes) after it, 4 px before the
title; a tab left out shows neither.

**Tab close** (`TabClose`) — 18 × 18, transparent, `Dim` `×`, margin
`8,0,-6,0`; hover `BtnHover` + `Bright`; pressed `BtnDown`.

**Caption buttons** (`CaptionButton`, `CaptionButtonClose`) — 46 wide × 40
high, transparent, a 10 × 10 glyph with a 1 px stroke in `Dim`; hover `BtnBg` +
`Bright`; pressed `BtnDown`. Close is the one red control: hover
`CloseHover`, pressed `CloseDown`. They are out of the tab order.

### Text inputs

`TextBox` and `PasswordBox`:

- `Input` fill, 1 px `FieldLine` border, radius 5, padding `7,5`, 13 px,
  about 27 px high.
- Text `Fg`; caret `Fg`; selection `Acc` at 0.35 opacity.
- Focus: border `Acc`, no glow, no default focus rectangle.
- Disabled: opacity 0.45.
- The content host is just a `ScrollContentPresenter`: the stock template
  reserves a row for a hidden scroll bar, which made fields taller than combos
  and buttons.

### Checkbox

- 14 × 14 well, radius 3, `Input` fill, 1 px `FieldLine` border.
- Checked: `Acc` fill and border, a white 1.8 px check.
- Label to the right, 8 px gap, `Dim` 13 px; the whole label is the hit area.
- Focus: `Acc` border on the well; disabled: opacity 0.45.
- `FormCheck`: margin `144,2,0,2`, `MinHeight` 22, left-aligned — a checkbox
  row at the value edge.

### Combo box

- Same visual as a text input (`Input`, `FieldLine`, radius 5, padding `7,5`),
  with a 26 px chevron column.
- Chevron: an 8 × 4 stroke in `Dim`, hover `Fg`.
- Popup: `Panel`, 1 px `BtnLine`, radius 5, 3 px padding, 3 px below the field,
  min-width the field, max height 260.
- Items: padding `8,4`, radius 4; highlighted `BtnBg`, selected `RowSel`.
- No native arrow chrome, no white dropdown.

### Cards

`Panel` fill, 1 px `Line` border, radius 6, no shadow. Do not nest cards; use
section headings and dividers inside one. The terminal and RDP surfaces are
cards; the Forwards editor is a card in its live mode and drops its own card
frame when it is the form's editor inside the dialog.

### The modal dialog

One window for the connection form, Settings and About. The connection dialog's
content is the form's `ConnectScreen`; Settings' content is `SettingsPage`; About
is `AboutPage`, 440 wide, with `AppMark` (the glitched prompt), the name, the build and facts about
the exe. Its automation id is the caller's (`ConnectDialog`, `SettingsDialog`,
`AboutDialog`), and so are its title and close ids. Escape, `Cancel` and `×`
close it; the main window takes no input while it shows. Import and Export are
`Overlay` sheets, not dialogs (7.7, 7.8).

### Menus

The tab menu is one `ContextMenu` (`TabMenu`, `x:Shared="False"`) opened by
`▾` and by a pill's right-click or menu key. An SSH tab's items: `Copy`
(`Ctrl+Shift+C`), `Paste` (`Ctrl+Shift+V`), `Select All`, `Find…`
(`Ctrl+Shift+F`), `Forwards…`, `Files (SFTP)`, `Log to File`, a separator,
`Reset Screen and Scrollback`, a separator, `Duplicate Tab` (`Ctrl+Shift+D`),
`Edit Session…`, `Send Input to All Tabs`, `Leave This Tab Out`, `Close Tab`
(`Ctrl+Shift+W`), then a separator, `Settings` and `About` (PLAN.md 7). An SSH tab's menu always lists the same items; one that
can't be used now is shown greyed, and only items that never apply to the
tab's kind are hidden. A checked item shows a 14 px `Acc` checkmark (the
checkbox's glyph) right of its text, 16 px after it; unchecked items reserve no
space. An item that turns something on or off is checkable and keeps its name;
no item changes its name to show its state. About is on `▾` only, not a pill's
menu, and is alone when there is no tab. Escape closes it and returns the
keyboard to the terminal.

The drawer's row menus are the same kind: a session's `Open`, `Open in New
Tab`, `Edit`, `Duplicate`, `Move to` (a submenu of `no folder` and the
folders), `Sort A–Z`, `Sort Z–A`, `Delete`; a folder's `Rename` (`F2`),
`Sort A–Z`, `Sort Z–A`, `Sort Folders A–Z` and `Delete Folder`.

The theme templates every menu (`ContextMenu`, `MenuItem`, `Separator`):

- the menu: `Panel` fill, 1 px `BtnLine` border, radius 5, padding 3, no drop
  shadow, 13 px monospace;
- an item: `Fg` text, padding `10,4`, the shortcut in `Dim` on the right, a
  submenu arrow where it has items, the check 16 px after the text (14 px,
  `Acc`, the checkbox's glyph, collapsed while unchecked); highlighted
  `BtnBg`; disabled opacity 0.5;
- a separator: a 1 px `Line` with 4 px above and below;
- a submenu: the same `Panel`/`BtnLine` box.

### Tooltips

`Panel` fill, 1 px `BtnLine`, radius 4, padding `8,4`, 12 px `Fg`, one or two
lines, no shadow. Every icon-only control has a tooltip and an accessible name.

### Scroll bars

11 px wide, transparent track, no arrows, no page buttons; thumb `Thumb`, 2 px
inset, radius 3, `MinHeight` 56; hover or drag `ThumbHover`. A table that is
designed to fit hides its horizontal bar; the flexible column absorbs the
width.

### Status text, messages and badges

- `Status`: 11 px `Dim`, one line with `…`; the full line is the tooltip and
  the UI Automation `HelpText`.
- `Message`: 13 px, `Dim` by default; an error is `Bad`, a question `Warn`, a
  success `Ok`. One sentence, wrapping; the message line under the form's
  buttons has a minimum height so the layout does not jump.
- `Badge` / `BadgeText`: a 1 px `Line` border, radius 4, padding `6,0,6,1`,
  11 px `Dim`; used for a pill's state word. Hidden badges take no space.
- Every message line is a `Polite` live region: a changed, non-empty message is
  announced once; terminal output never is.

### The session table (Import and Export)

`SessionsList` (a `ListView`) with `SessionsListItem` rows and the quiet
`SessionsGridViewHeader`:

- header: `Panel` fill, `Dim` 11 px text, padding `8,0`, height 26, a 1 px
  `Line` right and bottom border; the column gripper is an 8 px transparent
  `Thumb` straddling the divider, so columns resize and nothing white is
  painted;
- rows: 28 px, transparent, a 1 px `Line` bottom border; hover `RowHover`,
  selected `RowSel`, keyboard focus a 1 px `Acc` border;
- no zebra stripes, no vertical grid lines, no horizontal scroll bar.

### Empty state

One quiet sentence in `Dim` (`no connections`), centred in the content area,
with two neutral buttons under it (`New Connection`, `Saved Sessions`). No
illustration, no call-to-action card.

---

## 7. The screens

Each subsection names the catalogue PNG that shows it. The catalogue is
`TestCategory=Catalogue` (section 10).

### 7.1 The header, the tab strip and the tab menu

Catalogue: `08-tab-menu.png`, `09-pill-menu.png`, `14-ended-tab.png`.

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ [▣] [bmr@nas ×] [pi · closed ×] [new ×] [+][▾]              – □ ×          │
└──────────────────────────────────────────────────────────────────────────────┘
```

- A **40 px** row, `Panel`, no bottom line, padding `4,0,8,0`; the app's icon is
  centred, and the tabs and the buttons are 32 high on its bottom edge.
- Left: the brand button (`AppMark` 24 × 24, no text, 32 high and centred), then
  the tabs right beside it, then, fixed at the strip's right end: `‹` `›` (only
  while the tabs overflow), `+` and the `▾` tab menu. The four never scroll away.
- Pills: a title (at most 120 px, shrinking to 40 with the strip), an optional
  activity mark, a badge and a `×`; active `Bg`/`Bright` (joined to the
  content), others transparent/`Dim`; the pill whose question is on the card
  has a `Warn` border, and a waiting question shows a small `?` in `Warn`
  before the title. The strip scrolls sideways once the titles are at
  40 px: the wheel, `‹` `›` (120 px a press, each dimmed to 0.45 at its end but still enabled, so its clicks never fall through to the header's double-click maximize) and a
  selection.
- A truncated title scrolls on hover: 0.7 s delay, 60 px/s, a 1 s pause at each
  end, stopping when the pointer leaves or the pill is pressed.
- Right: the caption buttons (minimize, maximize, close). Double-clicking the
  header, outside a button, maximizes.
- Questions hang in a card below this row, under the pill they are about; the
  window's hangs at the right, under the caption buttons (7.10).

The `▾` and a pill's right-click open the same tab menu (section 6); `▾` acts
on the active tab, a pill's menu on that pill's tab. A connected SSH tab's menu
adds `Files (SFTP)` after `Forwards…` (7.13), then `Log to File` (ticked while
a log runs).

### 7.1a The full-screen strip

A `Popup` at the monitor's top centre, 520 × 28 DIPs on `Panel` with a 1 px
`Line` border on its left, right and bottom: the tab's title (`Fg`, trimmed)
in the `*` column, its status (`Dim`, at most 220 wide), `pin`/`unpin` as a
`Button.Bar` and `Exit Full Screen` as a `Button.Small`, 8–12 px apart, all
vertically centred. It shows 3 s after entering, after 300 ms on the middle
third of the top edge, and for 1 s after the pointer leaves; pinned it stays;
it hides when the window is not active.

### 7.2 The empty state

Catalogue: `13-empty-state.png`.

With no tabs (and no startup sessions), the window shows the content area's
quiet empty state: `no connections` in `Dim`, centred, with `New Connection`
and `Saved Sessions` under it. It is not a form and not an illustration.

### 7.3 The connection dialog and form

Catalogue: `01-new-form.png`, `02-new-advanced-a/b.png`, `03-ssh-edit-a/b.png`,
`05-rdp-edit-a/b.png`, `12-smallest-window-a/b.png`, `15-form-forwards.png`.

```
┌─ new connection ───────────────────────────────────── × ─┐
│ CONNECTION                                                │
│ protocol    [ ssh ▾ ]                                     │
│ host        [ nas.lan                    ] port [ 22 ]    │
│ user        [ bmr ]  if empty [ Windows user ▾ ]          │
│ AUTHENTICATION                                            │
│ method      [ key ▾ ]                                     │
│ key         [ default ▾ ] [Browse…]                       │
│ TERMINAL                                                  │
│ type        [ xterm-256color ▾ ]                          │
│ font        [ default ▾ ]  size [   ]                     │
│ SAVED SESSION                                             │
│ name        [ nas ]                                       │
│ folder      [ home ▾ ]                                    │
│ [x] connect at startup                                    │
│ [ ] log to file                                           │
│ [Show Advanced]                                           │
│ [ Connect ] [Save] [Save & Connect] [Cancel]              │
│ message line                                              │
└───────────────────────────────────────────────────────────┘
```

- The dialog's caption is the form's title (`new connection`, or the saved
  session's `folder / name`); the form shows no title of its own inside it.
- The form is a **modal dialog** over the main window, 34 + 644 + the scroll
  bar's gutter wide (about 695), centred, as tall as the form up to the
  window's height; the fields scroll inside, and the actions are pinned at the
  bottom above a 1 px `Line`.
- Sections are `SectionHeading` eyebrows: `CONNECTION`, `AUTHENTICATION`,
  `TERMINAL`, `RDP` (rdp only), `SAVED SESSION`, then `Show Advanced` and
  `NETWORK`, `FORWARDING`, `ENVIRONMENT`, `AFTER LOGIN`.
- Every row is a `FormRow`: a `FormLabel` in the 144 column, then its value at
  the value edge in a 72 / 200 / 336 / 500 field. Host + port, font + size and
  the user row's inline `if empty` end at the value edge.
- The password row's state line is a `Status` sentence in a horizontal
  `PasswordStateRow` (margin `144,3,0,0`, below the password row): `saved · leave empty to use it` with
  `Forget saved password`, or `never offered` with `ask again`, both
  `Button.Small`, 8 px apart, inside the value column. Both show
  when a password is saved and its target is also marked never. The row is
  also shown for a key session whose target has a never mark. A small
  button, not a link: the app has no link style.
- `Show Advanced` reveals the network, forwarding, environment and after-login
  sections; the
  button then reads `Hide Advanced`.
- RDP shows the `RDP` section instead of `TERMINAL`: four `FormCheck` boxes 26
  apart, then `audio` and `keys` as choice fields.
- Fields that do not apply are hidden, not disabled (section 1, rule 11).
- The actions: `Connect` (wider, `MinWidth` 96, padding `18,5`), `Save`,
  `Save & Connect`, `Cancel`; then the message line, 13 px, `Bad` for an error
  and `Warn` for a question. `Connect` is always in view at 900 × 520.

### 7.4 The forwards list in the form and the one editor

Catalogue: `15-form-forwards.png`, `16-forwards-editor.png`.

In the form, under `FORWARDING`, the `ports` row lists the saved forwards:

```
│ ports       localhost:4096 here → 127.0.0.1:4096 on BUILD_VM_HOST   │
│             L 4096:127.0.0.1:4096                                  │
│             [Edit forwards…]                                       │
```

The sentence is 13 px `Fg`; the OpenSSH line is 11 px `Dim`, with no state
(the form lists the saved set, not a connection); `Edit forwards…`
is a `Button.Small` at the value edge. With none, the list says `none` in
`FieldNote`. The `exposed beyond this machine: …` warning is `FieldWarning`
under the list.

`Edit forwards…` opens the one editor on the saved list, in the dialog (the
card's frame drops, its title hides, and its value edge is the form's). The
same control is the live tab's Forwards card:

```
┌─ Forwards ───────────────────────────────────────────────────────────┐
│ localhost:4096 here → 127.0.0.1:4096 on BUILD_VM_HOST                  │
│ L 4096:127.0.0.1:4096 · listening          [Open in browser] [Remove]│
│ ─────────────────────────────────────────────────────────────────────│
│ ADD                                                                   │
│ direction  [ local → server ▾ ]                                       │
│ port       [ 4096 ] to [ 127.0.0.1:4096                    ]  [Add]   │
│ or a line  [                                                       ]   │
│            OpenSSH notation: L 8080:host:80 · R 9000:localhost:22 · D 1080 │
│            [preview or error]                                         │
│ [changes are for this tab only] [Save to session]          [Close] [Add] │
└───────────────────────────────────────────────────────────────────────┘
```

- Rows: the sentence in 13 px `Fg`, the OpenSSH line in 11 px `Dim`, then ` · `
  and the state in its colour (`Dim` listening, `Bad` failed, `Warn` a target
  that refused); a 1 px `Line` between rows; `Open in browser` (L forwards
  only) and `Remove` on the right.
- The add grid uses the 144 label column: `direction` (choice), `port` (number)
  `to` the target (fills), `or a line` (fills). The notation note is a
  `FieldNote`; a preview or a refusal is a `FieldNote` in `Dim` or `Bad`.
- The footer, live (the card): `changes are for this tab only` in `Dim` and
  `Save to session` on the left (a tab opened from a saved session, while its
  set differs), then `Close` and `Add` on the right (`Add` is the default).
- The footer, saved (the dialog's page): `Cancel`, `Done` and `Add` on the
  right; no `Save to session` and no unsaved note.
- In the dialog the editor edits a working copy of the form's list: no state,
  no `Open in browser`. `Done` copies it back to the form; `Cancel` and Escape
  go back to the form with the list unchanged (Escape never closes the
  dialog). The keyboard starts on `port` and comes back on `Edit forwards…`.
- In the card it edits the live tab: Escape or a click outside closes the card
  and returns the keyboard to the terminal, and switching tabs closes it.

### 7.5 The Settings dialog

Catalogue: `06-settings-appearance.png`, `06-settings-terminal.png`,
`06-settings-connections.png`, `06-settings-files.png`,
`06-settings-startup.png`.

```
┌─ settings ────────────────────────────────────────────────────────── × ─┐
│ Appearance   │ interface font  [ Cascadia Mono ▾ ]                      │
│ Terminal     │ terminal font   [ Cascadia Mono ▾ ]  size [ 13 ]         │
│ Connections  │ tab title       [ user@host ▾ ]                          │
│ Files        │ colours         [ xterm ▾ ]                              │
│ Startup      │                 ▮▮▮▮▮▮▮▮▮▮▮▮▮▮▮▮                         │
│              │ tab font        [ Segoe UI ▾ ]     width [ normal ▾ ]    │
│              │ cursor          [ block ▾ ]                              │
│              │ blink           [x] blink the cursor                     │
│              │                                                          │
│              │           [Defaults]          [Cancel] [Apply] [OK]      │
└──────────────────────────────────────────────────────────────────────────┘
```

The category list is 152 px wide with a 12 px gap, so the dialog is 164 px
wider than the connection form; the page keeps the form's 144 + 500 grid and
its styles, so its labels and values line up with the form's. Only the chosen
page shows: Appearance (the rows above), Terminal (`COPY AND PASTE`,
`SCROLLBACK`, `BELL`, `LOGS`; `BELL` is `bell`, then `tone` (72 px, `Hz`) with
a `Play` button 8 px after the hint, then `length` (72 px, `ms`); `LOGS` is
the log folder with its note, `timestamp each line`, then `keep logs` (60 px,
`days · 0 keeps them all` 8 px after it)), Connections (`DEFAULTS`, `WAKE`, `AGENT FORWARDING`),
Files (the editor, then the viewer), Startup (`CONNECT AT STARTUP`: the `order` list in the
drawer's row look with Up, Down and Remove under it, then the `add` row, then
`reopen the tabs from last time` as a `FormCheck`) and Keyboard. The
selected item uses the drawer's selected-row look.

The Keyboard page is on the form grid like every page, but as tall as the
tallest other page, so the dialog keeps its size: its list scrolls inside it,
its scroll bar in the dialog's gutter so the boxes end where every page's
values end, with `Put back every key` under the list at the value edge. Its
eyebrows are the places (`EVERYWHERE`, `SESSIONS DRAWER`, `FILE TAB`,
`FIND BAR`, `PASTE BOX`). A row is a form row: the label in the 144 label
column (130 for the text, one line in the interface font, so labels stay
short: `second paste`, `to command line`), the changed row's 6 px round `Acc`
dot 4 px before the value edge, then the key in a read-only box across the
whole value column, the key left in it (`Ctrl+Alt+Shift+Key`; `Alt+1…9` for
go to tab; `none` for a command with no key). Inside the box at its right end:
`press the new key` (11 px, `Dim`) while the box has the keyboard, and `↺`
(`Button.Small`, 20 high) on a changed row; Backspace alone in the box sets
`none` (its tooltip says so). The key is `Fg`, `Dim` for an unchanged `none`,
`Acc` when changed and `Bad` on the row whose key breaks a rule; the reason is
the footer's message line.

```
EVERYWHERE
sessions        [ Shift+Tab                                        ]
close tab     • [ Alt+W                                          ↺ ]
find            [ Ctrl+Shift+F               press the new key     ]
…
                [Put back every key]
```
Notes are `FieldNote`s at the value edge; checkboxes are `FormCheck`s; paired
fields end at the value edge.
`Apply` saves and stays, `OK` saves and closes, `Cancel`/Escape/`×` close
without saving, `Defaults` fills the built-in values without writing them.

### 7.6 The drawer

Catalogue: `07-drawer.png`.

```
┌ saved sessions ────────────┐
│ [ filter               ]   │
│ scratch                    │
│ ▾ home                  2  │
│   nas                   ⚡  │
│   pi                       │
│ ▸ work                  5  │
│ ▾ empty-one             0  │
│                            │
│ message line               │
│ [New Session] [New Folder] │
│ [Import…] [Export…]     ⚙  │
└────────────────────────────┘
```

- A popup **300 px** wide and as tall as the content area, `Panel`, a 1 px
  `Line` on its right edge; it slides in over 150 ms (at once with animations
  off) and puts the keyboard in its filter.
- `saved sessions` is a `SectionHeading` at margin `14,12,14,8`; the filter is a
  full-width text box at `14,0,14,10`; rows are 28 px, a session in a folder
  sitting 16 px further in (26 vs 10); hover `RowHover`, selected `RowSel`; a
  folder header shows a chevron, its name and a count; `⚡` marks a session that
  connects at startup.
- The footer is two rows at the 14 px edges, every button `Button.Small` and
  one height: `New Session` and `New Folder` on the first; `Import…` and
  `Export…` on the second, with `⚙` (Settings) at its right end. The second row
  is 6 px below the first.
- The message line above the footer carries `Undo` and `Use Backup`
  (`Button.Small`, 8 px apart, one at a time, never beside a question), right
  of its text.
- Rename is in place (a field in the row); the row menus are section 6's.
- A dragged row shows a `RowSel` ghost; the drop target is lit `RowSel`. A
  `Between` drop shows a 2 px `Acc` line on the edge it means: 10 px inside
  the row at the left (26 px for a place inside a folder) and 8 px at the
  right; an edge scrolled out of view puts it at the tree's nearest visible
  edge.

### 7.7 Import

Catalogue: `10-import.png`.

```
IMPORT
from      [ ssh config ▾ ]  [Browse…] path
┌ table ────────────────────────────────────────────────────────┐
│ ☐  name    folder  host        port  user  auth  key  notes    │
│ ☑  nas     home    nas.lan     22    bmr   key        …        │
└───────────────────────────────────────────────────────────────┘
notes at the value edge
passwords  [x] import saved passwords  passphrase [••••••••]
folder     [ home ]            message        [Cancel] [Import 3 sessions]
```

- A sheet over the whole content area: `Panel`, a 1 px `Line`, 16 px padding;
  not light-dismissed; it follows the window.
- `from` is a `FormRow`: the 336 name combo, `Browse…` 8 after it (for a file
  source), the path 8 after that.
- The table is section 6's: a 32 px checkbox column, name/folder/host/port/
  user/auth/key and a flexible notes column (`Warn` for what is left behind,
  `Bad` for refusals).
- `ImportGlobalNotes` is a `FieldNote` at the value edge.
- The `passwords` row is a `FormRow` with the `passwords` label, the
  `FormCheck` at the value edge, then the inline `passphrase` label and the
  choice password box. It shows only for an export file that has passwords.
- The footer: the 144 label column, the choice folder field, the message 12
  after it, then `Cancel` and `Import N sessions`.

### 7.8 Export

Catalogue: `11-export.png`.

```
EXPORT
┌ table ────────────────────────────────────────────────────────┐
│ ☑  name    folder  host        port  user  auth  notes         │
│ ☑  nas     home    nas.lan     22    bmr   password  …         │
└───────────────────────────────────────────────────────────────┘
passwords  [ ] include saved passwords
passphrase [••••••••]  again [••••••••]
the file has no passwords: password sessions ask for theirs on the first connect
message                                  [Cancel] [Export 2 sessions…]
```

- The same sheet frame and table.
- The `passwords` row is a `FormRow`: the `passwords` label, the `FormCheck`
  `include saved passwords` at the value edge. Ticking it reveals the
  `passphrase` row (two choice password boxes, the inline `again` 12 after).
- `ExportNote` is a `FieldNote` at the value edge; the message and the two
  buttons close the sheet.

### 7.9 The status line

Catalogue: `14-ended-tab.png`, `12-smallest-window-a/b.png`.

```
connected · BUILD_VM_HOST · 12 ms
```

The visible line leads with the host (and a non-default port): `connected ·
BUILD_VM_HOST`, then warnings and details; a running log adds ` · logging`, a
tab receiving `Send Input to All Tabs` adds ` · input to N tabs` in `Warn`, and
a forwarded agent the server has used adds ` · agent used N×` once N is above
zero.
The tooltip and the UI Automation `HelpText` carry the algorithms, the full
fingerprint, the terminal type, the grid and ` · logging to <path>`:
`connected · BUILD_VM_HOST · mlkem768x25519-sha256 · … · ssh-ed25519
SHA256:… · xterm-256color · 120×40`.

A **20 px** row with a 3 px top margin and a 14 px right margin (the resize
grip's corner) at the bottom of every tab, 11 px `Dim`.
A normal close is `Dim`; a failure is `Bad`; a warning is `Warn`. The line
stays one row with `…` on screen; its full text is the tooltip and the UI
Automation `HelpText`.

Its other states share the row:

- **Ended:** `connection refused by …` (or the reason) with `Reconnect` and
  `Edit Session…` on the right, both `Button.Bar`.
- **Busy:** `connecting to …` with `Cancel` on the right, `Button.Bar`.
- **Find bar:** a 220 px `BarField`, `↑`/`↓`, a `Dim` count (`1 of 3`) or `Bad`
  `no match`, and `×`; the status text is hidden while it is open.
- **RDP login dialog:** the connection dialog's frame, title `rdp login`, with
  the target in `Dim` 12 px, `user` and `password` rows, `save password` in the
  value column when the session can keep one, and `Connect`/`Cancel` at the
  bottom right. It centres over the window; Cancel, Escape and × all end
  the tab the same way. Catalogue: `18-rdp-login.png`.
- **RDP host-key page:** the same frame, title `rdp host key`, for a jump host
  whose key is unknown: the SSH terminal's own words in `Fg` 12 px, wrapping
  at the form width (`The authenticity of host '[host]:port' can't be
  established.` and `ED25519 key fingerprint is SHA256:…`, or the
  `known_hosts` sentence and `This is expected only if the server's keys were
  changed on purpose.`), then `Accept and save` and `Cancel` at the bottom
  right, 8 px apart. **Cancel is the default** and has the keyboard; Accept,
  Cancel, Escape and × close the page, and only Accept trusts the key.
- **Save offer:** after an SSH login with a password typed in the terminal,
  `save the password for user@host?` in `Warn` 12 px, `CharacterEllipsis`, at
  most 320 px, then `Save`, `Not now` and `Never` (`Button.Bar`, 8 px before
  Save and 6 px between). The offer sits right of the status text, inside the
  bar; it never takes the keyboard and the terminal keeps it. It stays until
  Save, Not now, Never, the tab ending or reconnecting.

### 7.10 The question card

Catalogue: the header shots (`08-tab-menu.png`, `14-ended-tab.png`); the
login question in a tab's terminal is `17-terminal-question.png`; the
question state itself is not in the catalogue (it needs a connected tab).

A question hangs in a card, its own `Popup` window 4 px below the header: the
question in `Warn`, the action (`Close`, `Close All`, `Paste`, `OK`) and
`Cancel` (the default; Escape too), all `Button.Small`, 8 px apart. With extra
choices (`Question.More`) the action, the extra buttons and `Cancel` share one
row 8 px under the text, left-aligned and 8 px apart, in that order
(`ConfirmMore1`…`ConfirmMore3`); without them the action and `Cancel` stand
beside the text as before. The card
is the `Card` border (padded 10 px), its text wrapping at 560 px. A tab's
question hangs under that tab's pill, its left edge at the pill's left edge
(clamped inside the window), and names the tab: `close db-2?`, `paste 1.2 MiB
(34,000 lines) into db-2?`, `db-2: the key is on a network share (…) · open
it?`. No app question has an answer field; a login prompt is asked in its
tab's terminal. The window's own question (`2 sessions open ·
close all?`) and questions with no tab hang at the right, 10 px inside the
window's right edge, under the caption buttons. The card follows the window
when it moves or resizes and hides while the window is minimized. It stays
until answered: a click elsewhere does not cancel it, and only one question is
on screen, the next waiting its turn. Behind a modal dialog (the connection
form, Settings, an RDP tab's login or host-key page) the card hides and questions wait
until it closes; an app's question waits while an overlay is being typed in,
and the card sits above the overlays, but never above another app in front of
GlitchPipe. For the system double-click time after
the card appears it ignores mouse presses (its buttons see nothing; the
keyboard is never blocked). Never over the terminal: WPF cannot draw on the
native window, but the card is a `Popup`; the terminal never resizes for a
question.

### 7.11 The paste box

Catalogue: not in it (it needs a connected tab); the paste box is
its own popup over the terminal.

A paste with a line break opens a 560 px card at the pointer (top left for a
keyboard paste): `paste 3 lines · Enter pastes · click the text to edit` in
12 px `Dim`, the text in a multi-line field (3 to about 12 lines), then `Paste`
(pre-selected) and `Cancel`. Enter pastes and Escape cancels; in the text Enter
adds a line and `Ctrl+Enter` pastes. It is its own window, so it can sit over
the native terminal; Escape, a click in the terminal, another tab or the window
losing focus cancel it.

### 7.12 The link tip

An OSC 8 link's text may not say where it goes, so after half a second under
the pointer it shows `<address> · Ctrl+click to open` in a card like the paste
box's (`Panel` fill, `Line` edge, the same corner radius): 12 px `Fg`, its
text at most 560 wide, 20 px below the pointer, or 8 px above it when the
bottom edge would be crossed. A detected plain URL gets no tip: its text is
its address. A link that cannot open (`file:`, `mailto:`) is underlined but
gets neither the hand nor the tip, which would promise an open.

---

### 7.13 The file tab

Two `Card`s side by side (`Margin="6,4,6,0"`), 8 apart and equally wide, `3*` of
the height (at least 150), above a 40 px key row, then the command line, `1*`
(at least 108): black, 6 px wider than the panes on each side, a 1 px `Line`
border on top and 12/8 px inside, the terminal control filling it. Its prompt is
`<host>:<folder>>` in `Acc`, the line in the default foreground; the line stays
on one row and scrolls sideways. The 24 px status is below, `Margin="12,0"`. Each pane: a 31 px row with `this PC` or the server's host in `Dim`
(at most 160) and a `FilePath` path filling the rest — text on the card's top
line, a `Line` border on hover, `Input` behind it while it has the keyboard —
above a 1 px `Line`; then a `ListView` on the `FileRow` style (24 high, no
`SessionsListItem`, the selected row in `RowSel` and its name in `Bright`, a
folder or `..` in `Acc`, a hidden name in `Dim`, the keyboard's 1 px `Acc`
frame laid over the row so it moves nothing) with `FileHeading`s (24 high, on
the card's colour, with a gripper). Columns, in this order: `name` the rest less
the scroll bar, `size` 68 right-aligned in `Dim`, `permissions` 92, `owner` 76,
`group` 76 (the last three on the server's side only; the name keeps at least
180 px: as the window narrows, `owner` and `group` go first, then
`permissions`), `changed` 68 right-aligned in `Dim` (its tooltip is the whole
time); nothing scrolls
sideways. A folder ends with `\` here and `/` on the server, a link with ` →`;
the first row is `..` except at the top. The pane in use has its card's border
in `Acc`. The key row holds `Button.FileKey`s (`F2 Rename`, `F4 Edit`, `F5 Copy`, `F6 Move`, `F7 New Folder`, `F8 Delete`, 8 px apart); F2/F7 replace it with the
24 px name row: a `Status` label (`rename <name> to`, at most 300 with an
ellipsis, or `new folder in
<folder>`) and a `BarField` at most 400 (`FilesName`). A right press (or the
menu key) opens `Edit`, `Copy`, `Move`, `Rename`, `Delete`, a separator and
`New Folder`. The progress row shares the key row's first 40 px, right-aligned,
collapsed until a copy, then `<name> →
<folder> · 61 % · 11 MB/s · 4 s left` with a `×` 8 px after it; a batch with a
folder says `<name> → <folder> · file 12 · 1.2 GB so far · 11 MB/s` until its
tree is listed, then the batch form
`<name> → <folder> · file 37 of 412 · 1.2 GB of 3.4 GB · 2 min left`.
`FilesProgress` carries the summary and its tooltip. The tab's pill is
`files · <title>`; its badge says `copying`, `moving` or `deleting` (and
`asks` while a question waits for the tab).

---

## 8. Interaction, motion and accessibility

| Interaction | Behaviour |
|---|---|
| Hover | an instant colour change; no transition in WPF |
| Press | the darker fill (`BtnDown`); no scale or bounce |
| Focus | a 1 px `Acc` border; never removed without a replacement |
| Selection | `RowSel`; no animation |
| Ctrl+click a link | opens it in the default browser, even in a program tracking the mouse; a Ctrl+click anywhere else goes to the program |
| Hover a link | the link is underlined and the pointer is a hand; an OSC 8 link also shows its address tip after 0.5 s |
| Busy | a 2 px `Acc` line: a 160 px glow sweeping the terminal card's top back and forth, about 0.9 s per 600 DIP each way; no spinner |
| Hover delay for a truncated tab title | 0.7 s before it scrolls |
| Title scroll | 60 px/s; a 1 s pause at each end; reverse; stop when the pointer leaves or the pill is pressed |
| Drawer and pill reorder | 150 ms; none with reduced motion |
| Page transition | none; content swaps instantly |
| Toast | none; messages are inline where the action is |
| Reduced motion | stop the busy animation, the drawer slide and the reorder when `SystemParameters.ClientAreaAnimation` is false; the title scroll stays, because the user starts it and stops it |

Keyboard is first-class, and inside the terminal every key belongs to the
remote (including `Esc`, `Ctrl+C`, `/`, `F5` and `Alt+…`). The app's own keys:

These are the defaults; the Settings → Keyboard page changes any command's
key (PLAN.md 5), and every place that names a key names the current one.

- `Ctrl+Shift+T` new tab (or the dialog); `Ctrl+Shift+W` close tab;
  `Ctrl+Shift+D` duplicate tab; `Ctrl+Tab` / `Ctrl+Shift+Tab` next/previous tab;
  `Alt+1…9` pick that tab;
  `Ctrl+Shift+PageUp/PageDown` move the tab.
- `Shift+Tab` the drawer (in a sheet, card or the question card Shift+Tab
  moves back a field instead);
  `Ctrl+Shift+F` find; `Ctrl+Shift+C` copy;
  `Ctrl+Shift+V` paste.
- `F2` rename a drawer row; `Delete` delete it; `Shift+F10` or the menu key
  opens its menu (fixed, WPF's own).
- `Esc` closes the question card, the dialog, a card, or the find bar,
  in that order of what is open.
- Copy is at once, as SecureCRT: a double-click or `Shift`+click copies a word,
  a drag what it selected, `Ctrl+Shift+C` the selection; a right press with the
  marked text still on screen copies it and clears the marker, and the next
  press pastes. Paste is a plain right-click (by default), `Shift`+right-click,
  `Ctrl+Shift+V` or `Shift+Insert`, bracketed when the remote asked for it, and
  a multi-line paste opens the paste box (7.11).
- Questions are asked in the app, never in a system dialog: the question card
  (7.10, Cancel the default), a login question in its tab's
  terminal, an RDP tab's questions in its own dialog, and the drawer's own
  questions in its message line. An unknown jump-host key is asked in the RDP
  tab's dialog with Cancel as the default, as a security decision.

### 7.15 Saved commands and colours

The five colour names are `red`, `amber`, `green`, `blue`, `violet`
(`Violet #B58CFF`); a saved session's colour is a 2 × 14 vertical mark, 6 px before
everything else in its tab pill and 6 px after the name in its drawer row,
and a folder's colour is the same mark on its row. Settings → **Commands** (the seventh page) holds
the app's `commands` box; the form's Advanced area has the session's own
`SAVED COMMANDS` box. The import notice reads `<N> sessions found in
<source> · import them?` with one `Import…` action.

### 7.14 The viewer

`F3 View` (or `View` in a row menu) covers grid rows 0–2 in a `Popup` the
tab's width less 12 px: a `Grid` on `Bg`, a `*` row for the `FileViewer` and a
24 px row of `Button.FileKey`s (`Esc Close`, `W Wrap`, `E Encoding`, 8 px
apart, at the tab's left). A `Popup` and not a grid child because the command
line's terminal is a native window WPF cannot draw over. It follows the
window as it moves or resizes and stays just above it in the z-order (owned
by it, not topmost), so another app in front covers both; a 11 px
`ScrollBar` lies over its right edge, with 12 px of the text area kept free
for it; `Esc`, `q` or F3 closes it and the panes come back as they were,
with the selection and the pane's keyboard. The text is the terminal's font
and size on whole device-pixel cells (the advance of `0` rounded up, the line
height rounded up); the forty box characters and the blocks are drawn by the
app as `BlockGlyphs` rectangles in the text colour, everything else as
glyphs; the status line reads `<name> · <size> · 37 % · cp437 · wrap off`.

### Accessibility

- **Contrast:** every body pair on `Bg` and `Panel` passes AA (section 2); the
  one below is `Dim` on `RowSel` at 4.28:1, a selected row's labels only.
  Re-check a new pair before shipping.
- **Focus:** every keyboard-focusable control has a visible 1 px `Acc` focus
  border. Do not remove it; do not rely on hover alone. The terminal itself is
  the focus target when a tab is active.
- **Keyboard:** the primary workflow works without a mouse: open the drawer,
  filter, select, open, connect; the app keys above; every question has Cancel
  and Escape.
- **Names:** icon-only controls have a tooltip and an accessible name. A pill's
  accessible name is its title plus `tab`; its `ItemStatus` is the state word.
- **Status:** every colour-coded state also has text (`failed`, `closed`,
  `asks`, `retrying`). Do not rely on hue alone.
- **Live regions:** every message line is `Polite` — the connection line, the
  drawer, Settings, both sheets, the status line and the form's message. A
  changed, non-empty message is announced once; terminal output is never
  announced.
- **Targets:** buttons at least 20 px high on the status line and 24 px
  elsewhere (`Button.Small`), caption buttons 46 × 40, table rows 28 px,
  checkbox 14 px plus its full text label as the hit area.
- **Type:** 13 px is the minimum for body text; 11 px is for labels, notes,
  badges and metadata, never a paragraph.
- **Screen readers:** keep the session table's header and row roles, give
  every input an accessible name, and use real WPF controls (a `Button`, a
  `CheckBox`), never a styled panel that only looks like one.
- **Automation ids:** every control a test reads has an `AutomationId`, and an
  id stays unless its test is rewritten with it in the same change.

---

## 9. Do and don't

### Do

- Use `Bg` for the window and `Panel` for the header, cards and popups.
- Use 1 px `Line` borders to define structure.
- Use one accent, and only for focus, active, running, new, selected or
  progress.
- Use monospace throughout: 13 px body, 11/12 px labels, notes and status.
- Put every form value at the 144 + 500 grid's value edge, and size fields by
  the 72 / 200 / 336 / 500 classes.
- Keep rows compact: 27 px field rows 6 apart, 26 px checkbox rows, 28 px table
  rows, 26 px table headers.
- Use text + colour for every state.
- Keep buttons neutral; make the action obvious by position and label.
- Hide what never applies; grey a menu item that can't act now (rule 11).
- Ask questions in the question card, the RDP dialog (login and host key), or the
  drawer's message line, with Cancel the default.
- Test at 900 × 520 and at 100/125/150 % DPI.

### Don't

- Don't fill buttons with accent blue, or use a second accent.
- Don't use gradients, glass, blur, glows or drop shadows.
- Don't use 12–16 px card radii.
- Don't use 18–32 px headings.
- Don't use a second font family (the tab title's tab font is the one
  exception).
- Don't use zebra stripes or vertical grid lines.
- Don't use colour alone to distinguish a state.
- Don't put a literal width or `Margin="144` in a view; use the class.
- Don't draw over the native terminal window; a card is its own popup.
- Don't open a system dialog at all: every question is in the app.
- Don't show a password or passphrase in a list, a table or a message, and
  don't offer to store a passphrase.
- Don't use terminal black, ANSI colours or a second accent outside the
  terminal surface.

---

## 10. Keeping it fixed

### The screen catalogue

`Catalogue` (`TestCategory=Catalogue`) renders every screen and state of the
published exe to PNGs, each window captured by its handle so popups are in the
picture. It runs only with `SSH_ACCEPTANCE=1` and `SSH_CATALOGUE_OUT` set:

```powershell
$env:SSH_CATALOGUE_OUT = 'C:\path\to\shots'
.\build.ps1 -Acceptance -Only "TestCategory=Catalogue"
```

The PNGs are scratch: keep them out of git. On the build VM, run the `focus`
workflow with `catalogue` ticked.

Every UI change in a future round ships its catalogue, and the vet looks at it.
The current set: `01-new-form`, `02-new-advanced-a/b`, `03-ssh-edit-a/b`,
`05-rdp-edit-a/b`, `06-settings-appearance`, `06-settings-terminal`,
`06-settings-connections`, `06-settings-files`, `06-settings-startup`,
`07-drawer`, `08-tab-menu`,
`09-pill-menu`,
`10-import`, `11-export`, `12-smallest-window-a/b`, `13-empty-state`,
`14-ended-tab`, `15-form-forwards`, `16-forwards-editor`,
`17-terminal-question`, `18-rdp-login`.

### The geometry tests

`tests/Ssh.Tests/LayoutTests.cs` checks the grid through UI Automation
bounding rectangles (they need the published exe, not the fixture):

- **`The_ssh_form_lines_up`** — every value starts at the dialog's value edge;
  the choice, name and number classes have one width; host + port, font + size
  and the forwards list end at the value column; the user field, the inline
  `if empty` label and its choice share one row; no label is clipped.
- **`The_rdp_form_lines_up`** — the four RDP boxes start at the value edge and
  are 26 px apart; audio and keys are choice fields.
- **`Protocol_switch_keeps_the_grid`** — switching ssh → rdp → ssh keeps every
  row at the edge and no row closer than a checkbox row.
- **`The_settings_form_lines_up`** — Settings uses the same value edge and the
  same classes on every page; its two copy checkboxes are a checkbox row
  apart; the bell's Play sits beside its field; its labels fit.
- **`Labels_fit_with_a_wider_interface_font`** — the labels still fit with
  Courier New.
- **`A_long_jump_host_keeps_its_width`** — a 60-character jump host keeps the
  336 name width.
- **`The_form_fits_the_smallest_window`** — at 900 × 520 the form does not
  scroll sideways, `Connect` is in the dialog, the widest field ends inside
  the form, and no field runs under the scroll bar.
- **`The_form_is_a_dialog_over_the_window`**, **`A_new_tab_opens_the_drawer_as_a_launcher`**,
  **`The_form_lists_its_forwards`** — the dialog is the form's only home and behaves as one.
- **`Agent_options_are_hidden_not_disabled`** — the agent boxes appear only when
  they apply, and one box in under `forward agent`.
- **`The_form_lists_its_forwards`**, **`Edit_forwards_opens_the_editor_in_the_dialog`**,
  **`The_forwards_editor_lines_up`**,
  **`The_forwards_editor_keeps_its_buttons_at_the_smallest_window`** — the list,
  the one editor and its edge at both sizes.
- **`Settings_is_a_dialog_over_the_window`** — Settings is the same modal
  dialog, its own id, centred, with the main window disabled.
- **`The_drawer_lines_up`** — the filter is a form field's height, the footer's
  buttons share a height and two rows 6 px apart, and the 14 px edges hold.
- **`Import_and_export_line_up`** — both sheets start at the value edge, the
  source and folder are the right classes, the export note and passphrase do
  too, the table headers have no bright pixel (no white resize handle), and the
  `passwords` label sits in the label column, centred on its checkbox.
- **`The_bars_are_slim`** — the header is 40; the app's icon is 32 high and
  centred, `+`, `▾` and a tab are 32 high on its bottom edge; the first tab is at
  most 14 from the icon and at most 46 from the window's left edge, `+` at most 8
  after the last tab, then `▾`; one tab shows no arrows; the tab menu opens below
  the header;
- **`Many_tabs_scroll_with_fixed_arrows`** — 16 tabs: `‹ › + ▾` in that order
  left of the caption buttons, the arrows walk to either end (dimmed there, still enabled)
  and none of the four moves; the
  status line's `Reconnect` fits 20 and sits at the window's bottom.

When a change moves a number, update the test with it in the same change; never
widen a tolerance to make a failure pass, and never skip or mark a test
inconclusive. A check that no machine can drive (posted input never reaches the
Import sheet's popup, so a column drag) is not kept as a test: it is removed by
a ruling recorded in that round's report, and the user checks it by hand at the
next look.

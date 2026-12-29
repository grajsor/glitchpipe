# DESIGNGUIDE.md

A reusable design system for a dense desktop tool: the rules, the colour
tokens, the type, the metrics, the grid and the components any screen is built
from, and how they are kept. It names no screen of any one app. This app's own
screens, chrome, words and the files its numbers come from are in
[SCREENS.md](SCREENS.md); what the app does is [PLAN.md](PLAN.md).

The implementation notes are for a WPF app (a `Theme.xaml` resource
dictionary, styles and templates); the rules and numbers hold for any
toolkit.

---

## 1. The look

**A dense, monospaced tool, dark by default: near-black blue-grey surfaces (or
their light counterparts), thin 1 px lines, compact rows, one blue accent, and
colour used only to say what state something is in.**

It should feel quiet, fast and precise: a tool kept open all day, not a
marketing page. No gradients (a busy line's sweep and the app's own mark
aside), shadows, glass panels, oversized headings or decorative illustrations.
The content is the product; everything else is a thin frame around it.

### The rules

1. **The content first.** Chrome (a header, a status line, a side panel)
   never takes space from the main content. Nothing is drawn over a native
   child window (WPF cannot, so anything over it is a popup of its own).
2. **One accent.** Blue (`Acc`, `#6EA8FE` dark, `#0A58CA` light) means focus,
   active, running, new,
   selected or progress; as text it also marks an entry that opens or adds
   something in a list (a folder, `New…`). It is not the default button colour
   and never a fill for a whole surface, except a drop highlight's 20 %
   (section 6, Drop marks).
3. **Colour is semantic.** Green means success/positive, amber means
   warning/watch or a question, red means failure/negative. Nothing is coloured
   “for variety”.
4. **Structure is a 1 px line.** Cards, rows, inputs and headers are defined by
   borders, not shadows; the active tab by taking the content's fill (in high
   contrast, a 1 px `Acc` outline: section 2).
5. **Small type.** 11, 12 and 13 px only. Hierarchy comes from contrast,
   spacing and case — not from 24 px headings. An app names its few
   exceptions in its screens file.
6. **Monospace everywhere.** `Cascadia Mono` first, then `Consolas`, then
   `Courier New`. It is what makes columns, ports, versions and messages line
   up. An app may make one deliberate exception, named with its reason in its
   screens file.
7. **Compact but not cramped.** A header is a 40 px row, a status line 20, a
   table row 28, a form row about 27 px with 6 px between rows, a checkbox row
   26 px apart; the content area's margin is `2` (6 px of it is the window's
   resize edge).
8. **Quiet motion.** Almost none: a thin busy line, a short slide or reorder
   (150 ms), a hover delay before truncated text moves. No fades, bounces or
   page transitions.
9. **Every state has text.** A state is a word (`connecting`, `closed`,
   `failed`), and a status line says the reason. Colour reinforces the word,
   never replaces it.
10. **Custom skin, native behaviour.** The title bar is drawn by the app, but
    resizing, snapping, the system menu, keyboard navigation and native dialogs
    remain the platform's.
11. **Hidden when it never applies, greyed when it can't act now.** A form row
    that cannot apply to what is being edited is hidden; when it is hidden
    because of a choice made elsewhere, one `Dim` note says why. A toggle that
    depends on another toggle on the same page sits one box in (20 px) under it
    and is greyed while that one is off, keeping its value. A menu keeps its
    items in place: one that applies but can't be used right now is shown
    greyed, so the menu never changes shape (section 6, Menus).

### Implementation discipline

Keep every brush, font, radius and control template in `Theme.xaml`. Views
carry layout and semantic resource keys only — no hex literals, no per-screen
fonts, no one-off button styles, and no literal width or left margin where a
theme class exists. The colours' values live in `Palette.cs`, one table per
theme, and `Theme.xaml`'s brushes and gradient stops bind to it; views use the
keys. The busy line's sweep is `Theme.xaml`'s `BusySweep`, its stops bound to
`AccFade`, `AccHalf`, `Acc` and `AccCore`. If a screen needs a new colour, add a
named token, document it here, and use it everywhere. That is what keeps the
screens looking like one application instead of many.

---

## 2. Colour

Every brush an app paints, its value, and its role. All of them are
`Theme.xaml` resources; no view carries a hex of its own. (A native content
surface with its own palette, such as a terminal, is the exception; its
colours never leave that surface.)

### Core

| Token | Dark | Light | Role |
|---|---|---|---|
| `Bg` | `#0F131A` | `#F7F8FA` | the window behind everything, a modal dialog's background, the active tab's fill, a section card |
| `Panel` | `#141922` | `#ECEFF3` | raised surfaces: headers, cards, side panels, sheets, menus, popups, tooltips, a dialog's frame |
| `Line` | `#262D3A` | `#C9D1DC` | every 1 px border and divider: a header's edge, cards, rows, a panel's edge, a table header |
| `Fg` | `#D7DBE3` | `#1F2430` | body text, field text, sentences, table rows |
| `Dim` | `#8A93A3` | `#525B6A` | labels, notes, hints, status text, table headers, inactive tabs, metadata |
| `Bright` | `#FFFFFF` | `#0B0E14` | form and dialog titles, a brand, an active tab's text, button text |
| `Acc` | `#6EA8FE` | `#0A58CA` | focus borders, the border of the pane in use, a checked checkbox, the selection brush, a busy line, an activity mark, the drop marks, a folder's name in a file list, a list's `New…` entry |
| `AccCore` | `#CFE2FF` | `#0A58CA` | the busy line's bright middle |
| `OnFill` | `#FFFFFF` | `#FFFFFF` | a glyph on a strong fill: the checkbox's check, the close caption's × under the pointer |
| `Input` | `#0F1115` | `#FFFFFF` | text, password and combo fields; the checkbox well; a drop bar |
| `BtnBg` | `#2A3140` | `#E1E6ED` | a button's fill, a hovered caption button, a brand button while its panel is open |
| `BtnHover` | `#323A4C` | `#D5DCE5` | a hovered button or tab close, a tree toggle under the pointer |
| `BtnDown` | `#242A37` | `#C8D0DB` | a pressed button or tab close |
| `BtnLine` | `#3B4457` | `#A7B1BF` | button borders, popup and tooltip borders, a drag ghost, a drop bar |
| `FieldLine` | `#626B7D` | `#7A8494` | an unfocused input, combo or checkbox border |
| `RowHover` | `#1E2229` | `#E5E9EF` | a hovered table, list or tree row, a hovered tab, a brand under the pointer |
| `RowSel` | `#263043` | `#D3E2F7` | a selected row or combo item, a drag ghost, a drop target |
| `HotBg` | `#2A3140` | `#B4B8BE` | a highlighted menu, combo or key-list item |
| `HotAcc` | `#6EA8FE` | `#1F2430` | accent text on a `HotBg` fill, where light's `Acc` would be too weak |
| `SelFg` | `#D7DBE3` | `#1F2430` | text on a `RowSel` or `HotBg` fill |
| `TextSel` | `#264F78` | `#B9D3F5` | the file viewer's selection |
| `Bar` | `#202836` | `#E1E6ED` | a group header's fill in a list or tree, a section card's head |
| `Thumb` | `#3A414E` | `#7F8796` | a scrollbar thumb |
| `ThumbHover` | `#4D5667` | `#626B7A` | a hovered or dragged scrollbar thumb |

`Bg`, `Panel`, `Line` and `Bar` come in three dark shades the user picks; light
has one. Every other token is the same in all three dark shades.

### Semantic

| Token | Dark | Light | Role |
|---|---|---|---|
| `Ok` | `#4CC38A` | `#16733A` | success text, a quiet-state mark |
| `Warn` | `#E3B341` | `#8A5D00` | warnings, questions, the border of the tab a question is about, a target that refused |
| `Bad` | `#EF6B73` | `#C9252D` | errors, a failed state, a refused value |
| `Violet` | `#B58CFF` | `#7C4DD6` | a colour the user picks to mark an item, beside `Bad`, `Warn`, `Ok` and `Acc`; never a state |
| `CloseHover` | `#C42B1C` | `#C42B1C` | the close caption button under the pointer |
| `CloseDown` | `#9F2318` | `#9F2318` | the close caption button pressed |

A token the theme defines but no screen paints is not part of this guide: a
token enters it when a screen uses it. Where each token is painted in this app
is SCREENS.md 2.

### The semantic rules

- **Accent is not decoration.** It marks focus, the pane in use, the checked
  state, a selection, a running task, new activity and where a drag lands. If two things on a
  screen are blue, one of them is probably wrong.
- **Green, amber and red are state words first.** `Ok` for a saved value or a
  quiet state; `Warn` for a question or something the user should know;
  `Bad` for a failure. Never use them to make a button stand out.
- **Neutral for actions.** Buttons are `BtnBg`/`BtnLine`/`Bright`; the close
  caption is the one control that turns red, under the pointer, following the
  platform's close-button convention.
- **No fills for messages.** An error or warning is coloured text on the normal
  surface, not a red or amber block.
- **Three themes.** Dark is the default (three shades the user picks), light
  its counterpart, and Windows' high contrast wins while it is on.

### Contrast

WCAG ratios, computed from the palette (not estimated), for the default dark
shade and for light:

| Pair | Dark | Light |
|---|---|---|
| `Fg` on `Bg` | 13.41:1 | 14.60:1 |
| `Fg` on `Panel` | 12.70:1 | 13.45:1 |
| `Fg` on `Input` | 13.62:1 | 15.52:1 |
| `Dim` on `Bg` | 6.01:1 | 6.45:1 |
| `Dim` on `Panel` | 5.69:1 | 5.94:1 |
| `Acc` on `Bg` | 7.71:1 | 6.06:1 |
| `Ok` on `Bg` | 8.40:1 | 5.57:1 |
| `Warn` on `Bg` | 9.56:1 | 5.42:1 |
| `Bad` on `Bg` | 6.22:1 | 5.22:1 |
| `Bright` on `BtnBg` | 13.03:1 | 15.40:1 |
| `Fg` on `RowSel` | 9.54:1 | 11.82:1 |
| `Acc` on `RowSel` | 5.48:1 | 4.90:1 |
| `Acc` on `HotBg` (the check) | 5.39:1 | 3.23:1 |
| `Fg` on `TextSel` | 6.12:1 | 10.12:1 |
| `OnFill` on `Acc` (the check) | 2.42:1 | 6.44:1 |
| `OnFill` on `CloseHover` | 5.66:1 | 5.66:1 |
| `FieldLine` on `Input` | 3.53:1 | 3.78:1 |
| `FieldLine` on `Panel` | 3.29:1 | 3.28:1 |
| `Thumb` on `Bg` | 1.81:1 | 3.40:1 |

Light also: `Ok` 5.13, `Warn` 4.99, `Bad` 4.81, `Violet` 4.68 on `Panel`;
`Violet` 5.08 on `Bg`; `Thumb` 3.13 on `Panel`. Below AA in light: `Warn`,
`Bad`, `Violet` on `RowSel` (4.39, 4.22, 4.11), and `Bad` in dark
(4.43): on a selected row only short marks and a rename's reason are drawn in
them, and a colour mark's stripe is non-text (3:1 needed).
Non-text below 3:1 in both themes: `Line` and `BtnLine` (structure lines, quiet
by design: light 1.45 and 1.88, dark 1.35 and 1.80), dark's `Thumb` (1.81) and
dark's check (2.42); light's `Thumb` meets 3:1.

Every body pair passes AA in all three shades; the lowest on `Bg` or `Panel` is
`Dim` on the lightest shade's `Panel`, 5.39:1. **`Dim` is never drawn on `RowSel`
or `HotBg`** (4.28:1 and 4.21:1 in dark): on a selected row, a drop target or a
highlighted menu item, `Dim` text takes `SelFg` in every theme. `Acc` text on `HotBg` takes `HotAcc`. Re-check any new
pair before shipping.

### High contrast

While Windows' high contrast is on, it wins over `theme`: every token takes one
of Windows' five system colours (`GetSysColor`):

| Token | System colour |
|---|---|
| `Bg`, `Panel`, `Bar`, `Input`, `BtnBg`, `BtnHover`, `BtnDown`, `RowHover`, `OnFill` | Window |
| `Line`, `Fg`, `Dim`, `Bright`, `BtnLine`, `FieldLine`, `Thumb`, `Ok`, `Warn`, `Bad`, `Violet` | WindowText |
| `Acc`, `AccCore`, `ThumbHover`, `CloseHover`, `CloseDown` | HotTrack |
| `RowSel`, `HotBg`, `TextSel` | Highlight |
| `SelFg`, `HotAcc` | HighlightText |

`AccFade` and `AccHalf` are derived from `Acc`, so they are HotTrack as well.

**What is off:** the `windowColours` shades (high contrast ignores them), every
hover fill (`BtnHover` and `RowHover` are Window, so nothing changes under the
pointer; keyboard focus (`Acc`, on a selected row `SelFg`) and selection (Highlight) still show), the
colour marks' hues (an item's stripe draws in WindowText, a blue one in
HotTrack; the colour name is still in the editor), and the active pill's fill
cue (`Bg` and `Panel` are both Window; the active pill gets a 1 px `Acc`
outline on its three sides instead, a group's front tab without the keyboard one in `Line`).

**Text on a Highlight fill:** WindowText or HotTrack on Highlight is unreadable
in Windows' contrast themes (Aquatic 1.46:1 and 1.03:1, Desert 1.44:1 and
1.05:1; HighlightText on Highlight 7.89 and 7.27), so every text or glyph
drawn on a `RowSel`, `HotBg` or `TextSel` fill takes `SelFg` in high contrast.
In dark and light only `Dim` text changes there, and in light `Acc` text on `HotBg` (Contrast, above).

**Known:** an `Acc` decoration beside a part's text may not read while the
part is focused or pressed.

---

## 3. Type

### Family

```text
Cascadia Mono, Consolas, Courier New
```

Always monospace (rule 6): names, ports, numbers and columns align. An app
may let the user pick another installed monospace family; the stack above
stays behind it.

### Scale

| Role | Size | Weight | Colour |
|---|---|---|---|
| Window / body / fields / table cells | 13 px | normal | `Fg` |
| Form title | 13 px | bold | `Bright` |
| Dialog caption title | 13 px | normal | `Bright` |
| A section card's name | 13 px | normal | `Fg` |
| Tooltip, a small card's title | 12 px | normal | `Fg` / `Dim` |
| Labels, notes, hints, status line, badges, table header, metadata | 11 px | normal | `Dim`, or the state colour |
| Tab title | 12 px | normal | `Dim` / `Fg` / `Bright` |

There are no heading sizes; an app names any larger title in its screens file
(rule 5). Emphasis comes from `Bright`, bold or spacing, not scale. Line
height is WPF's normal line box at 13 px (about 1.35).

### Case and voice

- **Labels are lowercase:** `name`, `size`.
- **Actions are Title Case:** `Save`, `Cancel`.
- **A section card's name is lowercase:** `general`.
- **No exclamation marks and no emoji.** Unicode glyphs are controls: `×`
  close, `≡` the main menu, `▾` a drop-down, `+` new, `·` separators, `…` for something that opens or
  truncates.
- **A `·` joins status parts:** `saved · 3 files`.
- **A button or menu item that opens something to fill in or choose from ends in `…`:**
  `Import…`, whether that is a window, a card, a drawer or a field. One that acts at once,
  or only asks yes or no, does not: `Delete`.
- Errors are short sentences: `could not open notes.txt: access denied`. Warnings
  explain the next step; they do not blame the user.
- Empty states are one quiet sentence in `Dim`, not an illustration.

### Text rendering

```xml
FontFamily="{DynamicResource Mono}"
FontSize="13"
TextOptions.TextFormattingMode="Display"
UseLayoutRounding="True"
SnapsToDevicePixels="True"
```

`Mono` is a `DynamicResource` because the user can change the font while the app
runs. `Display` rounds monospace advances to whole pixels, which keeps columns crisp
but makes measured widths slightly wider than the ideal. At 13 px a character
is about 8 px, so widths are written as characters plus padding: the label
column is 144 (16 characters), a number field 72 (5–6), a choice 200, a name
336.

---

## 4. Metrics

### Units

Every number is a device-independent pixel (WPF's DIP, 1/96 inch). The system's
scale factor turns it into device pixels; at 125 % a 40 px header is 50 device
pixels. Fixed logical sizes are deliberate: a bigger window shows more rows,
not bigger rows. The layout is relative; the components are not.

### Spacing

Use these values, or sums of them: `2, 3, 4, 6, 8, 10, 12, 14, 16, 18, 24`.

| Situation | Value |
|---|---|
| Window content margin | 2 |
| Form row | margin `0, 3` (about 27 px high, 6 px between) |
| Checkbox row | `FormCheck` margin `144, 2, 0, 2`, 26 px apart |
| Between section cards | 10 |
| Note under a field | 11 px, at the value edge, 2 above / 4 below |
| Hint right of a short field | 8 after the field |
| Dialog content | `16, 12, 16, 16` |
| Dialog caption | 36 |
| Status line | 20 row, `0, 3, 14, 0` |
| Buttons in a row | 8 apart |

### Radii

| Element | Radius |
|---|---|
| A colour swatch | 2 |
| Checkbox well, small glyph buttons (a tab's close, a tree's toggle) | 3 |
| Badge, tooltip, drag ghost | 4 |
| Button, input, combo box, popup | 5 |
| Card, a group header's bar | 6 |
| Tab, its top corners only | 8 |
| A notice pill in the title bar | 10 |

Nothing with a frame around content goes above 6; the tab and the pill are
shapes of their own. No 12–16 px “friendly” cards.

### Borders and elevation

- Every bordered element: **1 px**. No 2 px borders for emphasis (a drop line is
  not a border; section 6, Drop marks).
- Focus: **1 px `Acc`** on the control's own border; never a glow.
- Busy: a **2 px** `Acc` line at the top of the surface that is busy; never a
  spinner.
- There is no elevation system. A card is a surface one step lighter or darker
  than what it sits on, with a 1 px border; a popup is `Panel` with a `BtnLine`
  border; no shadows.

### The modal dialog

One modal window serves every dialog (`ModalDialog`):

- a **36 px** caption row (`TitleText` in `Bright`, a `×` button);
- content margin `16,12,16,16`;
- width `FormMetrics.Width` = 34 (16 padding and a 1 px border each side) +
  644 (the form grid) + the scroll bar's gutter;
- height as tall as its content, capped at the owner's height − 48, with the
  content's own `MaxHeight` following;
- a question of one field about one part of the window may be narrower and centred over that part;
- centred over the main window, no resize, no taskbar entry, the main window
  disabled while it shows.

### Sheets

A sheet is not a dialog: it is a popup over the content area, a 1 px `Line`
frame with 16 px padding, that follows the window.

---

## 5. The grid and the width classes

Every form-like surface (a form, a settings page, an editor, a sheet) uses one
grid.

### Columns

| Part | Value |
|---|---|
| Label column | **144** (`LabelColumnWidth`, 16 characters) |
| Value column | **500** (`FormValueWidth`: room for two 200 choices with an inline label between them, and for a wider font) |
| Form grid | **644** (`FormGridWidth`: 144 + 500) |
| Dialog width | 34 + 644 + the scroll bar's gutter (`FormMetrics.Width`, about 695 at 96 dpi) |

Labels are `Dim`, lowercase, and top-aligned with the first line of their
value. Every value control, checkbox, note, hint, sentence and warning starts
at the **value edge**: the label column's right edge.

### Width classes

| Class | Size | Holds |
|---|---|---|
| number | **72** (`NumberWidth`) | a port, a size, a count, a short duration (5–6 characters) |
| choice | **200** (`ChoiceWidth`) | a drop-down of short words, a short field |
| name | **336** (`NameWidth`) | a name, a password, a font, a short reference |
| value | **500** (`FormValueWidth`) | a field that fills the value column: an address, a path, a list, free text |

A field that fills to the value edge uses the value column, not a literal
width. Two fields on one row end at the value edge; the second label sits
12 px after the first field.

The only exception to "everything starts at the value edge" is an inline
label and its field following another field on its row; an app names its
cases in its screens file.

### Row rhythm

- Field rows, checkbox rows and section cards: the spacing table (section 4;
  `FormRow` margin `0,3`; `FormCheck` is tighter than a field row so a group
  reads as one).
- A note under a field is 11 px, starts at the value edge and wraps at the
  value column (`FieldNote` margin `144,2,0,4`, `MaxWidth` 500).
- A hint to the right of a short field is 11 px `Dim`, 8 px after it, worded
  `<unit>, <what empty means>` (`FieldHint`).
- Information is `Dim`; a warning is `Warn` (`FieldWarning`); an error is
  `Bad`. All three sit at the value edge.

### The rule

No view carries a literal width or left margin where a theme class exists.
Widths are `{StaticResource NumberWidth}`, `ChoiceWidth`, `NameWidth` or
`FormValueWidth` (`SectionValueWidth` inside a section card), and a checkbox or
a note gets its 144 from `FormCheck` or `FieldNote`. `Margin="144,…"` in a view
is only for what has no class: a state line, a swatch strip or a preview at the
value edge, or a note that needs another gap above or below. Section 10 is how
it is kept true.

---

## 6. Components

Only what is used. States are the templates' own.

### Buttons

**Default** (`Button`)

- `BtnBg` fill, 1 px `BtnLine` border, `Bright` text, 13 px, padding `12,5`,
  radius 5, about 27 px high.
- Hover `BtnHover`; pressed `BtnDown`; keyboard focus `Acc` border; disabled
  opacity 0.45 and an arrow cursor.
- Actions are neutral: there is no filled accent button.

**`Button.Small`** — 11 px, padding `8,2`, `MinHeight` 24. For secondary
actions inside a form, a panel's footer, a dialog's `×` and a question's
answers.

**`Button.Bar`** — based on `Button.Small`, `MinHeight` 20, padding `8,0`,
11 px. For everything that shares a 20 px status line.

**`BarField`** — a bar's `TextBox`: height 20, font 12, padding `4,0`,
centred.

**`Toggle.Bar`** — a bar's on/off button, with `Button.Bar`'s look; checked, it
takes `RowSel` as its fill (in high contrast `BtnDown`), an `Acc` border and `Acc` text, also under the
pointer: a click leaves pointer and keyboard on it, and on must not look like off.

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
- Neither on nor off: an 8 × 2 `Fg` line in the unchecked well.
- Label to the right, 8 px gap, `Dim` 13 px; the whole label is the hit area.
- Focus: `Acc` border on the well; checked and focused (the well already `Acc`):
  a 1 px `Acc` ring 2 px outside the well, radius 5; disabled: opacity 0.45.
- `FormCheck`: margin `144,2,0,2`, `MinHeight` 22, left-aligned — a checkbox
  row at the value edge.

### Combo box

- Same visual as a text input (`Input`, `FieldLine`, radius 5, padding `7,5`),
  with a 26 px chevron column.
- Chevron: an 8 × 4 stroke in `Dim`, hover `Fg`.
- Popup: `Panel`, 1 px `BtnLine`, radius 5, 3 px padding, 3 px below the field,
  min-width the field, max height 260.
- Items: padding `8,4`, radius 4; highlighted `HotBg`, selected `RowSel`.
- No native arrow chrome, no white dropdown.

### Cards

`Panel` fill, 1 px `Line` border, radius 6, no shadow. Do not nest cards; use
dividers inside one. The one exception is a section card on a `Panel` card or
popup (an editor's part, the drawer's groups). A card on a `Panel` surface (a
group of rows in a side panel, or that section card) takes `Bg` as its fill. A
card shown inside a dialog drops its own frame and takes the dialog's value
edge.

**A section card** groups a form's rows under a name: a card as above, with a
28 px `Bar` head across its top (its corners follow the card's, radius 5
inside the frame), a 1 px `Line` under the head, and the name in it at 13 px
`Fg`, lowercase, 10 px in. Inside: 10 px padding at the sides, 4 px under the
head and above the bottom, the form's rows with no line between them; 10 px
between two section cards. The form grid sits inside the padding, so its
value column is the form's less 22 (the frame and the padding). A card with
no name has no head. Section cards are the only way a form is divided: there
are no headings between its rows.

### The modal dialog

One window for every dialog; its content is the page it shows. Its automation
id, title and close ids are the caller's. Escape, `Cancel` and `×` close it. A
sheet is not a dialog (section 4, Sheets).

### The message page

Something said once, that needs no form, is a page of the one modal dialog
(`MessagePage`, opened by `MainWindow.ShowMessage`), 480 wide:

- an icon at the top left, 32 px, 14 px before the text: `Info` is an `Acc`
  disc with a `Panel` "i" (a 4 px dot over a 3.5 × 12 bar with round ends);
  `None` leaves the column out. A new kind (a warning) is a new value of
  `MessageIcon` drawn the same way, never a bitmap;
- a heading in `Bright` 13 px (left out when empty), 6 px over the text;
- the text in `Fg` 12 px, 18 px lines, one fact a line;
- the buttons 16 px below, right-aligned, 8 px apart, in the order given, at
  least 96 wide. Any set works (`OK`; `Open Folder` and `OK`; `Accept and
  Save` and `Cancel`); one is the default and has the keyboard, and one may be
  the cancel button that Escape and `×` stand for. Every button closes the
  page; the caller decides what it meant.

It replaces a long result in a message line.

### Menus

A menu that a `≡` or `▾` button opens and that a right-click or the menu key
opens on the thing it acts on is one menu, the same in both places. A menu
always lists the same items for the same kind of thing; one that can't be used
now is shown greyed, and only items that never apply to that kind are hidden. A
checked item shows a checkmark (below); unchecked items reserve no space. An
item that turns something on or off is checkable and keeps its name; no item
changes its name to show its state. An item that puts a thing on a list or takes
it off names the one it will do (`Add …`, `Remove …`). Escape closes a menu and returns the
keyboard to where it was. Every item that can be picked and is the app's own has an access key (section 8).

The theme templates every menu (`ContextMenu`, `MenuItem`, `Separator`):

- the menu: `Panel` fill, 1 px `BtnLine` border, radius 5, padding 3, no drop
  shadow, 13 px monospace; it scrolls when it is taller than the screen;
- an item: `Fg` text, padding `10,4`, the shortcut in `Dim` on the right, a
  submenu arrow where it has items (both `SelFg` while highlighted), the check 16 px after the text (14 px,
  `Acc`, the checkbox's glyph, collapsed while unchecked); highlighted
  `HotBg`; disabled opacity 0.5;
- a separator: a 1 px `Line` with 4 px above and below;
- a submenu: the same `Panel`/`BtnLine` box, which scrolls the same way.

### Tooltips

`Panel` fill, 1 px `BtnLine`, radius 4, padding `8,4`, 12 px `Fg`, one or two
lines (a longer one wraps at 600 px), no shadow. Every icon-only control has a tooltip and an accessible name.

### Scroll bars

11 px wide, transparent track, no arrows, no page buttons; thumb `Thumb`, 2 px
inset, radius 3, `MinHeight` 56; hover or drag `ThumbHover`. A table that is
designed to fit hides its horizontal bar; the flexible column absorbs the
width.

### Status text, messages and badges

- `Status`: 11 px `Dim`, one line with `…`; the full line is the tooltip and
  the UI Automation `HelpText`.
- `Message`: 13 px, `Dim` by default; an error is `Bad`, a question `Warn`, a
  success `Ok`. One sentence, wrapping; a message line under a form's
  buttons has a minimum height so the layout does not jump.
- `Badge` / `BadgeText`: a 1 px `Line` border, radius 4, padding `6,0,6,1`,
  11 px `Dim`; for a short state word. Hidden badges take no space.
- Every message line is a `Polite` live region: a changed, non-empty message is
  announced once, except a routine `Dim` one; a clear or a routine message lets
  the same message be announced again; streamed content (a terminal's output, a log) never is.

### Tables

A `ListView` with quiet rows and header:

- header: `Panel` fill, `Dim` 11 px text, padding `8,0`, height 26, a 1 px
  `Line` right and bottom border; the column gripper is an 8 px transparent
  `Thumb` straddling the divider, so columns resize and nothing white is
  painted;
- rows: 28 px, transparent, a 1 px `Line` bottom border; hover `RowHover`,
  selected `RowSel`, keyboard focus a 1 px `Acc` border;
- no zebra stripes, no vertical grid lines, no horizontal scroll bar.

A file list is the denser kind: rows and header 24 px, no line between rows,
the header on the card's own colour, and the keyboard's 1 px `Acc` frame laid
over the row so it moves nothing.

### Drop marks

Where a dragged thing would land, or a panel will open:

- **a place** (a pane, a new window): a 1 px `Acc` border around a 20 % `Acc`
  fill, square corners, exactly the size of the place;
- **a slot between items** (rows, tabs): a 2 px `Acc` line at the slot;
- **an item that takes the drop** (a group header): the item lit `RowSel`.

Only one shows at a time, and it takes no mouse input.

### Empty state

One quiet sentence in `Dim`, centred in the content area, with at most a
couple of neutral buttons under it. No illustration, no call-to-action card.

---

## 7. Screens

An app's screens are not part of the guide; this app's are SCREENS.md 7.

---

## 8. Interaction, motion and accessibility

| Interaction | Behaviour |
|---|---|
| Hover | an instant colour change; no transition in WPF |
| Press | the darker fill (`BtnDown`); no scale or bounce |
| Focus | a 1 px `Acc` border; never removed without a replacement, but for the exceptions an app names |
| Selection | `RowSel`; no animation |
| Hover a link | the link is underlined and the pointer is a hand |
| Busy | a 2 px `Acc` line on the busy surface; no spinner |
| Slides and reorders | 150 ms; none with reduced motion |
| Page transition | none; content swaps instantly |
| Toast | none; messages are inline where the action is |
| Reduced motion | stop everything that moves by itself (a busy animation, a slide, a reorder) when `SystemParameters.ClientAreaAnimation` is false; motion the user starts and stops, such as a hovered title scrolling, may stay |

Keyboard is first-class. Inside content that owns the keyboard (a terminal,
an editor) every key belongs to it except the app's own keys. The app's keys
are defaults the user can change, and every place that names a key names the
current one. Escape closes the topmost thing that is open. Questions are asked
in the app, never in a system dialog, with Cancel the default, or the action when the user has just asked to close something.

**Access keys.** A menu's items and a dialog's buttons have a letter, underlined as Windows is set:
in a menu the letter picks the item, in a dialog Alt and the letter press the button.

- No letter twice in what one menu or dialog can show at once; the same item has the same letter
  everywhere. The usual letters where they are usual (Copy C, Paste P, Close C, Exit X), else the first letter,
  else one that is easy to see.
- None for a name the user gave (an underscore in it is written twice, or it would become one), for a button that every row of a list
  has, for `OK` and `Cancel` (Enter and Escape), or for a question that can come by itself: typing must not answer it.
- None in a window whose content owns the keyboard: WPF looks for access keys in the whole window, so one button's
  letter would be taken from the terminal beside it. A dialog, a popup and a menu are windows of their own.
- The accessible name has no underscore.

### Accessibility

- **Contrast:** every body pair on `Bg` and `Panel` passes AA in dark and light
  (section 2), and `Dim` text turns `SelFg` on a selected or highlighted row.
- **High contrast:** Windows' high contrast replaces every token with a system
  colour (section 2) and is followed live.
- **Focus:** every keyboard-focusable control has a visible 1 px `Acc` focus
  border. Do not remove it; do not rely on hover alone. An app names any
  exception, with its reason, in its screens file. The main content is
  the focus target when it is showing.
- **Keyboard:** the primary workflow works without a mouse, and every question
  has Cancel and Escape.
- **Names:** icon-only controls have a tooltip and an accessible name. A tab's
  accessible name says it is a tab; its state word is its item status.
- **Status:** every colour-coded state also has text (`failed`, `closed`).
  Do not rely on hue alone.
- **Live regions:** every message line is `Polite` (section 6, Status text,
  messages and badges).
- **Targets:** buttons at least 20 px high on a status line and 24 px
  elsewhere (`Button.Small`), caption buttons 46 × 40, table rows 28 px (24 in
  a file list),
  checkbox 14 px plus its full text label as the hit area.
- **Type:** 13 px is the minimum for body text; 11 px is for labels, notes,
  badges and metadata, never a paragraph.
- **Screen readers:** keep a table's header and row roles, give every input an
  accessible name, and use real WPF controls (a `Button`, a `CheckBox`), never
  a styled panel that only looks like one.
- **Automation ids:** every control a test reads has an `AutomationId`, and an
  id stays unless its test is rewritten with it in the same change.

---

## 9. Do and don't

### Do

- Put every form value at the 144 + 500 grid's value edge, and size fields by
  the 72 / 200 / 336 / 500 classes.
- Keep rows compact: 27 px field rows 6 apart, 26 px checkbox rows, 28 px table
  rows, 26 px table headers.
- Keep buttons neutral; make the action obvious by position and label.
- Hide what never applies; grey a menu item that can't act now (rule 11).
- Ask questions in the app, near what they are about, with Cancel the default (closing: the action).
- Test at the smallest window the app allows and at 100/125/150 % DPI.

### Don't

- Don't fill buttons with accent blue, or use a second accent.
- Don't use gradients (beyond a busy line's sweep and the app's mark), glass,
  blur, glows or drop shadows.
- Don't use 12–16 px card radii, or 18–32 px headings (beyond the exceptions an
  app names, rule 5).
- Don't use a second font family (beyond the one exception an app names, rule
  6).
- Don't use colour alone to distinguish a state.
- Don't put a literal width or left margin in a view where a class gives it.
- Don't ask a question or show a message in a system dialog: both are in the
  app. File pickers stay the platform's (rule 10).
- Don't show a password or passphrase in a list, a table or a message.
- Don't use a content surface's own palette (a terminal's black and ANSI
  colours) or a second accent outside that surface.

---

## 10. Keeping it fixed

Screens are kept fixed by a screenshot catalogue and geometry tests: when a
change moves a number, its test moves with it in the same change, and a
tolerance is never widened to make a failure pass. The tests cover what a user
could lose; the grid, the colours and the gaps are checked by eye on the
catalogue. This app's catalogue and
tests are in [TOOLING.md](TOOLING.md) (The screen catalogue and the layout
tests).

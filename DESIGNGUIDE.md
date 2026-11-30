# DESIGNGUIDE.md

A reusable visual language extracted from `cgui-wpf.exe`, the WPF front end in
`cgui-cs/`. It describes the decisions, not the application: the same system
should work for a downloader, a log viewer, a file manager, an admin console or
any other dense desktop tool.

The implementation is the source of truth:

- [`cgui-cs/Cgui.Wpf/Theme.xaml`](cgui-cs/Cgui.Wpf/Theme.xaml) — palette,
  typography, metrics and every control template.
- [`cgui-cs/Cgui.Wpf/MainWindow.xaml`](cgui-cs/Cgui.Wpf/MainWindow.xaml) —
  window chrome, page layout, table columns and spacing.

When this guide and the code disagree, the code wins. Update both.

### What is exact, what is judgment

| Area | Status |
|---|---|
| Palette hex values | copied exactly from `Theme.xaml` |
| Font stack, sizes, weights | copied exactly from `Theme.xaml` / `MainWindow.xaml` |
| Window, header, row, column and control metrics | copied from the XAML and measured on a running window (125% scaling, 2026-11-18) |
| Control states (hover, pressed, focus, disabled) | copied exactly from the templates |
| Contrast ratios | calculated from the palette, not estimated |
| “Ten rules”, do/don’t, layout recipes | extrapolated design guidance |
| CSS starter and non-WPF mappings | a starting point, not a pixel-perfect port |
| Light theme | deliberately undefined |
| Screenshot | not committed: the live window contains personal host, destination and release data |

One theme token is reserved rather than currently painted (`OkLine`); it
belongs to the palette, but no current screen uses it. `MarkBg`/`MarkFg` are
live: they paint the filter hits inside release names (`NameBadgePanel.cs`).

Where the reference app does not follow its own guide, the guide states the
rule and section 14 lists the deviation, so a new application copies the rule,
not the slip.

If this guide is being vetted, start with the exact rows. The judgment rows are
the parts most likely to need adapting for a different application.

---

## 1. The look in one sentence

**A dark, dense, monospaced operator console: near-black blue-grey surfaces,
thin 1 px borders, compact rows, one blue accent, and colour used only to say
what state something is in.**

It should feel quiet, fast and precise — closer to a terminal dashboard than to
a marketing page. There are no gradients, shadows, glass panels, oversized
headings or decorative illustrations.

### Ten rules that define it

1. **Data first.** The table is the page. Chrome, filters and actions are
   secondary.
2. **One accent.** Blue (`#6EA8FE`) means focus, active, running, new or
   progress. It is not the default button colour.
3. **Colour is semantic.** Green means success/positive, amber means
   warning/watch, red means failure/negative. Nothing is coloured “for variety”.
4. **Structure is a 1 px line.** Cards, table rows, inputs and buttons are
   defined by borders, not shadows.
5. **Small type.** 11, 12 and 13 px only. Hierarchy comes from contrast,
   spacing and case — not from 24 px headings.
6. **Monospace everywhere.** `Cascadia Mono` first, then `Consolas`, then
   `Courier New`. This is what makes columns, versions and numbers line up.
7. **Compact but not cramped.** 28 px table rows, 30 px headers, 14 px outer
   gutters, 8 px cell padding.
8. **Quiet motion.** Almost none. A 2 px busy bar, a 0.7 s hover delay before
   text scrolls, 60 ms filter debounce. No bouncing, fading or sliding panels.
9. **Every state has text.** Badges say `new`, `have`, `watch`, `gone`,
   `incomplete`; colour reinforces the word, never replaces it.
10. **Custom skin, native behaviour.** The title bar is drawn by the app, but
    resizing, snapping, the system menu, keyboard navigation and native dialogs
    remain the platform's.

### Implementation discipline

Keep every colour, font, radius and control template in one theme file. Views
carry layout and semantic resource keys only — no hex literals, no per-screen
fonts, no one-off button styles. If a screen needs a new colour, add a named
token, document it here, and use it everywhere. This is what keeps a family of
applications looking related instead of merely similar.

---

## 2. Anatomy of the reference window

Default window: **1280 × 840**, minimum **900 × 520**. Header **48 px**, outer
content gutter **14 px**.

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│ 48 px header / title bar                                                     │
│ [icon] app  v1.0beta1  [PC-Games] [0DAY]   Log Settings  user@host  – □ ×    │
├──────────────────────────────────────────────────────────────────────────────┤
│ 14 px side gutter                                                            │
│ 10 px                                                                        │
│ ┌ filter ─────────────────────────────┐  2884 scanned        [ Reload ]      │
│ │ filter — type to search locally…   │                                       │
│ └─────────────────────────────────────┘                                      │
│ message line, min 18 px: error (Bad) left · watch notice (WatchFg) right     │
│ ┌ card ─────────────────────────────────────────────────────────────────────┐
│ │ when        size  release                      rating        price         │
│ │ Nov 18 16:16 5.6G Disney.Dreamlight…           No user rev…  29.99€        │
│ │ … 28 px rows, 1 px separators, hover/selection …                          │
│ └───────────────────────────────────────────────────────────────────────────┘
│ 2884 releases (722 live, 2162 arc) · cache updated just now                 │
│                                                                              │
│ fetch into [ D:\Downloads               ▾ ] ☑ unpack limit [0] Mb/s [ Fetch ]│
│                                                                              │
│ JOBS [pause]                                                                 │
│ ┌ card, max 236 px ─────────────────────────────────────────────────────────┐
│ │ #   state   progress        files  speed        eta   release              │
│ │ …                                                                         │
│ └───────────────────────────────────────────────────────────────────────────┘
└──────────────────────────────────────────────────────────────────────────────┘
```

The header is also the title bar. The client area covers the whole window; the
top **42 px** is the caption area and the outer **6 px** is the resize border.
A 1 px glass edge at the bottom keeps the system shadow. On a maximized window,
inset the root by **8 px** so the header and caption buttons are not clipped.

Settings and Log replace everything below the header. They never open a second
main window. Secondary viewers (for example an `.nfo` reader) are owned,
non-modal windows using the same palette.

---

## 3. Colour

### 3.1 Core palette

| Token | Hex | Role | Typical use |
|---|---|---|---|
| `Bg` | `#14161A` | application canvas | window background, table header strip |
| `Panel` | `#1B1E24` | raised surface | cards, header, popups |
| `Line` | `#2B303A` | structural line | card borders, row separators, input borders |
| `Fg` | `#D7DBE3` | primary text | table cells, labels, body |
| `Dim` | `#8A93A3` | secondary text | column headers, hints, metadata, version |
| `Bright` | `#FFFFFF` | maximum emphasis | brand, active tab, button labels |
| `Acc` | `#6EA8FE` | accent / focus / active | focus borders, running, new, progress, sort arrow |
| `Input` | `#0F1115` | field surface | text inputs, combo boxes, checkbox well, progress track |
| `BtnBg` | `#2A3140` | button / active pill | button fill, active tab fill |
| `BtnHover` | `#323A4C` | button hover | button hover fill |
| `BtnDown` | `#242A37` | button pressed | pressed fill |
| `BtnLine` | `#3B4457` | control edge | button border, popup border, active pill border |
| `FieldLine` | `#626B7D` | field edge | text inputs, combo boxes, checkbox well; ≥ 3:1 on `Input` and `Panel` |
| `RowHover` | `#1E2229` | row hover | table row, inactive pill hover |
| `RowSel` | `#263043` | selected row | selected table row, selected menu item |
| `Thumb` | `#3A414E` | scrollbar thumb | slim scrollbar |
| `ThumbHover` | `#4D5667` | scrollbar hover | hovered/dragged thumb |
| `MarkBg` | `#3D3A1E` | search hit background | highlighted filter match |
| `MarkFg` | `#FFE58A` | search hit text | highlighted filter match |

### 3.2 Semantic palette

| Token | Hex | Meaning | Use |
|---|---|---|---|
| `Ok` | `#4CC38A` | success, positive | done, success text, “Positive” |
| `OkMuted` | `#3A9A70` | first positive step | “Mostly Pos” |
| `OkBright` | `#63E2A2` | stronger positive | “Very Pos+” |
| `OkBrightest` | `#8DFFC6` | strongest positive | “Overwhelm+” |
| `Bad` | `#EF6B73` | error, negative | failed, errors, “Mostly Neg”, gone |
| `Warn` | `#E3B341` | warning, mixed | mixed reviews, extracting, cancelled, incomplete |
| `WarnLine` | `#5A4A1E` | warning border | incomplete badge border |
| `OkLine` | `#24503A` | success border | success badge border |
| `BadLine` | `#5A2A2E` | error border | gone badge border |
| `NewLine` | `#2A3F5E` | new badge border | `new` badge border |
| `CloseHover` | `#C42B1C` | close hover | close caption button |
| `CloseDown` | `#9F2318` | close pressed | close caption button |

### 3.3 Category badges

These are the only badges allowed a tinted fill. They are persistent categories,
not transient status.

| Badge | Background | Border | Text |
|---|---|---|---|
| `archive` | `#1B2A46` | `#35507E` | `#F0A6C2` |
| `have` | `#15301F` | `#2E6B4A` | `#8DE3B5` |
| `watch` | `#3A2A12` | `#7A5A22` | `#FFC266` |

Transient badges — `new`, `incomplete`, `gone` — stay transparent and use only
a coloured border and text:

| Badge | Border | Text |
|---|---|---|
| `new` | `#2A3F5E` | `#6EA8FE` |
| `incomplete` | `#5A4A1E` | `#E3B341` |
| `gone` | `#5A2A2E` | `#EF6B73` |

Why: a filled badge reads as a stable category. A border-only badge reads as a
condition that may change. That distinction is intentional.

An **ordinal** value may use a ramp instead of one colour: the reference uses
`OkMuted` → `Ok` → `OkBright` → `OkBrightest` for the four positive review
grades, with `Warn` for mixed/unknown and `Bad` for negative. Use a ramp only
when the values are genuinely ordered; do not use four greens for unrelated
statuses.

Reference rating mapping: `Mostly Pos` → `OkMuted`; `Positive` → `Ok`;
`Very Pos+` → `OkBright`; `Overwhelm+` → `OkBrightest`; `Mixed`, `No user
reviews` and `Not Found` → `Warn`; `Mostly Neg` → `Bad`; anything else → `Dim`.

### 3.4 Colour proportions

Aim for roughly:

- **70–80%** `Bg` / `Panel` — the surface;
- **10–15%** `Fg` / `Dim` — text and lines;
- **under 5%** semantic colour — state only.

If a screen looks colourful, it is wrong. There should be no large blue blocks,
no rainbow charts by default and no coloured section backgrounds.

### 3.5 Contrast

Measured WCAG contrast on the reference palette:

| Pair | Ratio |
|---|---|
| `Fg` on `Bg` | 13.05:1 |
| `Dim` on `Bg` | 5.85:1 |
| `Dim` on `Panel` | 5.39:1 |
| `Acc` on `Bg` | 7.50:1 |
| `Ok` on `Bg` | 8.18:1 |
| `Bad` on `Bg` | 6.06:1 |
| `Warn` on `Bg` | 9.31:1 |
| `Bad` on `Panel` | 5.58:1 |
| `Bright` on `BtnBg` | 13.03:1 |
| `ArcFg` on `ArcBg` | 7.46:1 |
| `HaveFg` on `HaveBg` | 9.35:1 |
| `WatchFg` on `WatchBg` | 8.66:1 |
| `MarkFg` on `MarkBg` | 9.23:1 |

Cell text does not sit on `Bg`: rows are on `Panel`, selected rows on
`RowSel`. Those are the pairs that matter most:

| Pair | Ratio | WCAG AA (4.5:1) |
|---|---|---|
| `Fg` on `Panel` | 12.03:1 | pass |
| `Acc` on `Panel` | 6.91:1 | pass |
| `Ok` on `Panel` | 7.54:1 | pass |
| `Warn` on `Panel` | 8.58:1 | pass |
| `OkMuted` on `Panel` | 4.80:1 | pass, barely |
| `Fg` on `RowSel` | 9.54:1 | pass |
| `Bad` on `RowSel` | 4.43:1 | **fails** |
| `Dim` on `RowSel` | 4.28:1 | **fails** |
| `OkMuted` on `RowSel` | 3.81:1 | **fails** |

Non-text contrast (WCAG 1.4.11 asks 3:1 for control outlines):

| Pair | Ratio | Consequence |
|---|---|---|
| `Line` on `Panel` | 1.26:1 | card edges and row separators are deliberately faint |
| `Line` on `Input` | 1.43:1 | an unchecked checkbox is barely visible |
| `Line` on `RowSel` | 1.00:1 | a neutral badge loses its border on a selected row |
| `BtnLine` on `Panel` | 1.71:1 | buttons read by their fill, not their edge |
| `FieldLine` on `Input` | 3.53:1 | field edges meet WCAG 1.4.11 |
| `FieldLine` on `Panel` | 3.12:1 | field edges meet WCAG 1.4.11 |

`Dim` is the floor: do not go lighter-grey than `#8A93A3` for body-adjacent text
on these surfaces. Decorative borders (cards, separators) may be low contrast.
Borders that are the only sign of a control — a checkbox well, a badge on a
selected row — may not; see section 14.

### 3.6 Dark only

This language is dark-first. Do not generate a light theme by inverting the
neutrals: the semantic tints and the one-accent balance will not survive it. If
a light theme is ever required, define a separate token set with the same roles
and re-check every contrast pair.

### 3.7 CSS tokens

```css
:root {
  color-scheme: dark;

  --bg: #14161A;
  --panel: #1B1E24;
  --line: #2B303A;
  --fg: #D7DBE3;
  --dim: #8A93A3;
  --bright: #FFFFFF;

  --acc: #6EA8FE;
  --input: #0F1115;

  --btn-bg: #2A3140;
  --btn-hover: #323A4C;
  --btn-down: #242A37;
  --btn-line: #3B4457;

  --row-hover: #1E2229;
  --row-sel: #263043;
  --thumb: #3A414E;
  --thumb-hover: #4D5667;

  --ok: #4CC38A;
  --ok-muted: #3A9A70;
  --ok-bright: #63E2A2;
  --ok-brightest: #8DFFC6;
  --bad: #EF6B73;
  --warn: #E3B341;

  --warn-line: #5A4A1E;
  --ok-line: #24503A;
  --bad-line: #5A2A2E;
  --new-line: #2A3F5E;

  --arc-bg: #1B2A46;
  --arc-line: #35507E;
  --arc-fg: #F0A6C2;
  --have-bg: #15301F;
  --have-line: #2E6B4A;
  --have-fg: #8DE3B5;
  --watch-bg: #3A2A12;
  --watch-line: #7A5A22;
  --watch-fg: #FFC266;

  --mark-bg: #3D3A1E;
  --mark-fg: #FFE58A;

  --close-hover: #C42B1C;
  --close-down: #9F2318;
}
```

### 3.8 Terminal content

Terminal content is not interface, and its colours are not design tokens. A
terminal emulator must render the standard ANSI palette so that programs can
predict what their escapes mean; re-theming it with `Panel`, `Acc` and the rest
would make `ls`, vim and htop lie. `ssh` therefore sets the 16 ANSI colours,
the default background and foreground explicitly (`SessionView.MakeTheme`), and
passes 256-colour and 24-bit escapes through unchanged. No `Theme.xaml` token is
added for terminal content, and the terminal card's black well is not `Bg`.

---

## 4. Typography

### 4.1 Family

```text
Cascadia Mono, Consolas, Courier New
```

Always monospace. It is the single strongest part of the identity: names,
versions, byte sizes, dates, prices and columns all align naturally, and the
UI reads like a tool rather than a website.

Bundle Cascadia Mono if the platform does not ship it. `Consolas` is the
Windows fallback; `Courier New` is the last resort. Do not mix in a sans-serif
for “modern” labels.

### 4.2 Scale

| Role | Size | Weight | Colour |
|---|---|---|---|
| Window / body | 13 px | normal | `Fg` |
| Brand | 13 px | bold | `Bright` |
| Version | 11 px | normal | `Dim` |
| Section heading (`JOBS`, `CACHE`) | 12 px | normal | `Dim` |
| Sub-heading (`H3`, group label in a card) | 11 px | normal | `Dim` |
| Filter stamp, pause reason | 12 px | normal | `Dim` / `Warn` |
| Column header | 13 px | normal | `Dim`; `Fg` when sorted or hovered |
| Table cell | 13 px | normal | `Fg` |
| Small metadata / badge / hint | 11 px | normal | `Dim` or semantic |
| Tooltip | 12 px | normal | `Fg` |
| Log | 12 px | normal | `Fg` |

There are no 16, 18, 20 or 24 px headings in the reference. Do not introduce
them. If something needs emphasis, use `Bright`, bold or spacing — not scale.

Line height: approximately **1.35**. WPF's default line box at 13 px is close
enough; in CSS use `line-height: 1.35`.

### 4.3 Case and voice

- **Labels are lowercase**: `filter`, `when`, `size`, `release`, `rating`,
  `price`, `state`, `progress`, `files`, `speed`, `eta`, `key`, `value`,
  `source`, `note`.
- **Actions are Title Case**: `Reload`, `Fetch`, `Settings`, `Log`, `Refresh`,
  `Rebuild`, `Delete cache`, `Prune now`, `Save gui.conf`, `Open in Explorer`.
  (The reference still has three lowercase actions — `pause`/`resume`,
  `remove`, `search the box for this`; see section 14.)
- **View tabs carry the destination's own name** (`PC-Games`, `0DAY`): a
  proper noun keeps its spelling.
- **Section eyebrows may be uppercase**: `JOBS`, `CACHE`, `WATCH LIST`,
  `GUI SETTINGS (gui.conf)`. This is the only all-caps use.
- **No exclamation marks. No emoji.** Unicode glyphs are allowed as controls:
  `✕` clear/cancel, `↻` retry, `…` overflow, `–` minimize, `□` maximize.
- Errors are short sentences: “remote path missing or unreadable”. Warnings
  explain the next step; they do not blame the user.
- Empty states are one quiet sentence in `Dim`, not an illustration.
- Punctuation is typographic: `…` for truncation, `–` for ranges, `·` for
  metadata separators, `≥` for “at least”. Do not type three dots or use a
  hyphen where a dash belongs.

### 4.4 Text rendering

WPF reference:

```xml
FontFamily="{StaticResource Mono}"
FontSize="13"
TextOptions.TextFormattingMode="Display"
UseLayoutRounding="True"
```

`Display` rounds monospace advances to whole pixels, which keeps columns crisp
but makes measured widths slightly wider than the ideal. Design columns with
slack: a 16-character string at 8 px per character needs 128 px, not 122.

For the web:

```css
font-family: "Cascadia Mono", Consolas, "Courier New", monospace;
font-size: 13px;
line-height: 1.35;
font-variant-ligatures: none;
```

Disable ligatures: `=>`, `!=` and `--` should not turn into decorative glyphs
in a data tool.

---

## 5. Metrics and spacing

### 5.0 Units: every number is a device-independent pixel

Every `px` in this guide is a **logical unit**, never a physical screen pixel.
WPF calls it a DIP and defines it as 1/96 inch; a CSS `px` is also 1/96 inch.
Other stacks have their own logical unit — WinUI effective pixels, Android
`dp` (1/160 inch), Qt and Flutter logical pixels — and these numbers describe
proportions, not one physical size. The operating system's scale factor turns
the logical unit into device pixels: on the reference machine (2560 × 1440 at
125%) the 48 px header is 60 device pixels and the 1280 × 840 window is
1600 × 1050. That is what keeps the proportions at 100, 125, 150 or 200%: text,
rows and borders keep their relationships, and their physical size follows the
user's scaling setting.

Fixed logical sizes, not window-relative units, are deliberate:

- **Do not size components as a percentage of the window or screen.** A
  bigger window should show *more rows*, not *bigger rows*. Percentage
  heights make a data table show the same twelve rows at every size, which
  defeats a data-first layout.
- **The layout is relative, the components are not.** The name column is `*`,
  the primary table takes the remaining height, the filter caps at 460 px.
  Rows, padding, borders and type are fixed.
- **Column widths are really character counts.** In `Display` mode Cascadia
  Mono 13 is 8 px a character, so `when` 130 ≈ 14 characters (112) + 16 px padding,
  `rating` 144 = 16 + 16, `price` 120 = 13 + 16. On the web, write these as
  `ch` plus padding (`calc(16ch + 16px)`) so they follow the font.
- **A user zoom scales the whole tree, never single values.** In WPF wrap the
  root in a `LayoutTransform`/`ScaleTransform`; on the web set the root font
  size and express metrics in `rem` (13 px base = `1rem`, a 28 px row =
  `2.1538rem`). Keep 1 px borders as `1px` — a hairline should stay one logical
  pixel wide at any zoom. At a fractional scale it may occupy one or two device
  pixels; that is expected. Do not express borders in `rem`, or they become
  thick bars when the user zooms.
- **Declare per-monitor DPI awareness.** Windows only rescales a window moved
  between monitors with different scale factors when the app is per-monitor
  (v2) aware. `cgui-wpf` has no `app.manifest`; add one with
  `<dpiAwareness>PerMonitorV2</dpiAwareness>` rather than rely on the default.
- **Snap to device pixels.** `UseLayoutRounding="True"` and
  `SnapsToDevicePixels="True"` keep 1 px lines crisp at fractional scales
  such as 125% and 150%.

### 5.1 Spacing scale

Use only these values, or sums of them:

```text
2, 4, 6, 8, 10, 12, 14, 18, 24
```

| Situation | Value |
|---|---|
| Window content gutter | 14 px left/right/bottom |
| Header to filter row | 10 px |
| Message line under the filter | min 18 px, 4 px above and below |
| Header to Log card | 14 px |
| Header horizontal padding | 14 px left, 8 px right |
| Gap between header controls | 4 px (tabs), 8–14 px (groups) |
| Card inner cell padding | 8 px horizontal |
| Badge horizontal padding | 6 px |
| Table row height (DataGrid) | 28 px |
| Table header height (DataGrid) | 30 px |
| Hand-made table header strip (`HeadRow`) | ~26 px (5 px top/bottom padding + a ~15.6 px line box) |
| Hand-made table row (`BodyRow`) | content height + 5 px top/bottom (settings rows 4 px) |
| Section heading top margin | 18 px |
| Section heading bottom margin | 8 px |
| Between table and count line | 8 px |
| Between count line and fetch row | 10 px |
| Between fetch row and JOBS heading | 10 px |
| Between JOBS heading and job card | 8 px |

### 5.2 Radii

| Element | Radius |
|---|---|
| Checkbox | 3 px |
| Badge, tooltip, progress bar | 4 px |
| Button, input, combo box, tab, popup | 5 px |
| Card | 6 px |
| Caption buttons / header | 0 px |

No 12–16 px “friendly” cards. The largest radius in the system is 6 px.

### 5.3 Borders

- Every bordered element: **1 px**.
- Focus: **1 px accent**, never a 2 px glow.
- Busy indicator: **2 px** accent line along the top edge of the table.
- Do not use 2 px borders for emphasis. Use colour or contrast.

### 5.4 Elevation

There is no elevation system. A card is a slightly lighter surface with a 1 px
border. A popup is `Panel` with a `BtnLine` border. No `box-shadow`.

If a platform forces a shadow for a native popup, keep it minimal; do not add
shadows to cards or buttons to “match”.

---

## 6. Window shell

### 6.1 Header / title bar

- Height **48 px**, `Panel` background, 1 px `Line` bottom border.
- Entire header is the title bar. Controls that need clicks opt out of the
  drag region.
- Left cluster: **20 × 20** app mark, **9 px** gap, bold lowercase brand,
  **8 px** gap, 11 px `Dim` version, **14 px** gap, then view tabs.
- The app mark is a 20 px rounded square: `Bg` fill, `BtnLine` outline, a
  bold `>_` in `Acc`. It is an icon, not a hero logo:
  never enlarge it in the header or use it as a background watermark.
- The exe's icon (`src/Ssh.App/app.ico`, so the taskbar and Alt+Tab too) is
  the same mark, with `>_` drawn as strokes so it stays sharp at 16 px;
  `pwsh -STA -File src\Ssh.App\app-icon.ps1` draws it again.
- Right cluster: `Log`, `Settings`, identity text (`user@host:port`, `Dim`),
  then minimize / maximize / close.
- Caption buttons: **46 px wide × 48 px high**, transparent, 10 × 10 glyph with
  1 px stroke in `Dim`; hover `BtnBg` + `Bright`; pressed `BtnDown`. They are
  out of the tab order; `Alt+F4` still closes the window.
- Close is the only red caption control: hover `#C42B1C`, pressed `#9F2318`.
  The job cancel button also turns red on hover (7.1); those are the two
  deliberate exceptions to the one-accent rule, and both are red only under
  the pointer. Close follows the platform's close-button convention.
- Caption glyphs: minimize is a 10 px horizontal line; maximize a 10 px square;
  restore two offset squares; close an X. No icon font, no filled icons.
- Maximize inset: 8 px around the root when maximized.

### 6.2 View tabs

- Rectangular pills, not browser tabs: **5 px radius**, 1 px border.
- Inactive: transparent background, `Line` border, `Dim` text.
- Hover: `RowHover` background, `Fg` text.
- Active: `BtnBg` background, `BtnLine` border, `Bright` text.
- Padding **12 × 5**, 4 px between tabs. A session tab uses 4 px on the left,
  so its status mark sits at the edge, and 12 px on the right for the ×.
- The active state is data-driven (`Tag="on"` in the reference), not a sticky
  toggle state. A tab never “stays checked” after the page changes.
- For 2–5 destinations, keep them in the header as pills. Do not add a
  permanent sidebar; it takes horizontal space from the table. A sidebar is
  only justified when there are many top-level sections or nested navigation.

### 6.3 Content

- Outer margins: `14, 0, 14, 14` below the header; the first element adds its
  own top gap (filter row 10 px, Settings status line 10 px, Log card 14 px).
- One vertical stack: filter row, table, count line, action row, section
  heading, secondary card.
- Let the primary table take the remaining height (`*`), not a fixed height.
- Settings and Log replace the content area; the header stays.
- On a narrow window, collapse secondary metadata before shrinking the table.
  Minimum width is **900 px**; test there.
- A column that is blank for a whole view is hidden for that view, not shown
  empty: the 0DAY view drops `rating` and `price` and gives the width to the
  name.

---

## 7. Components

### 7.1 Buttons

**Default**

- Background `BtnBg`, border `BtnLine`, text `Bright`.
- Padding **12 × 5**, radius **5 px**, 1 px border.
- Cursor hand. No icon by default.
- Hover `BtnHover`; pressed `BtnDown`; keyboard focus border `Acc`; disabled
  opacity **0.45** and arrow cursor.

Measured height: about **27 px** (13 px font, roughly 15.6 px line + 2 × 5 px
padding + 2 px borders) — the same as a text input, so a button and a field on
one row line up.

**Small**

- Padding **8 × 1 × 8 × 2**, font **11 px**; measured height about **18 px**.
- Used for `pause`, `Refresh`, `Rebuild`, `Open gui.conf`, `Restore … .bak`,
  `Reload from disk`, and the `✕` that removes a settings key.
- The reference's 18 px is below a comfortable hit target. In a new
  implementation keep the small *look* but give it at least 24 px of height.

**Primary action**

- There is no filled blue primary button. `Fetch`, `Reload` and `Save` use the
  same neutral button. The accent is reserved for focus and state.
- A primary action can be slightly wider (`16 × 5` or `18 × 5`) but not a
  different colour.

**Icon buttons**

The job-row and clear buttons are transparent with a 1 px `Line` outline and
4 px radius; the glyph is `Dim`. Caption buttons are flat, full-height and
borderless (see 6.1). The job-row icons differ only in hover, which says what
the click does:

| Button | Glyph | Size | Hover |
|---|---|---|---|
| Open folder, retry (`Button.Icon`) | 14 × 12 path, 1.2 px stroke | ~28 × 22 | `Acc` glyph, `NewLine` border |
| Cancel job (`Button.Cancel`) | `✕` | ~24 × 20 | `Bad` glyph, `BadLine` border |
| Clear filter (`Button.Clear`) | `✕` | 24 × 24 | `Fg` glyph, `RowHover` fill, `Acc` border |
| Caption buttons | 10 × 10 path, 1 px | 46 × 48 | see 6.1 |

Cancel turning red under the pointer is the one place red marks an in-window
action (besides the window close button): it stops work in progress. It is red
only on hover, like the close button.
Tooltip and accessible name are required on every icon button.

**Clear button**

- 24 × 24, transparent, 1 px `Line` border, 4 px radius, `✕` in `Dim`.
- Hover: `RowHover` background, `Acc` border, `Fg` glyph.
- Sits inside the right edge of the input, 3 px from the edge.

### 7.2 Text inputs

- Background `Input` (darker than the page), 1 px `Line` border, 5 px radius.
- Padding **7 × 5** (about 27 px high); small variant **5 × 2** (about 21 px,
  used inside settings rows).
- Text `Fg`; caret `Fg`; selection `Acc`.
- Placeholder: `Dim`, same 13 px, clipped with `…`; it is a hint, not a label.
- Focus: border `Acc`, no glow, no default focus rectangle.
- Disabled: opacity 0.45.
- Labels sit outside the field in `Dim`, usually to the left (`fetch into`,
  `limit`, `Mb/s`).

### 7.3 Search / filter

- Full-width until 460 px; then leave the rest of the row for status/actions.
- Height comes from padding (about 27 px). The right padding grows to 30 px
  so text never runs under the clear button.
- Clear `✕` appears only when there is text; it clears and leaves the caret in
  the field.
- Debounce typing by **60 ms** before replacing a large row set.
- The stamp to the right (`2884 scanned`) is `Dim`; the action (`Reload`) is a
  normal button at the far right.
- Keyboard: `/` or `Ctrl+F` focuses, `Down` moves to the first row, `Esc`
  clears.

### 7.4 Checkbox

- 14 × 14 well, radius 3, `Input` background, 1 px `Line` border.
- Checked: `Acc` fill and border, white 1.8 px check mark.
- Label to the right, 8 px gap, `Dim` 13 px.
- Focus ring: `Acc` border on the well.
- Cursor hand on the whole label.

### 7.5 Combo box

- Same visual as a text input: `Input`, 1 px `Line`, 5 px radius.
- Editable text area plus a 26 px chevron button on the right.
- Chevron: 8 × 4 stroke `Dim`, hover `Fg`.
- Popup: `Panel`, `BtnLine` border, 5 px radius, 3 px padding, 3 px offset
  below the field, min-width equal to the field.
- Items: padding 8 × 4, 4 px radius; selected `RowSel`; highlighted `BtnBg`.
- No native arrow chrome, no white dropdown.

### 7.6 Cards

- Background `Panel`; 1 px `Line` border; radius **6 px**.
- No inner padding by default when the card contains a table: the table's
  header strip and rows reach the card edge.
- Cards can contain a header strip with `Bg` background, 1 px `Line` bottom
  border, **5 px** vertical padding (about 26 px). Only the DataGrid's header
  is fixed at 30 px; hand-made tables (jobs, settings) use the 26 px strip.
  Pick one per application if you can — see section 14.
- Do not nest cards. If a card needs sections, use section headings and
  dividers, not cards inside cards.
- Do not put a card inside a card to create “depth”.

### 7.7 Data table

This is the most important component.

| Property | Value |
|---|---|
| Card | `Panel`, 1 px `Line`, radius 6 |
| Header strip | `Bg`, 1 px `Line` bottom, height 30 |
| Header text | `Dim`, 13 px, left aligned except numeric columns; `Fg` when sorted or hovered |
| Row height | 28 px |
| Cell padding | 8 px horizontal |
| Separators | 1 px `Line`, horizontal only |
| Vertical grid | none |
| Zebra stripes | none |
| Row background | transparent |
| Hover | `RowHover` |
| Selected | `RowSel`, text stays `Fg` |
| Gone / disabled | opacity 0.45 |
| Cursor | hand on rows |
| Sort arrow | 8 × 4 `Acc` chevron, 1.5 px stroke, 7 px after the header text |
| Scrollbar | 11 px, thumb only |

Column rules:

- First column: date/time, fixed width (reference: 130 px), `Dim`.
- Size: fixed 80 px, right-aligned so units line up.
- Name: flexible (`*`), the only column that grows.
- Rating: fixed 144 px, semantic colour, `Dim` for counts such as
  `6 user reviews` (not a grade).
- Price: fixed 120 px, right-aligned.
- Do not let every column auto-size. Fixed numeric columns are what make the
  table calm.

Selection:

- Extended selection (Ctrl/Shift).
- Selection is a blue-grey plate (`RowSel`), never a saturated blue bar.
- Selected text stays `Fg`; do not switch to white-on-blue.
- The row remains readable when selected; hover is a quieter tint.

Sorting:

- Clicking a header sorts; the active column shows a chevron.
- Default order is newest/largest/best first.
- Blank values sort last in both directions.
- Ties keep the previous stable order.

### 7.8 Badges

- Inline, immediately after the name, never in a separate column.
- 1 px border, 4 px radius, padding **6 × 0 × 6 × 1**.
- Font **11 px**; margin right **6 px**.
- Text is lowercase and short (`new`, `have`, `watch`, `gone`, `incomplete`,
  `arc`). The archive badge reads `arc`, not `archive`.
- **Neutral badge** — the default, for plain facts such as a file count
  (`26F`): transparent, 1 px `Line` border, `Dim` text. It is the most common
  badge in the 0DAY view.
- Filled tints only for persistent categories: `arc`, `have`, `watch`.
- Transparent + coloured border for transient conditions: `new`, `incomplete`,
  `gone`.
- A badge is a label, not a button — except `have`, which opens a menu. If a
  badge is clickable, keep the badge look and give it a hover border, not a
  button fill.
- Hidden badges take no space.
- Order after the name: neutral/state badges first, then `watch`, then `have`.
- The name gives way (with `…`) before the badges do: badges keep their width.

### 7.9 Status text and inline messages

- Error: `Bad`, full sentence, wraps.
- Warning: `Warn`.
- Success: `Ok`.
- Running: `Acc`.
- Metadata/count: `Dim`.
- A watch notice is `WatchFg` and clickable; it is not a toast. It sits at the
  right of the message line under the filter, errors at the left.
- Do not stack toasts in a corner. Put the message where the action is, or in
  the log.
- Do not use a red or amber fill for a message block; the surface stays normal
  and only the text changes colour.
- One-line status areas have a minimum height (reference: 18–28 px) so the
  layout does not jump when a message appears.

### 7.10 Progress

- Height **14 px**, track `Input`, 1 px `Line`, radius 4.
- Fill `Acc`, square inside the rounded track.
- No percentage text inside the bar; put `42%`, counts, speed and ETA in
  adjacent columns.
- Indeterminate/busy: a **2 px** accent bar travelling along the top edge of
  the table. Start it only while work is running; stop it when idle.

### 7.11 Scrollbars

- Width/height **11 px**; transparent track; no arrows; no page buttons.
- Thumb `Thumb`, 3 px radius, 2 px inset.
- Hover/drag `ThumbHover`.
- Minimum thumb length **56 px** even with tens of thousands of rows.
- Hide the horizontal scrollbar in a table that is designed to fit; let the
  flexible name column absorb the width.

### 7.12 Menus and tooltips

**Menus**

- `Panel` background, `BtnLine` border, 5 px radius, 3 px padding, 13 px text,
  no drop shadow.
- Item padding 10 × 4, 4 px radius.
- Highlight `BtnBg`. Context-menu items have no selected state (combo-box
  items do: `RowSel`).
- Shortcut/gesture text on the right in `Dim`, at least 28 px from the label.
- Items that quote a value use typographic quotes: `Filter “Trailmakers…”`.
- An item that does not apply is collapsed, not disabled and not relabelled.
- No icons unless they add meaning; text first.

**Tooltips**

- `Panel` background, `BtnLine` border, 4 px radius, padding 8 × 4.
- Font 12 px, `Fg`.
- Short, lowercase or sentence case; one or two lines. No drop shadow.
- Every icon-only control gets a tooltip and an accessible name.

### 7.13 Log page

- One full-width card, `Panel`, 1 px `Line`, radius 6.
- 14 px below the header; read-only text area, 12 px, `NoWrap`, padding
  10 × 8, transparent background, no inner border; horizontal scrolling on.
- Selectable and copyable; `Ctrl+A`/`Ctrl+C` work.
- One colour: every line is `Fg`. Structure comes from aligned columns — time
  (`HH:mm:ss.fff`), stage (`start`, `cache`, `ssh`, `refresh`, `job`), then
  the message — not from colour. If a port wants coloured stages, use `Dim`
  for the stage and `Bad` for errors only; the reference does not do this.
- Keep the header and `Esc` back to the table.

### 7.14 Settings page

- Same header; content in a scroll viewer.
- Section eyebrows in `H2`: 12 px, `Dim`, uppercase, 18 px above / 8 px below.
- One card per section; no nested cards.
- Settings tables are hand-made: the 26 px header strip and content-height
  rows with 4 px vertical padding (about 30 px with a text field, 26 px with a
  checkbox, 35 px with a combo box, more when a note wraps). They are not
  28 px.
- Columns: key 220, value flexible, source 170, note 280, action 70. Fixed
  widths keep the source/note columns from jumping as values change.
- Key `Fg` 13 px; source `Dim` 11 px (`gui.conf:26`, `default`); note 11 px
  `Warn`, wrapping; the action column holds a small `✕` button.
- Long tables are grouped by an `H3` sub-heading inside the card (`SSH`,
  `Destination / transfer`, `Verification`, `Output`). Indent it 8 px like the
  cells.
- A list without columns (the watch list) has no header strip.
- Source and shadow values are visible, never hidden behind a tooltip.
- Save actions sit in a right-aligned row under the card; the status text is
  `Small`/`Dim` and wraps.
- Destructive actions (`Delete cache`, `Prune now`) are neutral buttons, not
  red. Red is for errors, not for “this might be dangerous”. Confirm natively.

### 7.15 Job / queue row

- Section heading `JOBS` (12 px, `Dim`, uppercase) with a small `pause` button
  and optional amber pause reason.
- Card max height **236 px**; 26 px header strip; rows are about 42 px (a
  two-line release cell plus 5 px padding above and below), not 28 px.
- Columns: `#` 60, `state` 100, `progress` 180, `files` 80, `speed` 190,
  `eta` 110, `release` `*`, action 48.
- State colours: queued `Dim`, running `Acc`, extracting `Warn`, done `Ok`,
  failed `Bad`, cancelled `Warn`.
- Right-click on the release cell gives the job menu (copy output, open log);
  the tooltip is the job's own output.
- Release cell: name in `Bright` on the first line, sub-line in 11 px `Dim`.
- Action slot holds exactly one of cancel `✕`, open folder, retry `↻`.
- Progress is a 14 px bar, no text inside; the numbers live in the columns.

### 7.16 Empty, loading and error states

- Empty: a single `Dim` sentence inside the card or content area. No giant
  icon, no illustration, no call-to-action card.
- Loading: keep the previous content if possible; show the 2 px busy line at
  the top of the table. Do not replace the table with a spinner.
- Error: `Bad` inline text near the action; if the whole page cannot load,
  show a compact `Bad` message and a normal `Reload` button.
- Disabled: opacity 0.45; never lower than 0.4, or text becomes unreadable.

---

## 8. Interaction and motion

| Interaction | Behaviour |
|---|---|
| Hover | instant colour change; 80–120 ms transition is acceptable on the web, none in WPF |
| Press | darker fill (`BtnDown`); no scale/bounce |
| Focus | 1 px `Acc` border; never remove it without a replacement |
| Selection | `RowSel`; no animation |
| Busy | 2 px `Acc` line: a 180 px segment sweeping the table top every 1.1 s; no spinner |
| Hover delay for long names | 0.7 s before scrolling |
| Name scroll speed | 60 px/s; 1 s pause at the end; reverse; stop when the mouse leaves |
| Filter debounce | 60 ms |
| Toast | do not use; inline messages and the Log |
| Page transition | none; content swaps instantly |
| Reduced motion | disable the busy animation and every motion that starts by itself when the platform asks; a long name's hover scroll stays, because the user starts it by resting the pointer and it stops when they move away (Remote Desktop sessions often turn animations off; section 14) |

In this application the long-name scroll runs on a truncated tab pill's title
(16.1): the title is clipped to the pill's 40–120 px title width and moves as a
translation, with no `…` while it moves. A title that fits never moves. The
pointer resting on the pill starts it; leaving, pressing or dragging stops it;
the pill's width or title changing stops it.

Keyboard is a first-class input:

- `/` or `Ctrl+F` focuses the filter.
- `Down` from the filter moves into the first row.
- `Enter` on the table performs the primary action for the selection.
- `I` opens the detail view (`.nfo` in the reference).
- `Ctrl+C` copies selected names.
- `Esc` clears the filter, drops the selection, closes the viewer, or returns
  from Log/Settings.
- `F5` reloads.
- No key deletes or rebuilds. Destructive actions require a click and a native
  confirmation, with **No** as the default button.

### 8.1 Accessibility
- **Contrast:** every text pair on `Bg` and `Panel` passes WCAG AA. Three
  pairs on a selected row (`RowSel`) do not, and several control outlines are
  below 3:1 — see section 3.5. Re-check any new pair before shipping.
- **Focus:** every keyboard-focusable control needs a visible 1 px `Acc` focus
  border. Do not remove it. Do not rely on hover alone. (The reference's
  job-row icons and filter clear button currently have none; section 14.)
- **Keyboard:** the primary workflow must be possible without a mouse: filter,
  move to rows, select, act, open detail, go back. Preserve the shortcuts in
  section 8 where they make sense.
- **Names:** icon-only buttons need a tooltip and an accessible name. A badge
  that is clickable needs an accessible name describing the action, not just
  the word “have”. (The reference sets `AutomationProperties.Name` only on the
  clear-filter button; section 14.)
- **Status:** every colour-coded state also has text (`failed`, `done`,
  `watch`, `gone`). Do not rely on hue alone.
- **Live regions:** every message line is `Polite`: the connection line, the
  drawer, settings, both sheets and the status line. Announce a changed,
  non-empty message once; never announce terminal output or routine status.
- **Targets:** icon buttons at least 24 × 24 (the reference's job-row icons are
  20–22 px high; section 14); caption buttons 46 × 48; data rows 28 px high;
  checkbox 14 px plus its full text label as the hit area.
- **Type:** 13 px is the minimum for body text. Reserve 11 px for badges,
  metadata and version strings, never for a paragraph.
- **Motion:** respect reduced-motion settings; stop the busy line and every
  motion that starts by itself when the platform asks. A hover scroll the user
  starts and stops stays. No flashing.
- **Screen readers:** keep table semantics (header cells, row/cell roles),
  label inputs, and avoid replacing real controls with styled `div`s that have
  no role. (The reference disables the main table's automation peer for
  scrolling performance; section 14.)

---

## 9. Layout recipes

### 9.1 List / dashboard

```text
header
filter row (input, stamp, reload)
primary card (table, fills remaining height)
count line
action row (destination, options, primary button)
section heading + secondary card (jobs)
```

Use this for any “many records, act on a selection” screen.

### 9.2 Settings

```text
header
scroll area
  status line
  section eyebrow
  card (table)
  action row
  section eyebrow
  card (table)
  action row
  problems section (only when present)
```

### 9.3 Log / detail

```text
header
full-height card with a read-only text surface
```

### 9.4 Empty first run

```text
header
filter row
card with one Dim sentence: “nothing here yet”
action row
```

Do not add a hero, illustration or onboarding carousel.

---

## 10. Porting the system

### 10.1 What to copy

Copy these decisions:

- the exact neutral ramp and semantic hues;
- monospace 13 px base;
- 48 px header, 14 px gutter, 28 px data rows, 30 px data-table header;
- 1 px borders, 5/6 px radii, no shadows;
- one accent used for focus/active/state;
- neutral buttons, semantic badges;
- lowercase labels, Title Case actions;
- compact, data-first hierarchy.

Do not copy WPF control templates into another stack. Recreate the visual
result with the platform's own controls.

### 10.2 Web starter

```css
* { box-sizing: border-box; }

html, body {
  margin: 0;
  height: 100%;
  background: var(--bg);
  color: var(--fg);
  font: 13px/1.35 "Cascadia Mono", Consolas, "Courier New", monospace;
  font-variant-ligatures: none;
}

.app {
  display: flex;
  flex-direction: column;
  height: 100%;
}

.header {
  height: 48px;
  flex: 0 0 48px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 0 8px 0 14px;
  background: var(--panel);
  border-bottom: 1px solid var(--line);
}

.content {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 10px 14px 14px;
}

.card {
  background: var(--panel);
  border: 1px solid var(--line);
  border-radius: 6px;
  overflow: hidden;
}

.button {
  appearance: none;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-height: 27px;
  padding: 5px 12px;
  border: 1px solid var(--btn-line);
  border-radius: 5px;
  background: var(--btn-bg);
  color: var(--bright);
  font: inherit;
  line-height: 1.2;
  cursor: pointer;
}

.button:hover { background: var(--btn-hover); }
.button:active { background: var(--btn-down); }
.button:focus-visible { outline: 1px solid var(--acc); outline-offset: -2px; }
.button:disabled { opacity: .45; cursor: default; }

.input {
  min-height: 27px;
  padding: 5px 7px;
  border: 1px solid var(--line);
  border-radius: 5px;
  background: var(--input);
  color: var(--fg);
  font: inherit;
  line-height: 1.2;
  caret-color: var(--fg);
}

.input::placeholder { color: var(--dim); }
.input:focus { outline: none; border-color: var(--acc); }

.table {
  width: 100%;
  border-collapse: collapse;
  table-layout: fixed;
}

.table thead th {
  height: 30px;
  padding: 0 8px;
  background: var(--bg);
  border-bottom: 1px solid var(--line);
  color: var(--dim);
  font-weight: 400;
  text-align: left;
}

.table tbody td {
  height: 28px;
  padding: 0 8px;
  border-bottom: 1px solid var(--line);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.table tbody tr:hover { background: var(--row-hover); }
.table tbody tr[aria-selected="true"] { background: var(--row-sel); }

.badge {
  display: inline-flex;
  align-items: center;
  height: 18px;
  padding: 0 6px 1px;
  margin-left: 6px;
  line-height: 1;
  border: 1px solid var(--line);
  border-radius: 4px;
  font-size: 11px;
  color: var(--dim);
}

.badge.new { border-color: var(--new-line); color: var(--acc); }
.badge.incomplete { border-color: var(--warn-line); color: var(--warn); }
.badge.gone { border-color: var(--bad-line); color: var(--bad); }
.badge.archive { background: var(--arc-bg); border-color: var(--arc-line); color: var(--arc-fg); }
.badge.have { background: var(--have-bg); border-color: var(--have-line); color: var(--have-fg); }
.badge.watch { background: var(--watch-bg); border-color: var(--watch-line); color: var(--watch-fg); }

::-webkit-scrollbar { width: 11px; height: 11px; }
::-webkit-scrollbar-track { background: transparent; }
::-webkit-scrollbar-thumb {
  background: var(--thumb);
  border: 2px solid transparent;
  border-radius: 3px;
  background-clip: padding-box;
}
::-webkit-scrollbar-thumb:hover {
  background-color: var(--thumb-hover);
  background-clip: padding-box;
}

@media (prefers-reduced-motion: reduce) {
  *, *::before, *::after { animation-duration: .01ms !important; transition-duration: .01ms !important; }
}
```

The starter is written in `px` to match the tables. If the app needs user
zoom, convert the same numbers to `rem` at a 13 px base as described in
section 5.0; do not mix the two systems.

For a frameless desktop web app, add a drag region on the header
(`-webkit-app-region: drag`) and mark every button/input
`-webkit-app-region: no-drag`. Do not hide the native title bar in a plain
browser tab.

### 10.3 WPF mapping

| Guide concept | WPF key / setting |
|---|---|
| Canvas | `Window.Background="{StaticResource Bg}"` |
| Card | `local:Card` with `Panel`, `Line`, 1 px, radius 6 |
| Hand-made table header strip | `HeadRow` |
| Hand-made table body row | `BodyRow` |
| DataGrid header | `DataGridColumnHeader` style, `ColumnHeaderHeight="30"` |
| Button | `Style="{StaticResource {x:Type Button}}"` |
| Small button | `Button.Small` |
| Tab | `Tab`, active `Tag="on"` |
| Text input | `Style="{StaticResource {x:Type TextBox}}"` |
| Placeholder | `Tag` on the `TextBox` |
| Checkbox | default `CheckBox` style |
| Combo box | default `ComboBox` style |
| Table | `Style="{StaticResource {x:Type DataGrid}}"` |
| Table row | `Style="{StaticResource {x:Type DataGridRow}}"` |
| Table cell | `Style="{StaticResource {x:Type DataGridCell}}"` |
| Badge | `Badge`, `Badge.Watch`, `Badge.Have` |
| Tooltip | default `ToolTip` style |
| Scrollbar | default `ScrollBar` style |
| Progress | default `ProgressBar` style |
| Window chrome | `WindowChrome CaptionHeight="42" ResizeBorderThickness="6"` |
| Font | `FontFamily="{StaticResource Mono}" FontSize="13"` |
| Pixel alignment | `UseLayoutRounding="True"` and `SnapsToDevicePixels="True"` |
| Text rendering | `TextOptions.TextFormattingMode="Display"` |

### 10.4 Other stacks

- **Qt**: set a dark `QPalette`; use `QFrame` + `QSS` for cards; `QTableView`
  row height 28, header 30; `setShowGrid(false)` and draw a 1 px bottom border
  in the delegate; set the app font to Cascadia Mono 13.
- **Flutter**: `ThemeData.dark` with `scaffoldBackgroundColor: Bg`,
  `cardColor: Panel`, `dividerColor: Line`; `DataTable` row height 28; card
  `RoundedRectangleBorder(radius: 6)`; text theme with a monospace family.
- **WinUI / MAUI**: same tokens; use `Border` with 1 px stroke and radius 6;
  `ListView` item height 28; `NavigationView` is too heavy — use a custom
  48 px header and pill buttons.
- **TUI**: the palette survives, but drop the 1 px borders; use spaces and
  dim/bright attributes; keep the semantic colours and the 28-row rhythm.

---

## 11. Do and don't

### Do

- Use `Bg` for the window and `Panel` for cards.
- Use 1 px `Line` borders to define structure.
- Use one accent, and only for focus/active/running/new/progress.
- Use monospace throughout: 13 px body, 11/12 px metadata and log.
- Right-align numeric columns.
- Keep data-table rows 28 px and headers 30 px; hand-made tables use their
  content height.
- Put badges inline after the name.
- Use text + colour for every state.
- Keep buttons neutral; make the action obvious by position and label.
- Use native confirmation dialogs.
- Test at 900 × 520 and at 100%/125%/150% DPI.
- Keep the log copyable and selectable.

### Don't

- Don't fill buttons with accent blue.
- Don't use gradients, glass, blur, neon glows or drop shadows.
- Don't use 12–16 px card radii.
- Don't use 18–32 px headings.
- Don't use multiple font families.
- Don't use zebra stripes or vertical grid lines.
- Don't use colour alone to distinguish a state.
- Don't put a badge in its own table column.
- Don't use toasts for errors that belong next to the action.
- Don't animate page transitions or hover states beyond a colour change.
- Don't make destructive buttons red; red means failure, not danger.
- Don't hide focus outlines.
- Don't use pure black (`#000`) or pure white text for body copy.
- Don't let a table auto-size every column; fix the numeric columns.

---

## 12. New-project checklist

- [ ] Dark neutral canvas `#14161A`; card `#1B1E24`; border `#2B303A`.
- [ ] One accent `#6EA8FE`, used for focus/active/state only.
- [ ] Monospace 13 px; 11/12 px for metadata and the log.
- [ ] 48 px header; 14 px content gutter.
- [ ] 1 px borders; 5/6 px radii; no shadows.
- [ ] 28 px data rows; 30 px data-table headers; 8 px cell padding.
- [ ] Neutral buttons; semantic badges; text labels on every badge.
- [ ] Lowercase labels; Title Case actions; uppercase only section eyebrows.
- [ ] Custom title bar with 46 × 48 caption buttons; close red on hover only.
- [ ] Slim 11 px scrollbars with a 56 px minimum thumb.
- [ ] Focus ring 1 px `Acc`; keyboard paths for the primary actions.
- [ ] Inline errors; no toast stack.
- [ ] Empty states are one quiet sentence.
- [ ] Test at the minimum window size and high DPI.
- [ ] Re-check contrast with the table in section 3.5.

---

## 13. Reference values at a glance

```text
Window          1280 × 840 default, 900 × 520 minimum
Header          48 px, Panel, 1 px Line bottom
Caption         42 px drag area, 6 px resize border, 46 × 48 buttons
Content gutter  14 px
Font            Cascadia Mono / Consolas / Courier New, 13 px
Sizes           13 body, 12 section/log/tooltip, 11 small/badge/version
Units           logical px, scaled by the OS; 1/96 in in WPF/CSS, platform-defined elsewhere; never device px
Table           DataGrid 30 px header, 28 px rows; hand-made 26 px header, content rows; 8 px cell padding
Card            Panel, 1 px Line, 6 px radius
Button          BtnBg, 1 px BtnLine, 5 px radius, 12 × 5 padding, ~27 px high
Small button    11 px, 8 × 1 × 8 × 2 padding, ~18 px high (use ≥ 24 in new apps)
Input           Input, 1 px FieldLine, 5 px radius, 7 × 5 padding, ~27 px high
Badge           11 px, 1 px border, 4 px radius, 6 px horizontal padding
Checkbox        14 px, 3 px radius
Progress        14 px high, 4 px radius, Acc fill
Scrollbar       11 px, 3 px thumb, 56 px minimum
Section H2      12 px Dim, 18 px above / 8 px below
Busy line       2 px Acc, 180 px segment, 1.1 s sweep along the table top
Motion          no page transitions; 60 ms filter debounce; 0.7 s marquee delay
```

---

## 14. Known deviations in the reference

Places where `cgui-wpf` (build `v1.0beta1-fcf6bf0`, checked 2026-11-18) does
not follow this guide. A new application follows the guide; these are the
reference's to fix.

| # | Where | What the app does | What the guide asks |
|---|---|---|---|
| 1 | Neutral badge on a selected row | `Line` border on `RowSel` is 1.00:1 — the `26F` badge outline vanishes | use a `Dim` border (4.28:1) and `Fg` text (9.54:1); `BtnLine` (1.36:1) and a `Panel` fill (1.26:1) do not fix it |
| 2 | Selected row text | `Dim`, `Bad` and `OkMuted` fall to 3.8–4.4:1 on `RowSel` | keep ≥ 4.5:1: lighten `RowSel` text one step, or darken `RowSel` |
| 3 | Unchecked checkbox | `Input` well with `Line` border, 1.43:1 — hard to see | border `Dim` (6.1:1 on `Input`); `BtnLine` is only 1.94:1 and still fails 3:1 |
| 4 | Lowercase actions | `pause`/`resume`, `remove`, `search the box for this` | Title Case: `Pause`, `Remove`, `Search the box for this` |
| 5 | Watch list `remove` | default-size button (rows ~39 px) | small button, like every other per-row action |
| 6 | `H3` group labels in the cfetch.conf card | flush against the card edge (0 px) | 8 px indent, aligned with the cells (`SSH`, `Destination / transfer`, `Verification`, `Output`) |
| 7 | Header strips | DataGrid 30 px, hand-made tables ~26 px | pick one height per app (7.6); the reference mixes two |
| 8 | Empty job list | header strip only, nothing below | one `Dim` sentence: `no jobs yet` |
| 9 | Settings notes | informational notes (`empty = sha256`) in `Warn` | `Dim` for notes, `Warn` only for a real warning |
| 10 | Reduced motion | marquee and busy bar always animate | stop both when Windows' “show animations” is off (`SystemParameters.ClientAreaAnimation`) |
| 11 | DPI | no `app.manifest`; the built exe is System DPI aware (measured), so it is bitmap-scaled when moved to a different-scale monitor | declare `PerMonitorV2` |
| 12 | Small buttons | ~18 px high | ≥ 24 px hit target |
| 13 | Settings status line (`SMsg`) | no colour of its own (`Fg`) whatever the message | `Bad` for errors, `Ok` for success, `Dim` otherwise |
| 14 | Job-row icon buttons | open/retry ~28 × 22, cancel ~24 × 20 | ≥ 24 × 24 hit target |
| 15 | Focus on job-row icons and filter clear | `FocusVisualStyle` is null and there is no focus trigger | 1 px `Acc` focus border like other buttons |
| 16 | Screen-reader table access | `QuietDataGrid`/`QuietItemsControl` return null automation peers | keep table semantics; see 8.1 |
| 17 | Icon-button names | job icons and caption buttons do not set `AutomationProperties.Name` (the clear button does) | set an accessible name on every icon-only button |

---

## 15. ssh addendum (this application)

Deliberate departures from this guide for a terminal client. Everything else
follows sections 1–13.

| # | Area | Decision |
|---|---|---|
| 1 | Terminal keys | Inside the terminal every key goes to the remote, including `Esc`, `Ctrl+C`, `/`, `F5` and `Alt+…`. Copy is at once, as SecureCRT: a double-click or `Shift`+click copies a word, a drag what it selected, `Ctrl+Shift+C` the selection; a right press with the marked text still on screen copies it and clears the marker, and the next press pastes; paste is a plain right-click (by default), `Shift`+right-click, `Ctrl+Shift+V` or `Shift+Insert`, bracketed when the remote asked for it, and a multi-line paste opens the paste box (16.7). |
| 2 | Terminal colours | The ANSI palette from section 3.8, not design tokens; 256-colour and 24-bit escapes pass through unchanged. |
| 3 | Tab pills | Header pills per 6.2 with a state word (`connecting`, `asks`, `retrying`, `closed`, `failed`); a tab linked to a saved session shows its name before it connects, and `new` is only for an empty tab; names shrink with `…`; the trailing `+` is an action, not a view. Colour reinforces the word, never replaces it. A pill title shrinks evenly with the strip from 120 px to 40 px and a truncated one scrolls on hover (8); past the 40 px floor the strip scrolls sideways with no scroll bar (wheel and scroll-into-view only) and `+` stays visible. A pill can be dragged to reorder; the others slide aside in 150 ms (none with reduced motion). A connected SSH tab has a 10 px status mark 4 px from the pill's left edge and 4 px before its title: an `Ok` checkmark while quiet, an `Acc` exclamation point when the tab is not active and remote output reached its normal screen. The shapes and colours say the state without depending on hue. |
| 4 | Questions | Asked in the header bar over the tab pills (16.5), never in a system dialog, with **Cancel** as the default. The one native dialog is the unknown host-key prompt, Yes/No with **No** as the default. Changed host keys never prompt. |
| 5 | Status line | 11 px `Dim`; a disconnected reason is `Bad` when it is a failure and `Dim` for a normal close; `Warn` while a forward failed or a variable was refused. Warnings come first, the fingerprint is short, and the full line is the tooltip/UI Automation `HelpText`; it stays one row with `…` on screen. |
| 6 | Busy line | The 2 px `Acc` sweep sits in the terminal card above the native terminal window (WPF cannot draw over the HWND) and is disabled when `SystemParameters.ClientAreaAnimation` is false; the terminal cursor is made steady with it. |
| 7 | Terminal content | The terminal (the Windows Terminal control) is its own surface, painted `#000000`, and is never given a design token or a light theme. Messages fkshh writes into it (`[connection lost: …]`) are plain text in brackets. |
| 8 | Font | The interface font may be another installed monospace family from the settings card (16.4); the terminal font is chosen separately, per connection or by default. |
| 9 | Tab font | The tab pills' titles are the one place that is not monospace: a narrow proportional font (`tabFont`, Bahnschrift Condensed by default, from every installed family) fits more of a title in a shrinking pill. The rest of a pill (badge, ×) stays in the interface font. |

---

## 16. The screens of this application

### 16.1 Header

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ [▣] ssh [▾] [bmr@nas] [pi · closed] [new] [+]     [Settings] [Sessions]  – □ × │
└──────────────────────────────────────────────────────────────────────────────┘
```

A **notice** in the header bar has its text and one Title Case action, no
Cancel; Escape and the action both dismiss it (the RDP clipboard note and the
crash report note). Questions keep Cancel. A keyboard-interactive question
reads `<tab> asks: <prompt>` with a hidden 150 px answer field, **Send**, the
default (Enter); Cancel or Escape refuses; the field has the focus when it
appears, and is cleared and collapsed whenever the bar closes.

The `▾` button left of the strip is the window's one tab menu (7.12); it acts
on the active tab, is in the header's Tab order, and Escape closes it and
returns the keyboard to the terminal. Its items, only those that apply:
`Copy`, `Paste`, `Select All`, `Find…`, `Forwards…` (a connected SSH tab),
`Reset Screen and Scrollback`, `Duplicate Tab`, `Close Tab`. `Settings` and `Sessions` are header
pills (6.2) in the fixed right cluster,
before the caption buttons; the one whose page is shown is the active pill,
and then no tab pill is. The `>_ ssh` corner is the drawer's button: it shows
`v261129.1` for a stamped release, or `dev 413628f` for an ordinary build
(DESIGNGUIDE 16.1); `RowHover` on hover and the pill border (`BtnLine`) while
the drawer is open; a double-click on it does not maximize the window. Tab
pills shrink before
they clip: every title is at most 120 px and shrinks evenly with the strip
down to 40 px, then the strip scrolls sideways (the wheel over it, the
selected pill brought into view, no scroll bar drawn) and `+` stays pinned
after the visible pills. A truncated title scrolls back and forth on hover
(8): 0.7 s delay, 60 px/s, a 1 s pause at each end, stopping at once when the
pointer leaves or the pill is pressed; it has no `…` while it moves, and a
title that fits never moves. It scrolls with Windows' animation effects on or
off (8: it is the user's own motion), and the pill has no tooltip. A
connected SSH tab shows a 10 px status mark 4 px from the pill's left edge and
4 px before its title: an `Ok` checkmark while quiet, and an `Acc` exclamation
point while the tab is not active and the remote has printed on its normal
screen. Text the app writes
itself and a full-screen program's redraws do not count; the tab being active
clears it.
A linked tab's name is there before it connects; `asks` (a field is waiting)
and `retrying` (the reconnect timer) join `connecting`, `closed` and `failed`
in the state word. At 900 × 520 everything fits.

```
│ [▣] ssh  [bmr@nas ×] [pi · closed ×] [new ×] [+] │
```

### 16.2 The connect screen

A tab that is not connected shows the connection form alone, at full width; the
saved sessions are the drawer's (16.3).

```
┌─ card ────────────────────────────────────────────────────────────────────┐
│ new connection                                                            │
│ CONNECTION                                                                │
│ protocol    [ ssh ▾ ]                                                     │
│ host        [ nas.lan                     ▾ ]  port  [ 22 ]               │
│ user        [ bmr                            ]                            │
│ if empty    [ Windows user (bmr) ▾ ]                                      │
│ AUTHENTICATION                                                            │
│ method      [ key ▾ ]                                                     │
│ key         [ default                 ▾ ] [Browse…]                       │
│ TERMINAL                                                                  │
│ type        [ xterm-256color ▾ ]                                          │
│ font        [ default ▾ ]                    size  [   ]                  │
│ SAVED SESSION                                                             │
│ name        [ nas                            ]                            │
│ folder      [ home                         ▾ ]  [x] connect at startup    │
│ [Show Advanced]                                                           │
│ [ Connect ] [Save] [Save & Connect]                                       │
│ message line                                                              │
└───────────────────────────────────────────────────────────────────────────┘
```

- **The form** is sections under H2 eyebrows (`SectionHeading`: 12 px `Dim`,
  uppercase, 18 px above / 8 px below), one row per field, every label in one
  128 px column (`FormLabel`), values flexible up to 720 px. Only two rows
  pair fields: host with port, font with size. Short choices (method, type,
  compression) are 160 px; names, hosts, paths and multi-line fields take the
  full width. Checkboxes sit in the value column. Labels lowercase (`host`,
  `if empty`), actions Title Case (`Show Advanced`, `Save & Connect`). Fields
  that do not apply are hidden, not disabled: the password row for key auth,
  the key row for password and Kerberos; the `Dim` note under the password
  only when a password is saved.
- **Show Advanced** reveals three more sections: `NETWORK` (`keepalive`, a
  64 px field and a `Dim` hint of the default, `empty: 30 s`; `compression`, a
  combo whose first item names the default, `default (off)`; `proxy`, `proxy
  password`, `jump host`), `FORWARDING` (`forwards`, a multi-line field of at
  least three lines, with each valid line's sentence in `Dim` just under it
  and the `exposed beyond this machine: …` warning `Warn` below that; `X11
  display`; `forward agent` (then `every key in the
agent`, enabled only with it, and both only while Settings' **Allow agent
forwarding** is on — the disabled form says `agent forwarding is off in
Settings`); `delegate kerberos
  ticket`) and `ENVIRONMENT` (`variables`, multi-line). The button reads
  `Hide Advanced` while they show.
- **The actions and the message line are pinned** under the fields, above a
  1 px `Line` rule: the fields scroll, `Connect` is always in view, even at
  900 × 520. `Connect` is the primary action: the neutral button, wider
  (`18 × 5`, 7.1).
- **Fields and buttons are one height** (about 27 px): the text box and
  password box templates host just a `ScrollContentPresenter`, because the
  stock `ScrollViewer` template reserves a row for its hidden scroll bar.
- **The message line** under the buttons is 7.9: one sentence, `Bad` for an
  error, `Warn` for a question (`login as: enter the user name`).

### 16.3 The drawer

`>_ ssh` or `Ctrl+Shift+O` slides the saved sessions out of the left edge of the
content area, over the session: a popup 300 px wide and as tall as the content
area, `Panel`, with a 1 px `Line` on its right edge. It slides in over 150 ms,
ease-out, and back out over 150 ms, ease-in (both at once with Windows'
animations off; out at once when the window moves, resizes, minimizes or is
left), and puts the keyboard in its filter. A folder's rename field is slim
(the row's 28 px, 2 px inset), its text exactly where the name was; only the
field's own focus border shows.

```
┌ saved sessions ────────────┐
│ [ filter               ]   │
│ scratch                    │  sessions without a folder first
│ ▾ home                  2  │  folder header: chevron, name, count
│   nas                   ⚡  │  ⚡ connects at startup
│   pi                       │
│ ▸ work                  5  │
│ ▾ empty-one             0  │  an empty folder persists
│                            │
│ message line               │  Bad for errors, Warn for questions
│ [New Session] [New Folder] │
│ [Import…] [Export…]     ⚙  │  ⚙ = Settings
└────────────────────────────┘
```

- **Rows** are 28 px, `RowHover` on hover, the selected row `RowSel`; sessions
  in a folder indent 16 px under their header. The label is an H2 eyebrow
  (`SectionHeading`); the filter is 7.3.
- **The message line** is 7.9 under the tree; a question puts its action button
  and `Cancel` to its right, `Cancel` the default (Escape too).
- **The footer:** `New Session` on the left; the drawer's own actions on the
  right (`New Folder`, `Import…`, `Export…`, `⚙` for Settings).
- **The row menu** is 7.12, opened by right-click, the Menu key or
  `Shift+F10`; the drawer asks its questions in the message line, never in a
  system dialog. A session's `Move to` is a submenu of `no folder` and the
  folders; a folder's menu is `Rename` and `Delete Folder`. Menus name their
  shortcuts on the right: `Edit` `F2`, `Delete` `Del`, the pill's `Close Tab`
  `Ctrl+Shift+W`.
- **In place:** `New Folder` opens a name field at the top of the tree; a
  folder's `Rename`/`F2` turns its name into a field in the row (Enter saves,
  Escape cancels). Both are ordinary text fields (7.2), one row tall.
- **The drag:** a session row dragged past Windows' drag distance becomes a
  ghost under the pointer — the row's name in a `RowSel` box with a `BtnLine`
  border (`DrawerDragGhost`). A `⤒ no folder` bar (`DrawerNoFolderBar`: `Input`
  fill, `BtnLine` border, 5 px radius) covers the filter while the drag lasts.
  Exactly one target is lit `RowSel`: the folder header the drop would move the
  session to, or the bar when the drop would take it out of its folder; rows
  lose their hover and selection colours meanwhile, so nothing else can be
  read as a target. Within 40 px of the tree's top or bottom edge the tree
  scrolls a row at a time, from a row every 150 ms at the zone's inner edge
  to every 40 ms against the edge. The gesture moves nothing until the drop.
- **Import… and Export…** close the drawer and open a **sheet** over the whole
  content area: `Panel`, a 1 px `Line` border, 16 px padding. Not
  light-dismissed — only `Cancel`, Escape outside a field, or finishing closes
  it — and it follows the window when it moves or resizes. `Import` shows
  `IMPORT FROM [source ▾]` (and `Browse…` for a file source), a card of the
  table rules (7.7) with a 32 px checkbox column, folder and auth columns and
  a flexible notes column (`Warn` for what is left behind, `Bad` for
  refusals), then a folder field, `Cancel` and `Import N sessions`; a file
  with passwords adds `[x] import saved passwords  passphrase [••••]`.
  `Export` shows `EXPORT`, a card with a checkbox per session (all ticked) and
  a notes column, `[ ] include saved passwords` (which shows
  `passphrase [••••]  again [••••]`), a `Dim` line saying what the file holds,
  then the message, `Cancel` and `Export N sessions…`.

### 16.4 The settings card

A card at the content area's top-left (its own popup, the size of its content or
the area, whichever is shorter), one 128 px label column and one 430 px value
column in five sections under H2 eyebrows: `FONTS AND TABS` (`interface font`,
`terminal font` with `size`, `tab title` (`user@host`, `user@name`, `name`,
`host`), `tab font` with `width` (`normal`, `semi-condensed`, `condensed`)),
`CONNECTION` (`keepalive` with a `Dim` `seconds, 0 off`, `compression`),
`COPY AND PASTE` (`word delimiters` and its `Default`, `click drift` with
`pixels`, `right-click pastes`, `edit a paste with line breaks`), `SCROLLBACK`
(`scrollback lines` with its memory note, `scroll to the bottom when I type or
paste`) and `AGENT FORWARDING` (`Allow agent forwarding` with its note). Paired
fields share the value column as 240 px + 16 px + 44 px inline label + the
secondary field; every value starts at the same edge in every section. The
interface and terminal font lists offer only installed monospace families; the
tab font list offers every installed family (15).

A `Line` rule, the message line (`saved` in `Ok`, an error in `Bad`) above the
action row, `Defaults` on its left and `Cancel`, `Apply` and `OK` (the primary
action, wider; Enter applies and closes) on its right close the card. `Apply`
applies and leaves the card open; `OK` applies and closes it; `Cancel` closes
without saving; `Defaults` fills the built-in values without writing them,
until Apply or OK; a refused value keeps the card open with the message and the
keyboard on the field. When the content is taller than the content area, the
fields scroll under the rule while the message and the actions stay on screen;
otherwise the card keeps its own height. Escape or a click outside closes it
and drops the edits.

### 16.5 The header bar's questions

Closing a connected tab and closing the window with connected tabs replace the
tab pills with one line, right-aligned against the caption buttons (10 px
from Minimize), so the window's × and its answer are close together: the
question in `Warn` (`close this session?`, `2 sessions open · close all?`), the
action (`Close`, `Close All`) and `Cancel`, the default (Escape too). Deleting a saved session is asked in the
drawer's own message line (16.3). Never over the terminal: WPF cannot draw on
the native window, and the terminal never resizes for a question.

The find bar replaces the status text in the same 24 px row: a 220 px field,
`↑`/`↓`, a `Dim` count (`1 of 3`) or `Bad` `no match`, and `×`; the status
text is hidden while it is open and comes back when it closes. A password or
passphrase prompt uses the same row: the label, a hidden password field,
`save password` only where saving is allowed, `Connect` and `×`; the
connect form stays hidden behind a `Dim` target and `Edit Session`.

### 16.6 The Forwards card

`Forwards…` in the tab menu opens a 650 px card over the tab (7.6): title
`Forwards` in `Bright`, then one row per forward of the tab's current set —
its sentence in `Fg`, its state to the right in `Dim` (`listening`,
`not connected`), `Bad` (`failed: <reason>`) or `Warn`
(`target refused HH:mm:ss · <reason>`), then `Open in browser` (L forwards only; opens
`http://localhost:<port>/`) and `Remove`. There is no zebra and no row
selection; a forward that cannot start shows its reason from `ForwardError`.

A `Line` rule and `ADD` section heading separate the add row: `direction` (a
combo: `a port here → the server side`, `a port on the server → this side`,
`SOCKS proxy here`), `port and target` (the target prefilled
`127.0.0.1:<port>` until edited, hidden for SOCKS), `or a line` (a whole
OpenSSH line; when not empty it wins over the fields). Under them the line as
OpenSSH writes it and its sentence, 11 px `Dim`, appear before `Add`; a refused
value shows its reason in 11 px `Bad`. The footer holds
`changes are for this tab only` in `Dim` and `Save to session` on the left
(when the tab is linked and the set differs), `Close` and `Add` (the default)
on the right. While the tab is not connected the rows say `not connected`, and
the fields, `Add` and `Remove` are disabled. Escape or a click outside closes
it and returns the keyboard to the terminal; switching tabs closes it too. The
port field has the focus when it opens. The number of forwards is capped at 32;
adding a second forward on the same bind and port on the same side (L/D here,
R on the server) is refused with `already forwarded: <display>`. After a
disconnect the form shows the tab's set, and a manual Connect starts what the
form shows.

### 16.7 The paste box

A paste with a line break opens a 560 px card at the pointer (top left for a
keyboard paste): `paste 3 lines · edit if you like, then Paste (Ctrl+Enter)`
in 12 px `Dim`, the text in a multi-line field (3 to about 12 lines), then
`Paste` and `Cancel`. Enter adds a line; `Ctrl+Enter` pastes. It is its own
window, so it can sit over the native terminal; Escape, a click in the
terminal, another tab or the window losing focus cancel it.

### 16.8 Do not

- Do not show a password or passphrase in a list, a table or a message, and do
  not offer to store a passphrase.
- Do not connect when a row is only selected.
- Do not open a system dialog for anything but an unknown host key.
- Do not use terminal black, ANSI colours or a second accent outside the
  terminal surface.

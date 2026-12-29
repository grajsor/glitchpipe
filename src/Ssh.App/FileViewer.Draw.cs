using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

// How the viewer draws its rows.
public sealed partial class FileViewer
{
    private (string Font, double Size, double Dpi, double Width, double Height, Typeface Typeface)? _metrics;

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle((Brush)(TryFindResource("Bg") ?? Brushes.Black), null, new Rect(0, 0, ActualWidth, ActualHeight));
        Brush selection = (Brush)(TryFindResource("TextSel") ?? Brushes.Transparent);
        if (_source is null || _count == 0)
        {
            return;
        }

        (double cellWidth, double cellHeight, Typeface typeface, double dpi, double size) = Metrics();
        if (cellWidth <= 0 || cellHeight <= 0)
        {
            return;
        }

        int rows = Rows();
        int columns = Columns();
        int index = IndexAtTop();
        double y = 0;
        Brush foreground = (Brush)(TryFindResource("Fg") ?? Brushes.Gainsboro);
        Brush current = (Brush)(TryFindResource("Acc") ?? Brushes.Transparent);
        Brush currentText = (Brush)(TryFindResource("Bg") ?? Brushes.Black);
        Brush selectedText = (Brush)(TryFindResource("SelFg") ?? foreground);
        bool redrawSelection = selectedText is SolidColorBrush selectedBrush &&
            foreground is SolidColorBrush foregroundBrush && selectedBrush.Color != foregroundBrush.Color;
        for (int row = 0; row < rows && index + row < _lines.Count; row++)
        {
            ViewerLine line = _lines[index + row];
            string text = _wrap
                ? line.Text
                : (line.Text.Length > _left ? line.Text[_left..] : string.Empty);
            if (!_wrap && text.Length > columns)
            {
                // Never cut a surrogate pair: half draws as a box.
                text = text[..(columns + (char.IsLowSurrogate(text[columns]) ? 1 : 0))];
            }

            List<Rect>? marked = null;
            if (Selection is var (from, to) && from < line.Offset + line.Bytes && to > line.Offset && RowsAreLoaded(out _))
            {
                (int first, int last) = SelectedCells(line, from, to);
                int shift = _wrap ? 0 : _left;
                first = Math.Max(0, first - shift);
                last -= shift;
                if (last > first)
                {
                    Rect rect = new(first * cellWidth, y, (last - first) * cellWidth, cellHeight);
                    drawingContext.DrawRectangle(selection, null, rect);
                    (marked ??= []).Add(rect);
                }
            }

            foreach (Rect rect in Cells(_finds, index + row, y, columns, cellWidth, cellHeight))
            {
                drawingContext.DrawRectangle(selection, null, rect);
                (marked ??= []).Add(rect);
            }

            DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, foreground, drawingContext);
            if (redrawSelection && marked is not null)
            {
                // High contrast: redraw selected text in SelFg.
                var clip = new GeometryGroup { FillRule = FillRule.Nonzero };
                foreach (Rect rect in marked)
                {
                    clip.Children.Add(new RectangleGeometry(rect));
                }

                drawingContext.PushClip(clip);
                DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, selectedText, drawingContext);
                drawingContext.Pop();
            }

            foreach (Rect rect in Cells(_currentFind, index + row, y, columns, cellWidth, cellHeight))
            {
                if (Palette.Current.IsHighContrast)
                {
                    // Colours may not differ here: the current find is outlined, others are filled.
                    drawingContext.DrawRectangle(foreground, null, rect);
                    drawingContext.DrawRectangle(currentText, null, new Rect(rect.X + (1 / dpi), rect.Y + (1 / dpi), Math.Max(0, rect.Width - (2 / dpi)), Math.Max(0, rect.Height - (2 / dpi))));
                    drawingContext.PushClip(new RectangleGeometry(rect));
                    DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, foreground, drawingContext);
                    drawingContext.Pop();
                    continue;
                }

                drawingContext.DrawRectangle(current, null, rect);
                drawingContext.PushClip(new RectangleGeometry(rect));
                DrawRow(text, line, row, y, cellWidth, cellHeight, typeface, size, dpi, currentText, drawingContext);
                drawingContext.Pop();
            }

            y += cellHeight;
        }

        DrawTicks(drawingContext, dpi);
    }

    /// <summary>A selected empty line shows one cell.</summary>
    private (int First, int Last) SelectedCells(ViewerLine line, long from, long to)
    {
        (List<int> byteAt, List<int> cellAt) = ViewerText.Columns(BytesOf(line), line, _encoding);
        int first = from < line.Offset ? 0 : cellAt[Math.Max(0, byteAt.FindLastIndex(at => line.Offset + at <= from))];
        int last = to >= line.Offset + line.Bytes ? Math.Max(line.Text.Length, 1) : cellAt[byteAt.FindIndex(at => line.Offset + at >= to)];
        return (first, last);
    }

    /// <summary>One row's finds on screen, cut to what is visible.</summary>
    private IEnumerable<Rect> Cells(List<(int Row, int From, int To)> finds, int row, double y, int columns, double cellWidth, double cellHeight)
    {
        int at = FirstWhere(finds, find => find.Row >= row);
        for (; at < finds.Count && finds[at].Row == row; at++)
        {
            int from = finds[at].From;
            int to = finds[at].To;
            if (!_wrap)
            {
                from = Math.Max(0, from - _left);
                to = Math.Min(columns, to - _left);
            }

            if (to > from)
            {
                yield return new Rect(from * cellWidth, y, (to - from) * cellWidth, cellHeight);
            }
        }
    }

    /// <summary>Marks where the counted finds are, under the transparent scroll bar. At most one per pixel row.</summary>
    private void DrawTicks(DrawingContext drawing, double dpi)
    {
        if (_total is not > 0 || _length <= 0 || RightInset < 10)
        {
            return;
        }

        Brush brush = (Brush)(TryFindResource("Warn") ?? Brushes.Transparent);
        double tall = Math.Max(1, Math.Round(2 * dpi)) / dpi;
        double rows = Math.Floor(Math.Max(0, ActualHeight - tall) * dpi);
        double last = -1;
        foreach (ViewerMatch find in _counted)
        {
            double at = Math.Min(rows, Math.Floor(ActualHeight * dpi * find.Offset / _length));
            if (at > last)
            {
                last = at;
                drawing.DrawRectangle(brush, null, new Rect(ActualWidth - 10, at / dpi, 9, tall));
            }
        }
    }

    /// <summary>
    /// Every character has its own cell, as in a terminal, or it would drift off the box shapes' grid. The font's
    /// characters go out as one glyph run: a text run per character took ~250 ms a page at 100 columns. Block shapes,
    /// surrogate pairs and characters the font lacks are drawn one by one.
    /// </summary>
    private void DrawRow(string text, ViewerLine line, int row, double y, double cellWidth, double cellHeight, Typeface typeface, double size, double dpi, Brush foreground, DrawingContext drawingContext)
    {
        GlyphTypeface? glyphs = GlyphsOf(typeface);
        ushort[]? indices = null;
        double[]? advances = null;
        int last = -1;
        ushort space = 0;
        if (glyphs is not null)
        {
            _ = glyphs.CharacterToGlyphMap.TryGetValue(' ', out space);
            indices = new ushort[text.Length];
            advances = new double[text.Length];
        }

        for (int at = 0; at < text.Length; at++)
        {
            char character = text[at];
            if (indices is not null && advances is not null)
            {
                indices[at] = space;
                advances[at] = cellWidth;
            }

            if (character is ' ' or '\uFE0F' || char.IsLowSurrogate(character))
            {
                continue; // U+FE0F asks for the emoji's colours; drawn, it is a box
            }

            string? marks = line.Marks?.FirstOrDefault(mark => mark.Cell == at + (_wrap ? 0 : _left)).Text;
            if (marks is not null && char.IsLetter(character))
            {
                // Draw as one character: fonts have é but seldom join e and its accent, or Hangul letters.
                string one = (character + marks).Normalize();
                character = one[0];
                marks = one.Length > 1 ? one[1..] : null;
            }

            if (marks is null && BlockGlyphs.Draws(character))
            {
                DrawCell(character, at, row, cellWidth, cellHeight, dpi, foreground, drawingContext);
                continue;
            }

            if (indices is not null && marks is null && !char.IsHighSurrogate(character) &&
                glyphs!.CharacterToGlyphMap.TryGetValue(character, out ushort glyph))
            {
                indices[at] = glyph;
                last = at;
                continue;
            }

            string single = char.IsHighSurrogate(character) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])
                ? text.Substring(at, 2)
                : character.ToString();
            double cells = (at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]) ? 2 : 1) * cellWidth;
            if (marks is null && single.Length == 1 && OtherGlyph(character, typeface, size, dpi) is var (font, em, other))
            {
                // Centred: another font's character is seldom as wide as the cells.
                double wide = font.AdvanceWidths[other] * em;
                var middle = new Point((at * cellWidth) + Math.Max(0, (cells - wide) / 2), Baseline(y));
                drawingContext.DrawGlyphRun(foreground, new GlyphRun(font, 0, false, em, (float)dpi, [other], middle, [wide], null, null, null, null, null, null));
                continue;
            }

            drawingContext.DrawText(Glyph(single + marks, typeface, size, foreground, dpi), new Point(at * cellWidth, y));
        }

        // The baseline FormattedText would use, to line up with text drawn per character, on a whole device pixel, or
        // the row blurs.
        double Baseline(double top) =>
            Math.Round((top + Glyph("M", typeface, size, foreground, dpi).Baseline) * dpi) / dpi;

        if (last < 0 || glyphs is null || indices is null || advances is null)
        {
            return;
        }

        var run = new GlyphRun(
            glyphs,
            0,
            false,
            size,
            (float)dpi,
            indices[..(last + 1)],
            new Point(0, Baseline(y)),
            advances[..(last + 1)],
            null,
            null,
            null,
            null,
            null,
            null);
        drawingContext.DrawGlyphRun(foreground, run);
    }

    /// <summary>Null for a composite font.</summary>
    private GlyphTypeface? GlyphsOf(Typeface typeface)
    {
        // The family names the font: a change of the font, size or DPI makes a new Typeface.
        string family = typeface.FontFamily.Source;
        if (!string.Equals(family, _glyphsTypefaceFor, StringComparison.Ordinal))
        {
            _glyphsTypefaceFor = family;
            _glyphsTypeface = typeface.TryGetGlyphTypeface(out GlyphTypeface found) ? found : null;
        }

        return _glyphsTypeface;
    }

    private string? _glyphsTypefaceFor;
    private GlyphTypeface? _glyphsTypeface;

    private static void DrawCell(char character, int column, int row, double cellWidth, double cellHeight, double dpi, Brush foreground, DrawingContext drawing)
    {
        // Shapes are computed in device pixels, where they are whole numbers at any scale.
        int width = Math.Max(1, (int)Math.Round(cellWidth * dpi));
        int height = Math.Max(1, (int)Math.Round(cellHeight * dpi));
        var cell = new Rect(column * width, row * height, width, height);
        var shapes = new List<Rect>();
        if (!BlockGlyphs.TryShapes(character, cell, shapes, out double opacity))
        {
            return;
        }

        Brush brush = opacity < 1 ? new SolidColorBrush(((SolidColorBrush)foreground).Color) { Opacity = opacity } : foreground;
        foreach (Rect shape in shapes)
        {
            drawing.DrawRectangle(brush, null, new Rect(shape.X / dpi, shape.Y / dpi, shape.Width / dpi, shape.Height / dpi));
        }
    }

    private readonly Dictionary<(string Text, Brush Brush), FormattedText> _glyphs = [];
    private readonly Dictionary<int, (GlyphTypeface Font, double Em)?> _otherFonts = [];
    private (string Font, double Size, double Dpi) _glyphsFor;

    /// <summary>Cached until font, size or scale changes.</summary>
    private FormattedText Glyph(string text, Typeface typeface, double size, Brush foreground, double dpi)
    {
        KeepGlyphsFor(size, dpi);
        if (!_glyphs.TryGetValue((text, foreground), out FormattedText? glyph))
        {
            glyph = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, foreground, dpi);
            _glyphs[(text, foreground)] = glyph;
        }

        return glyph;
    }

    private void KeepGlyphsFor(double size, double dpi)
    {
        var key = (AppSettings.Current.TerminalFont, size, dpi);
        if (key != _glyphsFor || _glyphs.Count > 4096)
        {
            _glyphs.Clear();
            _otherFonts.Clear();
            _glyphsFor = key;
        }
    }

    /// <summary>
    /// The glyph in Windows' fallback font, asked for once per 256 characters: a text each made a page of Chinese take
    /// half a second. Null: only a text can draw it.
    /// </summary>
    private (GlyphTypeface Font, double Em, ushort Glyph)? OtherGlyph(char character, Typeface typeface, double size, double dpi)
    {
        KeepGlyphsFor(size, dpi);
        if (!_otherFonts.TryGetValue(character >> 8, out (GlyphTypeface Font, double Em)? other))
        {
            var drawing = new DrawingGroup();
            using (DrawingContext context = drawing.Open())
            {
                context.DrawText(Glyph(character.ToString(), typeface, size, Brushes.Black, dpi), default);
            }

            Drawing? inner = drawing;
            while (inner is DrawingGroup group)
            {
                inner = group.Children.FirstOrDefault();
            }

            other = inner is GlyphRunDrawing { GlyphRun: { } run } ? (run.GlyphTypeface, run.FontRenderingEmSize) : null;
            _otherFonts[character >> 8] = other;
        }

        return other is var (font, em) && font.CharacterToGlyphMap.TryGetValue(character, out ushort glyph) ? (font, em, glyph) : null;
    }

    private (double CellWidth, double CellHeight, Typeface Typeface, double Dpi, double Size) Metrics()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string font = AppSettings.Current.TerminalFont;
        double size = AppSettings.Current.TerminalFontSize;
        if (_metrics is { } cached && cached.Font == font && cached.Size == size && cached.Dpi == dpi)
        {
            return (cached.Width, cached.Height, cached.Typeface, dpi, size);
        }

        var typeface = new Typeface(new FontFamily(font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var sample = new FormattedText("0", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, Brushes.Gray, dpi);
        double width = Math.Ceiling(sample.WidthIncludingTrailingWhitespace * dpi) / dpi;
        double height = Math.Ceiling(sample.Height * dpi) / dpi;
        _metrics = (font, size, dpi, width, height, typeface);
        return (width, height, typeface, dpi, size);
    }
}

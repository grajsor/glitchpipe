using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class BlockGlyphsTests
{
    private static readonly (char Character, string Arms, bool HorizontalDouble, bool VerticalDouble)[] Box =
    [
        ('─', "LR", false, false), ('═', "LR", true, true),
        ('│', "UD", false, false), ('║', "UD", true, true),
        ('┌', "RD", false, false), ('╔', "RD", true, true), ('╒', "RD", true, false), ('╓', "RD", false, true),
        ('┐', "LD", false, false), ('╗', "LD", true, true), ('╕', "LD", true, false), ('╖', "LD", false, true),
        ('└', "RU", false, false), ('╚', "RU", true, true), ('╘', "RU", true, false), ('╙', "RU", false, true),
        ('┘', "LU", false, false), ('╝', "LU", true, true), ('╛', "LU", true, false), ('╜', "LU", false, true),
        ('├', "UDR", false, false), ('╠', "UDR", true, true), ('╞', "UDR", true, false), ('╟', "UDR", false, true),
        ('┤', "UDL", false, false), ('╣', "UDL", true, true), ('╡', "UDL", true, false), ('╢', "UDL", false, true),
        ('┬', "LRD", false, false), ('╦', "LRD", true, true), ('╤', "LRD", true, false), ('╥', "LRD", false, true),
        ('┴', "LRU", false, false), ('╩', "LRU", true, true), ('╧', "LRU", true, false), ('╨', "LRU", false, true),
        ('┼', "LRUD", false, false), ('╬', "LRUD", true, true), ('╪', "LRUD", true, false), ('╫', "LRUD", false, true),
    ];

    [TestMethod]
    public void Blocks_and_lines_reach_their_cells_edges()
    {
        Rect[] cells = [new(10, 20, 8, 17), new(10, 20, 10, 21), new(10, 20, 12, 25)];
        foreach (Rect cell in cells)
        {
            foreach ((char character, string arms, bool horizontalDouble, bool verticalDouble) in Box)
            {
                List<Rect> shapes = Shapes(character, cell);
                Rect union = Union(shapes);
                Assert.AreEqual(arms.Contains('L', StringComparison.Ordinal), union.Left == cell.Left, $"{character} touches exactly L and D");
                Assert.AreEqual(arms.Contains('R', StringComparison.Ordinal), union.Right == cell.Right, $"{character} touches exactly L and R");
                Assert.AreEqual(arms.Contains('U', StringComparison.Ordinal), union.Top == cell.Top, $"{character} touches exactly U and D");
                Assert.AreEqual(arms.Contains('D', StringComparison.Ordinal), union.Bottom == cell.Bottom, $"{character} touches exactly D");
                foreach (Rect shape in shapes)
                {
                    Assert.IsTrue(shape.Left >= cell.Left && shape.Top >= cell.Top && shape.Right <= cell.Right && shape.Bottom <= cell.Bottom, $"{character} inside its cell: {shape}");
                    Assert.AreEqual(shape.Left, Math.Round(shape.Left), $"{character} whole x");
                    Assert.AreEqual(shape.Top, Math.Round(shape.Top), $"{character} whole y");
                    Assert.AreEqual(shape.Right, Math.Round(shape.Right), $"{character} whole right");
                    Assert.AreEqual(shape.Bottom, Math.Round(shape.Bottom), $"{character} whole bottom");
                }

                if (arms.Length == 2 && arms is not ("LR" or "UD"))
                {
                    // A corner's lines meet: the outer corner of what is drawn
                    // is itself drawn, for single, double and mixed lines.
                    double x = arms.Contains('R', StringComparison.Ordinal) ? union.Left + 0.5 : union.Right - 0.5;
                    double y = arms.Contains('D', StringComparison.Ordinal) ? union.Top + 0.5 : union.Bottom - 0.5;
                    Assert.IsTrue(shapes.Any(shape => shape.Contains(new Point(x, y))), $"{character}: the corner's lines meet");
                }

                if (horizontalDouble && arms.Contains('L', StringComparison.Ordinal))
                {
                    AssertDoubleEdge(shapes, cell, character, left: true);
                }

                if (horizontalDouble && arms.Contains('R', StringComparison.Ordinal))
                {
                    AssertDoubleEdge(shapes, cell, character, left: false);
                }

                if (verticalDouble && arms.Contains('U', StringComparison.Ordinal))
                {
                    AssertDoubleEdge(shapes, cell, character, top: true);
                }

                if (verticalDouble && arms.Contains('D', StringComparison.Ordinal))
                {
                    AssertDoubleEdge(shapes, cell, character, top: false);
                }
            }

            Assert.AreEqual(cell, Shapes('█', cell).Single(), "█ is the cell");
            Rect upper = Shapes('▀', cell).Single();
            Assert.AreEqual(cell.Left, upper.Left);
            Assert.AreEqual(cell.Right, upper.Right);
            Assert.AreEqual(cell.Top, upper.Top);
            Assert.IsTrue(upper.Bottom < cell.Bottom, "▀'s bottom is inside");
            Rect lower = Shapes('▄', cell).Single();
            Assert.AreEqual(cell.Left, lower.Left);
            Assert.AreEqual(cell.Right, lower.Right);
            Assert.AreEqual(cell.Bottom, lower.Bottom);
            Assert.AreEqual(Math.Round(cell.Top + (cell.Height / 2)), lower.Top, "▄ is the lower half");
            Rect leftHalf = Shapes('▌', cell).Single();
            Assert.AreEqual(cell.Left, leftHalf.Left);
            Assert.AreEqual(cell.Top, leftHalf.Top);
            Assert.AreEqual(cell.Bottom, leftHalf.Bottom);
            Rect rightHalf = Shapes('▐', cell).Single();
            Assert.AreEqual(cell.Right, rightHalf.Right);
            Assert.AreEqual(cell.Top, rightHalf.Top);
            Assert.AreEqual(cell.Bottom, rightHalf.Bottom);
            Assert.AreEqual(cell, Shapes('░', cell).Single());
            Assert.AreEqual(cell, Shapes('▒', cell).Single());
            Assert.AreEqual(cell, Shapes('▓', cell).Single());
            Assert.AreEqual(0.25, Opacity('░', cell));
            Assert.AreEqual(0.5, Opacity('▒', cell));
            Assert.AreEqual(0.75, Opacity('▓', cell));

            Rect oneEighth = Shapes('\u2581', cell).Single();
            Assert.AreEqual(cell.Left, oneEighth.Left);
            Assert.AreEqual(cell.Right, oneEighth.Right);
            Assert.AreEqual(cell.Bottom, oneEighth.Bottom);
            Assert.AreEqual(Math.Max(1, Math.Round(cell.Height / 8)), oneEighth.Height, "▁ is the lower eighth");
            Rect leftEighth = Shapes('\u258F', cell).Single();
            Assert.AreEqual(cell.Left, leftEighth.Left);
            Assert.AreEqual(cell.Top, leftEighth.Top);
            Assert.AreEqual(cell.Bottom, leftEighth.Bottom);
            Assert.AreEqual(Math.Max(1, Math.Round(cell.Width / 8)), leftEighth.Width, "▏ is the left eighth");

            Assert.IsFalse(BlockGlyphs.TryShapes('\u2504', cell, [], out _), "┄ is not drawn");
            Assert.IsFalse(BlockGlyphs.TryShapes('\u256D', cell, [], out _), "╭ is not drawn");
            Assert.IsFalse(BlockGlyphs.TryShapes('■', cell, [], out _), "U+25A0 is not in range");
            Assert.IsFalse(BlockGlyphs.TryShapes('A', cell, [], out _), "A is not a block");
        }
    }

    private static void AssertDoubleEdge(List<Rect> shapes, Rect cell, char character, bool? left = null, bool? top = null)
    {
        Rect[] onEdge = left is { } isLeft
            ? [.. shapes.Where(shape => Math.Abs((isLeft ? shape.Left : shape.Right) - (isLeft ? cell.Left : cell.Right)) <= 0.5)]
            : [.. shapes.Where(shape => Math.Abs((top == true ? shape.Top : shape.Bottom) - (top == true ? cell.Top : cell.Bottom)) <= 0.5)];
        Assert.AreEqual(2, onEdge.Length, $"{character}: a double arm is two shapes");
        for (int first = 0; first < onEdge.Length; first++)
        {
            for (int second = first + 1; second < onEdge.Length; second++)
            {
                Rect overlap = Rect.Intersect(onEdge[first], onEdge[second]);
                Assert.IsTrue(overlap.IsEmpty || overlap.Width <= 0 || overlap.Height <= 0, $"{character}: the double lines do not overlap");
            }
        }
    }

    private static List<Rect> Shapes(char block, Rect cell)
    {
        var shapes = new List<Rect>();
        Assert.IsTrue(BlockGlyphs.TryShapes(block, cell, shapes, out _), $"{block} has shapes");
        return shapes;
    }

    private static double Opacity(char block, Rect cell)
    {
        Assert.IsTrue(BlockGlyphs.TryShapes(block, cell, [], out double opacity), $"{block} has shapes");
        return opacity;
    }

    private static Rect Union(List<Rect> shapes) => shapes.Aggregate(Rect.Empty, Rect.Union);
}

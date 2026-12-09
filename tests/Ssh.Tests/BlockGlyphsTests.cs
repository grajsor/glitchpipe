using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class BlockGlyphsTests
{
    [TestMethod]
    public void Blocks_and_lines_reach_their_cells_edges()
    {
        Rect[] cells = [new(10, 20, 8, 17), new(10, 20, 10, 21), new(10, 20, 12, 25)];
        foreach (Rect cell in cells)
        {
            Assert.AreEqual(cell, Shapes(block: '█', cell).Single(), "█ is the cell");
            Rect upper = Shapes('▀', cell).Single();
            Assert.AreEqual(cell.Left, upper.Left);
            Assert.AreEqual(cell.Right, upper.Right);
            Assert.AreEqual(cell.Top, upper.Top);
            Assert.IsTrue(upper.Bottom < cell.Bottom, "▀'s bottom is inside");
            Rect lower = Shapes('▄', cell).Single();
            Assert.AreEqual(cell.Left, lower.Left);
            Assert.AreEqual(cell.Right, lower.Right);
            Assert.AreEqual(cell.Bottom, lower.Bottom);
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
            Rect horizontal = Shapes('─', cell).Single();
            Assert.AreEqual(cell.Left, horizontal.Left);
            Assert.AreEqual(cell.Right, horizontal.Right);
            Rect vertical = Shapes('│', cell).Single();
            Assert.AreEqual(cell.Top, vertical.Top);
            Assert.AreEqual(cell.Bottom, vertical.Bottom);
            Rect cross = Union(Shapes('┼', cell));
            Assert.AreEqual(cell.Left, cross.Left);
            Assert.AreEqual(cell.Top, cross.Top);
            Assert.AreEqual(cell.Right, cross.Right);
            Assert.AreEqual(cell.Bottom, cross.Bottom);
            List<Rect> doubleLine = Shapes('═', cell);
            Assert.AreEqual(2, doubleLine.Count);
            Assert.IsTrue(doubleLine.All(rect => rect.Left == cell.Left && rect.Right == cell.Right), "═: both lines reach left and right");
            List<Rect> corner = Shapes('╔', cell);
            Assert.IsTrue(corner.Any(rect => rect.Right == cell.Right), "╔ touches the right");
            Assert.IsTrue(corner.Any(rect => rect.Bottom == cell.Bottom), "╔ touches the bottom");
            Assert.IsFalse(corner.Any(rect => rect.Left == cell.Left), "╔ does not touch the left");
            Assert.IsFalse(corner.Any(rect => rect.Top == cell.Top), "╔ does not touch the top");
        }

        foreach (char character in Enumerable.Range(0x2500, 0x256C - 0x2500 + 1)
            .Concat(Enumerable.Range(0x2580, 0x2593 - 0x2580 + 1))
            .Select(value => (char)value))
        {
            Rect cell = cells[0];
            List<Rect> shapes = Shapes(character, cell);
            Assert.IsTrue(shapes.Count > 0, $"{character:X4} has shapes");
            foreach (Rect shape in shapes)
            {
                Assert.IsTrue(shape.Left >= cell.Left && shape.Top >= cell.Top && shape.Right <= cell.Right && shape.Bottom <= cell.Bottom, $"{character:X4} inside its cell: {shape}");
                Assert.AreEqual(shape.Left, Math.Round(shape.Left), $"{character:X4} whole x");
                Assert.AreEqual(shape.Top, Math.Round(shape.Top), $"{character:X4} whole y");
                Assert.AreEqual(shape.Right, Math.Round(shape.Right), $"{character:X4} whole right");
                Assert.AreEqual(shape.Bottom, Math.Round(shape.Bottom), $"{character:X4} whole bottom");
            }
        }

        Assert.IsFalse(BlockGlyphs.TryShapes('A', cells[0], [], out _), "A is not a block");
        Assert.IsFalse(BlockGlyphs.TryShapes('■', cells[0], [], out _), "U+25A0 is not in range");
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

using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What a block of cells looks like, in one line.</summary>
public class BlockLookTests
{
    private static (TableCellAddress, IReadOnlyList<string>, bool) Cell(string name, bool empty, params string[] look) =>
        (CellNames.TryParse(name, out var at) ? at : throw new ArgumentException(name), look, empty);

    [Fact]
    public void Most_cells_first_then_the_ones_that_differ_as_blocks()
    {
        var cells = new[]
        {
            Cell("A1", true, "font Arial", "size 9", "borders none"), Cell("B1", false, "font Arial", "size 9", "borders none"),
            Cell("A2", false, "font Arial", "size 10", "borders none"), Cell("B2", false, "font Arial", "size 10", "borders none"),
            Cell("A3", false, "font Arial", "size 10", "highlight #d9d9d9", "borders none"), Cell("B3", false, "font Arial", "size 10", "highlight #d9d9d9", "borders none"),
            Cell("A4", false, "font Arial", "size 10", "borders none"), Cell("B4", false, "font Arial", "size 10", "borders none"),
            Cell("A5", true, "font Arial", "size 9", "borders left 0.75pt"),
        };
        BlockLook.Say(cells, 10, named: true).Should().Be("font Arial, size 10, borders none; B1 size 9; A3:B3 highlight #d9d9d9; A5 borders left 0.75pt; 1 cells not read");
        BlockLook.Say([], 4, named: true).Should().BeNull();
    }

    [Theory]
    [InlineData("A1 B1 A2 B2", "A1:B2")]
    [InlineData("A1 B1 A2", "A1:B1, A2")]
    [InlineData("A1 C1 A2 C2 B4", "A1:A2, C1:C2, B4")]
    public void Cells_are_said_as_few_blocks(string cells, string expected) =>
        BlockLook.Blocks([.. cells.Split(' ').Select(c => CellNames.TryParse(c, out var at) ? at : default)], named: true).Should().Be(expected);

    [Fact]
    public void Cells_without_names_are_counted() => BlockLook.Blocks([new(0, 0), new(0, 1), new(2, 0)], named: false).Should().Be("0,0 to 0,1 and 2,0");

    [Theory]
    [InlineData("", "", "borders none")]
    [InlineData("Color=0,InnerLineWidth=0,OuterLineWidth=2,LineDistance=0", "Color=0,InnerLineWidth=0,OuterLineWidth=2,LineDistance=0", "borders left right 0.05pt")]
    [InlineData("Color=16711680,InnerLineWidth=0,OuterLineWidth=26,LineDistance=0", "Color=0,InnerLineWidth=26,OuterLineWidth=26,LineDistance=26", "borders left 0.75pt #ff0000 / right 1.45pt double")]
    public void Lines_around_a_cell(string left, string right, string expected) =>
        TextFormats.Borders(new Dictionary<string, string> { ["LeftBorder"] = left, ["RightBorder"] = right, ["TopBorder"] = "", ["BottomBorder"] = "" }).Should().Be(expected);

    [Fact]
    public void An_app_that_names_no_lines_says_nothing_of_them() => TextFormats.Borders(new Dictionary<string, string> { ["Formula"] = "" }).Should().BeNull();
}

using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

public class CellNamesTests
{
    [Theory]
    [InlineData(0, 0, "A1")]
    [InlineData(11, 0, "A12")]
    [InlineData(0, 25, "Z1")]
    [InlineData(9, 26, "AA10")]
    [InlineData(1048575, 16383, "XFD1048576")]
    public void A_place_and_its_name_say_the_same(int row, int column, string name)
    {
        CellNames.Of(new(row, column)).Should().Be(name);
        CellNames.TryParse(name, out var at).Should().BeTrue();
        at.Should().Be(new TableCellAddress(row, column));
    }

    [Theory]
    [InlineData("b7", true)]
    [InlineData("$B$7", true)]
    [InlineData("\"B\" 7", true)]
    [InlineData("B0", false)]
    [InlineData("7", false)]
    [InlineData("B", false)]
    [InlineData("B7:C9", false)]
    [InlineData("Order 7", false)]
    [InlineData(null, false)]
    public void Only_a_cells_name_is_one(string? name, bool holds)
    {
        CellNames.TryParse(name, out var at).Should().Be(holds);
        if (holds) at.Should().Be(new TableCellAddress(6, 1));
    }
}

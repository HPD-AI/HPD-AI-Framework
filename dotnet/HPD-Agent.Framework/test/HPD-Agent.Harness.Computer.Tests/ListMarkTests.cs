using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>A bullet or number that LibreOffice's slides keep out of the text, told from the places of the characters (boxes measured live, O180).</summary>
public class ListMarkTests
{
    [Theory]
    [InlineData(480, 294, 15, 5, 510, 293, 18, 33, true)]    // "•", then "C"
    [InlineData(480, 325, 16, 9, 510, 325, 20, 33, true)]    // "–"
    [InlineData(480, 359, 17, 8, 510, 357, 18, 32, true)]    // "1."
    [InlineData(510, 579, 16, 7, 522, 580, 14, 32, true)]    // no room left before the text: they overlap
    [InlineData(540, 294, 15, 5, 500, 293, 18, 33, true)]    // right to left
    [InlineData(470, 261, 17, 33, 486, 261, 8, 33, false)]   // "Pl"
    [InlineData(470, 420, 17, 33, 486, 420, 14, 33, false)]  // two fonts
    [InlineData(470, 270, 6, 9, 475, 261, 14, 33, false)]    // a small first letter, joined to the next
    [InlineData(700, 261, 8, 20, 470, 294, 14, 33, false)]   // the next one is on another line
    public void Told_by_its_place(int x, int y, int w, int h, int nx, int ny, int nw, int nh, bool mark) =>
        AtspiBackend.IsListMark((x, y, w, h), (nx, ny, nw, nh)).Should().Be(mark);

    [Theory] // asked first, it has the app forget what it last said of the letters asked for next
    [InlineData(0, 0, 245, 1)]
    [InlineData(0, 1, 245, 2)]     // letter 1 is the first after the bullet
    [InlineData(244, 0, 245, 243)] // the last one
    [InlineData(245, 0, 245, 244)] // the cursor after it
    [InlineData(0, 0, 1, null)]
    [InlineData(0, 0, 0, null)]
    public void Another_letter_is_one_the_text_has(int start, int mark, int count, int? other) =>
        AtspiBackend.OtherLetter(start, mark, count).Should().Be(other);

    [Fact]
    public void Adding_a_bullet_reads_as_that_alone()
    {
        string[] before = ["italic", "font Arial"];
        string[] after = [TextFormats.ListMark(1), "italic", "font Arial"];
        TextFormats.Difference(after, before).Should().Be("bullet/number (1 character)");
        TextFormats.Difference(before, after).Should().Be("not bullet/number");
        TextFormats.ListMark(2).Should().Be("bullet/number (2 characters)");
    }

    [Fact]
    public void What_an_app_did_not_say_of_the_paragraph_is_no_change()
    {
        TextPiece[] editing = [new(0, 2, "ab", Format: ["size 70"]) { ParagraphUnknown = true }], after = [new(0, 2, "ab", Format: ["size 60", "align center"])];
        TextFormats.Changes(editing, after).Should().Equal(("ab", "size 60"));
        TextFormats.Changes(after, editing).Should().Equal(("ab", "size 70"));
        TextFormats.Changes([editing[0] with { ParagraphUnknown = false }], after).Should().Equal(("ab", "size 60, align center"));
    }

    [Fact]
    public void Where_a_line_starts_compares_lines_but_is_no_change_of_formatting()
    {
        string[] bullet = [TextFormats.ListMark(1), "size 32", TextFormats.FromLeft(40)], plain = ["size 32", TextFormats.FromLeft(10)];
        TextFormats.Difference(plain, bullet).Should().Be("text_from_left 10px, not bullet/number");
        TextFormats.Changes([new TextPiece(0, 2, "ab", Format: plain)], [new TextPiece(0, 2, "ab", Format: ["size 32", TextFormats.FromLeft(8)])]).Should().BeEmpty();
        TextFormats.Changes([new TextPiece(0, 2, "ab", Format: bullet)], [new TextPiece(0, 2, "ab", Format: plain)]).Should().Equal(("ab", "not bullet/number"));
    }

    [Fact]
    public void Losing_a_bullet_is_said_and_one_nobody_can_see_is_no_change()
    {
        IReadOnlyList<TextPiece> Of(string mark) => [new TextPiece(0, 2, "ab", Format: [mark, "size 32"])];
        TextFormats.Changes(Of(TextFormats.ListMark(1)), Of(TextFormats.NoListMark)).Should().Equal(("ab", "bullet/number none"));
        TextFormats.Changes(Of(TextFormats.NoListMark), Of(TextFormats.ListMark(1))).Should().Equal(("ab", "bullet/number (1 character)"));
        TextFormats.Changes([new TextPiece(0, 0, "", Format: [TextFormats.UnknownListMark])], [new TextPiece(0, 0, "", Format: [])]).Should().BeEmpty();
    }
}

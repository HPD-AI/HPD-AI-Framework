using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using HPD.Agent.ToolHarness.Computer.Windows;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Generated text operations, code-point units, and backend coverage of every step.</summary>
public class TextTests
{
    [Fact]
    public void Writes_are_proven_by_a_reading_operation()
    {
        foreach (var op in TextOperationInfo.All)
        {
            var proof = TextOperationInfo.Proof(op);
            if (TextOperationInfo.Returns(op) == TextResult.None) proof.Should().NotBeNull($"{TextOperationInfo.Token(op)} is a write");
            else proof.Should().BeNull();
            if (proof is { } p) TextOperationInfo.Returns(p).Should().NotBe(TextResult.None);
        }
        TextOperationInfo.Proof(TextOperation.SelectRange).Should().Be(TextOperation.ReadSelection);
    }

    [Fact]
    public void Code_points_convert_to_and_from_utf16()
    {
        var s = "a😀b"; // the emoji is two UTF-16 units
        TextUnits.CodePoints(s).Should().Be(3);
        TextUnits.Utf16Index(s, 2).Should().Be(3);
        TextUnits.CodePointIndex(s, 3).Should().Be(2);
        TextUnits.Slice(s, 1, 1).Should().Be("😀");
        TextUnits.Slice(s, 2, 10).Should().Be("b");
    }

    [Fact]
    public void A_position_is_found_by_the_shortest_unique_text_from_it()
    {
        TextOperations.UniqueFrom("hello", 0).Should().Be("h");
        TextOperations.UniqueFrom("hello", 2).Should().Be("ll");
        TextOperations.UniqueFrom("hello", 3).Should().Be("lo");
        TextOperations.UniqueFrom("hello", 5).Should().Be("");
    }

    [Fact]
    public async Task A_secure_answer_stops_the_ladder()
    {
        var asked = 0;
        var r = await TextOperations.RunAsync(AccessibilityPlatform.Uia, TextOperation.Length, _ =>
        {
            asked++;
            return new(Evidence<TextAnswer>.Absent(TextOperations.SecureReason));
        });
        r.Reason.Should().Be(TextOperations.SecureReason);
        asked.Should().Be(1, "a secure element is never tried a second way");
    }

    [Fact]
    public void The_atspi_backend_runs_every_generated_step() =>
        NativeTextRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Atspi)
            .Select(r => $"{r.Owner}.{r.Member}").Where(m => !AtspiBackend.HandledTextMembers.Contains(m)).Should().BeEmpty();

    [Fact]
    [SupportedOSPlatform("windows10.0")] // analyzer only
    public void The_uia_backend_runs_every_generated_step() =>
        NativeTextRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Uia)
            .Where(r => !UiaBackend.HandledTextMembers.Contains($"{r.Owner}.{r.Member}") || r.Then is not (null or "Select"))
            .Select(r => r.Member).Should().BeEmpty();

    [Fact]
    [SupportedOSPlatform("macos")] // analyzer only
    public void The_ax_backend_runs_every_generated_step() =>
        NativeTextRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Ax && !AxBackend.HandledTextMembers.Contains(r.Member)).Select(r => r.Member).Should().BeEmpty();
}

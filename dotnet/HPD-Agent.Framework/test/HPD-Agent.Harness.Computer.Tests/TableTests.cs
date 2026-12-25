using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using HPD.Agent.ToolHarness.Computer.Windows;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Generated table operations, the shared step runner, and backend coverage of every step.</summary>
public class TableTests
{
    private static Evidence<IReadOnlyList<string>> Texts(params string[] t) => Evidence<IReadOnlyList<string>>.Known(t);

    [Fact]
    public void Every_operation_has_steps_on_every_os()
    {
        // What it is read for, the look of its cells, only AT-SPI tells.
        NativeTableRoutes.All.Where(r => r.Operation == TableOperation.SelectedBlock).Select(r => r.Platform).Should().Equal(AccessibilityPlatform.Atspi);
        foreach (var op in TableOperationInfo.All.Where(o => o != TableOperation.SelectedBlock))
            foreach (var os in new[] { AccessibilityPlatform.Uia, AccessibilityPlatform.Atspi, AccessibilityPlatform.Ax })
                NativeTableRoutes.For(os, op).Should().NotBeEmpty($"{TableOperationInfo.Token(op)} on {os}");
        TableOperationInfo.Returns(TableOperation.CellAt).Should().Be(TableResult.Text);
        TableOperationInfo.Returns(TableOperation.SelectedRows).Should().Be(TableResult.Indexes);
        TableOperationInfo.TryParse("column_headers", out var parsed).Should().BeTrue();
        parsed.Should().Be(TableOperation.ColumnHeaders);
    }

    [Fact]
    public async Task The_first_step_that_answers_wins_and_an_unreadable_one_is_remembered()
    {
        var asked = new List<string>();
        var r = await TableReader.RunAsync(AccessibilityPlatform.Ax, TableOperation.CellAt, new(1, 0), s =>
        {
            asked.Add(s.Member);
            return new(s.Kind == TableMemberKind.ParameterizedAttribute ? Evidence<IReadOnlyList<string>>.Unknown("cannot complete") : Texts("Row two"));
        });
        r.IsKnown.Should().BeTrue();
        r.Value.Should().Equal("Row two");
        asked.Should().Equal("AXCellForColumnAndRow", "AXRows");

        var none = await TableReader.RunAsync(AccessibilityPlatform.Ax, TableOperation.CellAt, new(1, 0), s =>
            new(s.Kind == TableMemberKind.ParameterizedAttribute ? Evidence<IReadOnlyList<string>>.Unknown("cannot complete") : Evidence<IReadOnlyList<string>>.Absent("no row")));
        none.IsUnknown.Should().BeTrue();
        none.Reason.Should().Be("cannot complete");
    }

    [Fact]
    public async Task A_negative_cell_is_refused_without_asking()
    {
        var r = await TableReader.RunAsync(AccessibilityPlatform.Uia, TableOperation.CellAt, new(-1, 0), _ => throw new InvalidOperationException("asked"));
        r.IsAbsent.Should().BeTrue();
    }

    [Fact]
    public async Task Cell_text_is_value_then_name_then_child()
    {
        var calls = 0;
        ValueTask<Evidence<string>> Answer(Evidence<string> e) { calls++; return new(e); }
        (await TableReader.CellTextAsync(() => Answer(Evidence<string>.Known("")), () => Answer(Evidence<string>.Known("Row two")), () => Answer(Evidence<string>.Known("child"))))
            .Value.Should().Be("Row two");
        calls.Should().Be(2);
        (await TableReader.CellTextAsync(() => Answer(Evidence<string>.Unknown("busy")), () => Answer(Evidence<string>.Absent())))
            .IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void The_atspi_backend_runs_every_generated_step()
    {
        NativeTableRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Atspi)
            .Select(r => $"{r.Owner}.{r.Member}").Where(c => !AtspiBackend.HandledTableCalls.Contains(c)).Should().BeEmpty();
    }

    [Fact]
    [SupportedOSPlatform("windows10.0")] // analyzer only: tables, no UI Automation calls
    public void The_uia_backend_runs_every_generated_step()
    {
        NativeTableRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Uia)
            .Where(r => !UiaBackend.HandledTableCalls.Contains($"{r.Owner}.{r.Member}") || (r.Then is { } t && !UiaBackend.TableThenProperties.ContainsKey(t)))
            .Select(r => r.Member).Should().BeEmpty();
    }

    [Fact]
    [SupportedOSPlatform("macos")] // analyzer only
    public void The_ax_backend_runs_every_generated_step()
    {
        NativeTableRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Ax && !AxBackend.HandlesTableStep(r)).Select(r => r.Member).Should().BeEmpty();
    }
}

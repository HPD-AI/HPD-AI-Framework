using System.Text;
using FluentAssertions;
using HPD.Agent.ToolHarness.Coding.Debugging;

namespace HPD.Agent.ToolHarness.Coding.Tests;

public sealed class DebugSharedSandboxTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(1000)]
    public void The_shells_own_lines_are_taken_out_in_pieces_of_any_size(int size)
    {
        var marks = new DebugSharedSandbox.EndMarks("mark");
        var written = Encoding.UTF8.GetBytes("one\n\nmar two é\nmark program 3\nthree\nmark debugger 0\nfour");
        var text = new List<byte>();
        var ended = new List<(string, int)>();

        for (var at = 0; at < written.Length; at += size)
            foreach (var (bytes, name, exitCode) in marks.Read(written.AsSpan(at, Math.Min(size, written.Length - at))))
            {
                text.AddRange(bytes.ToArray());
                if (name is not null) ended.Add((name, exitCode));
            }

        Encoding.UTF8.GetString(text.ToArray()).Should().Be("one\n\nmar two éthreefour");
        ended.Should().Equal(("program", 3), ("debugger", 0));
    }
}

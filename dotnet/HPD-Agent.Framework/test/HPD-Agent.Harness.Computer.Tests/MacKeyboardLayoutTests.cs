using System.Runtime.Versioning;
using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.MacOS;
using Xunit;

namespace HPD.Agent.ToolHarness.Computer.Tests;

[SupportedOSPlatform("macos")]
public class MacKeyboardLayoutTests
{
    // Four keys of a French keyboard, by their place: where a US one has q, a, 1 and m.
    private static char? French(ushort code, bool shift) => (code, shift) switch
    {
        (12, _) => 'a', (0, _) => 'q', (18, false) => '&', (18, true) => '1', (46, false) => ',', (46, true) => '?',
        (0x53, _) => '1', (0x51, _) => '=', (0x45, _) => '+', _ => null, // the keypad
    };

    [Theory]
    [InlineData('a', 12, false)]
    [InlineData('q', 0, false)]
    [InlineData(',', 46, false)]
    [InlineData('?', 46, true)]
    [InlineData('1', 18, true)]
    public void A_shortcut_goes_to_the_key_that_types_its_character(char wanted, int code, bool shift) =>
        MacKeyboardLayout.Find(wanted, French).Should().Be(((ushort)code, shift));

    [Theory]
    [InlineData('z')]
    [InlineData('=')] // on the keypad only
    [InlineData('+')]
    public void A_character_on_no_key_keeps_the_usual_key(char wanted) => MacKeyboardLayout.Find(wanted, French).Should().BeNull();
}

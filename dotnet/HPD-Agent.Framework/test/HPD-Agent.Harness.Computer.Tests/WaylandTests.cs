using HPD.Agent.ToolHarness.Computer.Linux.Wayland;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The Wayland wire encoding and the generated virtual-keyboard keymap.</summary>
public class WaylandTests
{
    [Fact]
    public void A_message_carries_its_size_and_opcode_and_pads_strings()
    {
        var msg = new WireWriter().Uint(7).String("wl_seat").Message(2, 0);
        msg.Length.Should().Be(8 + 4 + 4 + 8); // header, uint, string length, "wl_seat\0" padded to 8
        BitConverter.ToUInt32(msg, 0).Should().Be(2u);
        (BitConverter.ToUInt32(msg, 4) >> 16).Should().Be((uint)msg.Length);
        (BitConverter.ToUInt32(msg, 4) & 0xFFFF).Should().Be(0u);
        BitConverter.ToUInt32(msg, 12).Should().Be(8u, "the string length counts its NUL");
    }

    [Fact]
    public void Fixed_point_is_24_8()
    {
        var msg = new WireWriter().Fixed(1.5).Message(1, 0);
        BitConverter.ToInt32(msg, 8).Should().Be(384);
    }

    [Fact]
    public void The_keymap_extends_a_real_map_with_the_needed_characters()
    {
        var map = new XkbKeymap();
        var e = map.Keycode(0xe9);
        map.Keycode(0x01002713).Should().Be(e + 1);
        map.Keycode(0xe9).Should().Be(e, "a keysym is placed once");
        var text = map.Text();
        text.Should().Contain("include \"evdev+aliases(qwerty)\"").And.Contain("include \"pc+us+inet(evdev)\"");
        text.Should().Contain("<HPD1> = " + (e + 1)).And.Contain("0x01002713");
        XkbKeymap.ModifierKeycode(XkbKeymap.Control).Should().Be(37);
    }
}

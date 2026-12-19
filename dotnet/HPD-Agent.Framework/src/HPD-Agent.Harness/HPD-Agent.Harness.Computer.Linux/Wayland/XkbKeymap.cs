using System.Globalization;
using System.Text;

namespace HPD.Agent.ToolHarness.Computer.Linux.Wayland;

/// <summary>
/// The XKB keymap for a virtual keyboard: a full evdev keymap (pc+us), so named keys and modifiers sit on their real
/// evdev keycodes where toolkits expect them, plus the characters one request needs on spare keycodes past 600
/// (spec keys.wayland_rules: add missing characters to a copy of a real keymap, as CUA does on niri). A bare keymap
/// with only the needed keysyms typed printable text but GTK ignored BackSpace, arrows and Ctrl chords (live run).
/// </summary>
internal sealed class XkbKeymap
{
    public const int Shift = 1, Control = 4, Mod1 = 8, Mod4 = 64; // xkb modifier mask bits

    private const int First = 600;
    public const int Capacity = 300;

    private readonly List<uint> _syms = [];

    /// <summary>The xkb keycode (evdev + 8) of a modifier in the pc+us map: Shift_L, Control_L, Alt_L, Super_L.</summary>
    public static int ModifierKeycode(int mask) => mask switch { Shift => 50, Control => 37, Mod1 => 64, _ => 133 };

    /// <summary>The xkb keycode of an extra character keysym (added if new); -1 when full.</summary>
    public int Keycode(uint keysym)
    {
        var i = _syms.IndexOf(keysym);
        if (i < 0)
        {
            if (_syms.Count >= Capacity) return -1;
            _syms.Add(keysym);
            i = _syms.Count - 1;
        }
        return First + i;
    }

    public string Text()
    {
        var b = new StringBuilder();
        b.Append("xkb_keymap {\nxkb_keycodes \"hpd\" {\n include \"evdev+aliases(qwerty)\"\n maximum = ").Append(First + Capacity).Append(";\n");
        for (var i = 0; i < _syms.Count; i++) b.Append(" <HPD").Append(i).Append("> = ").Append(First + i).Append(";\n");
        b.Append("};\nxkb_types \"hpd\" { include \"complete\" };\nxkb_compat \"hpd\" { include \"complete\" };\n");
        b.Append("xkb_symbols \"hpd\" {\n include \"pc+us+inet(evdev)\"\n");
        for (var i = 0; i < _syms.Count; i++)
            b.Append(" key <HPD").Append(i).Append("> { [ 0x").Append(_syms[i].ToString("x8", CultureInfo.InvariantCulture)).Append(" ] };\n");
        b.Append("};\n};\n");
        return b.ToString();
    }
}

using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Keys pressed together, as <c>type</c> writes them: modifiers and one key with a plus between, such as <c>primary+shift+z</c>.</summary>
/// <param name="Held">What is held.</param>
/// <param name="HoldsPrimary">Also Command where the browser runs on a Mac, and Ctrl elsewhere, which is known when it is sent.</param>
/// <param name="Name">The key, by its name or the character itself.</param>
internal readonly record struct KeyChord(KeyModifiers Held, bool HoldsPrimary, string Name, NativeKey Key)
{
    public const string Primary = "primary";

    public KeyModifiers On(bool mac) => HoldsPrimary ? Held | (mac ? KeyModifiers.Meta : KeyModifiers.Ctrl) : Held;

    /// <summary>What others call them, and what models write. Each means one key only.</summary>
    private static string Known(string name) => name.ToLowerInvariant() switch
    {
        "arrowup" => "up", "arrowdown" => "down", "arrowleft" => "left", "arrowright" => "right", "return" => "enter", "esc" => "escape", "control" => "ctrl", "cmd" or "command" => "meta", "option" => "alt", var other => other,
    };

    /// <exception cref="BrowserException">There is no such key, or it can be read in two ways.</exception>
    public static KeyChord Parse(string chord)
    {
        // The last one can be a plus itself: "ctrl++", "+".
        var text = chord.Trim();
        var at = text.Length > 1 ? text.LastIndexOf('+', text.Length - 2) : -1;
        var (before, last) = at < 0 ? ("", text) : (text[..at], text[(at + 1)..]);
        var (held, primary) = (KeyModifiers.None, false);
        foreach (var part in before.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = Known(part);
            if (name == Primary) primary = true;
            else if (BrowserKeys.Modifiers.FirstOrDefault(m => m.Name == name) is { Name: not null } modifier) held |= modifier.Modifier;
            else if (BrowserKeys.Named(name) is not null || part.Length == 1) throw new BrowserException(Refusal.UnsupportedKey, $"'{chord}' has two keys. One is pressed at a time: put the others in steps of their own.");
            else throw Unknown(part);
        }

        last = last.Trim();
        if (BrowserKeys.Named(Known(last)) is { } named) return new(held, primary, Known(last), named);
        if (last.Length == 1)
        {
            // With a modifier "Z" and "z" are the same key: shift is written out.
            var with = held != KeyModifiers.None || primary;
            // With shift the key prints its other character: shift+/ is a question mark.
            if (held.HasFlag(KeyModifiers.Shift) && BrowserKeys.Printing(last[0]) is { Shift: false } plain && Shifted(plain.Key) is { } other) return new(held, primary, other.Text!, other);
            if (BrowserKeys.Printing(with && !held.HasFlag(KeyModifiers.Shift) ? char.ToLowerInvariant(last[0]) : last[0]) is { } printing) return new(printing.Shift ? held | KeyModifiers.Shift : held, primary, last, printing.Key);
        }

        // It means either of two keys, which do different things.
        if (last.Equals("delete", StringComparison.OrdinalIgnoreCase)) throw new BrowserException(Refusal.AmbiguousKey, "'delete' is two keys. backspace removes what is before the cursor, forward_delete what is after it.");
        if (BrowserKeys.Modifiers.Any(m => m.Name == Known(last)) || last.Equals(Primary, StringComparison.OrdinalIgnoreCase)) throw new BrowserException(Refusal.UnsupportedKey, $"'{chord}' holds a key and presses none.");
        throw Unknown(last);
    }

    private static NativeKey? Shifted(NativeKey key)
    {
        for (var c = ' '; c <= '~'; c++)
            if (BrowserKeys.Printing(c) is { Shift: true } printing && printing.Key.Code == key.Code) return printing.Key;
        return null;
    }

    private static BrowserException Unknown(string key) => new(Refusal.UnsupportedKey, key.Length == 0 ? "No key is named." :
        $"There is no key '{key}'. Keys are a character, enter, tab, escape, space, backspace, forward_delete, insert, home, end, pageup, pagedown, left, up, right, down and f1 to f12, with alt, ctrl, meta, shift or primary before them and a plus between. Text goes in text.");
}

using HPD.TUI.Core;

namespace HPD.TUI.Terminal;

internal static class ConsoleKeyMapper
{
    public static KeyEvent Map(ConsoleKeyInfo key)
    {
        var modifiers = KeyModifiers.None;

        if ((key.Modifiers & ConsoleModifiers.Control) != 0)
        {
            modifiers |= KeyModifiers.Ctrl;
        }

        if ((key.Modifiers & ConsoleModifiers.Shift) != 0)
        {
            modifiers |= KeyModifiers.Shift;
        }

        if ((key.Modifiers & ConsoleModifiers.Alt) != 0)
        {
            modifiers |= KeyModifiers.Alt;
        }

        return key.Key switch
        {
            ConsoleKey.Enter => new KeyEvent(KeyCode.Enter, default, modifiers),
            ConsoleKey.Backspace => new KeyEvent(KeyCode.Backspace, default, modifiers),
            ConsoleKey.Delete => new KeyEvent(KeyCode.Delete, default, modifiers),
            ConsoleKey.Escape => new KeyEvent(KeyCode.Escape, default, modifiers),
            ConsoleKey.Tab => new KeyEvent(KeyCode.Tab, default, modifiers),
            ConsoleKey.Home => new KeyEvent(KeyCode.Home, default, modifiers),
            ConsoleKey.End => new KeyEvent(KeyCode.End, default, modifiers),
            ConsoleKey.PageUp => new KeyEvent(KeyCode.PageUp, default, modifiers),
            ConsoleKey.PageDown => new KeyEvent(KeyCode.PageDown, default, modifiers),
            ConsoleKey.UpArrow => new KeyEvent(KeyCode.UpArrow, default, modifiers),
            ConsoleKey.DownArrow => new KeyEvent(KeyCode.DownArrow, default, modifiers),
            ConsoleKey.LeftArrow => new KeyEvent(KeyCode.LeftArrow, default, modifiers),
            ConsoleKey.RightArrow => new KeyEvent(KeyCode.RightArrow, default, modifiers),
            _ when TryCreateRune(key.KeyChar, out var rune) => new KeyEvent(KeyCode.Character, rune, modifiers),
            _ when TryGetControlLetter(key, out var letter) =>
                new KeyEvent(KeyCode.Character, letter, modifiers | KeyModifiers.Ctrl),
            _ => new KeyEvent(KeyCode.Unknown, default, modifiers)
        };
    }

    // Ctrl+letter arrives as a control character (Ctrl+C is U+0003). It is reported as the lowercase letter with Ctrl,
    // the same key event a Ctrl+letter gesture is bound to.
    internal static bool TryGetControlLetter(ConsoleKeyInfo key, out Rune letter)
    {
        letter = default;
        var value = key.KeyChar;
        if (value is >= '\x01' and <= '\x1a' and not ('\b' or '\t' or '\n' or '\r'))
        {
            letter = new Rune((char)('a' + value - 1));
            return true;
        }

        if (key.Key is >= ConsoleKey.A and <= ConsoleKey.Z && (key.Modifiers & ConsoleModifiers.Control) != 0)
        {
            letter = new Rune((char)('a' + (key.Key - ConsoleKey.A)));
            return true;
        }

        return false;
    }

    private static bool TryCreateRune(char value, out Rune rune)
    {
        rune = default;
        if (value == '\0' || char.IsControl(value) || char.IsSurrogate(value))
        {
            return false;
        }

        rune = new Rune(value);
        return true;
    }
}

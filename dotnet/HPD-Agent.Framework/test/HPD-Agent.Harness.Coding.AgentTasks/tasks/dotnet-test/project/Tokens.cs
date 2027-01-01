namespace Text;

public enum TokenKind { Number, Plus, Minus, Times, Divide, Open, Close, End }

public readonly record struct Token(TokenKind Kind, double Value = 0);

public static class Tokens
{
    public static IEnumerable<Token> Read(string text)
    {
        for (var at = 0; at < text.Length; at++)
        {
            var c = text[at];
            if (char.IsWhiteSpace(c)) continue;
            if (char.IsDigit(c))
            {
                var from = at;
                while (at + 1 < text.Length && (char.IsDigit(text[at + 1]) || text[at + 1] == '.')) at++;
                yield return new(TokenKind.Number, double.Parse(text[from..(at + 1)], System.Globalization.CultureInfo.InvariantCulture));
                continue;
            }
            yield return new(c switch
            {
                '+' => TokenKind.Plus,
                '-' => TokenKind.Minus,
                '*' => TokenKind.Times,
                '/' => TokenKind.Divide,
                '(' => TokenKind.Open,
                ')' => TokenKind.Close,
                _ => throw new FormatException($"'{c}' at {at}"),
            });
        }
        yield return new(TokenKind.End);
    }
}

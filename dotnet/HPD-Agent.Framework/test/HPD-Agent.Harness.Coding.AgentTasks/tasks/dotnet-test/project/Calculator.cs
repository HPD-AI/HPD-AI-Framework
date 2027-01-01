namespace Text;

/// <summary>Works out "2 * (3 + 4)". Times and divide go before plus and minus, and what is equal goes from left to right.</summary>
public sealed class Calculator
{
    private readonly List<Token> _tokens;
    private int _at;

    private Calculator(string text) => _tokens = [.. Tokens.Read(text)];

    public static double Evaluate(string text)
    {
        var calculator = new Calculator(text);
        var value = calculator.Sum();
        return calculator.Peek == TokenKind.End ? value : throw new FormatException("more than one sum");
    }

    private TokenKind Peek => _tokens[_at].Kind;

    private Token Next() => _tokens[_at++];

    private double Sum()
    {
        var value = Product();
        while (Peek is TokenKind.Plus or TokenKind.Minus)
            value = Next().Kind == TokenKind.Plus ? value + Product() : value - Sum();
        return value;
    }

    private double Product()
    {
        var value = Factor();
        while (Peek is TokenKind.Times or TokenKind.Divide)
            value = Next().Kind == TokenKind.Times ? value * Factor() : value / Product();
        return value;
    }

    private double Factor()
    {
        var token = Next();
        switch (token.Kind)
        {
            case TokenKind.Number:
                return token.Value;
            case TokenKind.Minus:
                return -Sum();
            case TokenKind.Open:
                var value = Sum();
                if (Next().Kind != TokenKind.Close) throw new FormatException("a ')' is missing");
                return value;
            default:
                throw new FormatException($"{token.Kind} where a number belongs");
        }
    }
}

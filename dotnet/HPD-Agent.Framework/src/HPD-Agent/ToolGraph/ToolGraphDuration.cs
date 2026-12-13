using System.Globalization;

namespace HPD.Agent.ToolGraph;

/// <summary>Durations as the model writes them: a number and a unit, <c>500ms</c>, <c>90s</c>, <c>2m</c>, <c>1h</c>.</summary>
internal static class ToolGraphDuration
{
    public static bool TryParse(string text, out TimeSpan value)
    {
        value = default;
        var unit = text.EndsWith("ms", StringComparison.Ordinal) ? 2 : text.Length > 0 && text[^1] is 's' or 'm' or 'h' ? 1 : 0;
        if (unit == 0 || !double.TryParse(text.AsSpan(0, text.Length - unit), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) ||
            !double.IsFinite(amount) || amount <= 0)
            return false;
        var scale = text.AsSpan(text.Length - unit).ToString() switch
        {
            "ms" => TimeSpan.TicksPerMillisecond,
            "s" => TimeSpan.TicksPerSecond,
            "m" => TimeSpan.TicksPerMinute,
            _ => TimeSpan.TicksPerHour
        };
        var ticks = amount * scale;
        if (ticks >= TimeSpan.MaxValue.Ticks)
            return false;
        value = TimeSpan.FromTicks((long)ticks);
        return value > TimeSpan.Zero;
    }
}

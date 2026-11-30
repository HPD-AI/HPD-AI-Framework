#nullable enable

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests.Generated;

/// <summary>A decoded vector: its proto3 JSON form, its encoding by the generated code, and the fields the reader skipped.</summary>
internal sealed record ProtoJsonResult(string Json, byte[] Encoded, int SkippedFields);

/// <summary>The hand-written half of the generated JSON writer: value formats shared by every message.</summary>
internal static partial class ProtoJson
{
    private static ProtoJsonResult Finish<T>(T message, int skippedFields, Action<Utf8JsonWriter, T> write)
        where T : IProtoMessage
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer, message);
        }

        return new ProtoJsonResult(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan), message.ToByteArray(), skippedFields);
    }

    private static void WriteFloatingPoint(Utf8JsonWriter writer, double value)
    {
        if (double.IsNaN(value))
        {
            writer.WriteStringValue("NaN");
        }
        else if (double.IsPositiveInfinity(value))
        {
            writer.WriteStringValue("Infinity");
        }
        else if (double.IsNegativeInfinity(value))
        {
            writer.WriteStringValue("-Infinity");
        }
        else
        {
            writer.WriteNumberValue(value);
        }
    }

    private static void WriteEnum(Utf8JsonWriter writer, string? name, int value)
    {
        if (name is null)
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteStringValue(name);
        }
    }

    // google.protobuf.Duration in JSON: seconds with 0, 3, 6 or 9 fraction digits and an "s" suffix.
    internal static string FormatDuration(long seconds, int nanos)
    {
        string text = seconds.ToString(CultureInfo.InvariantCulture);
        if (nanos != 0)
        {
            string fraction = Math.Abs((long)nanos).ToString("D9", CultureInfo.InvariantCulture);
            if (fraction.EndsWith("000000", StringComparison.Ordinal))
            {
                fraction = fraction[..3];
            }
            else if (fraction.EndsWith("000", StringComparison.Ordinal))
            {
                fraction = fraction[..6];
            }

            text += "." + fraction;
            if (nanos < 0 && seconds == 0)
            {
                text = "-" + text;
            }
        }

        return text + "s";
    }

    // google.protobuf.Timestamp in JSON: RFC 3339 in UTC with 0, 3, 6 or 9 fraction digits.
    internal static string FormatTimestamp(long seconds, int nanos)
    {
        string text = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        if (nanos != 0)
        {
            string fraction = nanos.ToString("D9", CultureInfo.InvariantCulture);
            if (fraction.EndsWith("000000", StringComparison.Ordinal))
            {
                fraction = fraction[..3];
            }
            else if (fraction.EndsWith("000", StringComparison.Ordinal))
            {
                fraction = fraction[..6];
            }

            text += "." + fraction;
        }

        return text + "Z";
    }
}

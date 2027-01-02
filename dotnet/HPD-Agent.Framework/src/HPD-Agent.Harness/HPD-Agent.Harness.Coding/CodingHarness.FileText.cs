using System.Text;

public partial class CodingToolHarness
{
    private const int BinarySniffBytes = 8192;

    internal static bool LooksBinary(byte[] sample, bool hasTextBom)
    {
        if (sample.Length == 0 || hasTextBom)
            return false;

        var controlCount = 0;
        foreach (var value in sample)
        {
            if (value == 0)
                return true;

            var printable = value is 0x09 or 0x0A or 0x0D ||
                            value is >= 0x20 and <= 0x7E ||
                            value >= 0x80;

            if (!printable)
                controlCount++;
        }

        return controlCount > sample.Length * 0.10;
    }

    internal static Encoding? DetectBomEncoding(byte[] sample)
    {
        if (sample.Length >= 4)
        {
            if (sample[0] == 0xFF && sample[1] == 0xFE && sample[2] == 0x00 && sample[3] == 0x00)
                return new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
            if (sample[0] == 0x00 && sample[1] == 0x00 && sample[2] == 0xFE && sample[3] == 0xFF)
                return new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);
        }

        if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

        if (sample.Length >= 2)
        {
            if (sample[0] == 0xFF && sample[1] == 0xFE)
                return new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            if (sample[0] == 0xFE && sample[1] == 0xFF)
                return new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
        }

        return null;
    }
}

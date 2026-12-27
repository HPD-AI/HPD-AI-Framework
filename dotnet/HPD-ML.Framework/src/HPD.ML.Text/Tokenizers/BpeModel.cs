namespace HPD.ML.Text;

/// <summary>Byte pair encoding: the pieces, their numbers, and which two merge into which, in order.</summary>
internal sealed class BpeModel
{
    /// <summary>From a <c>.tiktoken</c> file: a base64 piece and its number in each line.</summary>
    public static BpeModel FromTiktoken(byte[] file) => throw new NotImplementedException();

    /// <summary>From GPT-2's two files. The markers are the pieces of the list written like <c>&lt;|endoftext|&gt;</c>.</summary>
    public static (BpeModel Model, Dictionary<string, int> Markers) FromGpt2(byte[] vocabulary, byte[] merges)
        => throw new NotImplementedException();

    /// <summary>From a <c>tokenizer.json</c> of a byte-level BPE. Anything it cannot do exactly is refused.</summary>
    public static (BpeModel Model, Split Split, Dictionary<string, int> Markers) FromHuggingFace(byte[] json)
        => throw new NotImplementedException();

    /// <summary>One above the largest number of a piece.</summary>
    public int Count => throw new NotImplementedException();

    /// <summary>Adds the numbers of one piece, as <see cref="Splitter"/> cuts it, in UTF-8. Safe from any thread.</summary>
    public void Encode(ReadOnlySpan<byte> piece, List<int> ids) => throw new NotImplementedException();

    /// <summary>The bytes of a piece, or none for a number that has no piece.</summary>
    public ReadOnlySpan<byte> Bytes(int id) => throw new NotImplementedException();

    public void Save(BinaryWriter writer) => throw new NotImplementedException();

    public static BpeModel Load(BinaryReader reader) => throw new NotImplementedException();
}

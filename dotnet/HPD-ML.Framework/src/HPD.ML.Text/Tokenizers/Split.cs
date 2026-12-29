namespace HPD.ML.Text;

/// <summary>How a text is first cut into pieces, inside which letters are then merged.</summary>
public enum Split
{
    // Saved as a number, so append new ones.
    /// <summary>That of GPT-2, which many others took over.</summary>
    Gpt2,

    /// <summary>That of GPT-3.5 and GPT-4.</summary>
    Cl100k,

    /// <summary>That of GPT-4o.</summary>
    O200k,

    /// <summary>That of Llama 3.</summary>
    Llama3
}

namespace HPD.ML.NeuralNetworks;

/// <summary>
/// How a <see cref="Generator"/> picks words and when it stops. Words are numbers. A combination that makes no sense
/// throws when the generator is made, and nothing is silently ignored.
/// </summary>
/// <remarks>
/// Without settings it takes the likeliest word every time (greedy) and goes on until the network is full, or for ever
/// if nothing limits it. Set <see cref="Temperature"/> above 0 to sample.
/// </remarks>
public sealed record GenerationOptions
{
    // Length and stopping.

    /// <summary>The most new words of an answer.</summary>
    public int? MaxNewTokens { get; init; }

    /// <summary>The fewest new words: until then no answer ends with one of the <see cref="EndTokens"/>.</summary>
    public int MinNewTokens { get; init; }

    /// <summary>The longest text, the prompt included. Give this or <see cref="MaxNewTokens"/>, not both.</summary>
    public int? MaxTotalTokens { get; init; }

    /// <summary>
    /// After how long, from the start of the run, no more words are picked. It is looked at after each word, so every
    /// answer has at least one.
    /// </summary>
    public TimeSpan? MaxTime { get; init; }

    /// <summary>Words that end an answer. The one that ends it is part of the answer.</summary>
    public IReadOnlyList<int> EndTokens { get; init; } = [];

    // Picking.

    /// <summary>0 takes the likeliest word every time. Above 0, words are sampled: see <see cref="TemperatureFilter"/>.</summary>
    public float Temperature { get; init; }

    /// <summary>The same seed gives the same answers to the same prompt. Null is 0.</summary>
    public int? Seed { get; init; }

    /// <summary>How many answers to one prompt. They are computed side by side.</summary>
    public int Answers { get; init; } = 1;

    /// <summary>See <see cref="TopKFilter"/>.</summary>
    public int? TopK { get; init; }

    /// <summary>See <see cref="TopPFilter"/>.</summary>
    public float? TopP { get; init; }

    /// <summary>See <see cref="MinPFilter"/>.</summary>
    public float? MinP { get; init; }

    /// <summary>See <see cref="TopHFilter"/>.</summary>
    public float? TopH { get; init; }

    /// <summary>See <see cref="TypicalFilter"/>.</summary>
    public float? TypicalP { get; init; }

    /// <summary>See <see cref="EpsilonCutoffFilter"/>.</summary>
    public float? EpsilonCutoff { get; init; }

    /// <summary>See <see cref="EtaCutoffFilter"/>.</summary>
    public float? EtaCutoff { get; init; }

    /// <summary>The fewest words that the cuts above leave.</summary>
    public int MinTokensToKeep { get; init; } = 1;

    /// <summary>How often XTC is done. See <see cref="XtcFilter"/>.</summary>
    public float? XtcProbability { get; init; }

    /// <summary>The threshold of XTC, 0.1 if not given.</summary>
    public float? XtcThreshold { get; init; }

    /// <summary>Words that XTC never rules out, besides the <see cref="EndTokens"/>.</summary>
    public IReadOnlyList<int> XtcIgnoredTokens { get; init; } = [];

    // Repeats.

    /// <summary>See <see cref="RepeatPenaltyFilter"/>.</summary>
    public float? RepeatPenalty { get; init; }

    /// <summary>See <see cref="PresencePenaltyFilter"/>.</summary>
    public float? PresencePenalty { get; init; }

    /// <summary>See <see cref="FrequencyPenaltyFilter"/>.</summary>
    public float? FrequencyPenalty { get; init; }

    /// <summary>How many of the last words the three penalties look at, the prompt included; null for all.</summary>
    public int? PenaltyWindow { get; init; }

    /// <summary>See <see cref="NoRepeatNGramFilter"/>.</summary>
    public int? NoRepeatNGramSize { get; init; }

    /// <summary>See <see cref="GrowingLengthPenaltyFilter"/>.</summary>
    public GrowingLengthPenalty? LengthPenalty { get; init; }

    // Steering.

    /// <summary>Runs of words that never come. See <see cref="BannedSequencesFilter"/>.</summary>
    public IReadOnlyList<IReadOnlyList<int>> BannedSequences { get; init; } = [];

    /// <summary>See <see cref="SequenceBoostFilter"/>.</summary>
    public IReadOnlyList<SequenceBoost> SequenceBoosts { get; init; } = [];

    /// <summary>Words that never come.</summary>
    public IReadOnlyList<int> SuppressTokens { get; init; } = [];

    /// <summary>Words that are not the first new one.</summary>
    public IReadOnlyList<int> SuppressAtStart { get; init; } = [];

    /// <summary>See <see cref="ForcedFirstTokenFilter"/>.</summary>
    public int? ForcedFirstToken { get; init; }

    /// <summary>See <see cref="ForcedLastTokenFilter"/>.</summary>
    public int? ForcedLastToken { get; init; }

    /// <summary>See <see cref="RemoveNotFiniteFilter"/>. Without it, a NaN score throws.</summary>
    public bool RemoveNotFinite { get; init; }

    // Running.

    /// <summary>
    /// The most words of the prompt that the network reads at once. A prompt is read in as many full chunks as it has,
    /// and what is left in pieces whose lengths are powers of two, the largest first: with 32, a prompt of 16 words takes one
    /// run and one of 45 takes 32, 8, 4 and 1. New words are read one at a time. An engine that builds a program for each
    /// shape builds one for each length of a piece that has come up: with 32, at most six, however long the prompts are.
    /// </summary>
    public int PromptChunk { get; init; } = 32;

    /// <summary>
    /// The filters that these settings ask for, in the order in which they run: first what rules words in or out, then,
    /// when sampling, the temperature and the cuts. A <see cref="Generator"/> starts with this list.
    /// </summary>
    public List<ITokenFilter> MakeFilters()
    {
        Check();
        var filters = new List<ITokenFilter>();
        if (RemoveNotFinite)
            filters.Add(new RemoveNotFiniteFilter());
        if (SequenceBoosts.Count > 0)
            filters.Add(new SequenceBoostFilter(SequenceBoosts));
        if (RepeatPenalty is { } repeat)
            filters.Add(new RepeatPenaltyFilter(repeat, PenaltyWindow));
        if (PresencePenalty is { } presence)
            filters.Add(new PresencePenaltyFilter(presence, PenaltyWindow));
        if (FrequencyPenalty is { } frequency)
            filters.Add(new FrequencyPenaltyFilter(frequency, PenaltyWindow));
        if (NoRepeatNGramSize is { } size)
            filters.Add(new NoRepeatNGramFilter(size));
        if (BannedSequences.Count > 0)
            filters.Add(new BannedSequencesFilter(BannedSequences));
        if (MinNewTokens > 0)
            filters.Add(new MinNewTokensFilter(MinNewTokens, EndTokens));
        if (ForcedFirstToken is { } first)
            filters.Add(new ForcedFirstTokenFilter(first));
        if (ForcedLastToken is { } last)
            filters.Add(new ForcedLastTokenFilter(last));
        if (LengthPenalty is { } length)
            filters.Add(new GrowingLengthPenaltyFilter(length, EndTokens));
        if (SuppressTokens.Count > 0)
            filters.Add(new SuppressTokensFilter(SuppressTokens));
        if (SuppressAtStart.Count > 0)
            filters.Add(new SuppressAtStartFilter(SuppressAtStart));

        if (Temperature == 0)
            return filters;
        if (Temperature != 1)
            filters.Add(new TemperatureFilter(Temperature));
        if (TopH is { } h)
            filters.Add(new TopHFilter(h));
        if (TopK is { } k)
            filters.Add(new TopKFilter(k));
        if (TopP is { } p)
            filters.Add(new TopPFilter(p, MinTokensToKeep));
        if (MinP is { } min)
            filters.Add(new MinPFilter(min, MinTokensToKeep));
        if (TypicalP is { } typical)
            filters.Add(new TypicalFilter(typical, MinTokensToKeep));
        if (EpsilonCutoff is { } epsilon)
            filters.Add(new EpsilonCutoffFilter(epsilon, MinTokensToKeep));
        if (EtaCutoff is { } eta)
            filters.Add(new EtaCutoffFilter(eta, MinTokensToKeep));
        if (XtcProbability is { } probability)
            filters.Add(new XtcFilter(probability, XtcThreshold ?? 0.1f, [.. XtcIgnoredTokens, .. EndTokens]));
        return filters;
    }

    // What each filter cannot check about itself: how the settings go together.
    private void Check()
    {
        ArgumentNullException.ThrowIfNull(EndTokens);
        ArgumentNullException.ThrowIfNull(XtcIgnoredTokens);
        ArgumentNullException.ThrowIfNull(BannedSequences);
        ArgumentNullException.ThrowIfNull(SequenceBoosts);
        ArgumentNullException.ThrowIfNull(SuppressTokens);
        ArgumentNullException.ThrowIfNull(SuppressAtStart);
        Scores.Words(EndTokens, nameof(EndTokens));

        Must(Temperature >= 0 && float.IsFinite(Temperature), "Temperature is 0 or more.");
        bool cuts = TopK is not null || TopP is not null || MinP is not null || TypicalP is not null
            || EpsilonCutoff is not null || EtaCutoff is not null;
        Must(Temperature > 0 || !(cuts || TopH is not null || XtcProbability is not null || Seed is not null || Answers > 1),
            "TopK, TopP, MinP, TopH, TypicalP, the cutoffs, XTC, Seed and Answers are for sampling: set Temperature above 0.");
        Must(Answers >= 1, "Answers is at least 1.");
        Must(PromptChunk >= 1, "PromptChunk is at least 1.");
        Must(MinTokensToKeep >= 1, "MinTokensToKeep is at least 1.");
        Must(MinTokensToKeep == 1 || cuts, "MinTokensToKeep needs a cut: TopK, TopP, MinP, TypicalP, EpsilonCutoff or EtaCutoff.");
        Must(TopK is null || TopK >= MinTokensToKeep, "TopK is at least 1, and not below MinTokensToKeep.");
        Must(XtcProbability is not null || XtcThreshold is null && XtcIgnoredTokens.Count == 0,
            "XtcThreshold and XtcIgnoredTokens need XtcProbability.");
        Must(PenaltyWindow is null || RepeatPenalty is not null || PresencePenalty is not null || FrequencyPenalty is not null,
            "PenaltyWindow needs a repeat, presence or frequency penalty.");

        Must(MaxNewTokens is null or >= 1, "MaxNewTokens is at least 1.");
        Must(MaxTotalTokens is null or >= 2, "MaxTotalTokens is at least 2: a prompt and a new word.");
        Must(MaxNewTokens is null || MaxTotalTokens is null, "Give MaxNewTokens or MaxTotalTokens, not both.");
        Must(MaxTime is null || MaxTime > TimeSpan.Zero, "MaxTime is above 0.");
        Must(MinNewTokens >= 0, "MinNewTokens is 0 or more.");
        Must(MinNewTokens == 0 || EndTokens.Count > 0, "MinNewTokens needs EndTokens.");
        Must(!(MinNewTokens > MaxNewTokens), "MinNewTokens is above MaxNewTokens.");
        Must(LengthPenalty is null || EndTokens.Count > 0, "LengthPenalty needs EndTokens.");

        if (ForcedFirstToken is { } first)
        {
            Must(!SuppressTokens.Contains(first) && !SuppressAtStart.Contains(first) && !Banned(first),
                "ForcedFirstToken is also suppressed or banned.");
            Must(MinNewTokens == 0 || !EndTokens.Contains(first), "ForcedFirstToken ends the answer before MinNewTokens.");
            Must(!(MaxNewTokens == 1 && ForcedLastToken is { } only && only != first),
                "With one new word, ForcedFirstToken and ForcedLastToken must be the same.");
        }
        if (ForcedLastToken is { } last)
        {
            Must(!SuppressTokens.Contains(last) && !Banned(last), "ForcedLastToken is also suppressed or banned.");
            Must(!(MaxNewTokens == 1 && SuppressAtStart.Contains(last)), "ForcedLastToken is also suppressed at the start.");
        }

        bool Banned(int word) => BannedSequences.Any(s => s.Count == 1 && s[0] == word);

        static void Must(bool holds, string message)
        {
            if (!holds)
                throw new ArgumentException(message);
        }
    }
}

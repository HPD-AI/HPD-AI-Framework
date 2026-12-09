using HPD.Agent.Audio.Endpointing;
using HPD.Agent.Audio.Providers;
using HPD.Agent.Authority;
using HPD.Agent.Voice.Providers;

namespace HPD.Agent.Audio.Tests;

public sealed class StreamingTranscriptObservationNormalizerTests
{
    [Fact]
    public void Managed_bridge_commits_exactly_one_requested_finality_class()
    {
        Assert.False(ManagedStreamingSpeechToTextSource.IsAutomaticCommitObservation(
            StreamingSpeechToTextObservationKind.CommittedTranscript, timestampsRequested:true));
        Assert.True(ManagedStreamingSpeechToTextSource.IsAutomaticCommitObservation(
            StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps, timestampsRequested:true));
        Assert.True(ManagedStreamingSpeechToTextSource.IsAutomaticCommitObservation(
            StreamingSpeechToTextObservationKind.CommittedTranscript, timestampsRequested:false));
        Assert.False(ManagedStreamingSpeechToTextSource.IsAutomaticCommitObservation(
            StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps, timestampsRequested:false));
    }

    [Theory]
    [InlineData((int)StreamingSpeechToTextObservationKind.PartialTranscript, "h", true)]
    [InlineData((int)StreamingSpeechToTextObservationKind.FinalTranscript, "hello", true)]
    [InlineData((int)StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps, "hello", true)]
    [InlineData((int)StreamingSpeechToTextObservationKind.PartialTranscript, "", false)]
    [InlineData((int)StreamingSpeechToTextObservationKind.Unknown, "hello", false)]
    public void Managed_bridge_qualifies_only_text_bearing_speech_observations(
        int kindValue, string text, bool expected)
    {
        Assert.Equal(expected, ManagedStreamingSpeechToTextSource.IsSpeechEvidenceObservation(new()
        {
            ProviderSessionEpoch = 1,
            Sequence = 1,
            Kind = (StreamingSpeechToTextObservationKind)kindValue,
            Text = text
        }));
    }

    [Theory]
    [InlineData((int)StreamingSpeechToTextObservationKind.PartialTranscript)]
    [InlineData((int)StreamingSpeechToTextObservationKind.FinalTranscript)]
    [InlineData((int)StreamingSpeechToTextObservationKind.FinalTranscriptWithTimestamps)]
    [InlineData((int)StreamingSpeechToTextObservationKind.CommittedTranscript)]
    [InlineData((int)StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps)]
    [InlineData((int)StreamingSpeechToTextObservationKind.Error)]
    [InlineData((int)StreamingSpeechToTextObservationKind.Unknown)]
    [InlineData((int)StreamingSpeechToTextObservationKind.SessionClosed)]
    public void EveryQualifiedProviderObservationEntersClosedTranscriptUnion(int kindValue)
    {
        var kind = (StreamingSpeechToTextObservationKind)kindValue;
        var normalized = new StreamingTranscriptObservationNormalizer(Authority()).Normalize(new()
        {
            ProviderSessionEpoch = 1,
            Sequence = 1,
            Kind = kind,
            Text = kind == StreamingSpeechToTextObservationKind.Error ? null : "hello",
            ProviderEventType = kind.ToString(),
            LanguageCode = "en"
        });

        Assert.NotEmpty(normalized);
        Assert.All(normalized, static item => Assert.IsAssignableFrom<TranscriptObservation>(item));
        Assert.Equal(Enumerable.Range(1, normalized.Count).Select(static value => (ulong)value),
            normalized.Select(static item => item.SourceSequence));
        Assert.All(normalized, static item => Assert.True(item.ProvenanceDigest != default));
    }

    [Fact]
    public void GapAndEpochTransitionFailClosed()
    {
        var gap = new StreamingTranscriptObservationNormalizer(Authority());
        _ = gap.Normalize(Observation(1, 1));
        Assert.Throws<InvalidDataException>(() => gap.Normalize(Observation(1, 3)));

        var epoch = new StreamingTranscriptObservationNormalizer(Authority());
        _ = epoch.Normalize(Observation(1, 1));
        Assert.Throws<InvalidDataException>(() => epoch.Normalize(Observation(2, 2)));
    }

    private static StreamingSpeechToTextObservation Observation(ulong epoch, ulong sequence) => new()
    {
        ProviderSessionEpoch = epoch, Sequence = sequence,
        Kind = StreamingSpeechToTextObservationKind.PartialTranscript, Text = "hello"
    };

    private static ExpectedAuthorityVectorV1 Authority() => ExpectedAuthorityVectorV1.Create(
        new(RuntimeGenerationId.Create(), LiveSessionId.Create()),
        [new AuthorityAxisValueV1.Graph(GraphGenerationId.Create()),
         new AuthorityAxisValueV1.Activity(ActivityGenerationId.Create()),
         new AuthorityAxisValueV1.Provider(ProviderGenerationId.Create())]);
}

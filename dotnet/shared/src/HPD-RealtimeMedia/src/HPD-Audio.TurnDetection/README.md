# HPD-Audio.TurnDetection

The end-of-turn detector contract for HPD realtime media, with no native dependencies and no agent
types:

```csharp
public interface IEndOfTurnDetector
{
    ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct);
}

public sealed record EndOfTurnRequest
{
    public required ReadOnlyMemory<float> Audio { get; init; }   // last <= 8 s, 16 kHz mono
    public string? Transcript { get; init; }
    public string? LastAssistantText { get; init; }
    public string? Language { get; init; }
}

public sealed record EndOfTurnResult(double Probability, bool Eager = false);
```

Each detector reads only the fields it understands. `HPD-Audio.TurnDetection.SmartTurn` is an
audio detector. Ask a detector on `VoiceActivityEventKind.EndOfTurnCheck` from
`HPD-Audio.VoiceActivity`, with `VoiceActivityMonitor.GetRecentAudio(EndOfTurnAudio.MaximumDuration)`
as the audio. With no detector, a turn ends on silence alone at `VoiceActivityEventKind.SilenceTimeout`.

## Install

```bash
dotnet add package HPD-Audio.TurnDetection
```

## Use When

Use this package to write or consume an end-of-turn detector without depending on a particular model.

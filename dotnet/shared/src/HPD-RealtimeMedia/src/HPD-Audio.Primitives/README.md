# HPD-Audio.Primitives

Universal decoded audio primitives and source/sink contracts for HPD realtime media infrastructure.
`IClearableAudioSink` is a sink that queues what it accepts and can report (`QueuedDuration`) and
drop (`ClearAsync`) that queue, such as speech the listener interrupted.
`AudioChannelMixer` converts interleaved PCM16 between mono and stereo (stereo is averaged to mono,
mono is copied to both channels), and `ChannelMixingAudioSink` applies it to every frame written to
a sink.

Sources to play into a call with `CallAudio.PlayAsync`, which converts them to the call's format:

- `AudioSources.Tone(frequencyHz, format, duration, levelDbfs)`: a sine tone with continuous phase,
  for a set duration or until disposed.
- `AudioSources.Silence(format, duration)`.
- `WavAudioSource(path)` or `WavAudioSource(stream)`: a RIFF/WAVE file of 16-bit PCM, mono or
  stereo, at any rate, including `WAVE_FORMAT_EXTENSIBLE` with a PCM subformat. Any other encoding
  throws `NotSupportedException` naming it; a malformed file throws `InvalidDataException`.

```csharp
await using var greeting = new WavAudioSource("greeting.wav");
await call.Audio.PlayAsync(greeting, ct);
```

## Install

```bash
dotnet add package HPD-Audio.Primitives
```

## Use When

Use this package for the frame, source, and sink contracts every HPD realtime media audio package
shares, and for audio to play into calls.

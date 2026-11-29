# HPD-Audio.Primitives

Universal decoded audio primitives and source/sink contracts for HPD realtime media infrastructure.
`IClearableAudioSink` is a sink that queues what it accepts and can report (`QueuedDuration`) and
drop (`ClearAsync`) that queue, such as speech the listener interrupted.
`AudioChannelMixer` converts interleaved PCM16 between mono and stereo (stereo is averaged to mono,
mono is copied to both channels), and `ChannelMixingAudioSink` applies it to every frame written to
a sink.

## Install

```bash
dotnet add package HPD-Audio.Primitives
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.

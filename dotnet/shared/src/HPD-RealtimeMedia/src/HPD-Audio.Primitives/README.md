# HPD-Audio.Primitives

Universal decoded audio primitives and source/sink contracts for HPD realtime media infrastructure.
`IClearableAudioSink` is a sink that queues what it accepts and can report (`QueuedDuration`) and
drop (`ClearAsync`) that queue, such as speech the listener interrupted.

## Install

```bash
dotnet add package HPD-Audio.Primitives
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.

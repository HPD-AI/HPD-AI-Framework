# HPD-Audio.Resampling

Streaming PCM16 resampling for HPD realtime media: `AudioResampler`, a windowed-sinc polyphase
resampler between 8, 16, 24, 32, 44.1, and 48 kHz (mono or stereo), and the adapters
`ResamplingFrameViewSink`, `ResamplingAudioSink`, and `ResamplingAudioSource`.

## Install

```bash
dotnet add package HPD-Audio.Resampling
```

## Use When

Use this package to connect audio at one sample rate to a sink, source, or call at another, for
example 8 kHz telephony and 16 or 24 kHz speech models. 20 ms in gives exactly 20 ms out, and the
steady state does not allocate.

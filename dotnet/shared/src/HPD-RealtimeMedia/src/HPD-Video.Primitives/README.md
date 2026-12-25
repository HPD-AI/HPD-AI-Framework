# HPD-Video.Primitives

Decoded video frames for HPD realtime media: the I420 and NV12 pixel formats, plane layouts, retained
frames with their leases, a recycling frame pool, sources and sinks, a bounded frame pipe, and scaling, conversion
and rotation.

## Install

```bash
dotnet add package HPD-Video.Primitives
```

## Frames and ownership

- `VideoFrame` and `VideoFrameView` describe planes and their strides. Odd sizes are valid; chroma is rounded up.
- `OwnedVideoFrame` holds all its planes contiguously in one lease. Dispose it exactly once.
- `RecyclingVideoFramePool` is the default `IVideoFramePool`: renting and returning allocate nothing in steady state.
- `IVideoFrameSink` borrows a frame for the call. `IOwnedVideoFrameSink` takes the lease when it returns true.

## Sources and sinks

`IVideoSource.ReadAsync` gives the next frame, which the caller disposes, or null at the end. `IVideoSink` takes
borrowed and owned frames; its `TryWrite` never makes a writer wait.

`BoundedVideoFramePipe` is both, for any number of writers and one reader. A full pipe drops its oldest frame and counts
it (`DroppedFrameCount`). An owned frame passes through without a copy; a borrowed one is copied into a pooled frame.
`Complete` ends the stream after the queued frames; `DisposeAsync` returns the unread ones to their pools. A refused
owned frame stays the caller's.

`WriteAsync` waits for room instead of dropping, for a producer faster than its reader. It takes an owned frame: true means
the pipe has it; false (completed or disposed first) and `OperationCanceledException` leave it with the caller. Waiting
writers are served in order. `TryWrite` into a full pipe does not wait behind them: it drops the oldest queued frame and
takes its place.

## Transforms

`VideoFrameTransform.Scale` takes I420 or NV12 and writes either, at any size; at the same size it only converts. Each
destination sample is the average of the source area it covers, so enlarging repeats samples and blends only those on
an edge. `VideoFrameTransform.Rotate` turns a frame 0, 90, 180 or 270 degrees clockwise. Both write into a frame the
caller provides, write samples only, and allocate nothing in steady state.

# HPD-Video.Primitives

Decoded video frames for HPD realtime media: the I420 and NV12 pixel formats, plane layouts, retained
frames with their leases, a recycling frame pool, and borrowing and owning frame sinks.

## Frames and ownership

- `VideoFrame` and `VideoFrameView` describe planes and their strides. Odd sizes are valid; chroma is rounded up.
- `OwnedVideoFrame` holds all its planes contiguously in one lease. Dispose it exactly once.
- `RecyclingVideoFramePool` is the default `IVideoFramePool`: renting and returning allocate nothing in steady state.
- `IVideoFrameSink` borrows a frame for the call. `IOwnedVideoFrameSink` takes the lease when it returns true.

The package is not published yet: it ships with `VideoPipeline` (V-S4).

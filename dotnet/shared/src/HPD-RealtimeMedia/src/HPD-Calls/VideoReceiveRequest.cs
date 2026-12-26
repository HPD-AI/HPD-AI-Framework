#nullable enable

namespace HPD.Calls;

/// <summary>
/// What the application wants to receive of one video (<see cref="CallVideo.ReceiveRequest"/>): one value for the whole
/// wish, so that the newest one wins and nothing set before there is a picture is lost. It is a wish: the sender gives the
/// nearest size it has, and <see cref="CallVideo.Statistics"/> says what comes.
/// </summary>
/// <remarks>
/// A width or height outside 16 to 8192, or a frame rate outside 0.1 to 120, is ignored as if it were not set, and logged once.
/// </remarks>
public sealed record VideoReceiveRequest
{
    /// <summary>Gets the wish for everything the sender has.</summary>
    public static VideoReceiveRequest Full { get; } = new();

    /// <summary>Gets the wish for no picture for now.</summary>
    public static VideoReceiveRequest Paused { get; } = new() { IsPaused = true };

    /// <summary>Gets the widest picture wanted, or null for no limit.</summary>
    public int? MaxWidth { get; init; }

    /// <summary>Gets the highest picture wanted, or null for no limit.</summary>
    public int? MaxHeight { get; init; }

    /// <summary>
    /// Gets the most frames a second wanted, or null for no limit. Where the sender cannot be asked, the frames above it are
    /// dropped after decoding.
    /// </summary>
    public double? MaxFrameRate { get; init; }

    /// <summary>Gets a value indicating whether no picture is wanted for now.</summary>
    public bool IsPaused { get; init; }

    internal VideoReceiveRequest Bounded()
    {
        int? width = MaxWidth is >= 16 and <= 8192 ? MaxWidth : null;
        int? height = MaxHeight is >= 16 and <= 8192 ? MaxHeight : null;
        double? frameRate = MaxFrameRate is >= 0.1 and <= 120 ? MaxFrameRate : null;
        return width == MaxWidth && height == MaxHeight && Nullable.Equals(frameRate, MaxFrameRate)
            ? this
            : this with { MaxWidth = width, MaxHeight = height, MaxFrameRate = frameRate };
    }
}

/// <summary>
/// What a call kind asks the other side for, as <see cref="CallVideoRoute.ReceiveWanted"/> returns it: the application's
/// wish, and whether anybody reads the video.
/// </summary>
/// <param name="Request">The application's wish (<see cref="CallVideo.ReceiveRequest"/>).</param>
/// <param name="IsRead">
/// Whether the video is read: a read is pending, or one ended within the unread timeout. False before the first read.
/// </param>
public readonly record struct VideoReceiveWanted(VideoReceiveRequest Request, bool IsRead)
{
    /// <summary>Gets a value indicating whether no picture is wanted now, for either reason of this side.</summary>
    public bool IsPaused => Request.IsPaused || !IsRead;
}

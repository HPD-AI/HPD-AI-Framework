#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// Validates sender encodings as W3C WebRTC <c>addTransceiver</c> ("addTransceiver sendEncodings validation steps") and
/// <c>setParameters</c> say, and refuses scalability modes and more encodings than a sender takes.
/// </summary>
internal static class RtpEncodingValidation
{
    /// <summary>The most encodings a video sender takes.</summary>
    internal const int MaxVideoEncodings = 3;

    // The longest rid the one-byte header extension form carries (RFC 8285 section 4.2): a longer one could be left out of the packets.
    private const int MaxRidLength = 16;
    // The modes an encoding is sent in: one size each, which needs no more than a name of W3C's list for the encoder.
    private static void CheckScalability(RtpMediaKind kind, string? mode)
    {
        if (mode is not null && (kind != RtpMediaKind.Video || mode is not ("L1T1" or "L1T2" or "L1T3")))
        {
            throw new NotSupportedException(kind == RtpMediaKind.Video
                ? $"The scalability mode '{mode}' is not supported: L1T1, L1T2 and L1T3 are."
                : "Audio has no scalability mode.");
        }
    }

    /// <summary>Refuses a media kind that is not defined.</summary>
    internal static void CheckKind(RtpMediaKind kind)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The media kind is not defined.");
        }
    }

    /// <summary>
    /// Validates the encodings of a new sender. Throws <see cref="ArgumentException"/> for a malformed or inconsistent rid,
    /// <see cref="ArgumentOutOfRangeException"/> for a scale below 1.0 or a frame rate of 0 or less, and
    /// <see cref="NotSupportedException"/> for more encodings than the kind takes or a scalability mode; strips the video-only members
    /// from an audio encoding and the rid from a lone encoding.
    /// </summary>
    internal static RtpEncodingParameters[] ValidateForNewSender(RtpMediaKind kind, IReadOnlyList<RtpEncodingParameters>? encodings)
    {
        if (encodings is null || encodings.Count == 0)
        {
            return [new RtpEncodingParameters()];
        }

        ValidateRids(encodings);
        int most = kind == RtpMediaKind.Video ? MaxVideoEncodings : 1;
        if (encodings.Count > most)
        {
            throw new NotSupportedException(kind == RtpMediaKind.Video ? $"A video sender takes at most {most} encodings." : "An audio sender takes one encoding.");
        }

        ValidateRanges(encodings);
        if (encodings.Count > 1)
        {
            foreach (RtpEncodingParameters encoding in encodings)
            {
                if (encoding.Rid is null || encoding.Rid.Length > MaxRidLength)
                {
                    throw new ArgumentException($"Each of several encodings needs a rid of at most {MaxRidLength} characters.", "encodings");
                }
            }
        }

        foreach (RtpEncodingParameters encoding in encodings)
        {
            if (encoding.Ssrc is not null || encoding.RtxSsrc is not null)
            {
                throw new ArgumentException("Ssrc and RtxSsrc are read-only: the sender assigns them.", "encodings");
            }
        }

        RefuseUnsupported(kind, encodings);
        RtpEncodingParameters[] result = Normalize(kind, encodings);

        // W3C addTransceiver: without any scale, several encodings halve from one to the next, the last one full size.
        if (result.Length > 1 && Array.TrueForAll(result, static encoding => encoding.ScaleResolutionDownBy is null))
        {
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = result[i] with { ScaleResolutionDownBy = 1 << (result.Length - 1 - i) };
            }
        }

        return result;
    }

    /// <summary>Validates the encodings <see cref="RtpSender.SetParameters"/> takes, against the current ones.</summary>
    internal static RtpEncodingParameters[] ValidateForSetParameters(
        RtpMediaKind kind,
        IReadOnlyList<RtpEncodingParameters> encodings,
        IReadOnlyList<RtpEncodingParameters> current,
        RtpCodecParameters? negotiatedCodec)
    {
        ArgumentNullException.ThrowIfNull(encodings);
        if (encodings.Count != current.Count)
        {
            throw new InvalidOperationException("The number of encodings cannot change: setParameters does not renegotiate.");
        }

        for (int i = 0; i < encodings.Count; i++)
        {
            // The rid is read-only, and a lone encoding has none; a difference at any index is a change or a re-ordering.
            if (!string.Equals(encodings[i].Rid, current[i].Rid, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The encodings cannot be re-ordered and a rid cannot change.");
            }

            if (encodings[i].Ssrc != current[i].Ssrc || encodings[i].RtxSsrc != current[i].RtxSsrc)
            {
                throw new InvalidOperationException("Ssrc and RtxSsrc are read-only: they cannot be changed by setParameters.");
            }
        }

        foreach (RtpEncodingParameters encoding in encodings)
        {
            CheckScalability(kind, encoding.ScalabilityMode);
            if (encoding.Codec is { } codec && (negotiatedCodec is null || !codec.Matches(negotiatedCodec)))
            {
                throw new InvalidOperationException("The encoding's codec is not a negotiated send codec.");
            }
        }

        ValidateRanges(encodings);
        return Normalize(kind, encodings, keepRid: true);
    }

    /// <summary>Whether <paramref name="rid"/> matches the RFC 8851 section 10 <c>rid-id</c> grammar: <c>1*(alpha-numeric / "-" / "_")</c>.</summary>
    internal static bool IsValidRid(string? rid)
    {
        if (string.IsNullOrEmpty(rid))
        {
            return false;
        }

        foreach (char ch in rid)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-' && ch != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateRids(IReadOnlyList<RtpEncodingParameters> encodings)
    {
        int withRid = 0;
        foreach (RtpEncodingParameters encoding in encodings)
        {
            if (encoding is null)
            {
                throw new ArgumentException("An encoding is null.", "encodings");
            }

            if (encoding.Rid is { } rid)
            {
                if (!IsValidRid(rid))
                {
                    throw new ArgumentException($"The rid '{rid}' does not match 1*(alpha-numeric / \"-\" / \"_\") (RFC 8851 section 10).", "encodings");
                }

                withRid++;
            }
        }

        if (withRid != 0 && withRid != encodings.Count)
        {
            throw new ArgumentException("Some but not all encodings have a rid.", "encodings");
        }

        for (int i = 0; i < encodings.Count; i++)
        {
            for (int j = i + 1; j < encodings.Count; j++)
            {
                if (encodings[i].Rid is { } rid && string.Equals(rid, encodings[j].Rid, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"The rid '{rid}' is used by more than one encoding.", "encodings");
                }
            }
        }
    }

    private static void ValidateRanges(IReadOnlyList<RtpEncodingParameters> encodings)
    {
        foreach (RtpEncodingParameters encoding in encodings)
        {
            if (encoding.ScaleResolutionDownBy is { } scale && !(scale >= 1.0))
            {
                throw new ArgumentOutOfRangeException("encodings", scale, "ScaleResolutionDownBy must be at least 1.0.");
            }

            if (encoding.MaxFramerate is { } rate && !(rate > 0.0))
            {
                throw new ArgumentOutOfRangeException("encodings", rate, "MaxFramerate must be greater than 0.");
            }

            if (encoding.MaxBitrate is < 0)
            {
                throw new ArgumentOutOfRangeException("encodings", encoding.MaxBitrate, "MaxBitrate must not be negative.");
            }
        }
    }

    private static void RefuseUnsupported(RtpMediaKind kind, IReadOnlyList<RtpEncodingParameters> encodings)
    {
        foreach (RtpEncodingParameters encoding in encodings)
        {
            CheckScalability(kind, encoding.ScalabilityMode);
        }
    }

    private static RtpEncodingParameters[] Normalize(RtpMediaKind kind, IReadOnlyList<RtpEncodingParameters> encodings, bool keepRid = false)
    {
        var result = new RtpEncodingParameters[encodings.Count];
        for (int i = 0; i < result.Length; i++)
        {
            RtpEncodingParameters encoding = encodings[i];
            if (kind == RtpMediaKind.Audio)
            {
                // W3C: "If kind is audio, remove the scaleResolutionDownBy and maxFramerate members from all encodings."
                encoding = encoding with { ScaleResolutionDownBy = null, MaxFramerate = null };
            }

            if (!keepRid && result.Length == 1 && encoding.Rid is not null)
            {
                // W3C: "If the number of encodings now stored in sendEncodings is 1, then remove any rid member from the lone entry."
                encoding = encoding with { Rid = null };
            }

            result[i] = encoding;
        }

        return result;
    }
}

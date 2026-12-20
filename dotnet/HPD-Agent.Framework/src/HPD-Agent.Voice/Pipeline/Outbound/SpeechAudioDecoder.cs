using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Agent.Voice.Pipeline.Outbound;

/// <summary>How synthesized audio is encoded, as far as a call can play it.</summary>
internal enum SpeechAudioEncoding
{
    /// <summary>Raw PCM16 little-endian.</summary>
    Pcm16,

    /// <summary>G.711 μ-law.</summary>
    MuLaw,

    /// <summary>G.711 A-law.</summary>
    ALaw,

    /// <summary>A WAV file: its header says the rest.</summary>
    Wav,

    /// <summary>A compressed format a call cannot play without a decoder (MP3, Opus, AAC, FLAC, Ogg).</summary>
    Unplayable
}

/// <summary>A text-to-speech output format: its encoding and, when known, its rate.</summary>
internal readonly record struct SpeechAudioFormat(SpeechAudioEncoding Encoding, int? SampleRate)
{
    /// <summary>The rates <c>Call.Audio.PlayAsync</c> accepts.</summary>
    public static readonly int[] PlayableRates = [8000, 16000, 24000, 32000, 44100, 48000];

    public bool IsPlayable => Encoding != SpeechAudioEncoding.Unplayable;

    /// <summary>
    /// Reads a provider format name (<c>pcm</c>, <c>pcm_24000</c>, <c>ulaw_8000</c>, <c>wav</c>, <c>mp3_44100_128</c>) or a
    /// media type (<c>audio/pcm;rate=16000</c>, <c>audio/L16</c>, <c>audio/basic</c>, <c>audio/wav</c>). A bare PCM name
    /// takes <paramref name="defaultPcmRate"/>. Null for an empty or unknown name.
    /// </summary>
    public static SpeechAudioFormat? Parse(string? format, int? defaultPcmRate = null)
    {
        if (string.IsNullOrWhiteSpace(format))
            return null;
        var value = format.Trim().ToLowerInvariant();
        var rate = AudioContent.GetSampleRate(value);
        var name = value.Split(';', 2)[0].Trim();
        if (name.StartsWith("audio/", StringComparison.Ordinal) || name.StartsWith("application/", StringComparison.Ordinal))
        {
            return name switch
            {
                "audio/pcm" or "audio/l16" or "audio/raw" or "audio/x-raw" or "application/octet-stream" =>
                    new(SpeechAudioEncoding.Pcm16, rate ?? defaultPcmRate),
                "audio/basic" or "audio/pcmu" or "audio/mulaw" or "audio/x-mulaw" or "audio/ulaw" =>
                    new(SpeechAudioEncoding.MuLaw, rate ?? 8000),
                "audio/pcma" or "audio/alaw" or "audio/x-alaw" => new(SpeechAudioEncoding.ALaw, rate ?? 8000),
                "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave" => new(SpeechAudioEncoding.Wav, null),
                _ => new(SpeechAudioEncoding.Unplayable, null)
            };
        }

        var parts = name.Split('_');
        int? Rate() => parts.Length > 1 && int.TryParse(parts[1], out var parsed) && parsed > 0 ? parsed : null;
        return parts[0] switch
        {
            "pcm" or "pcm16" or "l16" or "linear16" or "s16le" => new(SpeechAudioEncoding.Pcm16, Rate() ?? defaultPcmRate),
            "ulaw" or "mulaw" or "pcmu" => new(SpeechAudioEncoding.MuLaw, Rate() ?? 8000),
            "alaw" or "pcma" => new(SpeechAudioEncoding.ALaw, Rate() ?? 8000),
            "wav" or "wave" => new(SpeechAudioEncoding.Wav, Rate()),
            "mp3" or "mpeg" or "opus" or "ogg" or "aac" or "flac" or "webm" or "m4a" => new(SpeechAudioEncoding.Unplayable, null),
            _ => null
        };
    }

    /// <summary>The playable rate closest to <paramref name="rate"/>; the higher one on a tie.</summary>
    public static int NearestPlayableRate(int rate)
    {
        var best = PlayableRates[0];
        foreach (var candidate in PlayableRates)
        {
            if (Math.Abs(candidate - rate) <= Math.Abs(best - rate))
                best = candidate;
        }
        return best;
    }
}

/// <summary>Thrown when a provider's audio cannot be played on a call.</summary>
internal sealed class SpeechAudioFormatException(string message) : InvalidOperationException(message);

/// <summary>
/// Turns one run of a provider's audio bytes into 20 ms PCM16 mono frames at the call's rate: parses a WAV header,
/// expands μ-law and A-law, mixes stereo to mono, and resamples (the RealtimeMedia resampler between the rates it knows,
/// linear interpolation otherwise, such as 22.05 kHz). Bytes may arrive split anywhere.
/// </summary>
internal sealed class SpeechAudioDecoder
{
    private readonly SpeechAudioFormat? _expected;
    private readonly int _outputRate;
    private readonly List<byte> _pending = [];
    private readonly List<short> _out = [];
    private SpeechAudioFormat? _format;
    private int _channels = 1;
    private bool _headerDone;
    private RateConverter? _converter;

    /// <param name="expected">The format asked of the provider, used when the audio does not say its own.</param>
    /// <param name="outputRate">The rate of the frames; one of <see cref="SpeechAudioFormat.PlayableRates"/>.</param>
    public SpeechAudioDecoder(SpeechAudioFormat? expected, int outputRate)
    {
        _expected = expected;
        _outputRate = outputRate;
    }

    public AudioFormat OutputFormat => new() { SampleFormat = AudioSampleFormat.Pcm16, ChannelCount = 1, SampleRate = _outputRate };

    /// <summary>Decodes the next bytes; returns the whole frames now ready.</summary>
    /// <exception cref="SpeechAudioFormatException">The audio is in a format a call cannot play.</exception>
    public IReadOnlyList<AudioFrame> Decode(ReadOnlySpan<byte> data, string? mediaType)
    {
        if (data.IsEmpty)
            return [];
        _format ??= ResolveFormat(mediaType);
        foreach (var b in data)
            _pending.Add(b);

        if (_format.Value.Encoding == SpeechAudioEncoding.Wav && !_headerDone && !TryReadWavHeader())
            return [];

        DecodePending(flush: false);
        return TakeFrames(flush: false);
    }

    /// <summary>The run's audio ended: returns what is left, the last frame possibly short.</summary>
    public IReadOnlyList<AudioFrame> Flush()
    {
        if (_format is null)
            return [];
        DecodePending(flush: true);
        if (_converter is not null)
            _out.AddRange(_converter.Flush());
        return TakeFrames(flush: true);
    }

    private SpeechAudioFormat ResolveFormat(string? mediaType)
    {
        var told = SpeechAudioFormat.Parse(mediaType, _expected?.SampleRate);
        // A bare "audio/pcm" says less than the format asked for, which names the rate.
        var format = told is { Encoding: SpeechAudioEncoding.Pcm16, SampleRate: null } && _expected is { Encoding: SpeechAudioEncoding.Pcm16 }
            ? _expected
            : told ?? _expected;
        if (format is null)
            throw new SpeechAudioFormatException(
                $"The text-to-speech audio has no media type and no output format was asked for, so a call cannot " +
                $"play it. Set Clients.TextToSpeech.AudioFormat to a PCM or WAV format.");
        if (!format.Value.IsPlayable)
            throw new SpeechAudioFormatException(
                $"The text-to-speech audio is '{mediaType}', which a call cannot play. Set Clients.TextToSpeech.AudioFormat " +
                $"to a PCM, WAV, μ-law or A-law format, such as 'pcm' (OpenAI) or 'pcm_24000' (ElevenLabs).");
        if (format.Value.Encoding == SpeechAudioEncoding.Pcm16 && format.Value.SampleRate is null)
            format = format.Value with { SampleRate = 24000 };
        if (format.Value.Encoding != SpeechAudioEncoding.Wav)
        {
            _headerDone = true;
            _converter = new RateConverter(format.Value.SampleRate!.Value, _outputRate);
        }
        return format.Value;
    }

    private bool TryReadWavHeader()
    {
        var bytes = _pending;
        if (bytes.Count < 12)
            return false;
        if (!(bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
              bytes[8] == 'W' && bytes[9] == 'A' && bytes[10] == 'V' && bytes[11] == 'E'))
            throw new SpeechAudioFormatException("The text-to-speech audio says it is WAV but has no RIFF/WAVE header.");

        var offset = 12;
        int? formatTag = null, channels = null, rate = null, bits = null;
        while (offset + 8 <= bytes.Count)
        {
            var id = new string([(char)bytes[offset], (char)bytes[offset + 1], (char)bytes[offset + 2], (char)bytes[offset + 3]]);
            var size = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(Slice(offset + 4, 4)));
            if (id == "data")
            {
                if (formatTag is null)
                    throw new SpeechAudioFormatException("The text-to-speech WAV audio has no fmt chunk before its data.");
                var encoding = (formatTag, bits) switch
                {
                    (1, 16) => SpeechAudioEncoding.Pcm16,
                    (7, 8) => SpeechAudioEncoding.MuLaw,
                    (6, 8) => SpeechAudioEncoding.ALaw,
                    _ => throw new SpeechAudioFormatException(
                        $"The text-to-speech WAV audio is format {formatTag} at {bits} bits; a call plays 16-bit PCM, μ-law or A-law.")
                };
                _format = new SpeechAudioFormat(encoding, rate);
                _channels = Math.Max(1, channels ?? 1);
                _converter = new RateConverter(rate ?? 24000, _outputRate);
                _pending.RemoveRange(0, offset + 8);
                _headerDone = true;
                return true;
            }
            if (offset + 8 + size > bytes.Count)
                return false;
            if (id == "fmt " && size >= 16)
            {
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(Slice(offset + 8, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(Slice(offset + 10, 2));
                rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(Slice(offset + 12, 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(Slice(offset + 22, 2));
            }
            offset += 8 + size + (size & 1);
        }
        return false;

        ReadOnlySpan<byte> Slice(int start, int length)
        {
            var span = new byte[length];
            for (var i = 0; i < length; i++)
                span[i] = bytes[start + i];
            return span;
        }
    }

    private void DecodePending(bool flush)
    {
        if (!_headerDone || _converter is null)
            return;
        var encoding = _format!.Value.Encoding;
        var bytesPerSample = encoding == SpeechAudioEncoding.Pcm16 ? 2 : 1;
        var frameBytes = bytesPerSample * _channels;
        var whole = _pending.Count - _pending.Count % frameBytes;
        if (whole == 0)
        {
            if (flush)
                _pending.Clear();
            return;
        }

        var mono = new short[whole / frameBytes];
        for (var frame = 0; frame < mono.Length; frame++)
        {
            var sum = 0;
            for (var channel = 0; channel < _channels; channel++)
            {
                var at = frame * frameBytes + channel * bytesPerSample;
                sum += encoding switch
                {
                    SpeechAudioEncoding.Pcm16 => (short)(_pending[at] | (_pending[at + 1] << 8)),
                    SpeechAudioEncoding.MuLaw => MuLawToLinear(_pending[at]),
                    _ => ALawToLinear(_pending[at])
                };
            }
            mono[frame] = (short)(sum / _channels);
        }
        _pending.RemoveRange(0, whole);
        if (flush)
            _pending.Clear();
        _out.AddRange(_converter.Convert(mono));
    }

    private IReadOnlyList<AudioFrame> TakeFrames(bool flush)
    {
        var samplesPerFrame = _outputRate / 50;
        var frames = new List<AudioFrame>();
        var offset = 0;
        while (_out.Count - offset >= samplesPerFrame || (flush && _out.Count - offset > 0))
        {
            var count = Math.Min(samplesPerFrame, _out.Count - offset);
            var data = new byte[count * 2];
            for (var i = 0; i < count; i++)
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), _out[offset + i]);
            frames.Add(new AudioFrame { Data = data, Format = OutputFormat, SamplesPerChannel = count });
            offset += count;
        }
        _out.RemoveRange(0, offset);
        return frames;
    }

    internal static short MuLawToLinear(byte value)
    {
        value = (byte)~value;
        var sign = value & 0x80;
        var exponent = (value >> 4) & 0x07;
        var mantissa = value & 0x0F;
        var sample = ((mantissa << 3) + 0x84) << exponent;
        sample -= 0x84;
        return (short)(sign != 0 ? -sample : sample);
    }

    internal static short ALawToLinear(byte value)
    {
        value ^= 0x55;
        var sign = value & 0x80;
        var exponent = (value >> 4) & 0x07;
        var mantissa = value & 0x0F;
        var sample = exponent == 0 ? (mantissa << 4) + 8 : ((mantissa << 4) + 0x108) << (exponent - 1);
        return (short)(sign != 0 ? sample : -sample);
    }

    /// <summary>Mono PCM16 rate conversion that keeps its state between calls.</summary>
    internal sealed class RateConverter
    {
        private readonly int _in;
        private readonly int _outRate;
        private readonly AudioResampler? _resampler;
        private double _position;
        private short _last;
        private bool _hasLast;

        public RateConverter(int inputRate, int outputRate)
        {
            if (inputRate <= 0)
                throw new SpeechAudioFormatException($"The text-to-speech audio has no usable sample rate ({inputRate}).");
            _in = inputRate;
            _outRate = outputRate;
            if (inputRate != outputRate && AudioResampler.IsSupported(inputRate, outputRate, 1))
                _resampler = new AudioResampler(inputRate, outputRate, 1);
        }

        public short[] Convert(short[] input)
        {
            if (_in == _outRate)
                return input;
            if (_resampler is not null)
            {
                var output = new short[_resampler.GetMaxOutputLength(input.Length)];
                var written = _resampler.Process(input, output);
                return output[..written];
            }

            // Linear interpolation over the previous call's last sample and this input.
            var step = (double)_in / _outRate;
            var result = new List<short>((int)(input.Length / step) + 2);
            var count = input.Length + (_hasLast ? 1 : 0);
            short At(int index) => _hasLast ? (index == 0 ? _last : input[index - 1]) : input[index];
            while (_position + 1 < count)
            {
                var index = (int)_position;
                var fraction = _position - index;
                result.Add((short)Math.Round(At(index) + (At(index + 1) - At(index)) * fraction));
                _position += step;
            }
            if (input.Length > 0)
            {
                _position -= count - 1;
                _last = input[^1];
                _hasLast = true;
            }
            return [.. result];
        }

        public short[] Flush()
        {
            if (_resampler is null)
                return [];
            var output = new short[_resampler.GetMaxOutputLength(4096)];
            var written = _resampler.Flush(output);
            return output[..written];
        }
    }
}

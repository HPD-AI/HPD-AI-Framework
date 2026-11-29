#nullable enable

namespace HPD.Audio.Calls.Tests;

/// <summary>
/// A deterministic synthetic speech and music corpus for DTMF talk-off and music-off tests. The repository
/// holds no recorded corpus and the tests download nothing, so the signals are synthesized to carry
/// what makes real speech and music hard for a DTMF detector:
/// </summary>
/// <remarks>
/// <para>
/// Speech: a source-filter model. The source is a Rosenberg glottal pulse train (40% opening, 16%
/// closing) whose pitch follows an intonation contour with glides of up to +-35%, 1% jitter, and 0.5 dB
/// shimmer, for male (85-155 Hz), female (165-255 Hz), and child (250-400 Hz) voices. It passes through
/// four cascaded two-pole formant resonators whose frequencies move between the targets of eight
/// vowels (Peterson and Barney averages) across each syllable, with lip radiation (a first difference).
/// Syllables are preceded by fricatives (band-limited noise), plosive bursts, or nasals, and separated
/// by pauses, at levels from -32 to -8 dBm0. Strong harmonics sit on and around the DTMF frequencies
/// at every pitch the glides sweep through.
/// </para>
/// <para>
/// Music: chords (triads, sevenths, and close dyads) and melodies in equal temperament across octaves
/// 2 to 7, with harmonic timbres from bright (second harmonic close to the fundamental, like strings
/// and brass) to mellow (second harmonic about 10 dB down, like a clarinet's low register or an organ
/// flute stop), slight inharmonicity, vibrato, and attack/decay envelopes. The note lists deliberately
/// include intervals near DTMF pairs, such as F5 + F#6 (698 + 1480 Hz, within 0.3% of the 3 key) and
/// Bb5 + E6 (932 + 1319 Hz, within 1.3% of the 0 key). Pure-sine instruments are excluded: two
/// unaccompanied sines at a DTMF pair are a valid DTMF signal for any detector.
/// </para>
/// </remarks>
internal static class SyntheticAudioCorpus
{
    private static readonly (double F1, double F2, double F3)[] Vowels =
    [
        (730, 1090, 2440), // a
        (270, 2290, 3010), // i
        (300, 870, 2240),  // u
        (530, 1840, 2480), // e
        (570, 840, 2410),  // o
        (660, 1720, 2410), // ae
        (490, 1350, 1690), // er
        (440, 1020, 2240)  // uh
    ];

    public static short[] Speech(int sampleRate, double seconds, int seed)
    {
        var random = new Random(seed);
        int total = (int)(seconds * sampleRate);
        double[] output = new double[total];
        int position = 0;
        while (position < total)
        {
            // A phrase by one speaker: 3-12 syllables.
            (double pitchLow, double pitchHigh) = random.Next(3) switch
            {
                0 => (85.0, 155.0),
                1 => (165.0, 255.0),
                _ => (250.0, 400.0)
            };
            double basePitch = pitchLow + (random.NextDouble() * (pitchHigh - pitchLow));
            double levelDbm0 = -32 + (random.NextDouble() * 24);
            int syllables = 3 + random.Next(10);
            for (int s = 0; s < syllables && position < total; s++)
            {
                position = Consonant(output, position, sampleRate, random, levelDbm0);
                position = Vowel(output, position, sampleRate, random, basePitch, levelDbm0);
                position += (int)(sampleRate * (0.02 + (random.NextDouble() * 0.12)));
            }

            position += (int)(sampleRate * (0.15 + (random.NextDouble() * 0.6)));
        }

        return Quantize(output);
    }

    public static short[] Music(int sampleRate, double seconds, int seed)
    {
        var random = new Random(seed);
        int total = (int)(seconds * sampleRate);
        double[] output = new double[total];
        int position = 0;

        // MIDI note numbers; 77 = F5, 90 = F#6, 82 = Bb5, 88 = E6, 79 = G5, 87 = D#6, 92 = G#6, 81 = A5.
        int[][] trapIntervals = [[77, 90], [82, 88], [79, 87], [81, 92], [77, 89], [78, 90], [82, 89], [80, 91]];
        int[][] chordShapes = [[0, 4, 7], [0, 3, 7], [0, 4, 7, 10], [0, 3, 7, 10], [0, 4, 7, 11], [0, 7, 12], [0, 5, 9], [0, 3, 6]];
        while (position < total)
        {
            double levelDbm0 = -28 + (random.NextDouble() * 20);
            Timbre timbre = Timbre.Random(random);
            double duration = 0.2 + (random.NextDouble() * 1.8);
            int choice = random.Next(10);
            int[] notes;
            if (choice < 3)
            {
                notes = trapIntervals[random.Next(trapIntervals.Length)];
            }
            else if (choice < 8)
            {
                int root = 40 + random.Next(52);
                notes = chordShapes[random.Next(chordShapes.Length)].Select(step => root + step).ToArray();
            }
            else
            {
                // A short melody: notes one after another.
                int note = 60 + random.Next(36);
                int count = 4 + random.Next(8);
                double step = 0.08 + (random.NextDouble() * 0.25);
                for (int i = 0; i < count && position < total; i++)
                {
                    Note(output, position, sampleRate, Frequency(note), step * 1.3, levelDbm0, timbre, random);
                    position += (int)(step * sampleRate);
                    note += random.Next(-5, 6);
                }

                continue;
            }

            foreach (int note in notes)
            {
                Note(output, position, sampleRate, Frequency(note), duration, levelDbm0 - (3 * Math.Log2(notes.Length)), timbre, random);
            }

            position += (int)(duration * sampleRate * (0.6 + (random.NextDouble() * 0.5)));
        }

        return Quantize(output);
    }

    private static double Frequency(int midi) => 440.0 * Math.Pow(2, (midi - 69) / 12.0);

    private static void Note(double[] output, int start, int sampleRate, double fundamental, double seconds, double levelDbm0, Timbre timbre, Random random)
    {
        int length = Math.Min((int)(seconds * sampleRate), output.Length - start);
        if (length <= 0)
        {
            return;
        }

        double peak = DtmfTestSignals.Dbm0ToPeak(levelDbm0);
        double vibratoRate = 4.5 + random.NextDouble() * 2;
        double vibratoDepth = timbre.Vibrato ? 0.004 + random.NextDouble() * 0.004 : 0;
        int harmonics = Math.Max(1, (int)((sampleRate / 2.0 - 100) / fundamental));
        harmonics = Math.Min(harmonics, 16);
        double[] phases = new double[harmonics];
        for (int h = 0; h < harmonics; h++)
        {
            phases[h] = random.NextDouble() * 2 * Math.PI;
        }

        double norm = 0;
        for (int h = 1; h <= harmonics; h++)
        {
            norm += timbre.Amplitude(h) * timbre.Amplitude(h);
        }

        norm = Math.Sqrt(norm);
        int attack = (int)(sampleRate * timbre.Attack);
        double decay = timbre.Decay;
        for (int n = 0; n < length; n++)
        {
            double t = n / (double)sampleRate;
            double envelope = n < attack ? n / (double)attack : Math.Exp(-(t - timbre.Attack) * decay);
            int release = length - n;
            if (release < sampleRate / 100)
            {
                envelope *= release / (sampleRate / 100.0);
            }

            double vibrato = 1 + (vibratoDepth * Math.Sin(2 * Math.PI * vibratoRate * t));
            double value = 0;
            for (int h = 1; h <= harmonics; h++)
            {
                double frequency = fundamental * h * Math.Sqrt(1 + (timbre.Inharmonicity * h * h)) * vibrato;
                if (frequency >= sampleRate / 2.0)
                {
                    break;
                }

                phases[h - 1] += 2 * Math.PI * frequency / sampleRate;
                value += timbre.Amplitude(h) * Math.Sin(phases[h - 1]);
            }

            output[start + n] += peak * envelope * value / norm;
        }
    }

    private static int Consonant(double[] output, int position, int sampleRate, Random random, double levelDbm0)
    {
        int kind = random.Next(5);
        if (kind == 0)
        {
            return position;
        }

        double peak = DtmfTestSignals.Dbm0ToPeak(levelDbm0 - 6);
        int length = kind switch
        {
            1 => (int)(sampleRate * (0.06 + (random.NextDouble() * 0.08))), // fricative
            2 => (int)(sampleRate * (0.008 + (random.NextDouble() * 0.015))), // plosive burst
            3 => (int)(sampleRate * (0.05 + (random.NextDouble() * 0.06))), // nasal (low murmur)
            _ => (int)(sampleRate * (0.04 + (random.NextDouble() * 0.05))) // aspirated /h/
        };
        length = Math.Min(length, output.Length - position);

        // Band-limited noise: a two-pole resonator on white noise; centre and width by kind.
        double centre = kind switch
        {
            1 => Math.Min(sampleRate * 0.4, 2500 + (random.NextDouble() * 2500)),
            2 => 1500 + (random.NextDouble() * 1500),
            3 => 250 + (random.NextDouble() * 100),
            _ => 1000 + (random.NextDouble() * 1000)
        };
        double bandwidth = kind == 3 ? 100 : 800 + (random.NextDouble() * 1200);
        var filter = new Resonator(centre, bandwidth, sampleRate);
        for (int n = 0; n < length; n++)
        {
            double envelope = Math.Sin(Math.PI * n / length);
            double noise = (random.NextDouble() * 2) - 1;
            output[position + n] += filter.Process(noise) * peak * envelope * 0.5;
        }

        return position + length;
    }

    private static int Vowel(double[] output, int position, int sampleRate, Random random, double basePitch, double levelDbm0)
    {
        int length = Math.Min((int)(sampleRate * (0.08 + (random.NextDouble() * 0.22))), output.Length - position);
        if (length <= 0)
        {
            return position;
        }

        (double F1, double F2, double F3) from = Vowels[random.Next(Vowels.Length)];
        (double F1, double F2, double F3) to = Vowels[random.Next(Vowels.Length)];
        double glide = (random.NextDouble() * 0.7) - 0.35;
        double peak = DtmfTestSignals.Dbm0ToPeak(levelDbm0);
        var f1 = new Resonator(from.F1, 80, sampleRate);
        var f2 = new Resonator(from.F2, 100, sampleRate);
        var f3 = new Resonator(from.F3, 140, sampleRate);
        var f4 = new Resonator(Math.Min(3500, sampleRate * 0.45), 200, sampleRate);
        double phase = 0;
        double period = 1;
        double amplitude = 1;
        double previous = 0;
        double gain = 0;
        double[] voiced = new double[length];
        for (int n = 0; n < length; n++)
        {
            double t = n / (double)length;
            if (phase >= period || n == 0)
            {
                phase -= n == 0 ? 0 : period;
                double pitch = basePitch * (1 + (glide * t)) * (1 + ((random.NextDouble() - 0.5) * 0.02));
                period = sampleRate / pitch;
                amplitude = Math.Pow(10, (random.NextDouble() - 0.5) * 0.05);
                f1.Retune(Lerp(from.F1, to.F1, t), 80);
                f2.Retune(Lerp(from.F2, to.F2, t), 100);
                f3.Retune(Lerp(from.F3, to.F3, t), 140);
            }

            double source = Rosenberg(phase / period) * amplitude;
            phase++;
            double radiated = source - previous;
            previous = source;
            double value = f4.Process(f3.Process(f2.Process(f1.Process(radiated))));
            voiced[n] = value;
            gain = Math.Max(gain, Math.Abs(value));
        }

        if (gain > 0)
        {
            for (int n = 0; n < length; n++)
            {
                double envelope = Math.Min(1, Math.Min(n, length - n) / (0.02 * sampleRate));
                output[position + n] += voiced[n] / gain * peak * envelope;
            }
        }

        return position + length;
    }

    private static double Rosenberg(double phase)
    {
        const double Opening = 0.4;
        const double Closing = 0.16;
        if (phase < Opening)
        {
            return 0.5 * (1 - Math.Cos(Math.PI * phase / Opening));
        }

        if (phase < Opening + Closing)
        {
            return Math.Cos(Math.PI * (phase - Opening) / (2 * Closing));
        }

        return 0;
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static short[] Quantize(double[] signal) =>
        signal.Select(value => (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue)).ToArray();

    private sealed class Resonator
    {
        private readonly int sampleRate;
        private double a1;
        private double a2;
        private double b0;
        private double y1;
        private double y2;

        public Resonator(double frequency, double bandwidth, int sampleRate)
        {
            this.sampleRate = sampleRate;
            Retune(frequency, bandwidth);
        }

        public void Retune(double frequency, double bandwidth)
        {
            frequency = Math.Min(frequency, sampleRate * 0.45);
            double r = Math.Exp(-Math.PI * bandwidth / sampleRate);
            a1 = 2 * r * Math.Cos(2 * Math.PI * frequency / sampleRate);
            a2 = -r * r;
            b0 = 1 - r;
        }

        public double Process(double x)
        {
            double y = (b0 * x) + (a1 * y1) + (a2 * y2);
            y2 = y1;
            y1 = y;
            return y;
        }
    }

    private sealed record Timbre(double Rolloff, double SecondHarmonicDb, double Inharmonicity, double Attack, double Decay, bool Vibrato)
    {
        public static Timbre Random(Random random) => new(
            Rolloff: 0.6 + (random.NextDouble() * 1.4),
            SecondHarmonicDb: -(random.NextDouble() * 10),
            Inharmonicity: random.NextDouble() < 0.4 ? random.NextDouble() * 0.0004 : 0,
            Attack: 0.005 + (random.NextDouble() * 0.08),
            Decay: random.NextDouble() * 2.5,
            Vibrato: random.NextDouble() < 0.5);

        public double Amplitude(int harmonic) => harmonic switch
        {
            1 => 1,
            2 => Math.Pow(10, SecondHarmonicDb / 20),
            _ => Math.Pow(harmonic, -Rolloff)
        };
    }
}

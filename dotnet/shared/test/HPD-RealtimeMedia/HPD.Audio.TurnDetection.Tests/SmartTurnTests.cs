#nullable enable

using System.Numerics;
using HPD.Audio.TurnDetection.SmartTurn;
using Microsoft.ML.OnnxRuntime;

namespace HPD.Audio.TurnDetection.Tests;

/// <summary>
/// The Smart Turn wrapper: the audio window, the features, the
/// missing-model message and an invalid model., and the shipped model.
/// </summary>
public sealed class SmartTurnTests : IDisposable
{
    private const int Frames = SmartTurnFeatureExtractor.Frames;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hpd-smart-turn-tests-" + Guid.NewGuid().ToString("N"));

    public SmartTurnTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void The_window_is_the_last_8_seconds_and_audio_is_required()
    {
        float[] tenSeconds = Enumerable.Range(0, 160_000).Select(static i => (float)i).ToArray();
        ReadOnlyMemory<float> window = SmartTurnDetector.SelectAudio(new EndOfTurnRequest { Audio = tenSeconds });
        Assert.Equal(128_000, window.Length);
        Assert.Equal(32_000f, window.Span[0]);
        Assert.Equal(159_999f, window.Span[^1]);

        float[] threeSeconds = new float[48_000];
        Assert.Equal(48_000, SmartTurnDetector.SelectAudio(new EndOfTurnRequest { Audio = threeSeconds }).Length);

        Assert.Throws<ArgumentNullException>(() => SmartTurnDetector.SelectAudio(null!));
        ArgumentException empty = Assert.Throws<ArgumentException>(() => SmartTurnDetector.SelectAudio(new EndOfTurnRequest { Audio = ReadOnlyMemory<float>.Empty }));
        Assert.Contains("16 kHz", empty.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_fft_matches_a_direct_dft()
    {
        var extractor = new SmartTurnFeatureExtractor();
        var random = new Random(3);
        var input = new Complex[400];
        for (int n = 0; n < input.Length; n++)
        {
            input[n] = new Complex((random.NextDouble() * 2) - 1, (random.NextDouble() * 2) - 1);
        }

        var output = new Complex[400];
        extractor.Transform(input, output);

        for (int k = 0; k < 400; k++)
        {
            Complex expected = Complex.Zero;
            for (int n = 0; n < 400; n++)
            {
                expected += input[n] * Complex.FromPolarCoordinates(1, -2 * Math.PI * k * n / 400);
            }

            Assert.True((expected - output[k]).Magnitude < 1e-9, $"bin {k}: {output[k]} != {expected}");
        }
    }

    [Fact]
    public void The_mel_scale_is_slaney()
    {
        Assert.Equal(15, SmartTurnFeatureExtractor.HertzToMel(1000), 12);
        Assert.Equal(3, SmartTurnFeatureExtractor.HertzToMel(200), 12);
        Assert.Equal(1000 * 6.4, SmartTurnFeatureExtractor.MelToHertz(42), 9);
        foreach (double hertz in new[] { 0.0, 120, 999, 1000, 3000, 8000 })
        {
            Assert.Equal(hertz, SmartTurnFeatureExtractor.MelToHertz(SmartTurnFeatureExtractor.HertzToMel(hertz)), 9);
        }
    }

    [Fact]
    public void Silence_gives_the_floor_value_everywhere()
    {
        float[] features = Extract(new float[16_000]);

        // log10(1e-10) = -10, so (-10 + 4) / 4.
        Assert.All(features, value => Assert.Equal(-1.5f, value));
    }

    [Fact]
    public void A_tone_peaks_in_its_mel_band_and_the_range_is_two()
    {
        float[] features = Extract(Tone(128_000, 1000, 0.5));

        int frame = 400;
        int peak = Enumerable.Range(0, 80).MaxBy(band => features[(band * Frames) + frame]);
        double peakHertz = SmartTurnFeatureExtractor.MelToHertz(SmartTurnFeatureExtractor.HertzToMel(8000) * (peak + 1) / 81);
        Assert.InRange(peakHertz, 900, 1100);
        Assert.Equal(2f, features.Max() - features.Min(), 4);
    }

    [Fact]
    public void Only_the_last_8_seconds_count()
    {
        float[] tail = Tone(128_000, 440, 0.3);
        float[] longer = new float[160_000];
        for (int index = 0; index < 32_000; index++)
        {
            longer[index] = (float)Math.Sin(index * 0.37);
        }

        tail.CopyTo(longer, 32_000);

        Assert.Equal(Extract(tail), Extract(longer));
    }

    [Fact]
    public void Short_audio_is_padded_in_front_and_normalization_ignores_level()
    {
        float[] oneSecond = Tone(16_000, 440, 0.3);
        float[] features = Extract(oneSecond);

        // Zeros go in front, so the speech is at the end of the window: early frames are padding at the floor.
        float floor = features.Min();
        Assert.All(Enumerable.Range(0, 80), band => Assert.Equal(floor, features[(band * Frames) + 50]));
        Assert.Contains(Enumerable.Range(0, 80), band => features[(band * Frames) + 750] > floor + 1);

        // Normalization divides by sqrt(variance + 1e-7) over the whole padded window, so a level change moves the
        // features only through that epsilon.
        float[] quieter = oneSecond.Select(static x => x * 0.1f).ToArray();
        float[] quietFeatures = Extract(quieter);
        for (int index = 0; index < features.Length; index++)
        {
            Assert.True(Math.Abs(features[index] - quietFeatures[index]) < 1e-3, $"feature {index}: {features[index]} != {quietFeatures[index]}");
        }
    }

    [Fact]
    public void A_missing_model_path_says_what_to_do()
    {
        string path = Path.Combine(directory, "missing.onnx");

        FileNotFoundException error = Assert.Throws<FileNotFoundException>(() => new SmartTurnDetector(new SmartTurnOptions { ModelPath = path }));

        Assert.Equal(path, error.FileName);
        Assert.Contains("SmartTurnOptions.ModelPath", error.Message, StringComparison.Ordinal);
        Assert.Contains(SmartTurnModelArtifact.DownloadUrl, error.Message, StringComparison.Ordinal);

        string fallback = SmartTurnDetector.MissingModelMessage(SmartTurnModelArtifact.DefaultModelPath, defaultPath: true);
        Assert.Contains("hpd-models", fallback, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_model_is_copied_to_the_default_location_and_used_without_a_path()
    {
        Assert.True(File.Exists(SmartTurnModelArtifact.DefaultModelPath), SmartTurnModelArtifact.DefaultModelPath);
        using var detector = new SmartTurnDetector();
        Assert.Equal(SmartTurnModelArtifact.DefaultModelPath, detector.ModelPath);
    }

    [Fact]
    public async Task The_shared_detector_loads_once_per_settings_and_outlives_dispose()
    {
        string copy = Path.Combine(directory, SmartTurnModelArtifact.FileName);
        File.Copy(SmartTurnModelArtifact.DefaultModelPath, copy);

        SmartTurnDetector shipped = SmartTurnDetector.Shared();
        Assert.Same(shipped, SmartTurnDetector.Shared(new SmartTurnOptions { ModelPath = SmartTurnModelArtifact.DefaultModelPath }));
        SmartTurnDetector copied = SmartTurnDetector.Shared(new SmartTurnOptions { ModelPath = copy, IntraOpThreads = 2 });
        Assert.NotSame(shipped, copied);
        Assert.Equal(copy, copied.ModelPath);
        Assert.Equal(2, copied.IntraOpThreads);

        shipped.Dispose();
        EndOfTurnResult result = await shipped.DetectAsync(new EndOfTurnRequest { Audio = new float[16_000] }, CancellationToken.None);
        Assert.InRange(result.Probability, 0, 1);
    }

    [Fact]
    public void A_shared_detector_that_fails_to_load_is_tried_again()
    {
        string path = Path.Combine(directory, "late.onnx");
        Assert.Throws<FileNotFoundException>(() => SmartTurnDetector.Shared(new SmartTurnOptions { ModelPath = path }));

        File.Copy(SmartTurnModelArtifact.DefaultModelPath, path);
        Assert.Equal(path, SmartTurnDetector.Shared(new SmartTurnOptions { ModelPath = path }).ModelPath);
    }

    [Fact]
    public void Bad_settings_and_files_are_refused()
    {
        string path = Path.Combine(directory, "model.onnx");
        File.WriteAllBytes(path, [1, 2, 3, 4]);

        Assert.Throws<ArgumentOutOfRangeException>(() => new SmartTurnDetector(new SmartTurnOptions { ModelPath = path, IntraOpThreads = 65 }));
        Assert.Throws<ArgumentException>(() => new SmartTurnDetector(new SmartTurnOptions { ModelPath = path, ModelSha256 = "xyz" }));
        Assert.Throws<InvalidDataException>(() => new SmartTurnDetector(new SmartTurnOptions { ModelPath = path, ModelSha256 = new string('a', 64) }));
        Assert.Throws<InvalidDataException>(() => new SmartTurnDetector(new SmartTurnOptions { ModelPath = path }));
        Assert.Throws<OnnxRuntimeException>(() => new SmartTurnDetector(new SmartTurnOptions { ModelPath = path, ModelSha256 = null }));
    }

    [Fact]
    public async Task The_model_returns_a_probability_when_provided()
    {
        using var detector = new SmartTurnDetector();
        EndOfTurnResult result = await detector.DetectAsync(new EndOfTurnRequest { Audio = Tone(48_000, 200, 0.2) }, CancellationToken.None);

        Assert.InRange(result.Probability, 0, 1);
        Assert.False(result.Eager);
    }

    private static float[] Extract(float[] audio)
    {
        var features = new float[SmartTurnFeatureExtractor.FeatureLength];
        new SmartTurnFeatureExtractor().Extract(audio, features);
        return features;
    }

    private static float[] Tone(int length, double frequency, double amplitude)
    {
        var samples = new float[length];
        for (int index = 0; index < length; index++)
        {
            samples[index] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * index / 16_000));
        }

        return samples;
    }
}

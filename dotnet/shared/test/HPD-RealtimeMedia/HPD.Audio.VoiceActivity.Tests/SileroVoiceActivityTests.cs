#nullable enable

using System.Security.Cryptography;
using HPD.Audio.VoiceActivity.Silero;
using Microsoft.ML.OnnxRuntime;

namespace HPD.Audio.VoiceActivity.Tests;

/// <summary>
/// The Silero wrapper: settings, the missing-model message, digest checks, an invalid model, and the
/// shipped model on synthetic audio.
/// </summary>
public sealed class SileroVoiceActivityTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hpd-silero-tests-" + Guid.NewGuid().ToString("N"));

    public SileroVoiceActivityTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void A_missing_model_path_says_what_to_do()
    {
        string path = Path.Combine(directory, "missing.onnx");

        FileNotFoundException error = Assert.Throws<FileNotFoundException>(() =>
            new SileroVoiceActivityModel(new SileroVoiceActivityOptions { ModelPath = path }));

        Assert.Equal(path, error.FileName);
        Assert.Contains("SileroVoiceActivityOptions.ModelPath", error.Message, StringComparison.Ordinal);
        Assert.Contains(SileroModelArtifact.Sha256, error.Message, StringComparison.Ordinal);
        Assert.Contains(SileroModelArtifact.DownloadUrl, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("default location", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_model_is_copied_to_the_default_location_and_used_without_a_path()
    {
        Assert.True(File.Exists(SileroModelArtifact.DefaultModelPath), SileroModelArtifact.DefaultModelPath);
        Assert.EndsWith(Path.Combine("hpd-models", "silero_vad.onnx"), SileroModelArtifact.DefaultModelPath, StringComparison.Ordinal);

        using var model = new SileroVoiceActivityModel();
        Assert.Equal(SileroModelArtifact.DefaultModelPath, model.ModelPath);
    }

    [Fact]
    public void The_shared_model_loads_once_per_settings_and_outlives_dispose()
    {
        string copy = Path.Combine(directory, SileroModelArtifact.FileName);
        File.Copy(SileroModelArtifact.DefaultModelPath, copy);

        SileroVoiceActivityModel shipped = SileroVoiceActivityModel.Shared();
        Assert.Same(shipped, SileroVoiceActivityModel.Shared(new SileroVoiceActivityOptions()));
        Assert.Same(shipped, SileroVoiceActivityModel.Shared(new SileroVoiceActivityOptions { ModelPath = SileroModelArtifact.DefaultModelPath }));
        SileroVoiceActivityModel copied = SileroVoiceActivityModel.Shared(new SileroVoiceActivityOptions { ModelPath = copy, IntraOpThreads = 2 });
        Assert.NotSame(shipped, copied);
        Assert.Equal(copy, copied.ModelPath);
        Assert.Equal(2, copied.IntraOpThreads);
        Assert.NotSame(copied, SileroVoiceActivityModel.Shared(new SileroVoiceActivityOptions { ModelPath = copy }));

        // Each stream still gets its own detector; disposing the shared model does not end it.
        using SileroVoiceActivityDetector first = shipped.CreateDetector();
        using SileroVoiceActivityDetector second = shipped.CreateDetector();
        Assert.NotSame(first, second);
        Assert.Same(shipped, first.Model);
        shipped.Dispose();
        first.Detect(new float[first.FrameSize]);
        using SileroVoiceActivityDetector third = shipped.CreateDetector();
    }

    [Fact]
    public void A_shared_model_that_fails_to_load_is_tried_again()
    {
        string path = Path.Combine(directory, "late.onnx");
        Assert.Throws<FileNotFoundException>(() => SileroVoiceActivityModel.Shared(new SileroVoiceActivityOptions { ModelPath = path }));

        File.Copy(SileroModelArtifact.DefaultModelPath, path);
        Assert.Equal(path, SileroVoiceActivityModel.Shared(new SileroVoiceActivityOptions { ModelPath = path }).ModelPath);
    }

    [Fact]
    public void A_missing_default_model_says_where_it_should_be()
    {
        string message = SileroVoiceActivityModel.MissingModelMessage(SileroModelArtifact.DefaultModelPath, defaultPath: true);
        Assert.Contains("hpd-models", message, StringComparison.Ordinal);
        Assert.Contains("SileroVoiceActivityOptions.ModelPath", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_out_of_range_are_refused_before_the_file_is_read()
    {
        string path = Path.Combine(directory, "missing.onnx");

        Assert.Throws<ArgumentOutOfRangeException>(() => new SileroVoiceActivityModel(new SileroVoiceActivityOptions { ModelPath = path, IntraOpThreads = 0 }));
        Assert.Throws<ArgumentException>(() => new SileroVoiceActivityModel(new SileroVoiceActivityOptions { ModelPath = path, ModelSha256 = "ABC" }));
    }

    [Fact]
    public void A_file_that_is_not_the_pinned_model_fails_the_digest_check()
    {
        string path = Path.Combine(directory, "silero_vad.onnx");
        File.WriteAllBytes(path, new byte[128]);

        InvalidDataException length = Assert.Throws<InvalidDataException>(() => new SileroVoiceActivityModel(new SileroVoiceActivityOptions { ModelPath = path }));
        Assert.Contains("128 bytes", length.Message, StringComparison.Ordinal);

        InvalidDataException digest = Assert.Throws<InvalidDataException>(() =>
            new SileroVoiceActivityModel(new SileroVoiceActivityOptions { ModelPath = path, ModelSha256 = new string('0', 64) }));
        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(new byte[128])), digest.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_that_is_not_an_onnx_model_fails_in_onnx_runtime()
    {
        string path = Path.Combine(directory, "garbage.onnx");
        File.WriteAllBytes(path, [1, 2, 3, 4]);

        Assert.Throws<OnnxRuntimeException>(() => new SileroVoiceActivityModel(new SileroVoiceActivityOptions { ModelPath = path, ModelSha256 = null }));
    }

    [Fact]
    public void The_shipped_model_scores_silence_low()
    {
        using var model = new SileroVoiceActivityModel();
        using SileroVoiceActivityDetector detector = model.CreateDetector();
        Assert.Equal(512, detector.FrameSize);
        using (SileroVoiceActivityDetector narrowband = model.CreateDetector(8_000))
        {
            Assert.Equal(256, narrowband.FrameSize);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => model.CreateDetector(24_000));
        Assert.Throws<ArgumentException>(() => detector.Detect(new float[511]));

        float silence = 0;
        for (int frame = 0; frame < 20; frame++)
        {
            silence = detector.Detect(new float[512]);
        }

        Assert.InRange(silence, 0f, 0.2f);
    }
}

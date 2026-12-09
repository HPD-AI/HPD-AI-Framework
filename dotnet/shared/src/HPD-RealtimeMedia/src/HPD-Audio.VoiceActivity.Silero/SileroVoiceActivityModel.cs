#nullable enable

using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace HPD.Audio.VoiceActivity.Silero;

/// <summary>The Silero VAD model artifact this package is qualified with.</summary>
public static class SileroModelArtifact
{
    /// <summary>The Silero VAD release.</summary>
    public const string Version = "6.2";

    /// <summary>The upstream commit the model file is taken from.</summary>
    public const string UpstreamCommit = "be95df9152c0d7618fa1edfeb296fc3dae32376f";

    /// <summary>The model file's SHA-256, lowercase hexadecimal.</summary>
    public const string Sha256 = "1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3";

    /// <summary>The model file's length in bytes.</summary>
    public const long Length = 2_327_524;

    /// <summary>The model's license.</summary>
    public const string License = "MIT";

    /// <summary>The model's file name.</summary>
    public const string FileName = "silero_vad.onnx";

    /// <summary>Where the pinned model file can be downloaded.</summary>
    public const string DownloadUrl = "https://raw.githubusercontent.com/snakers4/silero-vad/" + UpstreamCommit + "/src/silero_vad/data/" + FileName;

    /// <summary>
    /// Gets where the model is looked for when <see cref="SileroVoiceActivityOptions.ModelPath"/> is not
    /// set: <c>hpd-models/silero_vad.onnx</c> beside the application, where a package that ships the
    /// model places it.
    /// </summary>
    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "hpd-models", FileName);
}

/// <summary>Settings for <see cref="SileroVoiceActivityModel"/>.</summary>
public sealed record SileroVoiceActivityOptions
{
    /// <summary>
    /// Gets the path of the ONNX model, or null for <see cref="SileroModelArtifact.DefaultModelPath"/>.
    /// The package never downloads a model.
    /// </summary>
    public string? ModelPath { get; init; }

    /// <summary>
    /// Gets the SHA-256 the model file must have, lowercase hexadecimal; the default is the pinned
    /// <see cref="SileroModelArtifact.Sha256"/>. Null skips the check, for a model you verified yourself.
    /// </summary>
    public string? ModelSha256 { get; init; } = SileroModelArtifact.Sha256;

    /// <summary>Gets the number of threads ONNX Runtime uses inside one inference: 1 to 64. The default is 1.</summary>
    public int IntraOpThreads { get; init; } = 1;
}

/// <summary>
/// A loaded Silero VAD model. It is immutable and shared: create one detector per audio stream with
/// <see cref="CreateDetector"/>.
/// </summary>
/// <remarks>
/// Loading checks the file's digest and the model's inputs and outputs, then runs one inference at
/// each rate so the first frame of a call is not slow. Disposing the model while detectors are open
/// releases the ONNX session when the last detector is disposed. <see cref="Shared"/> gives the
/// process's one model for a set of options, which every caller with the same options uses. The
/// methods are thread-safe.
/// </remarks>
public sealed class SileroVoiceActivityModel : IDisposable
{
    private static readonly object SharedGate = new();
    private static readonly Dictionary<(string Path, string? Sha256, int Threads), SileroVoiceActivityModel> SharedModels = [];

    private readonly object gate = new();
    private int leases;
    private bool disposeRequested;
    private bool shared;

    /// <summary>Loads the model.</summary>
    /// <param name="options">The settings, or null for the defaults.</param>
    /// <exception cref="FileNotFoundException">There is no model file at the path; the message says where to get it.</exception>
    /// <exception cref="InvalidDataException">The file's digest or length differs, or it is not the streaming Silero model.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SileroVoiceActivityOptions.IntraOpThreads"/> is out of range.</exception>
    public SileroVoiceActivityModel(SileroVoiceActivityOptions? options = null)
    {
        options ??= new SileroVoiceActivityOptions();
        if (options.IntraOpThreads is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.IntraOpThreads, "IntraOpThreads must be from 1 to 64.");
        }

        if (options.ModelSha256 is { } digest && !IsSha256(digest))
        {
            throw new ArgumentException("ModelSha256 must be 64 lowercase hexadecimal characters, or null to skip the check.", nameof(options));
        }

        ModelPath = Path.GetFullPath(options.ModelPath ?? SileroModelArtifact.DefaultModelPath);
        IntraOpThreads = options.IntraOpThreads;
        if (!File.Exists(ModelPath))
        {
            throw new FileNotFoundException(MissingModelMessage(ModelPath, options.ModelPath is null), ModelPath);
        }

        if (options.ModelSha256 is { } expected)
        {
            VerifyDigest(ModelPath, expected);
        }

        using var sessionOptions = new SessionOptions
        {
            IntraOpNumThreads = options.IntraOpThreads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        Session = new InferenceSession(ModelPath, sessionOptions);
        try
        {
            ValidateContract(Session);
            SampleRateDimensions = Session.InputMetadata["sr"].Dimensions.Length == 0 ? [] : [1];
            using (SileroVoiceActivityDetector warm16 = new(this, 16_000, lease: false))
            {
                warm16.Detect(new float[warm16.FrameSize]);
            }

            using (SileroVoiceActivityDetector warm8 = new(this, 8_000, lease: false))
            {
                warm8.Detect(new float[warm8.FrameSize]);
            }
        }
        catch
        {
            Session.Dispose();
            throw;
        }
    }

    /// <summary>Gets the full path of the loaded model file.</summary>
    public string ModelPath { get; }

    /// <summary>Gets the number of threads ONNX Runtime uses inside one inference.</summary>
    public int IntraOpThreads { get; }

    internal InferenceSession Session { get; }

    /// <summary>
    /// Gets the process's model for <paramref name="options"/>, loading it the first time: every caller with the same
    /// model file, digest and thread count gets the same model, so it loads once however many streams use it.
    /// </summary>
    /// <remarks>
    /// The shared model lives as long as the process; disposing it does nothing. A load that fails is not kept, so a
    /// later call tries again (for example once the file is in place).
    /// </remarks>
    /// <param name="options">The settings, or null for the defaults (the shipped model).</param>
    /// <exception cref="FileNotFoundException">There is no model file at the path; the message says where to get it.</exception>
    /// <exception cref="InvalidDataException">The file's digest or length differs, or it is not the streaming Silero model.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SileroVoiceActivityOptions.IntraOpThreads"/> is out of range.</exception>
    public static SileroVoiceActivityModel Shared(SileroVoiceActivityOptions? options = null)
    {
        options ??= new SileroVoiceActivityOptions();
        var key = (Path.GetFullPath(options.ModelPath ?? SileroModelArtifact.DefaultModelPath), options.ModelSha256, options.IntraOpThreads);
        lock (SharedGate)
        {
            if (!SharedModels.TryGetValue(key, out SileroVoiceActivityModel? model))
            {
                model = new SileroVoiceActivityModel(options) { shared = true };
                SharedModels[key] = model;
            }

            return model;
        }
    }

    internal int[] SampleRateDimensions { get; }

    /// <summary>Creates a detector with its own recurrent state, for one audio stream.</summary>
    /// <param name="sampleRate">The rate of the frames: 16000 (512-sample frames) or 8000 (256-sample frames).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sampleRate"/> is not 16000 or 8000.</exception>
    /// <exception cref="ObjectDisposedException">The model was disposed.</exception>
    public SileroVoiceActivityDetector CreateDetector(int sampleRate = 16_000)
    {
        if (sampleRate is not (16_000 or 8_000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Silero reads 16000 or 8000 Hz.");
        }

        return new SileroVoiceActivityDetector(this, sampleRate, lease: true);
    }

    /// <inheritdoc />
    /// <remarks>Does nothing on the process's shared model (<see cref="Shared"/>).</remarks>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposeRequested || shared)
            {
                return;
            }

            disposeRequested = true;
            if (leases == 0)
            {
                Session.Dispose();
            }
        }
    }

    internal void Acquire()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposeRequested, this);
            leases++;
        }
    }

    internal void Release()
    {
        lock (gate)
        {
            leases--;
            if (disposeRequested && leases == 0)
            {
                Session.Dispose();
            }
        }
    }

    internal static string MissingModelMessage(string path, bool defaultPath) =>
        (defaultPath
            ? $"No Silero VAD model at '{path}', the default location, where HPD-Audio.VoiceActivity.Silero copies the model it ships; check that the application's output keeps the hpd-models folder, or "
            : $"No Silero VAD model at '{path}'. ") +
        $"Set SileroVoiceActivityOptions.ModelPath to a local copy of {SileroModelArtifact.FileName} " +
        $"(Silero VAD {SileroModelArtifact.Version}, {SileroModelArtifact.License} license, {SileroModelArtifact.Length} bytes, SHA-256 {SileroModelArtifact.Sha256}) " +
        $"from {SileroModelArtifact.DownloadUrl}. The package never downloads a model.";

    private static void VerifyDigest(string path, string expected)
    {
        using FileStream stream = File.OpenRead(path);
        if (expected == SileroModelArtifact.Sha256 && stream.Length != SileroModelArtifact.Length)
        {
            throw new InvalidDataException($"The Silero model at '{path}' is {stream.Length} bytes; the pinned {SileroModelArtifact.FileName} is {SileroModelArtifact.Length}.");
        }

        string actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (actual != expected)
        {
            throw new InvalidDataException($"The Silero model at '{path}' has SHA-256 {actual}; expected {expected}.");
        }
    }

    private static void ValidateContract(InferenceSession session)
    {
        if (!session.InputMetadata.ContainsKey("input") || !session.InputMetadata.ContainsKey("state") ||
            !session.InputMetadata.ContainsKey("sr") || !session.OutputMetadata.ContainsKey("output") ||
            !session.OutputMetadata.ContainsKey("stateN"))
        {
            throw new InvalidDataException("The ONNX model is not the streaming Silero VAD model: it needs inputs input, state and sr, and outputs output and stateN.");
        }
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>
/// A Silero VAD detector for one audio stream: 32 ms frames (512 samples at 16 kHz, 256 at 8 kHz),
/// with the model's recurrent state and 4 ms of context carried from frame to frame.
/// </summary>
/// <remarks>Create it with <see cref="SileroVoiceActivityModel.CreateDetector"/>. An instance is not thread-safe.</remarks>
public sealed class SileroVoiceActivityDetector : IVoiceActivityDetector
{
    private const int StateLength = 2 * 1 * 128;

    private readonly SileroVoiceActivityModel model;
    private readonly bool leased;
    private readonly int contextSize;
    private readonly float[] input;
    private readonly long[] sampleRate;
    private float[] state = new float[StateLength];
    private bool disposed;

    internal SileroVoiceActivityDetector(SileroVoiceActivityModel model, int sampleRate, bool lease)
    {
        this.model = model;
        if (lease)
        {
            model.Acquire();
        }

        leased = lease;
        SampleRate = sampleRate;
        FrameSize = sampleRate == 16_000 ? 512 : 256;
        contextSize = sampleRate == 16_000 ? 64 : 32;
        input = new float[contextSize + FrameSize];
        this.sampleRate = [sampleRate];
    }

    /// <inheritdoc />
    public int SampleRate { get; }

    /// <inheritdoc />
    public int FrameSize { get; }

    /// <summary>Gets the model the detector runs.</summary>
    public SileroVoiceActivityModel Model => model;

    /// <inheritdoc />
    /// <exception cref="OnnxRuntimeException">Inference failed.</exception>
    public float Detect(ReadOnlySpan<float> frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (frame.Length != FrameSize)
        {
            throw new ArgumentException($"The frame must be {FrameSize} samples; it was {frame.Length}.", nameof(frame));
        }

        // The input is the last contextSize samples of the previous frame, then this frame.
        input.AsSpan(FrameSize, contextSize).CopyTo(input);
        frame.CopyTo(input.AsSpan(contextSize));
        NamedOnnxValue[] inputs =
        [
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(input, [1, input.Length])),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(state, [2, 1, 128])),
            NamedOnnxValue.CreateFromTensor("sr", new DenseTensor<long>(sampleRate, model.SampleRateDimensions)),
        ];

        float probability;
        using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = model.Session.Run(inputs))
        {
            probability = 0;
            foreach (DisposableNamedOnnxValue result in results)
            {
                Tensor<float> tensor = result.AsTensor<float>();
                if (result.Name == "output")
                {
                    probability = tensor.GetValue(0);
                }
                else if (result.Name == "stateN")
                {
                    float[] next = new float[StateLength];
                    for (int index = 0; index < StateLength; index++)
                    {
                        next[index] = tensor.GetValue(index);
                    }

                    state = next;
                }
            }
        }

        return Math.Clamp(probability, 0f, 1f);
    }

    /// <inheritdoc />
    public void Reset()
    {
        Array.Clear(state);
        Array.Clear(input);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (leased)
        {
            model.Release();
        }
    }
}

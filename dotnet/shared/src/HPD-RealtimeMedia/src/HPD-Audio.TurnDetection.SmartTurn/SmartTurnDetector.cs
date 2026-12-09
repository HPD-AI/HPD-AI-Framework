#nullable enable

using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace HPD.Audio.TurnDetection.SmartTurn;

/// <summary>The Smart Turn model artifact this package targets.</summary>
public static class SmartTurnModelArtifact
{
    /// <summary>The Smart Turn release.</summary>
    public const string Version = "3.2";

    /// <summary>The model's file name: the int8 CPU build.</summary>
    public const string FileName = "smart-turn-v3.2-cpu.onnx";

    /// <summary>The model's license.</summary>
    public const string License = "BSD-2-Clause";

    /// <summary>Where the model is published.</summary>
    public const string DownloadUrl = "https://huggingface.co/pipecat-ai/smart-turn-v3/resolve/main/" + FileName;

    /// <summary>
    /// The SHA-256 of the shipped model file; <see cref="SmartTurnOptions.ModelSha256"/> defaults to it.
    /// </summary>
    public const string? Sha256 = "2bb026316b14a660486a75b1733cd3fbab8c2fd0314dc9af7be49f8cca967e4f";

    /// <summary>
    /// Gets where the model is looked for when <see cref="SmartTurnOptions.ModelPath"/> is not set:
    /// <c>hpd-models/smart-turn-v3.2-cpu.onnx</c> beside the application, where a package that ships the
    /// model places it.
    /// </summary>
    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "hpd-models", FileName);
}

/// <summary>Settings for <see cref="SmartTurnDetector"/>.</summary>
public sealed record SmartTurnOptions
{
    /// <summary>
    /// Gets the path of the ONNX model, or null for <see cref="SmartTurnModelArtifact.DefaultModelPath"/>.
    /// The package never downloads a model.
    /// </summary>
    public string? ModelPath { get; init; }

    /// <summary>
    /// Gets the SHA-256 the model file must have, lowercase hexadecimal, or null to skip the check. The
    /// default is <see cref="SmartTurnModelArtifact.Sha256"/>.
    /// </summary>
    public string? ModelSha256 { get; init; } = SmartTurnModelArtifact.Sha256;

    /// <summary>Gets the number of threads ONNX Runtime uses inside one inference: 1 to 64. The default is 1.</summary>
    public int IntraOpThreads { get; init; } = 1;
}

/// <summary>
/// End-of-turn detection with Pipecat Smart Turn v3: the last 8 s of 16 kHz audio in, the probability
/// that the speaker finished out.
/// </summary>
/// <remarks>
/// <para>
/// The detector reads only <see cref="EndOfTurnRequest.Audio"/>, which must be 16 kHz mono (the
/// detector cannot tell the rate; other rates give meaningless results). Longer audio is cut to its
/// last 8 s, shorter audio is padded with zeros. Run it after the speaker has been silent for about
/// 200 ms.
/// </para>
/// <para>
/// Detection runs synchronously on the calling thread (feature extraction and one inference, tens of
/// milliseconds on a CPU core) and is serialized per instance; the returned task is already complete.
/// <see cref="EndOfTurnResult.Eager"/> is always false. <see cref="Shared"/> gives the process's one
/// detector for a set of options, which every caller with the same options uses.
/// </para>
/// </remarks>
public sealed class SmartTurnDetector : IEndOfTurnDetector, IDisposable
{
    private const string PreferredInputName = "input_features";

    private static readonly object SharedGate = new();
    private static readonly Dictionary<(string Path, string? Sha256, int Threads), SmartTurnDetector> SharedDetectors = [];

    private bool shared;
    private readonly object gate = new();
    private readonly InferenceSession session;
    private readonly string inputName;
    private readonly SmartTurnFeatureExtractor extractor = new();
    private readonly float[] features = new float[SmartTurnFeatureExtractor.FeatureLength];
    private bool disposed;

    /// <summary>Loads the model.</summary>
    /// <param name="options">The settings, or null for the defaults.</param>
    /// <exception cref="FileNotFoundException">There is no model file at the path; the message says where to get it.</exception>
    /// <exception cref="InvalidDataException">The file's digest differs, or the model's input is not <c>[batch, 80, 800]</c> floats.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SmartTurnOptions.IntraOpThreads"/> is out of range.</exception>
    public SmartTurnDetector(SmartTurnOptions? options = null)
    {
        options ??= new SmartTurnOptions();
        if (options.IntraOpThreads is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.IntraOpThreads, "IntraOpThreads must be from 1 to 64.");
        }

        if (options.ModelSha256 is { } digest && !(digest.Length == 64 && digest.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
        {
            throw new ArgumentException("ModelSha256 must be 64 lowercase hexadecimal characters, or null to skip the check.", nameof(options));
        }

        ModelPath = Path.GetFullPath(options.ModelPath ?? SmartTurnModelArtifact.DefaultModelPath);
        IntraOpThreads = options.IntraOpThreads;
        if (!File.Exists(ModelPath))
        {
            throw new FileNotFoundException(MissingModelMessage(ModelPath, options.ModelPath is null), ModelPath);
        }

        if (options.ModelSha256 is { } expected)
        {
            using FileStream stream = File.OpenRead(ModelPath);
            string actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (actual != expected)
            {
                throw new InvalidDataException($"The Smart Turn model at '{ModelPath}' has SHA-256 {actual}; expected {expected}.");
            }
        }

        using var sessionOptions = new SessionOptions
        {
            IntraOpNumThreads = options.IntraOpThreads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        session = new InferenceSession(ModelPath, sessionOptions);
        try
        {
            inputName = ValidateContract(session);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Gets the full path of the loaded model file.</summary>
    public string ModelPath { get; }

    /// <summary>Gets the number of threads ONNX Runtime uses inside one inference.</summary>
    public int IntraOpThreads { get; }

    /// <summary>
    /// Gets the process's detector for <paramref name="options"/>, loading its model the first time: every caller with
    /// the same model file, digest and thread count gets the same detector, which serializes their detections.
    /// </summary>
    /// <remarks>
    /// The shared detector lives as long as the process; disposing it does nothing. A load that fails is not kept, so a
    /// later call tries again (for example once the file is in place).
    /// </remarks>
    /// <param name="options">The settings, or null for the defaults (the shipped model).</param>
    /// <exception cref="FileNotFoundException">There is no model file at the path; the message says where to get it.</exception>
    /// <exception cref="InvalidDataException">The file's digest differs, or the model's input is not <c>[batch, 80, 800]</c> floats.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SmartTurnOptions.IntraOpThreads"/> is out of range.</exception>
    public static SmartTurnDetector Shared(SmartTurnOptions? options = null)
    {
        options ??= new SmartTurnOptions();
        var key = (Path.GetFullPath(options.ModelPath ?? SmartTurnModelArtifact.DefaultModelPath), options.ModelSha256, options.IntraOpThreads);
        lock (SharedGate)
        {
            if (!SharedDetectors.TryGetValue(key, out SmartTurnDetector? detector))
            {
                detector = new SmartTurnDetector(options) { shared = true };
                SharedDetectors[key] = detector;
            }

            return detector;
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The request has no audio.</exception>
    /// <exception cref="InvalidDataException">The model's output is not a probability.</exception>
    public ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct)
    {
        ReadOnlyMemory<float> audio = SelectAudio(request);
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            extractor.Extract(audio.Span, features);
            var input = NamedOnnxValue.CreateFromTensor(
                inputName,
                new DenseTensor<float>(features, [1, SmartTurnFeatureExtractor.MelBands, SmartTurnFeatureExtractor.Frames]));
            float probability;
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(new[] { input }))
            {
                probability = results.First().AsTensor<float>().GetValue(0);
            }

            if (!(probability is >= 0 and <= 1))
            {
                throw new InvalidDataException($"The Smart Turn model returned {probability}, not a probability. The model at '{ModelPath}' may output logits; this package expects the published Smart Turn v3 export, which ends in a sigmoid.");
            }

            return ValueTask.FromResult(new EndOfTurnResult(probability));
        }
    }

    /// <inheritdoc />
    /// <remarks>Does nothing on the process's shared detector (<see cref="Shared"/>).</remarks>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed || shared)
            {
                return;
            }

            disposed = true;
            session.Dispose();
        }
    }

    /// <summary>The audio the model reads: the last 8 s of the request's audio.</summary>
    internal static ReadOnlyMemory<float> SelectAudio(EndOfTurnRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Audio.IsEmpty)
        {
            throw new ArgumentException("Smart Turn needs audio: the last (up to 8 s) of the turn as 16 kHz mono samples.", nameof(request));
        }

        return request.Audio.Length > EndOfTurnAudio.MaximumSamples
            ? request.Audio[^EndOfTurnAudio.MaximumSamples..]
            : request.Audio;
    }

    internal static string MissingModelMessage(string path, bool defaultPath) =>
        (defaultPath
            ? $"No Smart Turn model at '{path}', the default location, where HPD-Audio.TurnDetection.SmartTurn copies the model it ships; check that the application's output keeps the hpd-models folder, or "
            : $"No Smart Turn model at '{path}'. ") +
        $"Set SmartTurnOptions.ModelPath to a local copy of {SmartTurnModelArtifact.FileName} " +
        $"(Smart Turn v{SmartTurnModelArtifact.Version}, {SmartTurnModelArtifact.License} license) from {SmartTurnModelArtifact.DownloadUrl}. " +
        "The package never downloads a model.";

    private static string ValidateContract(InferenceSession session)
    {
        string name = session.InputMetadata.ContainsKey(PreferredInputName) || session.InputMetadata.Count != 1
            ? PreferredInputName
            : session.InputMetadata.Keys.First();
        if (!session.InputMetadata.TryGetValue(name, out NodeMetadata? input) || input.ElementType != typeof(float) ||
            input.Dimensions.Length != 3 || !Fits(input.Dimensions[1], SmartTurnFeatureExtractor.MelBands) ||
            !Fits(input.Dimensions[2], SmartTurnFeatureExtractor.Frames) || session.OutputMetadata.Count == 0)
        {
            throw new InvalidDataException(
                $"The ONNX model is not a Smart Turn v3 model: it needs one float input '{PreferredInputName}' of shape [batch, 80, 800] and a probability output.");
        }

        return name;
    }

    private static bool Fits(int dimension, int expected) => dimension == expected || dimension < 0;
}

using HPD.Agent.Providers;
using HPD.Agent.Providers.Audio.Silero;
using HPD.Agent.Providers.Audio.SmartTurn;
using HPD.Agent.Voice.Pipeline.Turns;
using HPD.Audio.TurnDetection;
using HPD.Audio.TurnDetection.SmartTurn;
using HPD.Audio.VoiceActivity;
using HPD.Audio.VoiceActivity.Silero;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// The agent's configured detector providers, Silero and Smart Turn, reach a call through its client set with their
/// settings; with none configured, the call uses the same detectors with their defaults.
/// </summary>
public sealed class ConfiguredDetectorTests : IDisposable
{
    private const string AgentId = "voice";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hpd-voice-detectors-" + Guid.NewGuid().ToString("N"));

    public ConfiguredDetectorTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task ConfiguredSilero_WithItsSettings_IsTheCallsDetector_WithNoWarning()
    {
        var model = CopyOf(SileroModelArtifact.DefaultModelPath);
        var config = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient())
            .WithSileroVoiceActivity(model, configure: options => options.IntraOpThreads = 2);
        await using var runtime = await BuildAsync(config);
        var logger = new WarningLog();

        await using var clients = await runtime.AcquireClientsAsync(AgentId);
        using var detector = await TurnDetectors.CreateVoiceActivityAsync(clients, logger, default);

        var silero = Assert.IsType<SileroVoiceActivityDetector>(
            Assert.IsType<TurnDetectors.BorrowedVoiceActivityDetector>(detector).Inner);
        Assert.Equal(model, silero.Model.ModelPath);
        Assert.Equal(2, silero.Model.IntraOpThreads);
        Assert.Equal(16_000, detector.SampleRate);
        Assert.NotSame(SileroVoiceActivityModel.Shared(), silero.Model);
        Assert.Equal(SileroAudioProvider.Key,
            clients.GetExecutionIdentity(ProviderClientFamily.VoiceActivityDetection)!.ProviderKey);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task ConfiguredSilero_GivesEachCallItsOwnDetector_OverOneModel_ReleasedWithTheCall()
    {
        await using var runtime = await BuildAsync(new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()).WithSileroVoiceActivity());

        SileroVoiceActivityDetector first;
        await using (var call = await runtime.AcquireClientsAsync(AgentId))
        {
            first = Assert.IsType<SileroVoiceActivityDetector>(
                await call.GetVoiceActivityAsync<IVoiceActivityDetector>());
            await using var other = await runtime.AcquireClientsAsync(AgentId);
            var second = Assert.IsType<SileroVoiceActivityDetector>(
                await other.GetVoiceActivityAsync<IVoiceActivityDetector>());

            Assert.NotSame(first, second);
            Assert.Same(first.Model, second.Model);
            // Default settings: the same model a call uses with no provider configured.
            Assert.Same(SileroVoiceActivityModel.Shared(), first.Model);
            first.Detect(new float[first.FrameSize]);
        }

        // The call's set disposed its detector at hang-up; the shared model stays loaded for the next call.
        Assert.Throws<ObjectDisposedException>(() => first.Detect(new float[first.FrameSize]));
        await using var next = await runtime.AcquireClientsAsync(AgentId);
        Assert.NotNull(await next.GetVoiceActivityAsync<IVoiceActivityDetector>());
    }

    [Fact]
    public async Task ConfiguredSmartTurn_WithItsSettings_IsTheCallsEndOfTurnDetector_WithNoWarning()
    {
        var model = CopyOf(SmartTurnModelArtifact.DefaultModelPath);
        var config = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient())
            .WithSmartTurnEndOfTurn(model, configure: options => options.IntraOpThreads = 2);
        await using var runtime = await BuildAsync(config);
        var logger = new WarningLog();

        await using var clients = await runtime.AcquireClientsAsync(AgentId);
        var detector = await TurnDetectors.CreateEndOfTurnAsync(clients, logger, default);

        var smartTurn = Assert.IsType<SmartTurnDetector>(detector);
        Assert.Equal(model, smartTurn.ModelPath);
        Assert.Equal(2, smartTurn.IntraOpThreads);
        Assert.NotSame(SmartTurnDetector.Shared(), smartTurn);
        Assert.Equal(SmartTurnAudioProvider.Key,
            clients.GetExecutionIdentity(ProviderClientFamily.EndOfTurnDetection)!.ProviderKey);
        Assert.Empty(logger.Warnings);
        var result = await smartTurn.DetectAsync(new EndOfTurnRequest { Audio = new float[16_000] }, default);
        Assert.InRange(result.Probability, 0, 1);
    }

    [Fact]
    public async Task ConfiguredSmartTurn_WithDefaults_IsTheDefaultDetector()
    {
        await using var runtime = await BuildAsync(new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()).WithSmartTurnEndOfTurn());

        await using var clients = await runtime.AcquireClientsAsync(AgentId);

        Assert.Same(SmartTurnDetector.Shared(), await TurnDetectors.CreateEndOfTurnAsync(clients, null, default));
        Assert.Same(TurnDetectors.CreateDefaultEndOfTurn(), SmartTurnDetector.Shared());
    }

    [Fact]
    public async Task Unconfigured_TheCallFallsBackToSileroAndSmartTurn_WithNoWarning()
    {
        await using var runtime = await BuildAsync(new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()));
        var logger = new WarningLog();

        await using var clients = await runtime.AcquireClientsAsync(AgentId);
        using var voiceActivity = await TurnDetectors.CreateVoiceActivityAsync(clients, logger, default);
        var endOfTurn = await TurnDetectors.CreateEndOfTurnAsync(clients, logger, default);

        var silero = Assert.IsType<SileroVoiceActivityDetector>(voiceActivity);
        Assert.Same(SileroVoiceActivityModel.Shared(), silero.Model);
        Assert.Same(SmartTurnDetector.Shared(), endOfTurn);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task ConfiguredSilero_WithAMissingModel_IsRefusedAndTheCallUsesTheDefault()
    {
        var config = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient())
            .WithSileroVoiceActivity(Path.Combine(_directory, "missing.onnx"));
        await using var runtime = await BuildAsync(config);
        var logger = new WarningLog();

        await using var clients = await runtime.AcquireClientsAsync(AgentId);
        using var detector = await TurnDetectors.CreateVoiceActivityAsync(clients, logger, default);

        Assert.Same(SileroVoiceActivityModel.Shared(), Assert.IsType<SileroVoiceActivityDetector>(detector).Model);
        Assert.Contains(logger.Warnings, warning => warning.Contains("voice activity provider", StringComparison.Ordinal));
    }

    private string CopyOf(string path)
    {
        var copy = Path.Combine(_directory, Path.GetFileName(path));
        File.Copy(path, copy);
        return copy;
    }

    private static async Task<AgentRuntime> BuildAsync(AgentConfig config) =>
        await new AgentRuntimeBuilder()
            .AddAgent(AgentId, config, isDefault: true)
            .BuildAsync();

    private sealed class WarningLog : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                lock (Warnings)
                    Warnings.Add(formatter(state, exception));
        }
    }
}

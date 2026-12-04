#nullable enable

using System.Collections.Concurrent;
using HPD.Audio.LiveKit;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HPD.RealtimeMedia.Hosting.Tests;

/// <summary>
/// The LiveKit settings of data and ICE over TCP (design T-S9 section 9): <c>Data</c> (default true) and
/// <c>Network:IceTcp</c> (default <c>Enabled</c>) map to <see cref="LiveKitOptions.Data"/> and
/// <see cref="LiveKitAudioCallOptions.IceTcp"/> with errors naming the key, and <c>Data</c> off while <c>Sip:TrunkId</c> is
/// set is a startup warning (no DTMF on dialed calls).
/// </summary>
public sealed class LiveKitDataSettingsTests
{
    [Fact]
    public void DataAndIceTcp_DefaultOn()
    {
        LiveKitOptions options = Map(new() { ["LiveKit:Url"] = "wss://livekit.example.com" });
        Assert.True(options.Data);
        Assert.Equal(IceTcpPolicy.Enabled, options.Calls.IceTcp);
    }

    [Theory]
    [InlineData("false", "Disabled", false, IceTcpPolicy.Disabled)]
    [InlineData("TRUE", "enabled", true, IceTcpPolicy.Enabled)]
    public void DataAndIceTcp_MapFromTheirKeys(string data, string iceTcp, bool expectedData, IceTcpPolicy expectedIceTcp)
    {
        LiveKitOptions options = Map(new()
        {
            ["LiveKit:Url"] = "wss://livekit.example.com",
            ["LiveKit:Data"] = data,
            ["LiveKit:Network:IceTcp"] = iceTcp
        });
        Assert.Equal(expectedData, options.Data);
        Assert.Equal(expectedIceTcp, options.Calls.IceTcp);
        options.Validate();
    }

    [Theory]
    [InlineData("LiveKit:Data", "sometimes", "LiveKit:Data: 'sometimes' is not true or false.")]
    [InlineData("LiveKit:Network:IceTcp", "Passive", "LiveKit:Network:IceTcp: 'Passive' is not one of")]
    public void BadValues_NameTheirKey(string key, string value, string message)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Map(new() { ["LiveKit:Url"] = "wss://livekit.example.com", [key] = value }));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IceTcp_OutOfRange_IsRefusedByTheOptions()
    {
        LiveKitOptions options = Map(new() { ["LiveKit:Url"] = "wss://livekit.example.com" });
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            (options with { Calls = options.Calls with { IceTcp = (IceTcpPolicy)7 } }).Validate());
        Assert.Equal("options.Calls.IceTcp", error.ParamName);
    }

    [Fact]
    public async Task DataOffWhileDialing_IsAStartupWarning_OnlyThen()
    {
        ConcurrentQueue<(EventId Event, string Message)> warned = await StartAsync(new()
        {
            ["LiveKit:Data"] = "false",
            ["LiveKit:Sip:TrunkId"] = "ST_trunk"
        });
        (EventId _, string message) = Assert.Single(warned, e => e.Event.Id == 5570);
        Assert.Contains("Data is off while Sip:TrunkId is set", message, StringComparison.Ordinal);

        Assert.DoesNotContain(await StartAsync(new() { ["LiveKit:Sip:TrunkId"] = "ST_trunk" }), e => e.Event.Id == 5570);
        Assert.DoesNotContain(await StartAsync(new() { ["LiveKit:Data"] = "false" }), e => e.Event.Id == 5570);
    }

    private static async Task<ConcurrentQueue<(EventId Event, string Message)>> StartAsync(Dictionary<string, string?> values)
    {
        var logs = new Capture();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        values["LiveKit:Url"] = "ws://127.0.0.1:7880";
        values["LiveKit:ApiKey"] = "APIkey";
        values["LiveKit:ApiSecret"] = "secret";
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        using IHost host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();
        return logs.Entries;
    }

    private static LiveKitOptions Map(Dictionary<string, string?> values)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var settings = new LiveKitSettings();
        configuration.GetSection("LiveKit").Bind(settings);
        return LiveKitSettingsMapper.Map(settings, "LiveKit", RealtimeMediaDefaults.LiveKit);
    }

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<(EventId Event, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((eventId, formatter(state, exception)));
        }
    }
}

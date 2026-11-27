namespace HPD.Agent.Tests.Session;

public sealed class ThreadCreatedContractTests
{
    [Fact]
    public void ThreadCreated_RoundTripsThroughTheEventCodec()
    {
        var codec = TestEventApplication.Codec;
        var created = new ThreadCreatedEvent("Main", null, null, null, DateTime.UtcNow)
        {
            SessionId = "session",
            ThreadId = "main"
        };

        var restored = Assert.IsType<ThreadCreatedEvent>(codec.DeserializeEvent(codec.Serialize(created)));

        Assert.Equal("Main", restored.Name);
    }

    [Fact]
    public void ThreadCreated_WithADefaultAgentFromAnOlderContract_IsRejected()
    {
        var codec = TestEventApplication.Codec;
        var json = codec.Serialize(new ThreadCreatedEvent("Main", null, null, null, DateTime.UtcNow)
        {
            SessionId = "session",
            ThreadId = "main"
        });
        var older = json.Replace("\"name\":", "\"defaultAgentId\":\"old-agent\",\"name\":", StringComparison.Ordinal);

        Assert.ThrowsAny<Exception>(() => codec.DeserializeEvent(older));
    }
}

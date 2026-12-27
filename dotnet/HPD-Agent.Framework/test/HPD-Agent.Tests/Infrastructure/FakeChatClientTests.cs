using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Infrastructure;

public sealed class FakeChatClientTests
{
    [Fact]
    public async Task ThreadsThatShareTheClient_EachGetOneResponse()
    {
        const int calls = 2_000;
        var client = new FakeChatClient();
        for (var index = 0; index < calls; index++)
            client.EnqueueTextResponse(index.ToString());

        var texts = new string[calls];
        await Parallel.ForAsync(0, calls, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (index, token) =>
            texts[index] = (await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")], cancellationToken: token)).Text);

        Assert.Equal(calls, texts.Distinct().Count());
        Assert.Equal(calls, client.CapturedRequests.Count);
        Assert.Equal(calls, client.CapturedRequestSnapshots.Count);
    }
}

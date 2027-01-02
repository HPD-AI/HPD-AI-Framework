using HPD.Agent.Middleware;

namespace HPD.Agent.Tests.SubAgents;

public sealed class SubAgentRunConfigMergeTests
{
    private sealed class Marker : IAgentMiddleware;

    private sealed class Evaluation : IAgentRunEvaluationConfig
    {
        public bool IsOff => false;
        public IAgentRunEvaluationConfig Snapshot() => this;
    }

    [Fact]
    public void Merge_keeps_the_exact_entrys_middleware_and_evaluations()
    {
        var sharedMiddleware = new Marker();
        var exactMiddleware = new Marker();
        var evaluation = new Evaluation();
        var shared = new SubAgentRunConfig
        {
            Middlewares = [new MiddlewareRunOverride()],
            RuntimeMiddleware = [sharedMiddleware]
        };
        var exact = new SubAgentRunConfig
        {
            Middlewares = [new MiddlewareRunOverride()],
            RuntimeMiddleware = [exactMiddleware],
            Evaluations = evaluation
        };

        var merged = SubAgentRunConfigurations.Merge(shared, exact, composition: null);

        Assert.Equal(2, merged.Middlewares.Count);
        Assert.Equal(new IAgentMiddleware[] { sharedMiddleware, exactMiddleware }, merged.RuntimeMiddleware);
        Assert.Same(evaluation, merged.Evaluations);
    }
}

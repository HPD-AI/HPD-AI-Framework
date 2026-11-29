using HPD.Agent.Providers;

namespace HPD.Agent.Tests.Core;

public sealed class ExplicitSecretTests
{
    [Fact]
    public void FromLiteral_ReturnsOpaqueRuntimeReference()
    {
        var authentication = ExplicitApiKeyProviderAuthentication.FromLiteral("explicit".AsSpan());

        Assert.StartsWith("runtime-secret:", authentication.RuntimeRegistrationName, StringComparison.Ordinal);
        Assert.DoesNotContain("explicit", authentication.RuntimeRegistrationName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiteralRegistration_AfterTheRuntimeIsDisposed_IsRejected()
    {
        var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync();
        await runtime.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() =>
            runtime.SecretRegistry.RegisterLiteral(ExplicitApiKeyProviderAuthentication.FromLiteral("late".AsSpan())));
    }

    [Fact]
    public async Task RuntimeRegistry_CopiesAndClearsOwnedSecret()
    {
        var registry = new ProviderRuntimeSecretRegistry();
        var source = "secret".ToCharArray();
        var name = registry.Register(source);
        source.AsSpan().Clear();

        await using var lease = registry.Acquire(name);
        Assert.Equal("secret", lease.Value.ToString());

        await registry.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => registry.Acquire(name));
    }
}

using FluentAssertions;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Providers;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class ProviderAccountServiceTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public ProviderAccountServiceTests(RemoteServerFixture server) => _server = server;

    [Fact]
    public async Task Sign_in_methods_and_accounts_match_the_runtime()
    {
        Parity.Wire(_server.Remote.ProviderAccounts.ListSignInMethods().ToList())
            .Should().Be(Parity.Wire(_server.InProcess.ProviderAccounts.ListSignInMethods().ToList()));
        Parity.Wire((await _server.Remote.ProviderAccounts.ListAccountsAsync()).ToList())
            .Should().Be(Parity.Wire((await _server.InProcess.ProviderAccounts.ListAccountsAsync()).ToList()));
    }

    [Fact]
    public async Task A_sign_in_the_runtime_refuses_throws_a_refusal_carrying_the_in_process_message()
    {
        var account = new ProviderAccountRequest("no-such-provider", "local", "work");

        var inProcess = await Capture(() => _server.InProcess.ProviderAccounts
            .BeginSignInAsync(account, ProviderAuthorizationFlow.DeviceAuthorization).AsTask());
        var remote = await Capture(() => _server.Remote.ProviderAccounts
            .BeginSignInAsync(account, ProviderAuthorizationFlow.DeviceAuthorization).AsTask());

        // The server encodes every refused request (ArgumentException, ClientSetupException, run-configuration errors)
        // as 400 provider_account_invalid with the message, so the remote service throws ArgumentException with it.
        inProcess.Should().BeAssignableTo<Exception>("the runtime refuses an unknown provider");
        remote.Should().BeOfType<ArgumentException>();
        ((ArgumentException)remote!).Message.Should().StartWith(((Exception)inProcess!).Message);
    }

    [Fact]
    public async Task A_blank_account_is_refused_before_any_request_in_both()
    {
        var account = new ProviderAccountRequest("p", "b", " ");

        var inProcess = await Capture(() => _server.InProcess.ProviderAccounts.SignOutAsync(account).AsTask());
        var remote = await Capture(() => _server.Remote.ProviderAccounts.SignOutAsync(account).AsTask());

        inProcess.Should().BeOfType<ArgumentException>();
        remote.Should().BeOfType<ArgumentException>();
    }

    [Fact]
    public async Task A_connection_test_for_an_unknown_provider_fails_the_same_way_in_both()
    {
        var request = new ProviderConnectionTestRequest(
            "no-such-provider", "local", new AnonymousProviderAuthentication(), "some-model");

        var inProcess = await Capture(() => _server.InProcess.ProviderAccounts.TestConnectionAsync(request).AsTask());
        var remote = await Capture(() => _server.Remote.ProviderAccounts.TestConnectionAsync(request).AsTask());

        // A failed test is a result, not an exception: the elapsed time is the only thing that differs.
        inProcess.Should().BeOfType<ProviderConnectionTestResult>();
        remote.Should().BeOfType<ProviderConnectionTestResult>();
        ((ProviderConnectionTestResult)remote!).Succeeded.Should().Be(((ProviderConnectionTestResult)inProcess!).Succeeded);
        ((ProviderConnectionTestResult)remote).Failure.Should().Be(((ProviderConnectionTestResult)inProcess).Failure);
    }

    [Fact]
    public async Task Advancing_or_cancelling_a_device_sign_in_that_does_not_exist_throws_a_refusal_in_both()
    {
        var account = new ProviderAccountRequest("test", "local", "work");

        var inProcess = await Capture(() => _server.InProcess.ProviderAccounts.AdvanceDeviceSignInAsync(account, "no-transaction").AsTask());
        var remote = await Capture(() => _server.Remote.ProviderAccounts.AdvanceDeviceSignInAsync(account, "no-transaction").AsTask());

        inProcess.Should().BeAssignableTo<Exception>();
        remote.Should().BeOfType<ArgumentException>();
        ((ArgumentException)remote!).Message.Should().StartWith(((Exception)inProcess!).Message);
    }

    /// <summary>The exception a call throws, or its result when it throws none.</summary>
    private static async Task<object?> Capture<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent.AspNetCore.DependencyInjection;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// The provider account routes are the <see cref="IProviderAccountManagementService"/> operations over HTTP, mapped by
/// the administration module only.
/// </summary>
public sealed class ProviderAccountEndpointsTests
{
    private const string Account = "/hpd/admin/composition/providers/openai/backends/codex/accounts/work";

    [Fact]
    public async Task GET_sign_in_methods_And_accounts_Return_The_Services_Lists()
    {
        using var server = CreateServer(new FakeProviderAccounts(), authorize: false);
        using var client = server.CreateClient();

        var methods = await client.GetFromJsonAsync<List<ProviderSignInMethodDto>>("/hpd/admin/composition/provider-sign-in-methods");
        var accounts = await client.GetFromJsonAsync<List<ProviderAccountDto>>("/hpd/admin/composition/provider-accounts");

        methods.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ProviderSignInMethodDto("openai", "codex", ["AuthorizationCodePkce"], true));
        accounts.Should().ContainSingle().Which.Status.Should().Be("Authorized");
    }

    [Fact]
    public async Task POST_sign_in_Returns_A_Polymorphic_Challenge_For_The_Route_Account()
    {
        var fake = new FakeProviderAccounts();
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/hpd/admin/composition/providers/openai/backends/codex/accounts/my%20work/sign-in",
            new BeginProviderSignInRequest("authorizationcodepkce"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("type").GetString().Should().Be("browser");
        json.RootElement.GetProperty("transactionId").GetString().Should().Be("tx-1");
        fake.LastAccount.Should().Be(new ProviderAccountRequest("openai", "codex", "my work"));
        fake.LastFlow.Should().Be(ProviderAuthorizationFlow.AuthorizationCodePkce);
    }

    [Fact]
    public async Task POST_sign_in_With_An_Unknown_Flow_Is_A_400_With_A_Code()
    {
        using var server = CreateServer(new FakeProviderAccounts(), authorize: false);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync($"{Account}/sign-in", new BeginProviderSignInRequest("Magic"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("code").GetString().Should().Be("provider_account_invalid");
        json.RootElement.GetProperty("errors").TryGetProperty("provider_account_invalid", out _).Should().BeTrue();
    }

    [Fact]
    public async Task POST_sign_in_When_The_Provider_Refuses_Is_A_409_With_A_Code()
    {
        var fake = new FakeProviderAccounts
        {
            Failure = new ProviderAuthenticationException(
                ProviderAuthenticationFailureKind.UnsupportedAuthentication, "openai", "codex",
                ProviderClientFamily.Chat, "id", "Not supported.")
        };
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync($"{Account}/sign-in", new BeginProviderSignInRequest("DeviceAuthorization"));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("code").GetString().Should().Be("provider_authentication_failed");
        json.RootElement.GetProperty("detail").GetString().Should().Be("Not supported.");
        json.RootElement.GetProperty("errors").GetProperty("UnsupportedAuthentication")[0].GetString().Should().Be("Not supported.");
    }

    [Fact]
    public async Task POST_sign_in_With_A_Rejected_Account_Is_A_400()
    {
        var fake = new FakeProviderAccounts { Failure = new ArgumentException("The account id is blank.") };
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync($"{Account}/sign-in", new BeginProviderSignInRequest("DeviceAuthorization"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task POST_browser_complete_Passes_The_Callback_And_Returns_204()
    {
        var fake = new FakeProviderAccounts();
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync($"{Account}/sign-in/browser/complete",
            new CompleteProviderBrowserSignInRequest("tx-1", new Uri("http://localhost/cb?code=abc&state=s")));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        fake.LastBrowserResponse!.TransactionId.Should().Be("tx-1");
        fake.LastBrowserResponse.CallbackUri.Should().Be(new Uri("http://localhost/cb?code=abc&state=s"));

        using var blank = await client.PostAsJsonAsync($"{Account}/sign-in/browser/complete",
            new CompleteProviderBrowserSignInRequest(" ", new Uri("http://localhost/cb")));
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Device_sign_in_Advances_And_Cancels_By_Transaction()
    {
        var fake = new FakeProviderAccounts();
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();

        using var advance = await client.PostAsync($"{Account}/sign-in/device/tx-9/advance", null);
        advance.StatusCode.Should().Be(HttpStatusCode.OK, await advance.Content.ReadAsStringAsync());
        var status = (await advance.Content.ReadFromJsonAsync<ProviderDeviceAuthorizationStatus>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        status.TransactionId.Should().Be("tx-9");
        status.Status.ToString().Should().Be("Pending");

        using var cancel = await client.DeleteAsync($"{Account}/sign-in/device/tx-9");
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
        fake.CanceledTransaction.Should().Be("tx-9");
    }

    [Fact]
    public async Task DELETE_account_Signs_Out_And_Returns_The_Result()
    {
        var fake = new FakeProviderAccounts();
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();

        using var response = await client.DeleteAsync(Account);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("localStateDeleted").GetBoolean().Should().BeTrue();
        fake.SignedOut.Should().Be(new ProviderAccountRequest("openai", "codex", "work"));
    }

    [Fact]
    public async Task POST_test_connection_Returns_The_Result_And_Maps_Unsupported_To_501()
    {
        var fake = new FakeProviderAccounts();
        using var server = CreateServer(fake, authorize: false);
        using var client = server.CreateClient();
        var request = new TestProviderConnectionRequest(new OAuthProviderAuthentication { AccountId = "work" }, "gpt-x");
        const string path = "/hpd/admin/composition/providers/openai/backends/codex/test-connection";

        using var ok = await client.PostAsJsonAsync(path, request);

        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        var result = (await ok.Content.ReadFromJsonAsync<ProviderConnectionTestResult>())!;
        result.Succeeded.Should().BeTrue();
        fake.LastTest!.Should().BeEquivalentTo(new { ProviderKey = "openai", BackendKey = "codex", ModelId = "gpt-x" });
        fake.LastTest.Authentication.Should().BeOfType<OAuthProviderAuthentication>();

        fake.TestUnsupported = true;
        using var unsupported = await client.PostAsJsonAsync(path, request);
        unsupported.StatusCode.Should().Be(HttpStatusCode.NotImplemented);

        using var blank = await client.PostAsJsonAsync(path, request with { ModelId = "" });
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void Routes_Live_In_The_Administration_Group_Only_And_Carry_Its_Policy()
    {
        using var server = CreateServer(new FakeProviderAccounts(), authorize: true);
        var endpoints = server.Services.GetServices<EndpointDataSource>()
            .SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>().ToArray();
        var paths = endpoints.Select(static endpoint => endpoint.RoutePattern.RawText!).ToArray();

        var provider = paths.Where(static path => path.Contains("provider-") || path.Contains("/backends/")).ToArray();
        provider.Should().HaveCount(8).And.OnlyContain(static path => path.StartsWith("/hpd/admin/composition/"));
        paths.Should().NotContain(static path => path.StartsWith("/hpd/api/") && path.Contains("/backends/"));
        foreach (var endpoint in endpoints.Where(endpoint => provider.Contains(endpoint.RoutePattern.RawText)))
            endpoint.Metadata.GetMetadata<AuthorizeAttribute>()!.Policy.Should().Be("AgentAdmin");
        paths.Should().NotContain(static path => path.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MapProviderAccounts_False_Does_Not_Map_The_Routes()
    {
        using var server = CreateServer(new FakeProviderAccounts(), authorize: false, mapProviderAccounts: false);
        using var client = server.CreateClient();

        (await client.GetAsync("/hpd/admin/composition/provider-accounts")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/hpd/admin/agents")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static TestServer CreateServer(FakeProviderAccounts fake, bool authorize, bool mapProviderAccounts = true)
    {
        var builder = new WebHostBuilder()
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddTestApplicationCompositions().AddHPDAgentRuntime(
                    "test-agent",
                    runtime => runtime.AddAgent("test-agent", new AgentConfig { Name = "test-agent" }));
                services.AddSingleton<IHPDAgentHostingServicesProvider>(sp => new FakeServicesProvider(
                    sp.GetRequiredService<HPDAgentRuntimeRegistry>(), fake));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    var admin = endpoints.MapGroup("/hpd/admin")
                        .MapHPDAgentAdministrationApi("test-agent", options => options.MapProviderAccounts = mapProviderAccounts);
                    endpoints.MapGroup("/hpd/api").MapHPDAgentRuntimeApi("test-agent");
                    if (authorize) admin.RequireAuthorization("AgentAdmin");
                });
            });
        return new TestServer(builder);
    }

    private sealed class FakeServicesProvider(HPDAgentRuntimeRegistry registry, IProviderAccountManagementService accounts)
        : IHPDAgentHostingServicesProvider
    {
        public HPDAgentHostingServices Get(string name) =>
            registry.Get(name).HostingServices with { ProviderAccounts = accounts };
    }

    private sealed class FakeProviderAccounts : IProviderAccountManagementService
    {
        public Exception? Failure { get; init; }
        public bool TestUnsupported { get; set; }
        public ProviderAccountRequest? LastAccount { get; private set; }
        public ProviderAuthorizationFlow? LastFlow { get; private set; }
        public BrowserAuthorizationResponse? LastBrowserResponse { get; private set; }
        public string? CanceledTransaction { get; private set; }
        public ProviderAccountRequest? SignedOut { get; private set; }
        public ProviderConnectionTestRequest? LastTest { get; private set; }

        public IReadOnlyList<ProviderSignInMethodDto> ListSignInMethods() =>
            [new("openai", "codex", ["AuthorizationCodePkce"], true)];

        public ValueTask<IReadOnlyList<ProviderAccountDto>> ListAccountsAsync(CancellationToken cancellationToken = default) =>
            new([new ProviderAccountDto("openai", "codex", "work", "Authorized", null)]);

        public ValueTask<ProviderAuthorizationChallenge> BeginSignInAsync(
            ProviderAccountRequest account, ProviderAuthorizationFlow flow, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            LastAccount = account;
            LastFlow = flow;
            return new(new BrowserAuthorizationChallenge
            {
                TransactionId = "tx-1",
                ProviderKey = account.ProviderKey,
                BackendKey = account.BackendKey,
                AccountId = account.AccountId,
                AuthorizationUri = new Uri("https://auth.example/authorize"),
                RedirectUri = new Uri("http://localhost/cb")
            });
        }

        public ValueTask CompleteBrowserSignInAsync(
            ProviderAccountRequest account, BrowserAuthorizationResponse response, CancellationToken cancellationToken = default)
        {
            LastBrowserResponse = response;
            return ValueTask.CompletedTask;
        }

        public ValueTask<ProviderDeviceAuthorizationStatus> AdvanceDeviceSignInAsync(
            ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default) =>
            new(new ProviderDeviceAuthorizationStatus
            {
                TransactionId = transactionId,
                Status = ProviderDeviceAuthorizationStatusKind.Pending
            });

        public ValueTask CancelDeviceSignInAsync(
            ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default)
        {
            CanceledTransaction = transactionId;
            return ValueTask.CompletedTask;
        }

        public ValueTask<ProviderDisconnectResult> SignOutAsync(
            ProviderAccountRequest account, CancellationToken cancellationToken = default)
        {
            SignedOut = account;
            return new(new ProviderDisconnectResult { LocalStateDeleted = true });
        }

        public ValueTask<ProviderConnectionTestResult> TestConnectionAsync(
            ProviderConnectionTestRequest request, CancellationToken cancellationToken = default)
        {
            if (TestUnsupported) throw new NotSupportedException("No connection tests here.");
            LastTest = request;
            return new(new ProviderConnectionTestResult(true, TimeSpan.FromMilliseconds(5), null));
        }
    }
}

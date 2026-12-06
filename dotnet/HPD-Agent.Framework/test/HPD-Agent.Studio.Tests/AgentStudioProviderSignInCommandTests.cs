using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Studio.Tests;

/// <summary>
/// Signing provider accounts in and out from the Providers page: begin and sign-out are acknowledged; poll acts on the
/// sign-in begun; only methods and accounts the runtime reports are accepted.
/// </summary>
public sealed partial class AgentStudioLifecycleCommandTests
{
    [Fact]
    public async Task Device_sign_in_begins_with_acknowledgement_and_polls_to_authorized()
    {
        var accounts = new FakeAccounts();
        LifecycleHarness harness = Harness(configure: services => services.AddSingleton<IProviderAccountManagementService>(accounts));
        var begin = new AgentStudioProviderSignInCommandProducer(harness.Services, AgentStudioExperimentContracts.BeginSignIn);
        var poll = new AgentStudioProviderSignInCommandProducer(harness.Services, AgentStudioExperimentContracts.PollSignIn);

        StudioCanonicalJson beginPreview = await SignInPreviewAsync(harness, begin, "agent.provider.signin.begin",
            new { accountId = "work", backendKey = "codex", flow = "device", providerKey = "openai" });
        StudioCanonicalJson begun = Assert.IsType<StudioCanonicalJson>(await begin.ExecuteAsync(harness.Invocation(
            "agent.studio.command.agent.provider.signin.begin.execute",
            SignInExecuteRequest(harness, beginPreview, "agent.provider.signin.begin",
                ("confirm.provider-signin.begin", "impact.provider-signin.begin"))), CancellationToken.None));
        RequireResult(harness, "agent.provider.signin.begin", begun);
        using (JsonDocument document = JsonDocument.Parse(begun.ToArray()))
        {
            Assert.Equal("ABCD-EFGH", document.RootElement.GetProperty("userCode").GetString());
            Assert.Equal("t-1", document.RootElement.GetProperty("transactionId").GetString());
        }
        Assert.Equal(new ProviderAccountRequest("openai", "codex", "work"), accounts.Begun);

        StudioCanonicalJson pollPreview = await SignInPreviewAsync(harness, poll, "agent.provider.signin.poll",
            new { accountId = "work", backendKey = "codex", providerKey = "openai", transactionId = "t-1" });
        StudioCanonicalJson polled = Assert.IsType<StudioCanonicalJson>(await poll.ExecuteAsync(harness.Invocation(
            "agent.studio.command.agent.provider.signin.poll.execute",
            SignInExecuteRequest(harness, pollPreview, "agent.provider.signin.poll", null)), CancellationToken.None));
        RequireResult(harness, "agent.provider.signin.poll", polled);
        using JsonDocument status = JsonDocument.Parse(polled.ToArray());
        Assert.Equal("Authorized", status.RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("browser", "work")]
    [InlineData("device", "not an account")]
    public async Task Sign_in_refuses_an_unoffered_flow_or_an_invalid_account(string flow, string accountId)
    {
        LifecycleHarness harness = Harness(configure: services =>
            services.AddSingleton<IProviderAccountManagementService>(new FakeAccounts()));
        var begin = new AgentStudioProviderSignInCommandProducer(harness.Services, AgentStudioExperimentContracts.BeginSignIn);

        Assert.Null(await begin.PreviewAsync(harness.Invocation("agent.studio.command.agent.provider.signin.begin.preview",
            SignInPreviewRequest(harness, "agent.provider.signin.begin",
                new { accountId, backendKey = "codex", flow, providerKey = "openai" })), CancellationToken.None));
    }

    [Fact]
    public async Task Sign_out_needs_a_signed_in_account_and_its_acknowledgement()
    {
        var accounts = new FakeAccounts();
        LifecycleHarness harness = Harness(configure: services => services.AddSingleton<IProviderAccountManagementService>(accounts));
        var signOut = new AgentStudioProviderSignInCommandProducer(harness.Services, AgentStudioExperimentContracts.SignOut);

        Assert.Null(await signOut.PreviewAsync(harness.Invocation("agent.studio.command.agent.provider.signout.preview",
            SignInPreviewRequest(harness, "agent.provider.signout",
                new { accountId = "personal", backendKey = "codex", providerKey = "openai" })), CancellationToken.None));

        StudioCanonicalJson preview = await SignInPreviewAsync(harness, signOut, "agent.provider.signout",
            new { accountId = "work", backendKey = "codex", providerKey = "openai" });
        await Assert.ThrowsAsync<StudioCommandFailedBeforeInfluenceException>(async () => await signOut.ExecuteAsync(
            harness.Invocation("agent.studio.command.agent.provider.signout.execute",
                SignInExecuteRequest(harness, preview, "agent.provider.signout",
                    ("confirm.provider-signin.begin", "impact.provider-signout"))), CancellationToken.None));
        Assert.Null(accounts.SignedOut);

        preview = await SignInPreviewAsync(harness, signOut, "agent.provider.signout",
            new { accountId = "work", backendKey = "codex", providerKey = "openai" });
        Assert.NotNull(await signOut.ExecuteAsync(harness.Invocation("agent.studio.command.agent.provider.signout.execute",
            SignInExecuteRequest(harness, preview, "agent.provider.signout",
                ("confirm.provider-signout", "impact.provider-signout"))), CancellationToken.None));
        Assert.Equal(new ProviderAccountRequest("openai", "codex", "work"), accounts.SignedOut);
    }

    private static async Task<StudioCanonicalJson> SignInPreviewAsync(LifecycleHarness harness,
        AgentStudioProviderSignInCommandProducer producer, string commandId, object input)
    {
        StudioCanonicalJson preview = Assert.IsType<StudioCanonicalJson>(await producer.PreviewAsync(
            harness.Invocation("agent.studio.command." + commandId + ".preview", SignInPreviewRequest(harness, commandId, input)),
            CancellationToken.None));
        StudioL41JsonValidator.Require(preview, harness.Runtime.Endpoints
            .Single(value => value.EndpointId == "agent.studio.command." + commandId + ".preview").ResultNodeId,
            harness.Runtime.Types);
        return preview;
    }

    private static void RequireResult(LifecycleHarness harness, string commandId, StudioCanonicalJson result) =>
        StudioL41JsonValidator.Require(result, harness.Runtime.Endpoints
            .Single(value => value.EndpointId == "agent.studio.command." + commandId + ".execute").ResultNodeId,
            harness.Runtime.Types);

    private static StudioCanonicalJson SignInPreviewRequest(LifecycleHarness harness, string commandId, object input) =>
        Json(new
        {
            commandId,
            input,
            pageId = "provider.catalog",
            responseAuthorityChecksum = Hex(harness.Authority.Checksum),
            target = ApplicationTarget(),
        });

    private static StudioCanonicalJson SignInExecuteRequest(LifecycleHarness harness, StudioCanonicalJson preview,
        string commandId, (string Purpose, string Impact)? acknowledgement)
    {
        using JsonDocument document = JsonDocument.Parse(preview.ToArray());
        string checksum = PreviewChecksum(preview);
        return Json(new Dictionary<string, object?>
        {
            ["acknowledgements"] = acknowledgement is { } value
                ? new[] { new { purposeId = value.Purpose, impactId = value.Impact, previewChecksum = checksum } }
                : Array.Empty<object>(),
            ["commandId"] = commandId,
            ["freshAuthentication"] = commandId == "agent.provider.signout" ? "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" : null,
            ["pageId"] = "provider.catalog",
            ["preview"] = document.RootElement.Clone(),
            ["requestIdentity"] = "signin-1",
            ["responseAuthorityChecksum"] = Hex(harness.Authority.Checksum),
            ["target"] = ApplicationTarget(),
        });
    }

    private sealed class FakeAccounts : IProviderAccountManagementService
    {
        public ProviderAccountRequest? Begun { get; private set; }
        public ProviderAccountRequest? SignedOut { get; private set; }

        public IReadOnlyList<ProviderSignInMethodDto> ListSignInMethods() =>
            [new("openai", "codex", ["DeviceAuthorization"], true)];

        public ValueTask<IReadOnlyList<ProviderAccountDto>> ListAccountsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ProviderAccountDto>>([new("openai", "codex", "work", "Authorized", null)]);

        public ValueTask<ProviderAuthorizationChallenge> BeginSignInAsync(ProviderAccountRequest account,
            ProviderAuthorizationFlow flow, CancellationToken cancellationToken = default)
        {
            Begun = account;
            return ValueTask.FromResult<ProviderAuthorizationChallenge>(new DeviceAuthorizationChallenge
            {
                TransactionId = "t-1",
                ProviderKey = account.ProviderKey,
                BackendKey = account.BackendKey,
                AccountId = account.AccountId,
                VerificationUri = new Uri("https://auth.example/device"),
                UserCode = "ABCD-EFGH"
            });
        }

        public ValueTask CompleteBrowserSignInAsync(ProviderAccountRequest account, BrowserAuthorizationResponse response,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<ProviderDeviceAuthorizationStatus> AdvanceDeviceSignInAsync(ProviderAccountRequest account,
            string transactionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderDeviceAuthorizationStatus
            {
                TransactionId = transactionId,
                Status = ProviderDeviceAuthorizationStatusKind.Authorized
            });

        public ValueTask CancelDeviceSignInAsync(ProviderAccountRequest account, string transactionId,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<ProviderDisconnectResult> SignOutAsync(ProviderAccountRequest account,
            CancellationToken cancellationToken = default)
        {
            SignedOut = account;
            return ValueTask.FromResult(new ProviderDisconnectResult
            {
                LocalStateDeleted = true,
                RemoteRevocation = new ProviderRevocationResult { Revoked = true }
            });
        }
    }
}

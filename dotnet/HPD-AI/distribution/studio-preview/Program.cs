using HPD.AI.Platform;
using HPD.AI.Platform.Studio;
using HPD.Agent;
using HPD.Agent.AspNetCore;
using HPD.Agent.AspNetCore.ProviderCredentials;
using HPD.Agent.Providers;
using HPD.Agent.Providers.OpenAI;
using HPD.Base;
using HPD.Base.Studio;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("https://localhost:5189");
builder.Services.AddHPDBase(Preview.ConfigureBase);
builder.Services.AddHPDAgentRuntime(Preview.ConfigureAgents);
// Keys and accounts saved from the Providers page; kept outside the repository so they are never committed.
builder.Services.AddProviderCredentialStore(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hpd-studio-preview", "provider-credentials"));
// Where a browser sign-in returns. Codex's public client only accepts the Codex CLI's loopback address; nothing listens
// there, so after approving, the user pastes the address the browser ends up on into the Providers page.
builder.Services.AddSingleton<Func<NormalizedProviderAuthorizationRequest, Uri>>(static request =>
    request.Identity is { ProviderKey: "openai", BackendKey: "codex" }
        ? new Uri("http://localhost:1455/auth/callback")
        : throw new InvalidOperationException($"This host has no sign-in redirect for {request.Identity.ProviderKey}/{request.Identity.BackendKey}."));
builder.Services.AddSingleton<IAuthorizationService, Preview.AllowAuthorization>();
builder.Services.AddHPDAIPlatform()
    .AddStudioAuthentication(static _ => new Preview.Authentication())
    .AddAgentStudio()
    // Operate mode lets the Providers page save keys and sign in; this host is for local use only.
    .AddHPDBaseStudio(static _ => new Preview.PrincipalResolver(), static options => options.Mode = StudioMode.Operate)
    .AddGraphStudio();
var app = builder.Build();
// Local inspection only: the identity below intentionally grants preview access.
app.Use(async (context, next) =>
{
    if (context.Connection.RemoteIpAddress is not { } remote || !System.Net.IPAddress.IsLoopback(remote) ||
        context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.MapGet("/", () => Results.Redirect("/studio/"));
app.MapHPDAIPlatform();
app.MapHPDAgent(static options => options.RoutePrefix = "/api/hpd").RequireStudioAuthorization();
app.Run();

internal static class Preview
{
    // Sample code agents on OpenRouter. Listing and editing work without a key; chat needs openrouter:ApiKey.
    // OpenAI Codex signs in with a ChatGPT account through HPD's experimental, unofficial OAuth profile; without it the
    // Providers page has no sign-in to offer for Codex.
    public static void ConfigureAgents(AgentRuntimeBuilder runtime) => runtime
        .WithOpenAICodexExperimentalOAuth(new OpenAICodexExperimentalOptions())
        .AddAgent("assistant", Agent("Assistant", "You are a helpful assistant. Answer questions concisely and accurately. " +
            "Use the math tools for any arithmetic instead of working it out yourself, one step per call.")
            .WithToolHarness<StudioPreview.MathTools>(), isDefault: true)
        .AddAgent("poet", Agent("Poet", "You are a creative poet. Respond to all requests with beautiful poetry."))
        .AddAgent("coder", Agent("Coder", "You are an expert programmer. Help users with coding questions and provide code examples."));

    private static AgentConfig Agent(string name, string instructions) => new()
    {
        Name = name,
        SystemInstructions = instructions,
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig { Provider = new ProviderReference { Key = "openrouter" }, ModelName = "openai/gpt-5.4-mini" },
        },
    };

    public static void ConfigureBase(HPDBaseBuilder builder)
    {
        builder.ConfigureSchema(static options => options.ApplicationId = "sample.application");
        builder.AddPolicyAuthority(new BasePolicyAuthorityDefinition
        {
            Id = "studio.allow", Version = 1, OwningModuleId = "base",
            EvaluatorContractId = "studio.allow", EvaluatorContractVersion = 1, CompositionOrder = 1,
        }, new AllowPolicy());
        foreach (string id in new[] { "base.studio.action.discover", "base.studio.action.execute", "base.studio.action.preview",
            "base.studio.bootstrap.read", "base.studio.diagnostics.inspect", "base.studio.invalidation.subscribe",
            "base.studio.receipt.discover", "base.studio.receipt.inspect", "base.studio.resource.discover",
            "base.studio.resource.inspect", "base.studio.resource.links", "base.studio.resource.search" })
            builder.AddStaticGrantAuthority(new BaseGrantAuthorityDefinition { Id = id, Version = 1, OwningModuleId = "base",
                SourceContractId = "base.studio.fixed-grant", SourceContractVersion = 1 }, new AccessGrant { Id = id,
                ApplicationId = "sample.application", ModuleId = "base", Audience = HPDBaseEndpointAudience.ControlPlane,
                Subject = new AccessSubject { Kind = AccessSubjectKind.User, Id = "operator" }, Action = id,
                Scope = new ResourceScope { Kind = ResourceScopeKind.Runtime }, Effect = GrantEffect.Allow });
    }

    public sealed class PrincipalResolver : IStudioPrincipalContextResolver
    {
        public ValueTask<PrincipalContext?> ResolveAsync(HttpContext httpContext, StudioSessionObservation session,
            CancellationToken cancellationToken) => ValueTask.FromResult<PrincipalContext?>(new PrincipalContext
            { AuthenticationState = PrincipalAuthenticationState.Authenticated, SubjectKind = AccessSubjectKind.User, SubjectId = "operator" });
        public ValueTask<BaseOwnedSubjectScopeEvidence?> ResolveScopeAsync(HttpContext httpContext, StudioSessionObservation session,
            CancellationToken cancellationToken) => ValueTask.FromResult<BaseOwnedSubjectScopeEvidence?>(new BaseOwnedSubjectScopeEvidence { Kind = BaseSubjectScopeKind.Global });
    }

    public sealed class Authentication : IStudioAuthenticationIntegration
    {
        public StudioAuthenticationDescriptor Descriptor { get; } = StudioAuthenticationDescriptor.Create(
            "studio.test-auth", 1, StudioAuthenticationKind.Bearer,
            "/auth/login", "/auth/callback", "/auth/logout", "/auth/session",
            ["https://localhost:5189/"], null, null, TimeSpan.FromHours(1), false, []);

        public ValueTask<StudioAuthenticationResult<StudioSessionObservation>> ObserveSessionAsync(
            HttpContext context, CancellationToken token)
            => ValueTask.FromResult(StudioAuthenticationResult<StudioSessionObservation>.Success(Session()));

        public ValueTask<StudioAuthenticationResult<StudioProtectedReturnTarget>> ProtectReturnTargetAsync(
            HttpContext context, string? target, CancellationToken token)
            => ValueTask.FromResult(StudioAuthenticationResult<StudioProtectedReturnTarget>.Success(
                StudioProtectedReturnTarget.Create(new byte[32])));

        public ValueTask BeginSignInAsync(HttpContext context, StudioProtectedReturnTarget target, CancellationToken token)
            => ValueTask.CompletedTask;
        public ValueTask CompleteCallbackAsync(HttpContext context, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask BeginSignOutAsync(HttpContext context, CancellationToken token) => ValueTask.CompletedTask;

        public ValueTask<StudioAuthenticationResult<StudioTransportAuthorization>> AuthorizeRequestAsync(
            HttpContext context, StudioTransportPurpose purpose, CancellationToken token)
        {
            StudioSessionObservation session = Session();
            return ValueTask.FromResult(StudioAuthenticationResult<StudioTransportAuthorization>.Success(
                StudioTransportAuthorization.Create(session, purpose, session.IssuedAtUtc.AddMinutes(1))));
        }

        public async ValueTask<StudioAuthenticationResult<StudioBrowserAuthorization>> AcquireBrowserAuthorizationAsync(
            HttpContext context, StudioTransportPurpose purpose, CancellationToken token)
        {
            StudioAuthenticationResult<StudioTransportAuthorization> result =
                await AuthorizeRequestAsync(context, purpose, token);
            return StudioAuthenticationResult<StudioBrowserAuthorization>.Success(
                StudioBrowserAuthorization.Create("X-HPD-Studio-Test", "opaque-test-authority", result.Value!));
        }

        public ValueTask<StudioAuthenticationResult<StudioFreshAuthenticationResult>> AcquireFreshAuthenticationAsync(
            HttpContext context, StudioFreshAuthenticationRequest request, CancellationToken token)
            => ValueTask.FromResult(StudioAuthenticationResult<StudioFreshAuthenticationResult>.Success(
                new StudioFreshAuthenticationResult.Unsupported()));

        public ValueTask<StudioAuthenticationResult<StudioFreshAuthenticationResult>> CompleteFreshAuthenticationAsync(
            HttpContext context, StudioFreshAuthenticationContinuation continuation, CancellationToken token)
            => ValueTask.FromResult(StudioAuthenticationResult<StudioFreshAuthenticationResult>.Success(
                new StudioFreshAuthenticationResult.Unsupported()));

        private StudioSessionObservation Session()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return StudioSessionObservation.Create(1, Digest(1), "control-plane", Digest(2),
                now, now.AddMinutes(5), Descriptor.Checksum);
        }
    }

    // Studio producers authorize through the host's ASP.NET policies; the preview allows them all.
    public sealed class AllowAuthorization : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(System.Security.Claims.ClaimsPrincipal user, object? resource,
            IEnumerable<IAuthorizationRequirement> requirements) => Task.FromResult(AuthorizationResult.Success());
        public Task<AuthorizationResult> AuthorizeAsync(System.Security.Claims.ClaimsPrincipal user, object? resource,
            string policyName) => Task.FromResult(AuthorizationResult.Success());
    }

    private sealed class AllowPolicy : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(PolicyEvaluationRequest request,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(PolicyDecision.Allow());
    }

    private static StudioSha256 Digest(byte value) => StudioSha256.FromDigest(Enumerable.Repeat(value, 32).Select(static x => (byte)x).ToArray());
}

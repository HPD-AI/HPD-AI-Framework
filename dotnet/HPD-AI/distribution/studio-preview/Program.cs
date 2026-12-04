using HPD.AI.Platform;
using HPD.AI.Platform.Studio;
using HPD.Base;
using HPD.Base.Studio;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("https://localhost:5189");
builder.Services.AddHPDBase(Preview.ConfigureBase);
builder.Services.AddHPDAIPlatform()
    .AddStudioAuthentication(static _ => new Preview.Authentication())
    .AddAgentStudio()
    .AddHPDBaseStudio(static _ => new Preview.PrincipalResolver())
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
app.Run();

internal static class Preview
{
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

    private sealed class AllowPolicy : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(PolicyEvaluationRequest request,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(PolicyDecision.Allow());
    }

    private static StudioSha256 Digest(byte value) => StudioSha256.FromDigest(Enumerable.Repeat(value, 32).Select(static x => (byte)x).ToArray());
}

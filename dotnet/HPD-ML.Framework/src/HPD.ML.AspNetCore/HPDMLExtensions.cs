namespace HPD.ML.AspNetCore;

using System.Diagnostics.Metrics;
using HPD.ML.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

public static class HPDMLExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Adds a <see cref="ModelRuntime"/> with the models to serve. Code of the application may ask for it and call the
        /// models directly; <c>MapHPDML</c> serves them over HTTP.
        /// </summary>
        public IServiceCollection AddHPDML(Action<HPDMLBuilder> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            var builder = new HPDMLBuilder();
            configure(builder);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(builder.MaxRequestBytes);

            services.AddSingleton(builder);
            services.AddSingleton(provider => new ModelRuntime(builder.Runtime with
            {
                MeterFactory = builder.Runtime.MeterFactory ?? provider.GetService<IMeterFactory>()
            }));
            services.AddSingleton<IHostedService, LoadModels>();
            return services;
        }
    }

    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Serves the models: <c>GET /health</c>, <c>GET /models</c>, <c>GET /models/{name}</c>, <c>GET /models/{name}/drift</c>, <c>GET /openapi.json</c>,
        /// <c>POST /models/{name}/feedback</c> for models that learn,
        /// <c>POST /models/{name}/{operation}</c> and, under it, <c>sessions</c> for stateful operations. Anyone who can reach them may call them unless the group that is
        /// given back requires more, as with <c>.RequireAuthorization()</c>.
        /// </summary>
        /// <param name="prefix">What the addresses start with.</param>
        public RouteGroupBuilder MapHPDML(string prefix = "")
        {
            var group = endpoints.MapGroup(prefix);
            group.MapGet("/health", (RequestDelegate)Handlers.Health);
            group.MapGet("/models", (RequestDelegate)Handlers.Models);
            group.MapGet("/models/{name}", (RequestDelegate)Handlers.Model);
            group.MapGet("/models/{name}/drift", (RequestDelegate)Handlers.Drift);
            group.MapGet("/openapi.json", (RequestDelegate)Handlers.OpenApi);
            group.MapPost("/models/{name}/{operation}", (RequestDelegate)Handlers.Invoke);
            group.MapPost("/models/{name}/feedback", (RequestDelegate)Handlers.Feedback);
            group.MapPost("/models/{name}/{operation}/sessions", (RequestDelegate)Handlers.OpenSession);
            group.MapPost("/models/{name}/{operation}/sessions/{id}", (RequestDelegate)Handlers.Push);
            group.MapDelete("/models/{name}/{operation}/sessions/{id}", (RequestDelegate)Handlers.DeleteSession);
            return group;
        }

        /// <summary>
        /// Lets a caller change what is served: <c>PUT /models/{name}</c> with <c>{"file": "shop.zip"}</c> loads a file of
        /// <see cref="HPDMLBuilder.ModelFolder"/>, with a <c>share</c> or as a <c>shadow</c> if asked;
        /// <c>POST /models/{name}/promote</c> with <c>{"version": "..."}</c> has a version serve;
        /// <c>DELETE /models/{name}/versions/{version}</c> drops one; <c>POST /models/{name}/update</c> has a model learn
        /// from its feedback, <c>DELETE /models/{name}/feedback/{id}</c> forgets the rows of a call; and
        /// <c>DELETE /models/{name}</c> stops serving a name.
        /// Require authorization on the group that is given back.
        /// </summary>
        public RouteGroupBuilder MapHPDMLManagement(string prefix = "")
        {
            if (endpoints.ServiceProvider.GetRequiredService<HPDMLBuilder>().ModelFolder is null)
                throw new InvalidOperationException(
                    $"Set {nameof(HPDMLBuilder)}.{nameof(HPDMLBuilder.ModelFolder)} to map the management addresses.");
            var group = endpoints.MapGroup(prefix);
            group.MapPut("/models/{name}", (RequestDelegate)Handlers.Put);
            group.MapDelete("/models/{name}", (RequestDelegate)Handlers.Delete);
            group.MapPost("/models/{name}/promote", (RequestDelegate)Handlers.Promote);
            group.MapPost("/models/{name}/update", (RequestDelegate)Handlers.Update);
            group.MapDelete("/models/{name}/feedback/{id}", (RequestDelegate)Handlers.Forget);
            group.MapDelete("/models/{name}/versions/{version}", (RequestDelegate)Handlers.DeleteVersion);
            return group;
        }
    }

    private sealed class LoadModels(ModelRuntime runtime, HPDMLBuilder builder) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            foreach (var (name, path, options) in builder.Models)
                await runtime.LoadAsync(name, path, options, cancellationToken).ConfigureAwait(false);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

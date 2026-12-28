namespace HPD.ML.AspNetCore;

using System.Buffers;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Runtime;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class Handlers
{
    public static Task Health(HttpContext context) => Run(context, () =>
    {
        var served = Runtime(context).Models.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var missing = Builder(context).Models.Select(m => m.Name).Where(n => !served.Contains(n)).ToList();
        return Write(context, missing.Count == 0 ? 200 : 503, json =>
        {
            json.WriteStartObject();
            json.WriteString("status", missing.Count == 0 ? "ready" : "not ready");
            json.WriteEndObject();
        });
    });

    public static Task Models(HttpContext context) => Run(context, () => Write(context, 200, json =>
    {
        json.WriteStartObject();
        json.WriteStartArray("models");
        foreach (var info in Runtime(context).Models)
            Describe.Model(json, info);
        json.WriteEndArray();
        json.WriteEndObject();
    }));

    public static Task Model(HttpContext context) => Run(context, () =>
    {
        var info = Info(Find(context));
        return Write(context, 200, json => Describe.Model(json, info));
    });

    public static Task OpenApi(HttpContext context) => Run(context, () =>
    {
        var path = (context.Request.PathBase + context.Request.Path).Value!;
        var prefix = path[..path.LastIndexOf('/')];
        return Write(context, 200, json => Describe.OpenApi(json, prefix, Runtime(context).Models));
    });

    public static Task Invoke(HttpContext context) => Run(context, async () =>
    {
        var model = Find(context);
        string asked = (string)context.Request.RouteValues["operation"]!;
        var contract = Info(model).Contract;
        var operation = contract.Find(asked) ?? throw new Problem(404,
            $"Model '{model.Name}' has no operation '{asked}'. It has: {string.Join(", ", contract.Operations.Select(o => o.Name))}.");

        var builder = Builder(context);
        var (document, files) = await RequestReader.ReadAsync(context, builder.MaxRequestBytes).ConfigureAwait(false);
        ModelAnswer answer;
        using (document)
        {
            var (rows, settings) = RequestReader.Read(
                document.RootElement, operation, files, Runtime(context).Options.MaxRowsPerCall);
            try
            {
                answer = await model.InvokeAsync(asked, rows, settings, context.RequestAborted).ConfigureAwait(false);
            }
            catch (KeyNotFoundException) when (!Runtime(context).TryGet(model.Name, out _))
            {
                throw new Problem(404, $"No model is served as '{model.Name}'.");
            }
            catch (ArgumentException ex)
            {
                throw new Problem(400, ex.Message);
            }
            catch (InvalidOperationException ex) when (ex is not (ModelBusyException or ModelChangedException or ModelDoesNotFitException or ObjectDisposedException))
            {
                // What the model says may name things of the server, so it goes to the log only.
                Log(context).LogWarning(ex, "Model {Model} could not answer {Operation}", model.Name, asked);
                throw new Problem(422, "The model could not answer these rows. A file may be damaged, or a value far from any it knows.");
            }
        }

        await Write(context, 200, json =>
        {
            json.WriteStartObject();
            json.WriteString("version", answer.Version);
            AnswerWriter.Rows(json, answer.Rows);
            json.WriteEndObject();
        }).ConfigureAwait(false);
    });

    public static Task Put(HttpContext context) => Run(context, async () =>
    {
        var builder = Builder(context);
        string name = (string)context.Request.RouteValues["name"]!;
        var (document, _) = await RequestReader.ReadAsync(context, builder.MaxRequestBytes).ConfigureAwait(false);
        string? file = null;
        bool pinned = false;
        using (document)
        {
            var body = document.RootElement;
            if (body.ValueKind == JsonValueKind.Object)
            {
                if (body.TryGetProperty("file", out var given) && given.ValueKind == JsonValueKind.String)
                    file = given.GetString();
                pinned = body.TryGetProperty("pinned", out var pin) && pin.ValueKind == JsonValueKind.True;
            }
        }

        // The name of a file in the folder, and nothing that leads out of it.
        if (string.IsNullOrEmpty(file) || file is "." or ".." || file.AsSpan().IndexOfAny('/', '\\') >= 0
            || Path.GetFileName(file) != file)
            throw new Problem(400, "'file' is the name of a file in the model folder.");
        string path = Path.Combine(builder.ModelFolder!, file);
        if (!File.Exists(path))
            throw new Problem(404, $"There is no model file '{file}'.");

        ModelInfo info;
        try
        {
            info = await Runtime(context).LoadAsync(name, path, pinned, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ModelDoesNotFitException ex)
        {
            throw new Problem(409, ex.Message);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
        {
            Log(context).LogWarning(ex, "Model {Model} could not be loaded from {File}", name, file);
            throw new Problem(400, $"'{file}' could not be loaded as a model.");
        }

        await Write(context, 200, json => Describe.Model(json, info)).ConfigureAwait(false);
    });

    public static Task Delete(HttpContext context) => Run(context, () =>
    {
        string name = (string)context.Request.RouteValues["name"]!;
        if (!Runtime(context).Remove(name))
            throw new Problem(404, $"No model is served as '{name}'.");
        context.Response.StatusCode = 204;
        return Task.CompletedTask;
    });

    private static ModelRuntime Runtime(HttpContext context) => context.RequestServices.GetRequiredService<ModelRuntime>();
    private static HPDMLBuilder Builder(HttpContext context) => context.RequestServices.GetRequiredService<HPDMLBuilder>();

    private static ILogger Log(HttpContext context)
        => context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("HPD.ML.AspNetCore");

    private static ServedModel Find(HttpContext context)
    {
        string name = (string)context.Request.RouteValues["name"]!;
        return Runtime(context).TryGet(name, out var model) ? model : throw new Problem(404, $"No model is served as '{name}'.");
    }

    /// <summary>The model may have been removed since it was found.</summary>
    private static ModelInfo Info(ServedModel model)
    {
        try
        {
            return model.Info;
        }
        catch (KeyNotFoundException)
        {
            throw new Problem(404, $"No model is served as '{model.Name}'.");
        }
    }

    /// <summary>Answers, and turns what goes wrong into a problem of RFC 9457.</summary>
    private static async Task Run(HttpContext context, Func<Task> handle)
    {
        try
        {
            await handle().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller has gone.
        }
        catch (Problem problem)
        {
            await Refuse(context, problem.Status, problem.Message, problem.Errors).ConfigureAwait(false);
        }
        catch (ModelBusyException)
        {
            context.Response.Headers.RetryAfter = "1";
            await Refuse(context, 429, "The model is busy. Try again shortly.").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ModelChangedException or ModelDoesNotFitException or ObjectDisposedException)
        {
            Log(context).LogWarning(ex, "A model is not available");
            await Refuse(context, 503, "The model is not available.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log(context).LogError(ex, "A request for a model failed");
            await Refuse(context, 500, "The request failed.").ConfigureAwait(false);
        }
    }

    private static Task Refuse(HttpContext context, int status, string detail, IReadOnlyList<string>? errors = null)
        => Write(context, status, json =>
        {
            json.WriteStartObject();
            json.WriteNumber("status", status);
            json.WriteString("detail", detail);
            if (errors is not null)
            {
                json.WriteStartArray("errors");
                foreach (var error in errors)
                    json.WriteStringValue(error);
                json.WriteEndArray();
            }

            json.WriteEndObject();
        }, "application/problem+json");

    /// <summary>Written whole before it is sent, so that a failure does not leave half an answer.</summary>
    private static async Task Write(HttpContext context, int status, Action<Utf8JsonWriter> write, string type = "application/json")
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
            write(json);
        context.Response.StatusCode = status;
        context.Response.ContentType = type;
        context.Response.ContentLength = buffer.WrittenCount;
        await context.Response.Body.WriteAsync(buffer.WrittenMemory, context.RequestAborted).ConfigureAwait(false);
    }
}

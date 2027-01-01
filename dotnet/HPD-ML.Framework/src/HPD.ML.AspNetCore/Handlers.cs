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
        var learning = Find(context).Learning;
        return Write(context, 200, json => Describe.Model(json, info, learning));
    });

    public static Task Feedback(HttpContext context) => Run(context, async () =>
    {
        var model = Learns(context);
        var (document, _) = await RequestReader.ReadAsync(context, Builder(context).MaxRequestBytes).ConfigureAwait(false);
        using (document)
        {
            var (id, labels, places) = RequestReader.Feedback(document.RootElement, Runtime(context).Options.MaxRowsPerCall);
            using var owned = labels;
            try
            {
                await model.FeedbackAsync(id, labels, places, context.RequestAborted).ConfigureAwait(false);
            }
            catch (FeedbackNotFoundException ex)
            {
                throw new Problem(404, ex.Message);
            }
            catch (ArgumentException ex)
            {
                throw new Problem(400, ex.Message);
            }
        }

        context.Response.StatusCode = 204;
    });

    public static Task Update(HttpContext context) => Run(context, async () =>
    {
        var model = Learns(context);
        ModelUpdate update;
        try
        {
            update = await model.UpdateAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException
            && ex is not ObjectDisposedException)
        {
            // What training says may name things of the server, so it goes to the log only.
            Log(context).LogWarning(ex, "Model {Model} could not be updated", model.Name);
            throw new Problem(409, "The model could not be updated: too few labelled rows, an update that is running, " +
                "or rows that do not fit the learner. The server's log says which.");
        }

        await Write(context, 200, json => Describe.Update(json, update)).ConfigureAwait(false);
    });

    public static Task Forget(HttpContext context) => Run(context, async () =>
    {
        var model = Learns(context);
        if (!await model.ForgetAsync((string)context.Request.RouteValues["id"]!, context.RequestAborted).ConfigureAwait(false))
            throw new Problem(404, "No rows are kept under that id.");
        context.Response.StatusCode = 204;
    });

    private static ServedModel Learns(HttpContext context)
    {
        var model = Find(context);
        return model.Learning is not null ? model : throw new Problem(404, $"Model '{model.Name}' does not learn.");
    }

    public static Task Drift(HttpContext context) => Run(context, () =>
    {
        var model = Find(context);
        HPD.ML.Core.DriftReport report;
        try
        {
            report = model.Drift();
        }
        catch (KeyNotFoundException)
        {
            throw new Problem(404, $"No model is served as '{model.Name}'.");
        }

        return Write(context, 200, json => Describe.Drift(json, report));
    });

    public static Task OpenApi(HttpContext context) => Run(context, () =>
    {
        var path = (context.Request.PathBase + context.Request.Path).Value!;
        var prefix = path[..path.LastIndexOf('/')];
        return Write(context, 200, json => Describe.OpenApi(json, prefix, Runtime(context).Models));
    });

    public static Task Invoke(HttpContext context) => Run(context, () =>
    {
        var (model, operation) = Operation(context);
        return Answer(context, model, operation, (rows, settings, key) =>
            model.InvokeAsync(operation.Name, rows, settings, key, context.RequestAborted));
    });

    public static Task OpenSession(HttpContext context) => Run(context, async () =>
    {
        var (model, operation) = Operation(context);
        string? key = null;
        if (await HasBody(context).ConfigureAwait(false))
        {
            var (document, _) = await RequestReader.ReadAsync(context, Builder(context).MaxRequestBytes).ConfigureAwait(false);
            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new Problem(400, "The request is an object, with a 'key' if you name the session.");
                if (document.RootElement.TryGetProperty("key", out var given))
                    key = given.ValueKind == JsonValueKind.String && Keyed(given.GetString()!)
                        ? given.GetString()
                        : throw new Problem(400, $"'key' is text of 1 to {LongestKey} characters without '/'.");
            }
        }

        var session = await Asking(context, model, operation.Name,
            () => model.OpenAsync(operation.Name, key, context.RequestAborted)).ConfigureAwait(false);
        context.Response.Headers.Location = $"{context.Request.PathBase}{context.Request.Path}/{Uri.EscapeDataString(session.Key)}";
        await Write(context, 201, json =>
        {
            json.WriteStartObject();
            json.WriteString("id", session.Key);
            json.WriteString("model", session.Model);
            json.WriteString("operation", session.Operation);
            json.WriteEndObject();
        }).ConfigureAwait(false);
    });

    public static Task Push(HttpContext context) => Run(context, async () =>
    {
        var (model, operation) = Operation(context);
        var session = await Session(context, model, operation.Name).ConfigureAwait(false);
        await Answer(context, model, operation, (rows, settings, key) => key is null
            ? session.PushAsync(rows, settings, context.RequestAborted)
            : throw new Problem(400, "A session has its version since it was opened: a push takes no 'key'.")).ConfigureAwait(false);
    });

    public static Task DeleteSession(HttpContext context) => Run(context, async () =>
    {
        var (model, operation) = Operation(context);
        var session = await Session(context, model, operation.Name).ConfigureAwait(false);
        if (!await session.DeleteAsync(context.RequestAborted).ConfigureAwait(false))
            throw new Problem(404, $"There is no session '{session.Key}'.");
        context.Response.StatusCode = 204;
    });

    /// <summary>A session may be opened with no body at all. One that has a body says what it is.</summary>
    private static async Task<bool> HasBody(HttpContext context)
    {
        if (context.Request.ContentType is not null)
            return true;
        if (await context.Request.Body.ReadAsync(new byte[1], context.RequestAborted).ConfigureAwait(false) > 0)
            throw new Problem(415, "Send application/json.");
        return false;
    }

    private const int LongestKey = 200;

    private static bool Keyed(string key) => key.Length is > 0 and <= LongestKey && !key.Contains('/') && !string.IsNullOrWhiteSpace(key);

    private static Task<RuntimeSession> Session(HttpContext context, ServedModel model, string operation)
    {
        string key = (string)context.Request.RouteValues["id"]!;
        if (!Keyed(key))
            throw new Problem(404, "There is no such session.");
        return Asking(context, model, operation, () => model.SessionAsync(operation, key, context.RequestAborted));
    }

    private static (ServedModel Model, ModelOperation Operation) Operation(HttpContext context)
    {
        var model = Find(context);
        string asked = (string)context.Request.RouteValues["operation"]!;
        var contract = Info(model).Contract;
        return (model, contract.Find(asked) ?? throw new Problem(404,
            $"Model '{model.Name}' has no operation '{asked}'. It has: {string.Join(", ", contract.Operations.Select(o => o.Name))}."));
    }

    /// <summary>Reads the rows of a request, asks about them, and writes the answer.</summary>
    private static async Task Answer(
        HttpContext context, ServedModel model, ModelOperation operation,
        Func<IDataHandle, Dictionary<string, object>?, string?, Task<ModelAnswer>> ask)
    {
        var builder = Builder(context);
        var (document, files) = await RequestReader.ReadAsync(context, builder.MaxRequestBytes).ConfigureAwait(false);
        ModelAnswer given;
        using (document)
        {
            var (rows, settings, key) = RequestReader.Read(
                document.RootElement, operation, files, Runtime(context).Options.MaxRowsPerCall);
            using (rows)
                given = await Asking(context, model, operation.Name, () => ask(rows, settings, key)).ConfigureAwait(false);
        }

        using var answer = given;
        await Write(context, 200, json =>
        {
            json.WriteStartObject();
            json.WriteString("version", answer.Version);
            if (answer.Id is { } id)
                json.WriteString("id", id);
            AnswerWriter.Rows(json, answer.Rows);
            json.WriteEndObject();
        }).ConfigureAwait(false);
    }

    /// <summary>Calls the runtime, and says which of what it throws is the caller's to put right.</summary>
    private static async Task<T> Asking<T>(HttpContext context, ServedModel model, string operation, Func<Task<T>> ask)
    {
        try
        {
            return await ask().ConfigureAwait(false);
        }
        catch (SessionNotFoundException ex)
        {
            throw new Problem(404, ex.Message);
        }
        catch (SessionVersionException ex)
        {
            throw new Problem(409, ex.Message);
        }
        catch (KeyNotFoundException) when (!Runtime(context).TryGet(model.Name, out _))
        {
            throw new Problem(404, $"No model is served as '{model.Name}'.");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new Problem(400, ex.Message);
        }
        catch (InvalidOperationException ex) when (ex is not (ModelBusyException or ModelChangedException or ModelDoesNotFitException or ObjectDisposedException))
        {
            // What the model says may name things of the server, so it goes to the log only.
            Log(context).LogWarning(ex, "Model {Model} could not answer {Operation}", model.Name, operation);
            throw new Problem(422, "The model could not answer these rows. A file may be damaged, or a value far from any it knows.");
        }
    }

    public static Task Put(HttpContext context) => Run(context, async () =>
    {
        var builder = Builder(context);
        string name = (string)context.Request.RouteValues["name"]!;
        var (document, _) = await RequestReader.ReadAsync(context, builder.MaxRequestBytes).ConfigureAwait(false);
        string? file = null;
        var options = new ModelLoadOptions();
        using (document)
        {
            var body = document.RootElement;
            if (body.ValueKind == JsonValueKind.Object)
            {
                if (body.TryGetProperty("file", out var given) && given.ValueKind == JsonValueKind.String)
                    file = given.GetString();
                bool Is(string property) => body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
                double? share = null;
                if (body.TryGetProperty("share", out var part))
                    share = part.ValueKind == JsonValueKind.Number
                        ? part.GetDouble()
                        : throw new Problem(400, "'share' is a number over 0 and at most 1.");
                options = new()
                {
                    Pinned = Is("pinned"), Shadow = Is("shadow"), AllowContractChange = Is("allowContractChange"), Share = share
                };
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
            info = await Runtime(context).LoadAsync(name, path, options, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ModelDoesNotFitException or ModelContractException)
        {
            // These name the file by its path on the server.
            Log(context).LogWarning(ex, "Model {Model} could not be loaded from {File}", name, file);
            throw new Problem(409, ex is ModelDoesNotFitException
                ? $"'{file}' does not fit in the memory limit."
                : $"'{file}' does not take or give what the serving version does. Send 'allowContractChange' if callers are ready.");
        }
        catch (ArgumentException ex)
        {
            throw new Problem(400, ex.Message);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
        {
            Log(context).LogWarning(ex, "Model {Model} could not be loaded from {File}", name, file);
            throw new Problem(400, $"'{file}' could not be loaded as a model.");
        }

        await Write(context, 200, json => Describe.Model(json, info)).ConfigureAwait(false);
    });

    public static Task Promote(HttpContext context) => Run(context, async () =>
    {
        var model = Find(context);
        var (document, _) = await RequestReader.ReadAsync(context, Builder(context).MaxRequestBytes).ConfigureAwait(false);
        string version;
        using (document)
            version = document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("version", out var given) && given.ValueKind == JsonValueKind.String
                ? given.GetString()!
                : throw new Problem(400, "'version' says which version is to serve.");

        ModelInfo info;
        try
        {
            info = await Runtime(context).PromoteAsync(model.Name, version, context.RequestAborted).ConfigureAwait(false);
        }
        catch (KeyNotFoundException ex)
        {
            throw new Problem(404, ex.Message);
        }

        await Write(context, 200, json => Describe.Model(json, info)).ConfigureAwait(false);
    });

    public static Task DeleteVersion(HttpContext context) => Run(context, () =>
    {
        string name = (string)context.Request.RouteValues["name"]!;
        string version = (string)context.Request.RouteValues["version"]!;
        try
        {
            if (!Runtime(context).Remove(name, version))
                throw new Problem(404, "There is no such version.");
        }
        catch (InvalidOperationException ex)
        {
            throw new Problem(409, ex.Message);
        }

        context.Response.StatusCode = 204;
        return Task.CompletedTask;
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

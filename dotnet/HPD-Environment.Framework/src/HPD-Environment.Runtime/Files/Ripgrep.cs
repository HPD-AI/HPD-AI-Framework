namespace HPD.Environment.Runtime.Files;

using System.Globalization;
using System.Text;
using System.Text.Json;
using HPD.Environment.Contracts;

/// <summary>
/// Shared ripgrep protocol for Environment-owned workspace acceleration. The
/// Agent never invokes ripgrep directly; a provider executes these arguments
/// in the execution unit whose content it is exposing.
/// </summary>
internal static class WorkspaceRipgrep
{
    /// <summary>The shell command of a search. It fails with 127 where <c>rg</c> is not there.</summary>
    internal static string BuildCommand(IReadOnlyList<string> arguments) =>
        "command -v rg >/dev/null 2>&1 || exit 127; exec rg " + string.Join(' ', arguments.Select(Quote));

    /// <summary>Quotes one POSIX shell argument.</summary>
    internal static string Quote(string value) =>
        "'" + value.Replace(
            "'",
            "'\"'\"'",
            StringComparison.Ordinal) + "'";

    /// <summary>Builds deterministic JSON-output arguments for one search.</summary>
    internal static IReadOnlyList<string> BuildArguments(
        EnvironmentSearchRequest request,
        string searchPath)
    {
        var arguments = new List<string>
        {
            "--no-config",
            "--no-messages",
            "--color=never",
            "--threads=1",
            "--no-require-git",
        };
        switch (request.OutputMode)
        {
            case EnvironmentSearchOutputMode.Matches:
                arguments.Add("--json");
                break;
            case EnvironmentSearchOutputMode.FilesWithMatches:
                arguments.Add("--files-with-matches");
                break;
            case EnvironmentSearchOutputMode.Count:
                arguments.Add("--count");
                arguments.Add("--with-filename");
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    request.OutputMode,
                    "The workspace search output mode is invalid.");
        }
        switch (request.CaseMode)
        {
            case EnvironmentSearchCaseMode.Sensitive:
                arguments.Add("--case-sensitive");
                break;
            case EnvironmentSearchCaseMode.Insensitive:
                arguments.Add("--ignore-case");
                break;
            case EnvironmentSearchCaseMode.Smart:
                arguments.Add("--smart-case");
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    request.CaseMode,
                    "The workspace search case mode is invalid.");
        }

        AddFlag(arguments, request.FixedStrings, "--fixed-strings");
        AddFlag(arguments, request.WordRegexp, "--word-regexp");
        if (request.Multiline)
        {
            arguments.Add("--multiline");
            arguments.Add("--multiline-dotall");
        }
        AddFlag(arguments, request.IncludeHidden, "--hidden");
        AddFlag(
            arguments,
            !request.RespectIgnoreFiles,
            "--no-ignore");
        AddOption(
            arguments,
            "--before-context",
            (int?)request.BeforeContext);
        AddOption(
            arguments,
            "--after-context",
            (int?)request.AfterContext);
        AddOption(
            arguments,
            "--max-count",
            request.MaxMatchesPerFile);
        AddOption(arguments, "--max-depth", request.MaxDepth);
        AddOption(arguments, "--max-columns", request.MaxColumns);
        AddOption(
            arguments,
            "--max-filesize",
            request.MaxFileSizeBytes);

        if (request.GlobPattern is { Length: > 0 } glob)
        {
            arguments.Add("--glob");
            arguments.Add(glob);
        }
        foreach (string include in request.IncludeGlobs)
        {
            arguments.Add("--glob");
            arguments.Add(include);
        }
        foreach (string exclude in request.ExcludeGlobs)
        {
            arguments.Add("--glob");
            arguments.Add("!" + exclude);
        }
        if (!request.IncludeHidden)
        {
            arguments.Add("--glob");
            arguments.Add("!**/.*");
        }

        arguments.Add("--regexp");
        arguments.Add(request.Query);
        arguments.Add("--");
        arguments.Add(searchPath);
        return arguments;
    }

    /// <summary>
    /// Parses ripgrep JSON events into portable match and context records.
    /// Partial output is retained for timeout, cancellation, and failure.
    /// </summary>
    internal static WorkspaceRipgrepParseResult Parse(
        string standardOutput,
        EnvironmentSearchRequest request,
        int? exitCode,
        bool timedOut,
        bool cancelled,
        string? standardError,
        Func<string, EnvironmentPath?> mapPath)
    {
        if (request.OutputMode != EnvironmentSearchOutputMode.Matches)
        {
            return ParseFileOutput(
                standardOutput,
                request,
                exitCode,
                timedOut,
                cancelled,
                standardError,
                mapPath);
        }

        var matches = new List<MutableWorkspaceMatch>();
        var pendingContext =
            new Dictionary<EnvironmentPath, List<EnvironmentSearchContextLine>>();
        var lastMatch =
            new Dictionary<EnvironmentPath, MutableWorkspaceMatch>();
        bool capReached = false;
        string? parseError = null;

        using var reader = new StringReader(standardOutput);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("type", out JsonElement type))
                {
                    continue;
                }
                if (type.GetString() == "context")
                {
                    WorkspaceRipgrepLine? context =
                        ReadLine(root, mapPath);
                    if (context is null)
                    {
                        continue;
                    }
                    var contextLine = new EnvironmentSearchContextLine
                    {
                        Line = context.Line,
                        Text = TrimLineEnding(context.Text),
                    };
                    if (lastMatch.TryGetValue(
                            context.Path,
                            out MutableWorkspaceMatch? previous) &&
                        context.Line > previous.Line)
                    {
                        previous.ContextLines.Add(contextLine);
                    }
                    else
                    {
                        if (!pendingContext.TryGetValue(
                                context.Path,
                                out List<EnvironmentSearchContextLine>? pending))
                        {
                            pending = [];
                            pendingContext[context.Path] = pending;
                        }
                        pending.Add(contextLine);
                    }
                    continue;
                }
                if (type.GetString() != "match")
                {
                    continue;
                }

                WorkspaceRipgrepLine? match =
                    ReadLine(root, mapPath);
                if (match is null)
                {
                    continue;
                }
                if (matches.Count >= request.MaxResults)
                {
                    capReached = true;
                    break;
                }

                var result = new MutableWorkspaceMatch
                {
                    Path = match.Path,
                    Line = match.Line,
                    Column = match.Column,
                    LineText = TrimLineEnding(match.Text),
                };
                if (pendingContext.Remove(
                        match.Path,
                        out List<EnvironmentSearchContextLine>? before))
                {
                    result.ContextLines.AddRange(before);
                }
                matches.Add(result);
                lastMatch[match.Path] = result;
            }
            catch (JsonException exception)
            {
                parseError = exception.Message;
                break;
            }
        }

        EnvironmentSearchStatus status;
        if (cancelled)
        {
            status = EnvironmentSearchStatus.Cancelled;
        }
        else if (timedOut)
        {
            status = EnvironmentSearchStatus.TimedOut;
        }
        else if (parseError is not null)
        {
            status = EnvironmentSearchStatus.Failed;
        }
        else if (capReached)
        {
            status = EnvironmentSearchStatus.Truncated;
        }
        else if (exitCode == 0)
        {
            status = EnvironmentSearchStatus.Completed;
        }
        else if (exitCode == 1)
        {
            status = EnvironmentSearchStatus.NoMatches;
        }
        else
        {
            status = EnvironmentSearchStatus.Failed;
        }

        string? message = parseError ??
            (string.IsNullOrWhiteSpace(standardError)
                ? capReached
                    ? "result_limit"
                    : null
                : Bounded(standardError, 2_048));
        return new WorkspaceRipgrepParseResult(
            new EnvironmentSearchResultSet
            {
                Results = matches
                    .Select(match => new EnvironmentSearchResult
                    {
                        Path = match.Path,
                        Line = match.Line,
                        Column = match.Column,
                        LineText = match.LineText,
                        ContextLines = match.ContextLines,
                    })
                    .ToArray(),
                Status = status,
                Message = message,
            },
            parseError is null && !capReached &&
            !timedOut && !cancelled &&
            exitCode is 0 or 1);
    }

    private static WorkspaceRipgrepParseResult ParseFileOutput(
        string standardOutput,
        EnvironmentSearchRequest request,
        int? exitCode,
        bool timedOut,
        bool cancelled,
        string? standardError,
        Func<string, EnvironmentPath?> mapPath)
    {
        var files = new List<EnvironmentPath>();
        var counts = new List<EnvironmentSearchCount>();
        string? parseError = null;
        bool capReached = false;
        using var reader = new StringReader(standardOutput);
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            if ((request.OutputMode == EnvironmentSearchOutputMode.FilesWithMatches
                    ? files.Count
                    : counts.Count) >= request.MaxResults)
            {
                capReached = true;
                break;
            }
            EnvironmentPath? path;
            long count = 0;
            if (request.OutputMode ==
                EnvironmentSearchOutputMode.Count)
            {
                int separator = line.LastIndexOf(':');
                if (separator <= 0 ||
                    !long.TryParse(
                        line.AsSpan(separator + 1),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out count))
                {
                    parseError = "invalid_count_output";
                    break;
                }
                path = mapPath(line[..separator]);
            }
            else
            {
                path = mapPath(line);
            }
            if (path is null)
            {
                continue;
            }
            if (request.OutputMode ==
                EnvironmentSearchOutputMode.FilesWithMatches)
            {
                files.Add(path.Value);
            }
            else
            {
                counts.Add(new EnvironmentSearchCount
                {
                    Path = path.Value,
                    Count = count,
                });
            }
        }

        EnvironmentSearchStatus status = cancelled
            ? EnvironmentSearchStatus.Cancelled
            : timedOut
                ? EnvironmentSearchStatus.TimedOut
                : parseError is not null
                    ? EnvironmentSearchStatus.Failed
                    : capReached
                        ? EnvironmentSearchStatus.Truncated
                        : exitCode switch
                        {
                            0 => EnvironmentSearchStatus.Completed,
                            1 => EnvironmentSearchStatus.NoMatches,
                            _ => EnvironmentSearchStatus.Failed,
                        };
        return new WorkspaceRipgrepParseResult(
            new EnvironmentSearchResultSet
            {
                Files = files,
                Counts = counts,
                Status = status,
                Message = parseError ??
                    (string.IsNullOrWhiteSpace(standardError)
                        ? capReached ? "result_limit" : null
                        : Bounded(standardError, 2_048)),
            },
            parseError is null &&
            !capReached &&
            !timedOut &&
            !cancelled &&
            exitCode is 0 or 1);
    }

    private static WorkspaceRipgrepLine? ReadLine(
        JsonElement root,
        Func<string, EnvironmentPath?> mapPath)
    {
        if (!root.TryGetProperty("data", out JsonElement data) ||
            !data.TryGetProperty("path", out JsonElement pathElement) ||
            !TryReadText(pathElement, out string? pathText) ||
            pathText is null ||
            mapPath(pathText) is not { } logical ||
            !data.TryGetProperty("lines", out JsonElement linesElement) ||
            !TryReadText(linesElement, out string? text) ||
            text is null ||
            !data.TryGetProperty(
                "line_number",
                out JsonElement lineNumberElement) ||
            !lineNumberElement.TryGetInt64(out long line))
        {
            return null;
        }

        long column = 1;
        if (data.TryGetProperty(
                "submatches",
                out JsonElement submatches) &&
            submatches.ValueKind == JsonValueKind.Array &&
            submatches.GetArrayLength() > 0 &&
            submatches[0].TryGetProperty(
                "start",
                out JsonElement startElement) &&
            startElement.TryGetInt32(out int byteStart) &&
            byteStart >= 0)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            int boundedStart = Math.Min(byteStart, bytes.Length);
            column = Encoding.UTF8
                .GetString(bytes, 0, boundedStart).Length + 1;
        }

        return new WorkspaceRipgrepLine(
            logical,
            line,
            column,
            text);
    }

    private static bool TryReadText(
        JsonElement container,
        out string? text)
    {
        text = null;
        if (container.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (container.TryGetProperty(
                "text",
                out JsonElement textElement) &&
            textElement.ValueKind == JsonValueKind.String)
        {
            text = textElement.GetString();
            return true;
        }
        if (container.TryGetProperty(
                "bytes",
                out JsonElement bytesElement) &&
            bytesElement.ValueKind == JsonValueKind.String)
        {
            try
            {
                text = Encoding.UTF8.GetString(
                    Convert.FromBase64String(
                        bytesElement.GetString() ?? string.Empty));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
        return false;
    }

    private static string TrimLineEnding(string value) =>
        value.TrimEnd('\r', '\n');

    private static string Bounded(string value, int maxLength) =>
        value.Length <= maxLength
            ? value
            : value[..maxLength] + "[truncated]";

    private static void AddFlag(
        List<string> arguments,
        bool enabled,
        string flag)
    {
        if (enabled)
        {
            arguments.Add(flag);
        }
    }

    private static void AddOption<T>(
        List<string> arguments,
        string flag,
        T? value)
        where T : struct, IFormattable
    {
        if (value is not { } actual)
        {
            return;
        }
        arguments.Add(flag);
        arguments.Add(actual.ToString(
            null,
            CultureInfo.InvariantCulture));
    }

    private sealed record WorkspaceRipgrepLine(
        EnvironmentPath Path,
        long Line,
        long Column,
        string Text);

    private sealed record MutableWorkspaceMatch
    {
        public required EnvironmentPath Path { get; init; }
        public required long Line { get; init; }
        public required long Column { get; init; }
        public required string LineText { get; init; }
        public List<EnvironmentSearchContextLine> ContextLines { get; } = [];
    }
}

/// <summary>Portable results plus whether ripgrep completed normally.</summary>
internal sealed record WorkspaceRipgrepParseResult(
    EnvironmentSearchResultSet ResultSet,
    bool CompletedNormally);

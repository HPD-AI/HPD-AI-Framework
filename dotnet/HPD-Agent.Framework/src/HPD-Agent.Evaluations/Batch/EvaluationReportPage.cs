// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Batch;

/// <summary>
/// The report as one HTML file in the look of HPD AI Studio. Its classes are Tailwind's and the studio's: after a change to them run
/// <c>npm run build:evaluation-report</c> in <c>typescript/hpd-ai-studio/shell</c>, which reads this file and writes EvaluationReportPage.css.
/// </summary>
internal static class EvaluationReportPage
{
    private const int LongestToolText = 4_000;

    private enum State { Passed, Failed, NotTested, NoVerdict }

    private static readonly string Style = Resource("css");
    private static readonly string Script = Resource("js");

    internal static string Render(EvaluationReport report, DateTimeOffset made)
    {
        var cases = report.Runs.GroupBy(static run => run.CaseId, StringComparer.Ordinal).Select(static (runs, place) => new Case(place, runs.Key, [.. runs])).ToList();
        var page = new StringBuilder();
        page.Append($"""
            <!DOCTYPE html>
            <html lang="en" data-module-id="agents">
            <head>
            <meta charset="UTF-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{Text(report.Experiment)} · Evaluation report</title>
            <style>{Style}</style>
            </head>
            <body class="bg-canvas font-sans text-body text-text">
            <div class="lg:grid lg:min-h-screen lg:grid-cols-[17rem_minmax(0,1fr)]">

            """);
        Sidebar(page, cases);
        page.Append("""<main class="mx-auto grid w-full min-w-0 max-w-6xl content-start gap-6 p-4 sm:p-8">""").AppendLine();
        Header(page, report, made);
        Numbers(page, report);
        Reasons(page, report);
        Checks(page, report);
        Analyses(page, report);
        Cases(page, cases);
        page.Append($"""
            </main>
            </div>
            <script>{Script}</script>
            </body>
            </html>

            """);
        return page.ToString();
    }

    // ── The frame ─────────────────────────────────────────────────────────────

    private static void Sidebar(StringBuilder page, List<Case> cases)
    {
        page.Append("""
            <aside class="studio-task-navigation border-b border-nav-line bg-nav text-nav-text lg:sticky lg:top-0 lg:h-screen lg:border-b-0 lg:border-r">
            <div class="flex items-center gap-2.5 px-2">
            <svg class="shrink-0" width="20" height="20" viewBox="0 0 28 28" aria-hidden="true"><rect x="1" y="6" width="8" height="10" rx="2.5" fill="var(--studio-mark-ink)"/><rect x="1" y="18" width="8" height="9" rx="2.5" fill="var(--studio-mark-ink)"/><rect x="19" y="1" width="8" height="12" rx="2.5" fill="var(--studio-mark-ink)"/><rect x="19" y="15" width="8" height="12" rx="2.5" fill="var(--studio-mark-ink)"/><rect x="10" y="12.5" width="8" height="7" rx="2.2" fill="var(--studio-module-mark)"/></svg>
            <strong class="studio-truncate text-sm font-semibold tracking-tight">HPD Evaluations</strong>
            </div>
            <nav class="hidden min-h-0 flex-1 content-start gap-0.5 overflow-y-auto lg:grid" aria-label="Cases">
            <span class="studio-label-on-nav px-2 pb-1.5">Cases</span>

            """);
        foreach (var one in cases)
        {
            page.Append($"""
                <a class="studio-nav-item gap-2" href="#case-{one.Place}" data-open-case><span class="studio-truncate flex-1">{Text(one.Id)}</span><span class="text-meta tabular-nums {(one.Is(State.Failed) ? "text-danger" : "text-nav-text-muted")}" title="{one.Passed}">{(one.Tested == 0 ? "–" : $"{one.Count(State.Passed)}/{one.Tested}")}</span></a>

                """);
        }

        page.Append("""
            </nav>
            <label class="flex items-center justify-between gap-2 px-2 text-meta text-nav-text-muted" data-needs-script hidden>
            <span>Appearance</span>
            <select class="rounded-studio-sm bg-nav px-1.5 py-1 text-meta text-nav-text studio-focus-ring" data-appearance><option value="system">System</option><option value="light">Light</option><option value="dark">Dark</option></select>
            </label>
            </aside>

            """);
    }

    private static void Header(StringBuilder page, EvaluationReport report, DateTimeOffset made)
    {
        var reasons = report.FailureReasons;
        var said = reasons.Count == 0 ? Badge("Passed", "studio-badge-good", "✓")
            : reasons is [EvaluationReport.NothingChecked] ? Badge("Nothing checked", "", "–")
            : Badge("Failed", "studio-badge-danger", "✕");
        var facts = new List<string> { made.ToUniversalTime().ToString("d MMMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture) };
        Add("Agent", report.Runs.Select(static run => string.IsNullOrEmpty(run.AgentName) ? run.AgentId : run.AgentName));
        Add("Model", report.Runs.Select(static run => run.Turn?.ModelId));
        page.Append($"""
            <header class="grid gap-1.5">
            <p class="text-body-sm text-text-muted">Evaluation report</p>
            <div class="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1.5"><h1 class="studio-text-safe text-title font-semibold tracking-tight">{Text(report.Experiment)}</h1>{said}</div>
            <p class="studio-text-safe text-body-sm text-text-muted">{Text(string.Join(" · ", facts))}</p>
            </header>

            """);

        void Add(string name, IEnumerable<string?> values)
        {
            var all = values.Where(static value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).ToList();
            if (all.Count > 0)
                facts.Add($"{name}{(all.Count > 1 ? "s" : "")} {string.Join(", ", all.Take(3))}{(all.Count > 3 ? $" and {all.Count - 3} more" : "")}");
        }
    }

    // ── The overview ──────────────────────────────────────────────────────────

    private static void Numbers(StringBuilder page, EvaluationReport report)
    {
        var states = report.Runs.Select(StateOf).ToList();
        int passed = Of(State.Passed), failed = Of(State.Failed), lost = Of(State.NotTested), silent = Of(State.NoVerdict);
        var seconds = report.Runs.Where(static run => run.Turn is { Duration.Ticks: > 0 }).Select(static run => run.Turn!.Duration.TotalSeconds).Order().ToList();
        var tokens = report.Runs.Sum(static run => Tokens(run) ?? 0);

        page.Append("""<dl class="grid grid-cols-[repeat(auto-fit,minmax(8.5rem,1fr))] overflow-hidden rounded-studio border border-border bg-panel">""").AppendLine();
        page.Append($"""
            <div class="-ml-px -mt-px grid content-start gap-1 border-l border-t border-border px-4 py-3 col-span-full sm:col-span-2">
            <dt class="text-body-sm text-text-muted">Runs that passed</dt>
            <dd class="grid gap-2"><span class="text-title font-semibold tabular-nums">{(passed + failed == 0 ? "—" : Percent((double)passed / (passed + failed)))}<span class="ml-2 text-body-sm font-normal text-text-muted">{(passed + failed == 0 ? "no run was judged" : $"{passed} of {passed + failed} that were tested")}</span></span>{Bar(passed, failed, lost + silent)}</dd>
            </div>

            """);
        Number("Passed", passed.ToString(CultureInfo.InvariantCulture), "text-success", "✓");
        Number("Failed", failed.ToString(CultureInfo.InvariantCulture), "text-danger", "✕");
        Number("Not tested", lost.ToString(CultureInfo.InvariantCulture), "text-warning", "–");
        if (silent > 0) Number("No verdict", silent.ToString(CultureInfo.InvariantCulture), "text-text-muted", "·");
        if (seconds.Count > 0) Number("Typical time", Seconds((seconds[(seconds.Count - 1) / 2] + seconds[seconds.Count / 2]) / 2), null, null);
        if (tokens > 0) Number("Tokens", Short(tokens), null, null);
        page.AppendLine("</dl>");

        int Of(State state) => states.Count(one => one == state);

        void Number(string name, string value, string? tone, string? sign) => page.Append($"""
            <div class="-ml-px -mt-px grid content-start gap-1 border-l border-t border-border px-4 py-3">
            <dt class="text-body-sm text-text-muted">{(sign is null ? "" : $"""<span class="mr-1.5 {tone}" aria-hidden="true">{sign}</span>""")}{name}</dt>
            <dd class="text-title font-semibold tabular-nums">{value}</dd>
            </div>

            """);
    }

    private static void Reasons(StringBuilder page, EvaluationReport report)
    {
        if (report.FailureReasons.Where(static reason => reason != EvaluationReport.NothingChecked).ToList() is { Count: > 0 } reasons)
        {
            page.Append("""
                <section class="grid gap-2" aria-labelledby="why"><h2 id="why" class="text-heading font-semibold">Why it failed</h2>
                <ul class="grid divide-y divide-border rounded-studio border border-danger-soft bg-panel">

                """);
            foreach (var reason in reasons)
                page.Append($"""<li class="studio-text-safe flex gap-2.5 px-4 py-2.5"><span class="text-danger" aria-hidden="true">✕</span><span class="min-w-0">{Text(reason)}</span></li>""").AppendLine();
            page.AppendLine("</ul></section>");
        }

        // Above what is allowed it is a reason already.
        if (report.InfrastructureErrorRate > 0.02 && report.InfrastructureErrorRate <= report.AllowedInfrastructureErrors)
            page.Append($"""<p class="studio-status studio-status-warning">{Percent(report.InfrastructureErrorRate)} of the runs were lost to the infrastructure, so the rates are less sure. Run the batch again with Continue.</p>""").AppendLine();
    }

    private static void Checks(StringBuilder page, EvaluationReport report)
    {
        // The worst first: that is what one comes for.
        var ids = report.CheckIds.OrderByDescending(report.SaysWhatPassed).ThenBy(report.PassRate).ThenBy(static id => id, StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return;
        page.Append($"""
            <section class="grid gap-2" aria-labelledby="checks"><h2 id="checks" class="text-heading font-semibold">Checks</h2>
            {TableStart("Checks")}<thead><tr><th>Check</th><th>Passed</th><th class="w-full min-w-40">Pass rate</th><th>Average</th><th>Lowest to highest</th></tr></thead><tbody>

            """);
        foreach (var id in ids)
        {
            var verdicts = report.Verdicts(id).OfType<bool>().ToList();
            var all = report.GetAggregate(id);
            var must = report.Runs.SelectMany(static run => run.Checks).Any(check => check.CheckId == id && check.Policy == EvalPolicy.MustAlwaysPass);
            var passed = verdicts.Count(static yes => yes);
            var never = report.Checks(id).Count(static check => check.Status == CheckStatus.NotRun);
            page.Append($"""
                <tr><td><div class="grid min-w-44 gap-0.5 sm:min-w-64"><span class="break-words font-mono text-code">{Text(id)}</span><span class="text-meta text-text-muted">{(must ? "Must pass" : "Tracked")}</span></div></td>
                <td class="whitespace-nowrap tabular-nums">{(verdicts.Count == 0 ? Muted("only measures") : $"{passed} of {verdicts.Count}")}{(never == 0 ? "" : $"""<span class="block text-meta text-text-muted" title="The run failed before this check, which counts as not passed.">{never} never reached</span>""")}</td>
                <td>{(verdicts.Count == 0 ? Muted("—") : $"""<div class="grid gap-1.5"><span class="tabular-nums">{Percent(all.PassRate)}</span>{Bar(passed, verdicts.Count - passed, 0)}</div>""")}</td>
                <td class="tabular-nums">{(all.Average is { } average ? Number(average) : Muted("—"))}</td>
                <td class="whitespace-nowrap tabular-nums">{(all is { Min: { } least, Max: { } most } ? $"{Number(least)} to {Number(most)}" : Muted("—"))}</td></tr>

                """);
        }

        page.AppendLine("</tbody></table></div></section>");
    }

    private static void Analyses(StringBuilder page, EvaluationReport report)
    {
        if (report.Analyses.Count == 0)
            return;
        page.Append($"""
            <section class="grid gap-2" aria-labelledby="analyses"><h2 id="analyses" class="text-heading font-semibold">Across all runs</h2>
            {TableStart("Across all runs")}<thead><tr><th>Result</th><th>Analysis</th><th class="w-full">What it found</th></tr></thead><tbody>

            """);
        foreach (var analysis in report.Analyses)
            page.Append($"""<tr><td>{(analysis.Passed ? Badge("Passed", "studio-badge-good", "✓") : Badge("Failed", "studio-badge-danger", "✕"))}</td><td class="font-mono text-code">{Text(analysis.AnalyzerName)}</td><td class="studio-text-safe">{Text(analysis.Message)}</td></tr>""").AppendLine();
        page.AppendLine("</tbody></table></div></section>");
    }

    // ── The cases ─────────────────────────────────────────────────────────────

    private static void Cases(StringBuilder page, List<Case> cases)
    {
        if (cases.Count == 0)
            return;
        page.Append($"""
            <section class="grid min-w-0 gap-2" aria-labelledby="cases">
            <div class="flex flex-wrap items-center gap-2"><h2 id="cases" class="mr-auto text-heading font-semibold">Cases</h2>
            <div class="flex flex-wrap items-center gap-2" data-needs-script hidden>
            <input class="w-56 rounded-studio-sm border border-border bg-panel px-2.5 py-1.5 text-body-sm studio-focus-ring" type="search" placeholder="Search" aria-label="Search the cases" data-search>
            <div class="flex gap-1" role="group" aria-label="Which cases to show">

            """);
        Show("", "All", cases.Count);
        Show("failed", "Failed", cases.Count(static one => one.Is(State.Failed)));
        Show("lost", "Not tested", cases.Count(static one => one.Is(State.NotTested)));
        page.Append("""
            </div>
            <button class="studio-button studio-button-sm" type="button" data-close-all>Close all</button>
            </div></div>
            <div class="grid divide-y divide-border overflow-hidden rounded-studio border border-border bg-panel" data-cases>

            """);
        foreach (var one in cases)
            One(page, one);
        page.Append("""
            </div>
            <p class="studio-empty" data-none hidden>No case matches.</p>
            </section>

            """);

        void Show(string which, string name, int count)
        {
            if (which.Length == 0 || count > 0)
                page.Append($"""<button class="studio-button studio-button-sm gap-1.5 aria-pressed:border-accent-border aria-pressed:bg-accent-soft aria-pressed:text-accent-text" type="button" aria-pressed="{(which.Length == 0 ? "true" : "false")}" data-show="{which}">{name}<span class="tabular-nums text-text-muted">{count}</span></button>""").AppendLine();
        }
    }

    private static void One(StringBuilder page, Case one)
    {
        var question = one.Runs.Select(static run => run.Turn?.UserInput).FirstOrDefault(static text => !string.IsNullOrEmpty(text));
        page.Append($"""
            <details class="group/case scroll-mt-4" id="case-{one.Place}" data-case data-failed="{Yes(one.Is(State.Failed))}" data-lost="{Yes(one.Is(State.NotTested))}">
            <summary class="flex cursor-pointer list-none items-center gap-3 px-4 py-3 hover:bg-panel-soft studio-focus-ring [&::-webkit-details-marker]:hidden">
            {Arrow("group-open/case:rotate-90")}
            <span class="grid min-w-0 flex-1 gap-0.5"><span class="studio-truncate font-medium">{Text(one.Id)}</span>{(question is null ? "" : $"""<span class="studio-truncate text-body-sm text-text-muted">{Text(Start(question))}</span>""")}</span>
            <span class="hidden shrink-0 gap-1 sm:flex" aria-hidden="true">{string.Concat(one.Runs.Take(12).Select(static run => Mark(StateOf(run))))}</span>
            <span class="shrink-0 text-body-sm tabular-nums text-text-muted">{one.Passed}</span>
            </summary>
            <div class="grid divide-y divide-border border-t border-border bg-panel-soft">

            """);
        // Of a case with failures those are what one wants to see; of one run, that run.
        foreach (var run in one.Runs)
            Run(page, run, open: one.Runs.Count == 1 || StateOf(run) != State.Passed);
        page.AppendLine("</div></details>");
    }

    private static void Run(StringBuilder page, CaseRun run, bool open)
    {
        var state = StateOf(run);
        var facts = new List<string>();
        if (run.Turn is { Duration.Ticks: > 0 } timed) facts.Add(Seconds(timed.Duration.TotalSeconds));
        if (Tokens(run) is { } tokens) facts.Add($"{Short(tokens)} tokens");
        if (run.Attempts > 1) facts.Add($"{run.Attempts} attempts");
        if (run.Turn is { ModelId: { Length: > 0 } model }) facts.Add(model);

        page.Append($"""
            <details class="group/run"{(open ? " open" : "")}>
            <summary class="flex cursor-pointer list-none flex-wrap items-center gap-x-3 gap-y-1 py-2.5 pl-10 pr-4 text-body-sm hover:bg-nav-raised studio-focus-ring [&::-webkit-details-marker]:hidden">
            {Arrow("group-open/run:rotate-90")}<span class="font-medium">Run {run.Repeat}</span>{StateBadge(state)}
            <span class="ml-auto text-meta tabular-nums text-text-muted">{Text(string.Join(" · ", facts))}</span>
            </summary>
            <div class="grid gap-4 pb-5 pl-10 pr-4 pt-1">

            """);
        if (run.Problem is { } problem)
            page.Append($"""<div class="studio-status {(state == State.NotTested ? "studio-status-warning" : "studio-status-danger")} grid gap-1"><p class="studio-text-safe">{Text(problem.Message)}</p><p class="text-meta">{Ended(run.Outcome)} · <code class="font-mono">{Text(problem.Code)}</code></p></div>""").AppendLine();

        page.Append("""<div class="grid items-start gap-4 xl:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)]">""").AppendLine();
        if (run.Turn is { } turn)
            Conversation(page, turn);
        Said(page, run);
        page.AppendLine("</div>");
        Note(page, "Cleaning up its environment failed", run.CleanupProblem);
        Note(page, "OnCaseComplete failed", run.CallbackProblem);
        page.AppendLine("</div></details>");
    }

    private static void Conversation(StringBuilder page, TurnEvaluationContext turn)
    {
        page.Append("""<div class="grid min-w-0 content-start gap-3 rounded-studio border border-border bg-panel p-4">""").AppendLine();
        if (turn.ConversationHistory.Count > 0)
            page.Append($"""<p class="text-center text-meta text-text-muted">after {turn.ConversationHistory.Count} earlier {(turn.ConversationHistory.Count == 1 ? "message" : "messages")}</p>""").AppendLine();
        if (turn.UserInput.Length > 0)
            page.Append($"""<div class="max-h-96 max-w-[85%] justify-self-end overflow-auto whitespace-pre-wrap break-words rounded-[1.125rem] bg-[color-mix(in_oklch,var(--studio-text)_7%,var(--studio-panel))] px-3.5 py-2" aria-label="Question">{Text(turn.UserInput)}</div>""").AppendLine();
        foreach (var call in turn.ToolCalls)
        {
            page.Append($"""
                <details class="group/tool min-w-0 text-body-sm"><summary class="flex cursor-pointer list-none items-center gap-2 rounded-studio-xs studio-focus-ring [&::-webkit-details-marker]:hidden">{Arrow("group-open/tool:rotate-90")}<span class="studio-truncate font-mono text-code text-text-soft">{Text(call.Name)}</span><span class="ml-auto shrink-0 text-meta tabular-nums text-text-muted">{(call.WasPermissionDenied ? "not allowed" : call.Duration > TimeSpan.Zero ? Seconds(call.Duration.TotalSeconds) : "")}</span></summary>
                <div class="ml-1.5 mt-1.5 grid min-w-0 gap-2 border-l border-border-strong pl-3 text-meta text-text-muted">{Block("Arguments", call.ArgumentsJson)}{Block("Result", call.Result)}</div></details>

                """);
        }

        page.Append(turn.OutputText.Length > 0
            ? $"""<div class="max-h-[32rem] min-w-0 overflow-auto whitespace-pre-wrap break-words" aria-label="Answer">{Text(turn.OutputText)}</div>"""
            : Muted("The agent gave no answer in words.")).AppendLine();
        if (!string.IsNullOrEmpty(turn.GroundTruth))
            page.Append($"""<div class="grid gap-1 border-t border-border pt-3"><span class="text-meta text-text-muted">Expected</span><div class="max-h-60 overflow-auto whitespace-pre-wrap break-words text-text-soft">{Text(turn.GroundTruth)}</div></div>""").AppendLine();
        page.AppendLine("</div>");
    }

    private static void Said(StringBuilder page, CaseRun run)
    {
        if (run.Checks.Count == 0)
            return;
        page.Append("""<ul class="grid min-w-0 divide-y divide-border rounded-studio border border-border bg-panel" aria-label="Checks of this run">""").AppendLine();
        // What went wrong comes first, and what must pass before what is tracked.
        foreach (var check in run.Checks.OrderBy(static check => check.Status is CheckStatus.Failed or CheckStatus.Error ? 0 : 1).ThenBy(static check => check.Policy == EvalPolicy.MustAlwaysPass ? 0 : 1))
        {
            page.Append($"""
                <li class="grid gap-1 px-4 py-2.5"><div class="flex min-w-0 items-start gap-2"><span class="min-w-0 flex-1 break-words font-mono text-code">{Text(check.CheckId)}</span>{(Value(check) is { } value ? $"""<span class="text-body-sm tabular-nums">{Text(value)}</span>""" : "")}{CheckBadge(check)}</div>
                {(check.Reason is { Length: > 0 } reason ? $"""<p class="studio-text-safe max-h-40 overflow-auto whitespace-pre-wrap text-body-sm text-text-muted">{Text(reason)}</p>""" : "")}</li>

                """);
        }

        page.AppendLine("</ul>");
    }

    // ── What a run is ─────────────────────────────────────────────────────────

    private sealed record Case(int Place, string Id, List<CaseRun> Runs)
    {
        internal int Count(State state) => Runs.Count(run => StateOf(run) == state);
        internal bool Is(State state) => Count(state) > 0;

        /// <summary>A run that was not tested says nothing of the agent, so it is not in the count but beside it.</summary>
        internal int Tested => Runs.Count - Count(State.NotTested);

        internal string Passed => string.Join(" · ", new[]
        {
            Tested > 0 ? $"{Count(State.Passed)} of {Tested} passed" : null,
            Is(State.NotTested) ? $"{(Tested > 0 ? Count(State.NotTested) + " " : "")}not tested" : null,
        }.OfType<string>());
    }

    /// <summary>By what keeps the batch from passing: a tracked check that failed does not fail its run.</summary>
    private static State StateOf(CaseRun run) =>
        !run.Counts ? State.NotTested
        : run.Outcome != RunOutcome.Judged || EvaluationReport.Violations(run).Any() ? State.Failed
        : run.Checks.Any(static check => check.Status is CheckStatus.Passed or CheckStatus.Failed) ? State.Passed
        : State.NoVerdict;

    private static long? Tokens(CaseRun run) => run.Turn?.TurnUsage is { } usage
        ? usage.TotalTokenCount ?? (usage.InputTokenCount is null && usage.OutputTokenCount is null ? null : (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0))
        : null;

    private static string Ended(RunOutcome outcome) => outcome switch
    {
        RunOutcome.AgentFailed => "The agent failed",
        RunOutcome.EnvironmentLost => "The environment was lost",
        RunOutcome.ConfigurationError => "Not tested: it is not set up right",
        RunOutcome.InfrastructureError => "Not tested: the infrastructure failed",
        _ => outcome.ToString(),
    };

    private static string? Value(CheckResult check) => check.Status is CheckStatus.Error or CheckStatus.NotApplicable or CheckStatus.NotRun ? null : check.Metric switch
    {
        NumericMetric { Value: { } number } => Number(number),
        StringMetric { Value: { } text } => Start(text),
        _ => null,
    };

    // ── Small parts ───────────────────────────────────────────────────────────

    private static string StateBadge(State state) => state switch
    {
        State.Passed => Badge("Passed", "studio-badge-good", "✓"),
        State.Failed => Badge("Failed", "studio-badge-danger", "✕"),
        State.NotTested => Badge("Not tested", "studio-badge-warning", "–"),
        _ => Badge("No verdict", "", "·"),
    };

    private static string CheckBadge(CheckResult check) => check switch
    {
        { Status: CheckStatus.Passed } => Badge("Passed", "studio-badge-good", "✓"),
        { Status: CheckStatus.Failed, Policy: EvalPolicy.MustAlwaysPass } => Badge("Failed", "studio-badge-danger", "✕"),
        { Status: CheckStatus.Failed } => Badge("Failed, tracked", "studio-badge-warning", "✕"),
        { Status: CheckStatus.Error } => Badge("No answer", "studio-badge-danger", "!"),
        { Status: CheckStatus.NotApplicable } => Badge("Nothing to judge", "", "–"),
        { Status: CheckStatus.NotRun } => Badge("Not run", "", "–"),
        _ => Badge("Measured", "", "·"),
    };

    private static string Badge(string name, string tone, string sign) =>
        $"""<span class="studio-badge shrink-0 gap-1 {tone}"><span aria-hidden="true">{sign}</span>{name}</span>""";

    private static string Mark(State state) => state switch
    {
        State.Passed => """<span class="grid size-4 place-items-center rounded-studio-xs bg-success-muted text-[0.625rem] leading-none text-success">✓</span>""",
        State.Failed => """<span class="grid size-4 place-items-center rounded-studio-xs bg-danger-muted text-[0.625rem] leading-none text-danger">✕</span>""",
        State.NotTested => """<span class="grid size-4 place-items-center rounded-studio-xs bg-warning-muted text-[0.625rem] leading-none text-warning">–</span>""",
        _ => """<span class="grid size-4 place-items-center rounded-studio-xs bg-nav-raised text-[0.625rem] leading-none text-text-muted">·</span>""",
    };

    /// <summary>The numbers stand beside it, so it is hidden from who cannot see it.</summary>
    private static string Bar(int passed, int failed, int others)
    {
        return $"""<span class="flex h-1.5 w-full gap-0.5" aria-hidden="true">{Part(passed, "bg-success")}{Part(failed, "bg-danger")}{Part(others, "bg-border-strong")}</span>""";

        static string Part(int count, string color) =>
            count == 0 ? "" : $"""<span class="min-w-1 rounded-studio-pill {color}" style="flex-grow:{count.ToString(CultureInfo.InvariantCulture)}"></span>""";
    }

    private static string TableStart(string name) =>
        $"""<div class="overflow-auto rounded-studio border border-border bg-panel studio-focus-ring" role="region" aria-label="{name}" tabindex="0"><table class="w-full border-collapse text-left text-body-sm [&_td]:px-4 [&_td]:py-2.5 [&_td]:align-top [&_th]:whitespace-nowrap [&_th]:px-4 [&_th]:py-2 [&_th]:text-meta [&_th]:font-medium [&_th]:text-text-muted [&_thead]:bg-panel-soft [&_tr]:border-b [&_tr]:border-border [&_tbody_tr:last-child]:border-b-0">""";

    private static string Arrow(string turned) =>
        $"""<svg class="size-3 shrink-0 text-text-muted transition-transform {turned}" viewBox="0 0 12 12" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true"><path d="M4.5 2.5 8 6l-3.5 3.5"/></svg>""";

    private static string Block(string name, string text) => string.IsNullOrWhiteSpace(text) ? "" :
        $"""<div class="grid min-w-0 gap-1"><span>{name}</span><pre class="m-0 max-h-60 overflow-auto whitespace-pre-wrap break-words rounded-studio-sm bg-panel-soft px-3 py-2 font-mono text-text-soft">{Text(text.Length <= LongestToolText ? text : $"{text[..LongestToolText]}\n… and {text.Length - LongestToolText} characters more")}</pre></div>""";

    private static void Note(StringBuilder page, string name, string? text)
    {
        if (!string.IsNullOrEmpty(text))
            page.Append($"""<p class="studio-text-safe text-body-sm text-warning">{name}: {Text(text)}</p>""").AppendLine();
    }

    private static string Muted(string text) => $"""<span class="text-text-muted">{text}</span>""";

    private static string Yes(bool value) => value ? "true" : "false";

    private static string Start(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 160 ? line : line[..160] + "…";
    }

    private static string Percent(double share) => share.ToString("0.#%", CultureInfo.InvariantCulture);

    private static string Number(double value) => value.ToString(Math.Abs(value) >= 1000 ? "N0" : "0.##", CultureInfo.InvariantCulture);

    private static string Seconds(double seconds) => seconds switch
    {
        < 1 => string.Create(CultureInfo.InvariantCulture, $"{seconds * 1000:0} ms"),
        < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0} s"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{(int)(seconds / 60)} min {seconds % 60:00} s"),
    };

    private static string Short(long count) => count switch
    {
        < 1_000 => count.ToString(CultureInfo.InvariantCulture),
        < 1_000_000 => (count / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => (count / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
    };

    private static string Text(string text) => WebUtility.HtmlEncode(text);

    private static string Resource(string kind)
    {
        using var stream = typeof(EvaluationReportPage).Assembly.GetManifestResourceStream($"HPD.Agent.Evaluations.EvaluationReportPage.{kind}")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

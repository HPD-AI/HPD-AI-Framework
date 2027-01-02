// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.Evaluations.Storage;
using HPD.Base;

namespace HPD.Agent.Evaluations.HpdBase;

/// <summary>Keeps the runs of batches and what checks said in HPD Base, so that they are there after a restart.</summary>
public sealed class HpdBaseEvaluationStore : IEvaluationStore
{
    private static readonly PrincipalContext StorePrincipal = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-agent-stores",
    };

    private readonly BaseSession _session;

    /// <summary>Creates a store over the sessions of an HPD Base application.</summary>
    public HpdBaseEvaluationStore(IBaseSessionFactory sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        _session = sessions.For(StorePrincipal);
    }

    /// <inheritdoc />
    public async ValueTask WriteRunAsync(EvaluationRunRecord run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        HpdBaseEvaluationRun stored = new()
        {
            Experiment = run.Experiment,
            CaseId = run.Run.CaseId,
            Repeat = run.Run.Repeat,
            Outcome = run.Run.Outcome.ToString(),
            AgentId = run.Run.AgentId,
            DoneAt = run.CreatedAt.ToUniversalTime(),
            Payload = JsonSerializer.Serialize(run, EvaluationRecordJson.Context.EvaluationRunRecord),
        };
        await _session.Collection(HpdBaseEvaluationRun.Collection)
            .UpsertAsync(Key("run", run.Experiment, run.Run.CaseId, $"{run.Run.Repeat}"), stored, stored, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask WriteChecksAsync(IReadOnlyCollection<EvaluationCheckRecord> checks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checks);
        BaseCollectionSession<HpdBaseEvaluationCheck> collection = _session.Collection(HpdBaseEvaluationCheck.Collection);
        foreach (EvaluationCheckRecord check in checks)
        {
            HpdBaseEvaluationCheck stored = new()
            {
                CheckId = check.Check.CheckId,
                Version = check.Check.Version,
                Status = check.Check.Status.ToString(),
                Source = check.Source.ToString(),
                AgentId = check.AgentId,
                SessionId = check.SessionId,
                ThreadId = check.ThreadId,
                Experiment = check.Experiment,
                CaseId = check.CaseId,
                JudgedAt = check.CreatedAt.ToUniversalTime(),
                Payload = JsonSerializer.Serialize(check, EvaluationRecordJson.Context.EvaluationCheckRecord),
            };
            await collection.UpsertAsync(Key("check", check.Id), stored, stored, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<EvaluationRunRecord> GetRunsAsync(
        RunQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (_, run) in FindRunsAsync(query, cancellationToken).ConfigureAwait(false))
            yield return run;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<EvaluationCheckRecord> GetChecksAsync(
        CheckQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (_, check) in FindChecksAsync(query, cancellationToken).ConfigureAwait(false))
            yield return check;
    }

    /// <inheritdoc />
    public async ValueTask DeleteRunsAsync(RunQuery query, CancellationToken cancellationToken = default)
    {
        // Pages go on from where the last one ended, so nothing is deleted while they are read.
        List<(RecordId Id, CheckQuery Checks)> found = [];
        await foreach (var (id, run) in FindRunsAsync(query, cancellationToken).ConfigureAwait(false))
            found.Add((id, new() { Experiment = run.Experiment, CaseId = run.Run.CaseId, Repeat = run.Run.Repeat }));
        foreach (var (id, checks) in found)
        {
            await DeleteChecksAsync(checks, cancellationToken).ConfigureAwait(false);
            await _session.Collection(HpdBaseEvaluationRun.Collection).DeleteAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DeleteChecksAsync(CheckQuery query, CancellationToken cancellationToken = default)
    {
        List<RecordId> found = [];
        await foreach (var (id, _) in FindChecksAsync(query, cancellationToken).ConfigureAwait(false))
            found.Add(id);
        foreach (RecordId id in found)
            await _session.Collection(HpdBaseEvaluationCheck.Collection).DeleteAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private IAsyncEnumerable<(RecordId Id, EvaluationRunRecord Run)> FindRunsAsync(RunQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        BaseQuery<HpdBaseEvaluationRun> stored = _session.Collection(HpdBaseEvaluationRun.Collection).Query().OrderBy(HpdBaseEvaluationRun.Fields.DoneAt);
        if (query.Experiment is { } experiment) stored = stored.Where(HpdBaseEvaluationRun.Fields.Experiment, experiment);
        if (query.CaseId is { } caseId) stored = stored.Where(HpdBaseEvaluationRun.Fields.CaseId, caseId);
        if (query.Outcome is { } outcome) stored = stored.Where(HpdBaseEvaluationRun.Fields.Outcome, outcome.ToString());
        if (query.AgentId is { } agentId) stored = stored.Where(HpdBaseEvaluationRun.Fields.AgentId, agentId);
        return ReadAsync(stored, static run => run.Payload, EvaluationRecordJson.Context.EvaluationRunRecord, query.Matches, cancellationToken);
    }

    private IAsyncEnumerable<(RecordId Id, EvaluationCheckRecord Check)> FindChecksAsync(CheckQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        BaseQuery<HpdBaseEvaluationCheck> stored = _session.Collection(HpdBaseEvaluationCheck.Collection).Query().OrderBy(HpdBaseEvaluationCheck.Fields.JudgedAt);
        if (query.CheckId is { } checkId) stored = stored.Where(HpdBaseEvaluationCheck.Fields.CheckId, checkId);
        if (query.Version is { } version) stored = stored.Where(HpdBaseEvaluationCheck.Fields.Version, version);
        if (query.Source is { } source) stored = stored.Where(HpdBaseEvaluationCheck.Fields.Source, source.ToString());
        if (query.AgentId is { } agentId) stored = stored.Where(HpdBaseEvaluationCheck.Fields.AgentId, agentId);
        if (query.SessionId is { } sessionId) stored = stored.Where(HpdBaseEvaluationCheck.Fields.SessionId, sessionId);
        if (query.ThreadId is { } threadId) stored = stored.Where(HpdBaseEvaluationCheck.Fields.ThreadId, threadId);
        if (query.Experiment is { } experiment) stored = stored.Where(HpdBaseEvaluationCheck.Fields.Experiment, experiment);
        if (query.CaseId is { } caseId) stored = stored.Where(HpdBaseEvaluationCheck.Fields.CaseId, caseId);
        return ReadAsync(stored, static check => check.Payload, EvaluationRecordJson.Context.EvaluationCheckRecord, query.Matches, cancellationToken);
    }

    /// <summary>Reads what the query finds, and keeps what matches all of it.</summary>
    private static async IAsyncEnumerable<(RecordId, TRecord)> ReadAsync<TStored, TRecord>(
        BaseQuery<TStored> query, Func<TStored, string> payload, JsonTypeInfo<TRecord> type, Func<TRecord, bool> matches,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TStored : class
    {
        // It goes from page to page by itself, also where HPD Base gives no cursor.
        await foreach (BaseRecord<TStored> item in query.StreamAsync(int.MaxValue, cancellationToken).ConfigureAwait(false))
        {
            TRecord record;
            try
            {
                record = JsonSerializer.Deserialize(payload(item.Value), type) ?? throw new JsonException("The payload is null.");
            }
            catch (JsonException error)
            {
                throw new InvalidDataException($"The stored evaluation record '{item.Id}' cannot be read.", error);
            }

            if (matches(record))
                yield return (item.Id, record);
        }
    }

    private static RecordId Key(string kind, params string[] parts) => RecordId.Create(
        kind + "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('/', parts.Select(Uri.EscapeDataString))))).ToLowerInvariant());
}

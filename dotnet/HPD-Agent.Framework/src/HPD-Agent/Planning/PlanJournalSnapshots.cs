using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.Planning;

/// <summary>Produces durable plan facts when a journal is seeded from thread state.</summary>
internal static class PlanJournalSnapshots
{
    internal static IReadOnlyList<AgentEvent> Create(Thread thread)
    {
        if (!thread.MiddlewareState.TryGetValue(typeof(PlanModePersistentStateData).FullName!, out var json)) return [];
        var state = JsonSerializer.Deserialize(json, SessionJsonContext.Combined.PlanModePersistentStateData)
            ?? throw new JsonException("Invalid persisted plan state.");
        if (state.Plan is not { } plan) return [];
        var identity = $"{thread.SessionId}:{thread.Id}:{json}";
        return
        [
            new PlanUpdatedEvent(plan.Id, PlanUpdateType.Snapshot, plan,
                "Restored current plan", new DateTimeOffset(DateTime.SpecifyKind(plan.CompletedAt ?? plan.CreatedAt, DateTimeKind.Utc)))
            {
                SessionId = thread.SessionId, ThreadId = thread.Id,
                EventId = "plan-snapshot-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            }
        ];
    }
}

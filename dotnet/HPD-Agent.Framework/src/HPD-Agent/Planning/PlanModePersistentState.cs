using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using HPD.Agent;

namespace HPD.Agent.Planning;

/// <summary>
/// Immutable representation of an agent's plan for completing a complex task.
/// Plans are conversation-scoped working memory that helps agents maintain context and progress.
/// </summary>
/// <remarks>
/// <para><b>Immutability:</b></para>
/// <para>
/// This is an immutable record that integrates with the MiddlewareState container.
/// All mutations return new instances via 'with' expressions.
/// </para>
/// </remarks>
public sealed record AgentPlanData
{
    /// <summary>Unique identifier for this plan</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>The goal or objective this plan aims to accomplish</summary>
    public string Goal { get; init; } = string.Empty;

    /// <summary>Ordered list of steps to complete the goal (immutable)</summary>
    public ImmutableList<PlanStepData> Steps { get; init; } = ImmutableList<PlanStepData>.Empty;

    /// <summary>When this plan was created</summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>Additional context notes discovered during execution (immutable)</summary>
    public ImmutableList<string> ContextNotes { get; init; } = ImmutableList<string>.Empty;

    /// <summary>Whether this plan has been marked as complete</summary>
    public bool IsComplete { get; init; } = false;

    /// <summary>When the plan was completed (if applicable)</summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary>
    /// Creates a new plan with an updated step.
    /// </summary>
    public AgentPlanData WithUpdatedStep(string stepId, PlanStepStatus status, string? notes = null)
    {
        var stepIndex = Steps.FindIndex(s => s.Id == stepId);
        if (stepIndex < 0)
            return this;

        var existingStep = Steps[stepIndex];
        var updatedStep = existingStep with
        {
            Status = status,
            Notes = notes ?? existingStep.Notes,
            LastUpdated = DateTime.UtcNow
        };

        return this with { Steps = Steps.SetItem(stepIndex, updatedStep) };
    }

    /// <summary>
    /// Creates a new plan with an additional step.
    /// </summary>
    public AgentPlanData WithAddedStep(string description, string? afterStepId = null)
    {
        var newStepId = (Steps.Count + 1).ToString();
        var newStep = new PlanStepData
        {
            Id = newStepId,
            Description = description,
            Status = PlanStepStatus.Pending
        };

        if (afterStepId != null)
        {
            var afterIndex = Steps.FindIndex(s => s.Id == afterStepId);
            if (afterIndex >= 0)
            {
                return this with { Steps = Steps.Insert(afterIndex + 1, newStep) };
            }
        }

        return this with { Steps = Steps.Add(newStep) };
    }

    /// <summary>
    /// Creates a new plan with an additional context note.
    /// </summary>
    public AgentPlanData WithContextNote(string note)
    {
        var timestampedNote = $"[{DateTime.UtcNow:HH:mm:ss}] {note}";
        return this with { ContextNotes = ContextNotes.Add(timestampedNote) };
    }

    /// <summary>
    /// Creates a new plan marked as complete.
    /// </summary>
    public AgentPlanData AsCompleted()
    {
        return this with
        {
            IsComplete = true,
            CompletedAt = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Builds a formatted string representation for injection into prompts.
    /// </summary>
    public string BuildPlanPrompt()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[CURRENT_PLAN]");
        sb.AppendLine($"Goal: {Goal}");
        sb.AppendLine($"Plan ID: {Id}");
        sb.AppendLine($"Created: {CreatedAt:yyyy-MM-dd HH:mm:ss}");

        if (IsComplete)
        {
            sb.AppendLine($"Status: ✓ COMPLETED at {CompletedAt:HH:mm:ss}");
        }
        else
        {
            sb.AppendLine("Status: In Progress");
        }

        sb.AppendLine();
        sb.AppendLine("Steps:");
        foreach (var step in Steps)
        {
            var statusIcon = step.Status switch
            {
                PlanStepStatus.Pending => "○",
                PlanStepStatus.InProgress => "◐",
                PlanStepStatus.Completed => "●",
                PlanStepStatus.Blocked => "✖",
                _ => "?"
            };

            sb.AppendLine($"  {statusIcon} [{step.Id}] {step.Description} ({step.Status})");
            if (!string.IsNullOrEmpty(step.Notes))
            {
                sb.AppendLine($"      Notes: {step.Notes}");
            }
        }

        if (ContextNotes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Context Notes:");
            foreach (var note in ContextNotes)
            {
                sb.AppendLine($"  • {note}");
            }
        }

        sb.AppendLine("[END_CURRENT_PLAN]");
        return sb.ToString();
    }

    /// <summary>
    /// Gets a step by ID.
    /// </summary>
    public PlanStepData? GetStep(string stepId)
    {
        return Steps.FirstOrDefault(s => s.Id == stepId);
    }
}

/// <summary>
/// Immutable representation of a single step in an agent's plan.
/// </summary>
public sealed record PlanStepData
{
    /// <summary>Unique identifier for this step (e.g., "1", "2a", "3")</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Description of what this step involves</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Current status of this step</summary>
    public PlanStepStatus Status { get; init; } = PlanStepStatus.Pending;

    /// <summary>Optional notes about this step (progress, blockers, findings)</summary>
    public string? Notes { get; init; }

    /// <summary>When this step was last updated</summary>
    public DateTime LastUpdated { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Status of a plan step.
/// </summary>
public enum PlanStepStatus
{
    /// <summary>Step has not been started yet</summary>
    Pending,

    /// <summary>Step is currently being worked on</summary>
    InProgress,

    /// <summary>Step has been successfully completed</summary>
    Completed,

    /// <summary>Step is blocked and cannot proceed</summary>
    Blocked
}

/// <summary>
/// Persistent plan-mode state for one thread: at most one plan.
/// </summary>
/// <remarks>
/// <para>
/// Plan state is thread-scoped middleware state (the default scope), stored in Thread.MiddlewareState.
/// It follows the conversation path and is copied when the thread forks.
/// </para>
/// <code>
/// var plan = context.State.MiddlewareState.PlanModePersistent()?.Plan;
/// context.UpdateState(s => s with
/// {
///     MiddlewareState = s.MiddlewareState.WithPlanModePersistent(
///         (s.MiddlewareState.PlanModePersistent() ?? new()).WithPlan(newPlan))
/// });
/// </code>
/// </remarks>
[MiddlewareState(Persistent = true)]
internal sealed record PlanModePersistentStateData
{
    /// <summary>The thread's plan, or null when it has none.</summary>
    public AgentPlanData? Plan { get; init; }

    /// <summary>Whether the thread has a plan that is not complete.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasActivePlan => Plan is { IsComplete: false };

    /// <summary>Returns state holding <paramref name="plan"/> as the thread's plan.</summary>
    public PlanModePersistentStateData WithPlan(AgentPlanData plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return this with { Plan = plan };
    }

    /// <summary>Returns state with no plan.</summary>
    public PlanModePersistentStateData WithoutPlan() => this with { Plan = null };

    /// <summary>
    /// Creates a new plan with the given goal and steps.
    /// </summary>
    public static AgentPlanData CreatePlan(string goal, string[]? initialSteps = null)
    {
        var steps = ImmutableList<PlanStepData>.Empty;

        if (initialSteps != null)
        {
            for (int i = 0; i < initialSteps.Length; i++)
            {
                steps = steps.Add(new PlanStepData
                {
                    Id = (i + 1).ToString(),
                    Description = initialSteps[i],
                    Status = PlanStepStatus.Pending
                });
            }
        }

        return new AgentPlanData
        {
            Goal = goal,
            Steps = steps,
            CreatedAt = DateTime.UtcNow
        };
    }
}

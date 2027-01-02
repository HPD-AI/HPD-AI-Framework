using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// Answers by the invocation they are of. The runtime can run one again, after a broken connection for example, and then nothing may be sent twice: the stored answer is given.
/// That one was there is known longer than its answer, and then it is refused.
/// </summary>
internal sealed class ReplyStore(TimeProvider? time = null)
{
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);
    private const int MostKnown = 4096;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly OrderedDictionary<string, (Task<BrowserActResult> Answer, long At)> _answers = [];

    /// <param name="count">How many steps it has.</param>
    public async Task<BrowserActResult> OnceAsync(string invocation, int count, Func<Task<BrowserActResult>> act)
    {
        TaskCompletionSource<BrowserActResult>? mine = null;
        Task<BrowserActResult> answer;
        lock (_gate)
        {
            if (_answers.TryGetValue(invocation, out var known)) answer = known.Answer.IsCompleted && _time.GetElapsedTime(known.At) > Kept ? Task.FromResult(Unknown(count)) : known.Answer;
            else
            {
                mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
                answer = mine.Task;
                _answers.Add(invocation, (answer, _time.GetTimestamp()));
                while (_answers.Count > MostKnown) _answers.RemoveAt(0);
            }
        }

        if (mine is null)
        {
            var stored = await answer.ConfigureAwait(false);
            return stored with { Notes = [new(NoteKinds.Repeated, "This call was made before. Nothing was done again: this is its answer."), .. stored.Notes ?? []] };
        }

        try
        {
            var result = await act().ConfigureAwait(false);
            mine.SetResult(result);
            return result;
        }
        // It broke off, and what it had done by then nobody knows.
        catch { mine.SetResult(Unknown(count)); throw; }
    }

    private static BrowserActResult Unknown(int count) => new()
    {
        Ok = false, Steps = [.. Enumerable.Range(0, count).Select(static _ => new StepAnswer { Effect = Effects.NotRun })],
        Error = new(Refusal.ReplayUnknown.Token(), Refusal.ReplayUnknown.Explanation(), "Look at the page to see what was done."),
    };
}

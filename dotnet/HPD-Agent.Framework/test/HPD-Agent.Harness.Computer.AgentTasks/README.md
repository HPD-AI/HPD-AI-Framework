# Computer agent tasks

Runs desktop tasks with a real model, or replays written calls without one. The options are at the top of `Program.cs`;
OSWorld tasks need `osworld/setup.sh` first.

## Found a bug? Replay it, don't rerun the task

A task run costs money and minutes, and the model does something else each time. A replay sends the exact calls to the real app
with no model: it is free, takes about a minute, and shows the bug itself.

1. **Find the moment.** The run's transcript (`<out>/<task>.<model>.md`) has every call (`-> Act {...}`) and its answer
   (`<- Act {...}`). Find the first answer that is wrong, not the last thing that failed.
2. **Write the calls down**, one per line, without the transcript's `"request"` wrapper. Keep only what is needed to get there:

   ```
   # what goes wrong, and what right looks like
   {"Observe": {"action": "windows"}}
   {"Observe": {"action": "find", "window": "w2", "role": "textbox", "text": "EMPLOYEE"}}
   {"Act": {"window": "w2", "steps": [{"step": "type", "target": "e65", "text": "John Doe"}]}}
   {"Capture": {"window": "w2"}}
   ```

   `@window:Budget` is the window whose title contains "Budget", `@capture` the last capture's id, and `{"Sleep": 500}` waits.
   `{"Note": "full"}` prints what an agent with that `DesktopAwareness` would be told at that moment.
   Refs (`e65`) depend on the calls before them: run the script once, read the refs from its answers, and put those in. Do that
   again after changing an earlier line.
3. **Run it** on the same task, so that the app and its files are the same:

   ```
   dotnet build test/HPD-Agent.Harness.Computer.AgentTasks -f net11.0 &&
   dotnet test/HPD-Agent.Harness.Computer.AgentTasks/bin/Debug/net11.0/HPD-Agent.Harness.Computer.AgentTasks.dll \
     --helper <hpd-computer-helper> --osworld <checkout> --osworld-python <dir> --script <file> <task id>
   ```

   Captures are saved beside the script (`<file>.1.png`), so run a copy outside the repository. Look at them: an answer can say
   it worked when the screen shows it did not.
4. **See it fail before fixing it.** If the replay works, something else differs: the calls before, the app's state, how busy the
   computer was. Say that the bug was not reproduced rather than assume the cause.
5. **Fix, build, replay.** Stop when the build fails: the old program still runs, and its answers look like results. Publish the
   helper again when a backend or the wire changed.
6. **Keep it.** Add a unit test for the rule that was wrong. Keep the script in `replays/` when only the real app shows the bug.

## When to run the model

A replay shows that the harness does the right thing, not that a model then finishes the task. For that, run a batch now and then:
the tasks that failed and some that passed, since a fix can break those. One run of a task proves little; the same task can pass
and fail with nothing changed. A run that lost the connection to the model is run again, not counted.

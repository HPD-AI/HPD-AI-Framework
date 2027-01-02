// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.StoreContract;

namespace HPD.Agent.Evaluations.Tests.Storage;

public sealed class InMemoryEvaluationStoreTests : EvaluationStoreContract
{
    protected override Task WithStoreAsync(Func<IEvaluationStore, Task> test) => test(new InMemoryEvaluationStore());
}

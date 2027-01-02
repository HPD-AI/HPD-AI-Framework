// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json.Serialization;

namespace HPD.Agent.Evaluations.HpdBase;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(HpdBaseEvaluationCheck))]
[JsonSerializable(typeof(HpdBaseEvaluationRun))]
[JsonSerializable(typeof(HpdBaseDatasetVersion))]
[JsonSerializable(typeof(HpdBaseDatasetHead))]
internal sealed partial class HpdBaseEvaluationStoreJsonContext : JsonSerializerContext;

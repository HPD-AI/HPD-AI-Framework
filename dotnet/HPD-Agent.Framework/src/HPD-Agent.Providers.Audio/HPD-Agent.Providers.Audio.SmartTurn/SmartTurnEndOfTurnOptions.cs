// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json.Serialization;
using HPD.Audio.TurnDetection.SmartTurn;

namespace HPD.Agent.Providers.Audio.SmartTurn;

/// <summary>The Smart Turn provider's settings: the model file and how inference runs.</summary>
public sealed class SmartTurnEndOfTurnOptions : global::HPD.Agent.IProviderConfig
{
    /// <summary>
    /// Gets or sets the path of the ONNX model, or null for the model HPD-Audio.TurnDetection.SmartTurn ships
    /// (<see cref="SmartTurnModelArtifact.DefaultModelPath"/>). The provider never downloads a model.
    /// </summary>
    public string? ModelPath { get; set; }

    /// <summary>Gets or sets the SHA-256 the model file must have, lowercase hexadecimal; the default is the pinned Smart Turn v3.2.</summary>
    public string ModelSha256 { get; set; } = SmartTurnModelArtifact.Sha256!;

    /// <summary>Gets or sets the number of threads ONNX Runtime uses inside one inference: 1 to 64. The default is 1.</summary>
    public int IntraOpThreads { get; set; } = 1;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SmartTurnEndOfTurnOptions))]
public partial class SmartTurnJsonContext : JsonSerializerContext;

// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Audio.VoiceActivity.Silero;

namespace HPD.Agent.Providers.Audio.Silero;

/// <summary>The Silero provider's settings: the model file and how inference runs.</summary>
public sealed class SileroVadOptions : global::HPD.Agent.IProviderConfig
{
    /// <summary>
    /// Gets or sets the path of the ONNX model, or null for the model HPD-Audio.VoiceActivity.Silero ships
    /// (<see cref="SileroModelArtifact.DefaultModelPath"/>). The provider never downloads a model.
    /// </summary>
    public string? ModelPath { get; set; }

    /// <summary>Gets or sets the SHA-256 the model file must have, lowercase hexadecimal; the default is the pinned Silero VAD 6.2.</summary>
    public string ModelSha256 { get; set; } = SileroModelArtifact.Sha256;

    /// <summary>Gets or sets the number of threads ONNX Runtime uses inside one inference: 1 to 64. The default is 1.</summary>
    public int IntraOpThreads { get; set; } = 1;
}

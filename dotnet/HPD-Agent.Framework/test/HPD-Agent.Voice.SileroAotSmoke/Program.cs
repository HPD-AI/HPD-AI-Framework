// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Diagnostics;
using System.Globalization;
using HPD.Agent.Providers.Audio.Silero;

// NativeAOT smoke for the agent's Silero provider: builds a detector the way the provider does and runs the real ONNX
// model for HPD_SILERO_SOAK_WINDOWS windows (default 1). eng/qualify-silero-vad.cs greps the output lines.
var modelPath = Environment.GetEnvironmentVariable("HPD_SILERO_VAD_MODEL_PATH");
using var detector = SileroAudioProvider.CreateDetector(
    new SileroVadOptions { ModelPath = string.IsNullOrWhiteSpace(modelPath) ? null : modelPath });

var soakText = Environment.GetEnvironmentVariable("HPD_SILERO_SOAK_WINDOWS");
var soakWindows = string.IsNullOrWhiteSpace(soakText) ? 1 : int.Parse(soakText, CultureInfo.InvariantCulture);
if (soakWindows is < 1 or > 1_000_000)
    throw new InvalidOperationException("HPD_SILERO_SOAK_WINDOWS must be between 1 and 1000000.");

var frame = new float[detector.FrameSize];
var started = Stopwatch.GetTimestamp();
for (var index = 0; index < soakWindows; index++)
{
    var probability = detector.Detect(frame);
    if (probability is < 0 or > 1)
        throw new InvalidOperationException("The real Silero ONNX detector did not execute under NativeAOT.");
}

var elapsed = Stopwatch.GetElapsedTime(started);
if (soakWindows > 1)
    Console.WriteLine($"silero-soak-windows={soakWindows} elapsed-ms={elapsed.TotalMilliseconds:F0} " +
        $"windows-per-second={soakWindows / elapsed.TotalSeconds:F0}");

Console.WriteLine("voice-activity-aot=pass");
return 0;

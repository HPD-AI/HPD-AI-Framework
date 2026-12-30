namespace HPD.ML.LightGBM.Native;

using System.Runtime.InteropServices;

/// <summary>
/// Helper methods for LightGBM native interop: error checking and model export.
/// </summary>
internal static class NativeHelper
{
    /// <summary>Check LightGBM return code, throw with error message on failure.</summary>
    internal static void Check(int returnCode)
    {
        if (returnCode != 0)
            throw new InvalidOperationException(
                $"LightGBM error: {Marshal.PtrToStringUTF8(LightGbmApi.GetLastError())}");
    }

    /// <summary>Throws an exception that says what to do if the native library cannot be loaded.</summary>
    internal static void EnsureLibraryLoads()
    {
        try
        {
            LightGbmApi.GetLastError();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            string file = OperatingSystem.IsWindows() ? "lib_lightgbm.dll"
                : OperatingSystem.IsMacOS() ? "lib_lightgbm.dylib"
                : "lib_lightgbm.so";
            throw new DllNotFoundException(
                $"Training needs LightGBM's native library, which could not be loaded on {RuntimeInformation.RuntimeIdentifier}. " +
                "HPD-ML-LightGBM brings it for win-x64, linux-x64, linux-arm64, osx-x64 and osx-arm64. On linux-x64 and " +
                "osx-x64 it also needs the OpenMP runtime (libgomp, libomp). On any other platform, install or build LightGBM and " +
                $"put {file} next to the application. " +
                $"Scoring, saving and loading trained models work without it. The loader said: {ex.Message}", ex);
        }
    }

    /// <summary>Export the first iterations of a booster to a string. 0 means all of them.</summary>
    internal static string GetModelString(SafeBoosterHandle booster, int iterations = 0)
    {
        // First call to get required buffer size
        Check(LightGbmApi.BoosterSaveModelToString(
            booster.Handle, 0, iterations, 0, 0, out long requiredLen, nint.Zero));

        // Allocate and get model string
        var buffer = Marshal.AllocHGlobal((nint)requiredLen);
        try
        {
            Check(LightGbmApi.BoosterSaveModelToString(
                booster.Handle, 0, iterations, 0, requiredLen, out _, buffer));
            return Marshal.PtrToStringUTF8(buffer)!;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>How often the first iterations of a booster split on each feature. 0 means all of them.</summary>
    internal static double[] GetFeatureImportance(SafeBoosterHandle booster, int iterations = 0)
    {
        Check(LightGbmApi.BoosterGetNumFeature(booster.Handle, out int numFeatures));
        var result = new double[numFeatures];
        var pinned = GCHandle.Alloc(result, GCHandleType.Pinned);
        try
        {
            Check(LightGbmApi.BoosterFeatureImportance(
                booster.Handle, iterations, importanceType: 0, pinned.AddrOfPinnedObject()));
            return result;
        }
        finally { pinned.Free(); }
    }
}

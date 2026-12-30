namespace HPD.ML.Native.CodeGen;

/// <summary>One native library and the header its declarations come from.</summary>
/// <param name="Name">Its folder in Headers, and the package HPD.ML.NeuralNetworks.Name.</param>
/// <param name="Header">The header to read, under its folder.</param>
/// <param name="Traverse">The headers, under its folder, whose declarations are written.</param>
/// <param name="Target">The machine the header is read for, whatever machine the tool runs on.</param>
/// <param name="ImportName">The library the functions are imported from.</param>
internal sealed record Library(string Name, string Header, string Traverse, string Target, string ImportName)
{
    public string Folder => Name.ToLowerInvariant();

    public static readonly Library[] All =
    [
        new("Pjrt", "xla/pjrt/c/pjrt_c_api.h", "xla/pjrt/c/*.h", "x86_64-unknown-linux-gnu", "pjrt"),
        // MLX runs on Apple's Arm processors, where the header declares more (16-bit floats) than elsewhere.
        new("Mlx", "mlx/c/mlx.h", "mlx/c/*.h", "arm64-apple-macosx", "mlxc"),
        new("Mkl", "hpd_mkl.h", "*.h", "x86_64-unknown-linux-gnu", "mkl_rt"),
    ];
}

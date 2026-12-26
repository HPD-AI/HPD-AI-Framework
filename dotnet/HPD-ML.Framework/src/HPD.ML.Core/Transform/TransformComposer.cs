namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Compose transforms left-to-right.</summary>
public static class TransformComposer
{
    /// <summary>
    /// Returns a <see cref="ComposedTransform"/>, or the transform itself when there is only one.
    /// </summary>
    public static ITransform Compose(params ReadOnlySpan<ITransform> transforms)
        => transforms.Length switch
        {
            0 => throw new ArgumentException("At least one transform is required.", nameof(transforms)),
            1 => transforms[0],
            _ => new ComposedTransform(transforms.ToArray())
        };
}

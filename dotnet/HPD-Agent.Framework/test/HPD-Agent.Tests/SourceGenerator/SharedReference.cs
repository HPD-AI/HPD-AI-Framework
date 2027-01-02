using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>
/// A library that compiled sources refer to, read once for all tests. A test refers to hundreds of them, and with a copy of its own for each
/// test the suite needed more memory than some machines have.
/// </summary>
internal static class SharedReference
{
    private static readonly ConcurrentDictionary<string, Lazy<PortableExecutableReference>> Read = new(StringComparer.Ordinal);

    public static PortableExecutableReference To(string path) =>
        Read.GetOrAdd(path, static path => new(() => MetadataReference.CreateFromFile(path))).Value;
}

#nullable enable

namespace HPD.Media.Sip.Tests;

/// <summary>
/// Measures what code allocates on the current thread for the allocation gates of design 13.1. A run counts as clean when
/// one of up to five measured passes allocates nothing. Code that allocates per call allocates in every pass and fails;
/// one-off runtime work that lands inside a pass when tests run in parallel does not: a gen 2 collection lets
/// <see cref="System.Buffers.ArrayPool{T}.Shared"/> trim its cached arrays so the next rent allocates once, and tier-up
/// under load can be late. Warm-up (first-call JIT, type loading, static initialization, first rents) is the caller's job
/// before measuring.
/// </summary>
internal static class AllocationGate
{
    private const int Attempts = 5;

    /// <summary>Returns the bytes allocated by one run of <paramref name="run"/>: zero if any of the passes allocated nothing, else the last pass's.</summary>
    public static long Measure(Action run)
    {
        long allocated = 0;
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            run();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated == 0)
            {
                break;
            }
        }

        return allocated;
    }
}

#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Congestion;

/// <summary>The kind of media a sender carries; it sets whether the sender may be padded for.</summary>
public enum AllocationKind : byte
{
    /// <summary>Audio. It never asks for padding (design R8).</summary>
    Audio = 0,

    /// <summary>Video.</summary>
    Video = 1,
}

/// <summary>A sender's share priority, as W3C <c>RTCPriorityType</c>; the weights are 0.5, 1, 2 and 4.</summary>
public enum AllocationPriority : byte
{
    /// <summary>Weight 0.5.</summary>
    VeryLow = 0,

    /// <summary>Weight 1.</summary>
    Low = 1,

    /// <summary>Weight 2.</summary>
    Medium = 2,

    /// <summary>Weight 4.</summary>
    High = 3,
}

/// <summary>One encoding of a sender: its minimum, target and maximum, and whether it is active.</summary>
public readonly struct EncodingRange
{
    /// <summary>Creates a range.</summary>
    /// <param name="minBitrate">The lowest rate at which the encoding is useful, in bit/s.</param>
    /// <param name="targetBitrate">The rate the encoding is given before a later one gets anything, in bit/s.</param>
    /// <param name="maxBitrate">The highest rate the encoding uses, in bit/s.</param>
    /// <param name="active">Whether the encoding is sent.</param>
    public EncodingRange(long minBitrate, long targetBitrate, long maxBitrate, bool active = true)
    {
        MinBitrate = minBitrate;
        TargetBitrate = targetBitrate;
        MaxBitrate = maxBitrate;
        Active = active;
    }

    /// <summary>Gets the lowest useful rate, in bit/s.</summary>
    public long MinBitrate { get; }

    /// <summary>
    /// Gets the rate a sender with several encodings gives this one before the next gets any, in bit/s. Only the largest encoding that is on
    /// is given more, up to <see cref="MaxBitrate"/>. It plays no part for a sender's only encoding.
    /// </summary>
    public long TargetBitrate { get; }

    /// <summary>Gets the highest rate, in bit/s.</summary>
    public long MaxBitrate { get; }

    /// <summary>Gets a value indicating whether the encoding is sent.</summary>
    public bool Active { get; }
}

/// <summary>Identifies a sender in the allocator.</summary>
public readonly struct AllocationHandle : IEquatable<AllocationHandle>
{
    internal AllocationHandle(int id)
    {
        Id = id;
    }

    /// <summary>Gets the id, positive for a registered sender.</summary>
    public int Id { get; }

    /// <inheritdoc/>
    public bool Equals(AllocationHandle other) => Id == other.Id;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is AllocationHandle other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Id;

    /// <summary>Compares two handles.</summary>
    public static bool operator ==(AllocationHandle left, AllocationHandle right) => left.Equals(right);

    /// <summary>Compares two handles.</summary>
    public static bool operator !=(AllocationHandle left, AllocationHandle right) => !left.Equals(right);
}

/// <summary>What a sender asks the allocator for (design section 4.7).</summary>
public readonly struct AllocationConfig
{
    /// <summary>Gets the kind of media.</summary>
    public required AllocationKind Kind { get; init; }

    /// <summary>Gets the share priority. <see cref="AllocationPriority.Low"/> (W3C's default) by default.</summary>
    public AllocationPriority Priority { get; init; }

    /// <summary>Gets a value indicating whether the sender's minimum is allocated even when the target cannot pay for all minimums (audio: true).</summary>
    public bool EnforceMinimum { get; init; }

    /// <summary>Gets the rate allocated to the sender, after all minimums, before the rest is shared by priority, in bit/s. It is also the rate video may be padded up to.</summary>
    public long PriorityBitrate { get; init; }

    /// <summary>Gets a value indicating whether the sender may take surplus above its maximum, up to twice the maximum (video: true; audio: false).</summary>
    public bool Elastic { get; init; }

    /// <summary>
    /// Gets the most the sender's encodings are given together, in bit/s, or null for no limit but their maxima. It bounds the surplus of an elastic
    /// sender too.
    /// </summary>
    public long? MaxTotalBitrate { get; init; }

    /// <summary>
    /// Gets a value indicating whether the sender has nothing to send for now: the others have its share, and its encodings are as they were when it
    /// is back. Its maximum still counts in <see cref="AllocationLimits.MaxAllocatableBitrate"/>, which bounds what is believed of the network.
    /// </summary>
    public bool Idle { get; init; }

    /// <summary>
    /// Gets the encodings, the smallest first. A sender's minimum is its first active encoding's minimum; its maximum is the targets of the
    /// active encodings before the last one and the maximum of the last.
    /// </summary>
    public required ReadOnlyMemory<EncodingRange> Encodings { get; init; }

    /// <summary>
    /// Gets a value indicating whether the sender shows a screen: a larger encoding then needs 1.35 times its minimum to be turned on, and
    /// else 1.2 times (libwebrtc's hysteresis of simulcast layers).
    /// </summary>
    public bool ScreenContent { get; init; }

    /// <summary>
    /// Gets the fraction of an allocation that goes to protection (FEC, RTX), between 0 (inclusive) and 1 (exclusive). It raises the
    /// minimum a paused sender needs to resume (libwebrtc <c>MinBitrateWithHysteresis</c>).
    /// </summary>
    public double ProtectionOverhead { get; init; }
}

/// <summary>One encoding's result of an allocation.</summary>
public readonly struct EncodingAllocation
{
    /// <summary>Gets the sender.</summary>
    public AllocationHandle Handle { get; init; }

    /// <summary>Gets the encoding's index in the sender's <see cref="AllocationConfig.Encodings"/>.</summary>
    public int EncodingIndex { get; init; }

    /// <summary>Gets the allocated rate in bit/s; zero when paused.</summary>
    public long Bitrate { get; init; }

    /// <summary>Gets a value indicating whether the encoding is paused (nothing is allocated to it).</summary>
    public bool Paused { get; init; }
}

/// <summary>
/// Divides the controller's target among the senders and their encodings (libwebrtc <c>call/bitrate_allocator.cc</c>; design
/// section 4.7).
/// </summary>
/// <remarks>
/// <para>
/// Allocation rules: a target of zero pauses everything. Below the sum of the minimums (with hysteresis) it enforces minimums first,
/// then serves the priorities from high to very low: within each, the senders that were running, then paused senders whose resume
/// threshold <c>min + max(10% of min, 20 kbit/s)</c> is covered, in registration order; and it splits the remainder evenly. Otherwise every sender gets its minimum, then its priority bitrate, then the rest by
/// priority weight. Above the sum of the maximums every sender gets its maximum, and elastic senders share the surplus up to twice their
/// maximum.
/// </para>
/// <para>
/// Within a sender, the encodings get their target from the smallest up, and the first whose minimum does not fit ends it; what is left goes
/// to the largest one that is on, up to its maximum, so a sender's only encoding gets all of it. An encoding after the first active one is
/// turned on only when the rate has covered <see cref="BitrateAllocator.EnableFactor"/> times its minimum, or its target when that is less,
/// for <see cref="BitrateAllocator.EnableAfter"/> without a break, and stays on while its minimum fits. An encoding that was on when
/// <see cref="EncodingRange.Active"/> was taken from it is on again as soon as its minimum fits, when that is within
/// <see cref="BitrateAllocator.EnableAfter"/> of its return: the rate was never found to lack, and the target, which was limited by what was
/// asked for, needs a moment to follow. Later it is turned on like any other.
/// </para>
/// <para>The allocator holds one leaf lock and never calls out while holding it.</para>
/// </remarks>
public sealed class BitrateAllocator
{
    /// <summary>The most senders registered at once.</summary>
    public const int MaxSenders = 64;

    /// <summary>The most encodings per sender.</summary>
    public const int MaxEncodingsPerSender = 16;

    /// <summary>How long the rate has to cover a larger encoding before it is turned on.</summary>
    public static readonly TimeSpan EnableAfter = TimeSpan.FromSeconds(2);

    // simulcast_rate_allocator.cc:50-51: the hysteresis of a layer, camera and screen.
    private const double VideoEnableFactor = 1.2;
    private const double ScreenEnableFactor = 1.35;

    // bitrate_allocator.cc:45 (kTransmissionMaxBitrateMultiplier): elastic senders take surplus up to twice their maximum.
    private const long ElasticMultiplier = 2;

    // bitrate_allocator.cc:48-49 (kToggleFactor 0.1, kMinToggleBitrateBps 20 kbit/s): the resume threshold of a paused sender.
    private const double ToggleFactor = 0.1;
    private const long MinToggleBitrate = 20_000;

    private readonly object gate = new();
    private readonly TimeProvider time;
    private readonly ILogger? logger;
    private readonly List<Sender> senders = [];
    private int nextId = 1;
    private int lastPaused = -1;
    private AllocationLimits limits;
    private long[] allocationScratch = new long[8];
    private double[] capacityScratch = new double[8];
    private int[] orderScratch = new int[8];

    /// <summary>Initializes an allocator.</summary>
    /// <param name="time">The clock of the time a rate has to hold before a larger encoding is turned on.</param>
    /// <param name="logger">A logger for state-change events, or null.</param>
    public BitrateAllocator(TimeProvider time, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        this.time = time;
        this.logger = logger;
    }

    private sealed class Sender
    {
        public int Id;
        public AllocationConfig Config;
        public EncodingRange[] Encodings = [];
        // Whether the rate last found room for each encoding, and since when it has covered one that is not on.
        public bool[] On = [];
        public long?[] CoveredSince = [];
        // Whether an encoding was on when it was taken away and has not fitted since, and since when it is back.
        public bool[] Taken = [];
        public long?[] BackSince = [];
        public long Min;
        public long Max;
        // The maximum when it sends: an idle sender is given nothing, and may be back at any moment.
        public long Room;
        public double Weight;
        public double MediaRatio = 1.0;
        public long LastAllocated = -1;

        public long LastAllocatedOrMin => LastAllocated == -1 ? Min : LastAllocated;
    }

    /// <summary>Gets the totals the controller and the prober read.</summary>
    public AllocationLimits Limits
    {
        get
        {
            lock (gate)
            {
                return limits;
            }
        }
    }

    /// <summary>The factor on its minimum at which a larger encoding is turned on.</summary>
    /// <param name="screenContent">Whether the sender shows a screen.</param>
    public static double EnableFactor(bool screenContent) => screenContent ? ScreenEnableFactor : VideoEnableFactor;

    /// <summary>Gets the number of registered senders.</summary>
    public int SenderCount
    {
        get
        {
            lock (gate)
            {
                return senders.Count;
            }
        }
    }

    /// <summary>Gets the number of entries <see cref="Allocate"/> writes: the encodings of all registered senders.</summary>
    public int EncodingCount
    {
        get
        {
            lock (gate)
            {
                return CountEncodings();
            }
        }
    }

    /// <summary>Registers a sender.</summary>
    /// <param name="config">What the sender asks for.</param>
    /// <returns>The sender's handle.</returns>
    /// <exception cref="ArgumentException">The configuration is invalid, or the allocator is full.</exception>
    public AllocationHandle Register(in AllocationConfig config)
    {
        Validate(config);
        lock (gate)
        {
            if (senders.Count >= MaxSenders)
            {
                throw new ArgumentException($"At most {MaxSenders} senders can be registered.", nameof(config));
            }

            var sender = new Sender { Id = nextId++ };
            Apply(sender, config);
            senders.Add(sender);
            UpdateLimits();
            return new AllocationHandle(sender.Id);
        }
    }

    /// <summary>Replaces a sender's configuration. Its hysteresis state is kept while the encoding count stays.</summary>
    /// <param name="handle">The sender.</param>
    /// <param name="config">The new configuration.</param>
    /// <exception cref="ArgumentException">The handle is unknown or the configuration is invalid.</exception>
    public void Update(AllocationHandle handle, in AllocationConfig config)
    {
        Validate(config);
        lock (gate)
        {
            Sender sender = Find(handle) ?? throw new ArgumentException("The handle is not registered.", nameof(handle));
            Apply(sender, config);
            UpdateLimits();
        }
    }

    /// <summary>Removes a sender. An unknown handle is ignored.</summary>
    /// <param name="handle">The sender.</param>
    public void Unregister(AllocationHandle handle)
    {
        lock (gate)
        {
            Sender? sender = Find(handle);
            if (sender is not null)
            {
                senders.Remove(sender);
                UpdateLimits();
            }
        }
    }

    /// <summary>Divides <paramref name="target"/> among the registered senders and writes one entry per encoding, senders in registration order.</summary>
    /// <param name="target">The target rate in bit/s.</param>
    /// <param name="result">The caller's buffer, at least <see cref="EncodingCount"/> long; nothing is allocated.</param>
    /// <returns>
    /// The clock's timestamp at which the same target turns a further encoding on, or null when none waits for its time. Nothing changes by
    /// itself: the caller allocates again then.
    /// </returns>
    /// <exception cref="ArgumentException">The buffer is too small.</exception>
    public long? Allocate(long target, Span<EncodingAllocation> result) =>
        TryAllocate(target, result, out int encodingCount, out long? next)
            ? next
            : throw new ArgumentException($"The result needs {encodingCount} entries.", nameof(result));

    /// <summary>
    /// Divides <paramref name="target"/> as <see cref="Allocate"/> does, for a caller beside which senders come and go: the count and
    /// the entries are of one moment.
    /// </summary>
    /// <param name="target">The target rate in bit/s.</param>
    /// <param name="result">The caller's buffer.</param>
    /// <param name="encodingCount">The entries written, or those the buffer needs when it is too small.</param>
    /// <param name="next">The clock's timestamp at which the same target turns a further encoding on, or null.</param>
    /// <returns>False when the buffer is too small; nothing was divided then.</returns>
    public bool TryAllocate(long target, Span<EncodingAllocation> result, out int encodingCount, out long? next)
    {
        int paused;
        int senderCount;
        next = null;
        lock (gate)
        {
            encodingCount = CountEncodings();
            if (result.Length < encodingCount)
            {
                return false;
            }

            int count = senders.Count;
            senderCount = count;
            if (count == 0)
            {
                return true;
            }

            long now = time.GetTimestamp();

            EnsureScratch(count);
            Span<long> allocation = allocationScratch.AsSpan(0, count);
            AllocateSenders(Math.Max(target, 0), allocation);

            int index = 0;
            paused = 0;
            for (int i = 0; i < count; i++)
            {
                Sender sender = senders[i];
                if (sender.Config.Idle)
                {
                    for (int e = 0; e < sender.Encodings.Length; e++)
                    {
                        sender.CoveredSince[e] = null;
                        result[index++] = new EncodingAllocation { Handle = new AllocationHandle(sender.Id), EncodingIndex = e, Paused = true };
                    }

                    continue;
                }

                long total = allocation[i];
                FillEncodings(sender, total, now, time, result, ref index, out bool anyEnabled, ref next);
                sender.LastAllocated = total;
                if (total > 0)
                {
                    // libwebrtc: the media ratio of a running sender is its allocation without protection.
                    sender.MediaRatio = 1.0 - sender.Config.ProtectionOverhead;
                }

                if (!anyEnabled)
                {
                    paused++;
                }
            }

            UpdateLimits();
            if (paused == lastPaused)
            {
                paused = -1;
            }
            else
            {
                lastPaused = paused;
            }
        }

        if (paused >= 0 && logger is not null)
        {
            CongestionLog.PausedChanged(logger, paused, senderCount, target);
        }

        return true;
    }

    private static void Validate(in AllocationConfig config)
    {
        if (!Enum.IsDefined(config.Kind))
        {
            throw new ArgumentException("The kind is not defined.", "config.Kind");
        }

        if (!Enum.IsDefined(config.Priority))
        {
            throw new ArgumentException("The priority is not defined.", "config.Priority");
        }

        if (config.MaxTotalBitrate is <= 0)
        {
            throw new ArgumentException("MaxTotalBitrate must be above 0.", "config.MaxTotalBitrate");
        }

        if (config.PriorityBitrate < 0)
        {
            throw new ArgumentException("PriorityBitrate must not be negative.", "config.PriorityBitrate");
        }

        if (!(config.ProtectionOverhead >= 0.0 && config.ProtectionOverhead < 1.0))
        {
            throw new ArgumentException("ProtectionOverhead must be at least 0 and below 1.", "config.ProtectionOverhead");
        }

        ReadOnlySpan<EncodingRange> encodings = config.Encodings.Span;
        if (encodings.IsEmpty || encodings.Length > MaxEncodingsPerSender)
        {
            throw new ArgumentException($"A sender needs 1 to {MaxEncodingsPerSender} encodings.", "config.Encodings");
        }

        foreach (EncodingRange range in encodings)
        {
            if (range.MinBitrate < 0 || range.TargetBitrate < range.MinBitrate || range.MaxBitrate < range.TargetBitrate)
            {
                throw new ArgumentException("An encoding needs 0 <= MinBitrate <= TargetBitrate <= MaxBitrate.", "config.Encodings");
            }
        }
    }

    private static void Apply(Sender sender, in AllocationConfig config)
    {
        ReadOnlySpan<EncodingRange> source = config.Encodings.Span;
        bool sameShape = sender.Encodings.Length == source.Length;
        sender.Config = config with { Encodings = default };
        if (!sameShape)
        {
            sender.On = new bool[source.Length];
            sender.CoveredSince = new long?[source.Length];
            sender.Taken = new bool[source.Length];
            sender.BackSince = new long?[source.Length];
            sender.LastAllocated = -1;
        }
        else
        {
            for (int i = 0; i < source.Length; i++)
            {
                // Another minimum is another question: the time the rate covered the old one does not count.
                if (source[i].MinBitrate != sender.Encodings[i].MinBitrate)
                {
                    sender.CoveredSince[i] = null;
                }
            }
        }

        sender.Encodings = source.ToArray();

        long min = 0;
        bool haveMin = false;
        long below = 0;
        long max = 0;
        foreach (EncodingRange range in source)
        {
            if (!range.Active)
            {
                continue;
            }

            if (!haveMin)
            {
                min = range.MinBitrate;
                haveMin = true;
            }

            // Only the last one that is wanted is ever given more than its target.
            max = below + range.MaxBitrate;
            below += range.TargetBitrate;
        }

        if (config.MaxTotalBitrate is { } total && total < max)
        {
            max = total;
            min = Math.Min(min, total);
        }

        sender.Min = config.Idle ? 0 : min;
        sender.Max = config.Idle ? 0 : max;
        sender.Room = max;
        sender.Weight = config.Priority switch
        {
            AllocationPriority.VeryLow => 0.5,
            AllocationPriority.Low => 1.0,
            AllocationPriority.Medium => 2.0,
            _ => 4.0,
        };
        sender.MediaRatio = 1.0;
    }

    private Sender? Find(AllocationHandle handle)
    {
        foreach (Sender sender in senders)
        {
            if (sender.Id == handle.Id)
            {
                return sender;
            }
        }

        return null;
    }

    private int CountEncodings()
    {
        int count = 0;
        foreach (Sender sender in senders)
        {
            count += sender.Encodings.Length;
        }

        return count;
    }

    private void EnsureScratch(int count)
    {
        if (allocationScratch.Length < count)
        {
            int size = Math.Max(count, allocationScratch.Length * 2);
            allocationScratch = new long[size];
            capacityScratch = new double[size];
            orderScratch = new int[size];
        }
    }

    private static long MinWithHysteresis(Sender sender)
    {
        long min = sender.Min;
        if (sender.LastAllocatedOrMin == 0)
        {
            min += Math.Max((long)(ToggleFactor * min), MinToggleBitrate);
        }

        if (sender.MediaRatio > 0.0 && sender.MediaRatio < 1.0)
        {
            min += (long)(min * (1.0 - sender.MediaRatio));
        }

        return min;
    }

    private void AllocateSenders(long bitrate, Span<long> allocation)
    {
        allocation.Clear();
        if (bitrate == 0)
        {
            return;
        }

        long sumMin = 0;
        long sumMax = 0;
        int active = 0;
        for (int i = 0; i < senders.Count; i++)
        {
            Sender sender = senders[i];
            sumMin += sender.Min;
            sumMax += sender.Max;
            if (sender.Max > 0)
            {
                active++;
            }
        }

        if (active == 0)
        {
            return;
        }

        if (!EnoughForAll(bitrate, sumMin))
        {
            LowRateAllocation(bitrate, allocation);
        }
        else if (bitrate <= sumMax)
        {
            NormalRateAllocation(bitrate, sumMin, allocation);
        }
        else
        {
            MaxRateAllocation(bitrate, allocation);
        }
    }

    private bool EnoughForAll(long bitrate, long sumMin)
    {
        if (bitrate < sumMin)
        {
            return false;
        }

        int active = 0;
        foreach (Sender sender in senders)
        {
            if (sender.Max > 0)
            {
                active++;
            }
        }

        long extraPerSender = (bitrate - sumMin) / active;
        foreach (Sender sender in senders)
        {
            if (sender.Max > 0 && sender.Min + extraPerSender < MinWithHysteresis(sender))
            {
                return false;
            }
        }

        return true;
    }

    private void LowRateAllocation(long bitrate, Span<long> allocation)
    {
        long remaining = bitrate;
        for (int i = 0; i < senders.Count; i++)
        {
            Sender sender = senders[i];
            long allocated = sender.Max > 0 && sender.Config.EnforceMinimum ? sender.Min : 0;
            allocation[i] = allocated;
            remaining -= allocated;
        }

        // All senders of a higher priority, running or paused, before any of a lower one; within one priority the running ones
        // first, then the paused ones, in registration order (design V-S5 section 4.5). What a sender cannot resume with is
        // left for those after it, and it is asked first again with the next target, so it cannot starve.
        for (AllocationPriority priority = AllocationPriority.High; remaining > 0; priority--)
        {
            for (int i = 0; i < senders.Count; i++)
            {
                Sender sender = senders[i];
                if (sender.Config.Priority != priority || sender.Max == 0 || sender.Config.EnforceMinimum || sender.LastAllocatedOrMin == 0)
                {
                    continue;
                }

                long required = MinWithHysteresis(sender);
                if (remaining >= required)
                {
                    allocation[i] = required;
                    remaining -= required;
                }
            }

            for (int i = 0; i < senders.Count; i++)
            {
                Sender sender = senders[i];

                if (sender.Config.Priority != priority || sender.Max == 0 || sender.LastAllocatedOrMin != 0)
                {
                    continue;
                }

                long required = MinWithHysteresis(sender);
                if (remaining >= required)
                {
                    allocation[i] = required;
                    remaining -= required;
                }
            }

            if (priority == AllocationPriority.VeryLow)
            {
                break;
            }
        }

        if (remaining > 0)
        {
            DistributeEvenly(remaining, includeZero: false, elastic: false, allocation);
        }
    }

    private void NormalRateAllocation(long bitrate, long sumMin, Span<long> allocation)
    {
        Span<double> capacity = capacityScratch.AsSpan(0, senders.Count);
        for (int i = 0; i < senders.Count; i++)
        {
            Sender sender = senders[i];
            allocation[i] = sender.Min;
            capacity[i] = sender.Max - sender.Min;
        }

        bitrate -= sumMin;
        for (int i = 0; i < senders.Count; i++)
        {
            long margin = senders[i].Config.PriorityBitrate - allocation[i];
            if (margin > 0 && bitrate > 0 && senders[i].Max > 0)
            {
                long extra = Math.Min(margin, bitrate);
                allocation[i] += extra;
                capacity[i] -= extra;
                bitrate -= extra;
            }
        }

        if (bitrate > 0)
        {
            DistributeRelatively(bitrate, capacity, allocation);
        }
    }

    private void DistributeRelatively(long remaining, ReadOnlySpan<double> capacity, Span<long> allocation)
    {
        int count = senders.Count;
        Span<int> order = orderScratch.AsSpan(0, count);
        double prioritySum = 0;
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
            prioritySum += senders[i].Weight;
        }

        // Ascending by capacity per unit of priority: senders that cannot use their share are filled first (bitrate_allocator.cc:<c>DistributeBitrateRelatively</c>).
        for (int i = 1; i < count; i++)
        {
            int key = order[i];
            double keyValue = capacity[key] / senders[key].Weight;
            int j = i - 1;
            while (j >= 0 && capacity[order[j]] / senders[order[j]].Weight > keyValue)
            {
                order[j + 1] = order[j];
                j--;
            }

            order[j + 1] = key;
        }

        int position = 0;
        double remainingBitrate = remaining;
        for (; position < count; position++)
        {
            int i = order[position];
            double share = senders[i].Weight / prioritySum;
            double wanted = share * remainingBitrate;
            if (wanted < capacity[i])
            {
                break;
            }

            allocation[i] += (long)capacity[i];
            remainingBitrate -= capacity[i];
            prioritySum -= senders[i].Weight;
        }

        for (; position < count; position++)
        {
            int i = order[position];
            double fraction = senders[i].Weight / prioritySum;
            allocation[i] += (long)(fraction * remainingBitrate);
        }
    }

    private void MaxRateAllocation(long bitrate, Span<long> allocation)
    {
        for (int i = 0; i < senders.Count; i++)
        {
            allocation[i] = senders[i].Max;
            bitrate -= senders[i].Max;
        }

        DistributeEvenly(bitrate, includeZero: true, elastic: true, allocation);
    }

    /// <summary>
    /// Shares <paramref name="bitrate"/> evenly, capped per sender: at the maximum, or at twice the maximum for an elastic sender
    /// when <paramref name="elastic"/> is set (bitrate_allocator.cc:<c>DistributeBitrateEvenly</c>, review B23).
    /// </summary>
    private void DistributeEvenly(long bitrate, bool includeZero, bool elastic, Span<long> allocation)
    {
        int count = senders.Count;
        Span<int> order = orderScratch.AsSpan(0, count);
        int listed = 0;
        for (int i = 0; i < count; i++)
        {
            if (senders[i].Max > 0 && (includeZero || allocation[i] != 0))
            {
                order[listed++] = i;
            }
        }

        Span<int> list = order[..listed];
        for (int i = 1; i < list.Length; i++)
        {
            int key = list[i];
            long keyLimit = Limit(key, elastic);
            int j = i - 1;
            while (j >= 0 && Limit(list[j], elastic) > keyLimit)
            {
                list[j + 1] = list[j];
                j--;
            }

            list[j + 1] = key;
        }

        for (int position = 0; position < list.Length; position++)
        {
            int i = list[position];
            long extra = bitrate / (list.Length - position);
            long total = extra + allocation[i];
            bitrate -= extra;
            long limit = Limit(i, elastic);
            if (total > limit)
            {
                bitrate += total - limit;
                total = limit;
            }

            allocation[i] = total;
        }
    }

    private long Limit(int index, bool elastic)
    {
        Sender sender = senders[index];
        long limit = elastic && sender.Config.Elastic ? sender.Max * ElasticMultiplier : sender.Max;
        return sender.Config.MaxTotalBitrate is { } total ? Math.Min(limit, total) : limit;
    }

    private static void FillEncodings(
        Sender sender, long total, long now, TimeProvider time, Span<EncodingAllocation> result, ref int index, out bool anyEnabled, ref long? next)
    {
        var handle = new AllocationHandle(sender.Id);
        double factor = EnableFactor(sender.Config.ScreenContent);
        int start = index;
        int firstActive = -1;
        int lastActive = -1;
        int lastEnabled = -1;
        bool chain = true;
        long below = 0;
        long remaining = total;
        for (int e = 0; e < sender.Encodings.Length; e++)
        {
            EncodingRange range = sender.Encodings[e];
            long allocated = 0;
            if (!range.Active)
            {
                // What the rate said of it stands for when it is wanted again.
                sender.CoveredSince[e] = null;
                sender.BackSince[e] = null;
                sender.Taken[e] |= sender.On[e];
            }
            else
            {
                lastActive = e;
                if (firstActive < 0)
                {
                    // The first active encoding takes what the sender was given: the sender's own minimum and hysteresis decide on it.
                    firstActive = e;
                    sender.On[e] = total > 0;
                    sender.CoveredSince[e] = null;
                    sender.Taken[e] = false;
                }
                else
                {
                    UpdateOn(sender, e, total - below, factor, now, time, ref next);
                }

                // The first one that does not fit ends it.
                chain &= sender.On[e];
                if (chain)
                {
                    allocated = Math.Min(remaining, range.TargetBitrate);
                    if (allocated > 0)
                    {
                        lastEnabled = e;
                    }
                }

                below += range.TargetBitrate;
            }

            remaining -= allocated;
            result[index++] = new EncodingAllocation { Handle = handle, EncodingIndex = e, Bitrate = allocated, Paused = allocated == 0 };
        }

        anyEnabled = lastEnabled >= 0;
        if (remaining > 0 && lastEnabled >= 0)
        {
            // What is left goes to the largest one that is on, up to its maximum; what a sender has above all maximums (an elastic sender) goes
            // to it too once it is the largest wanted. A remainder that could not turn on a larger encoding is not surplus and is left unused.
            int slot = start + lastEnabled;
            long given = result[slot].Bitrate;
            long boosted = lastEnabled == lastActive ? given + remaining : Math.Min(given + remaining, sender.Encodings[lastEnabled].MaxBitrate);
            result[slot] = new EncodingAllocation { Handle = handle, EncodingIndex = lastEnabled, Bitrate = boosted, Paused = false };
        }
    }

    // Whether the rate has room for an encoding after the first: its minimum while it is on, and to be turned on the hysteresis, for a time.
    private static void UpdateOn(Sender sender, int encoding, long available, double factor, long now, TimeProvider time, ref long? next)
    {
        EncodingRange range = sender.Encodings[encoding];
        if (sender.Taken[encoding])
        {
            long back = sender.BackSince[encoding] ??= now;
            bool fits = available >= range.MinBitrate && available > 0;
            sender.On[encoding] = fits;
            if (fits || time.GetElapsedTime(back, now) >= EnableAfter)
            {
                sender.Taken[encoding] = false;
                sender.BackSince[encoding] = null;
            }

            return;
        }

        if (sender.On[encoding])
        {
            sender.On[encoding] = available >= range.MinBitrate && available > 0;
            return;
        }

        long needed = Math.Min((long)(range.MinBitrate * factor), range.TargetBitrate);
        if (available < needed || available <= 0)
        {
            sender.CoveredSince[encoding] = null;
            return;
        }

        long since = sender.CoveredSince[encoding] ??= now;
        if (time.GetElapsedTime(since, now) >= EnableAfter)
        {
            sender.On[encoding] = true;
            sender.CoveredSince[encoding] = null;
            return;
        }

        long due = since + (long)((Int128)EnableAfter.Ticks * time.TimestampFrequency / TimeSpan.TicksPerSecond);
        next = next is { } earlier ? Math.Min(earlier, due) : due;
    }

    // The rate that makes a sender of several encodings able to turn its largest one on: the targets below it and what it needs to be turned
    // on (video_send_stream_impl.cc:CalculateMaxPadBitrateBps).
    private static long LayerPadding(Sender sender)
    {
        int last = -1;
        long below = 0;
        int count = 0;
        for (int i = 0; i < sender.Encodings.Length; i++)
        {
            if (!sender.Encodings[i].Active)
            {
                continue;
            }

            if (last >= 0)
            {
                below += sender.Encodings[last].TargetBitrate;
            }

            last = i;
            count++;
        }

        if (count < 2)
        {
            return 0;
        }

        EncodingRange top = sender.Encodings[last];
        long padding = below + Math.Min((long)(top.MinBitrate * EnableFactor(sender.Config.ScreenContent)), top.TargetBitrate);
        return sender.Config.MaxTotalBitrate is { } total ? Math.Min(padding, total) : padding;
    }

    private void UpdateLimits()
    {
        long minAllocatable = 0;
        long maxAllocatable = 0;
        long maxPadding = 0;
        foreach (Sender sender in senders)
        {
            maxAllocatable += sender.Room;
            if (sender.Max == 0)
            {
                continue;
            }

            long padding = sender.Config.Kind == AllocationKind.Video ? Math.Max(sender.Config.PriorityBitrate, LayerPadding(sender)) : 0;
            if (sender.Config.EnforceMinimum)
            {
                minAllocatable += sender.Min;
            }
            else if (sender.LastAllocated == 0 && sender.Config.Kind == AllocationKind.Video)
            {
                padding = Math.Max(MinWithHysteresis(sender), padding);
            }

            maxPadding += padding;
        }

        limits = new AllocationLimits
        {
            MinAllocatableBitrate = minAllocatable,
            MaxAllocatableBitrate = maxAllocatable,
            MaxPaddingBitrate = maxPadding,
        };
    }
}

#nullable enable

using System.Runtime.CompilerServices;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// What one RTP packet says of its frame in the dependency descriptor header extension (RTP Payload Format For AV1, appendix A):
/// which frame it is, its layers, and the frames it refers to. It is for any codec.
/// </summary>
public readonly record struct RtpDependencyDescriptor
{
    /// <summary>The length of a descriptor that says no more than its template, in bytes.</summary>
    public const int ShortLength = 3;

    /// <summary>Gets a value indicating whether the packet is the first of its frame.</summary>
    public bool StartOfFrame { get; init; }

    /// <summary>Gets a value indicating whether the packet is the last of its frame.</summary>
    public bool EndOfFrame { get; init; }

    /// <summary>Gets the number of the frame. It goes up by one for each frame sent, and wraps after 65535.</summary>
    public ushort FrameNumber { get; init; }

    /// <summary>Gets the spatial layer of the frame.</summary>
    public int SpatialId { get; init; }

    /// <summary>Gets the temporal layer of the frame.</summary>
    public int TemporalId { get; init; }

    /// <summary>Gets how many frames back each frame is that this one refers to.</summary>
    public RtpFrameDistances References { get; init; }

    /// <summary>Gets the structure the packet brings, which holds from its frame on; only the first packet of a keyframe has one.</summary>
    public RtpFrameDependencyStructure? AttachedStructure { get; init; }

    /// <summary>
    /// Gets which decode targets can still be decoded, one bit each with the lowest bit for the first, when the packet says so. A
    /// packet with a structure and no word of it means all.
    /// </summary>
    public uint? ActiveDecodeTargets { get; init; }

    /// <summary>Gets the widest picture of the frame's spatial layer, or zero when the structure does not say.</summary>
    public int Width { get; init; }

    /// <summary>Gets the highest picture of the frame's spatial layer, or zero when the structure does not say.</summary>
    public int Height { get; init; }

    /// <summary>
    /// Reads a descriptor. A packet of a frame whose structure was not received cannot be read: its repetition, or the next
    /// keyframe, brings one.
    /// </summary>
    /// <param name="extension">The bytes of the header extension.</param>
    /// <param name="current">The structure in force, or null before the first.</param>
    /// <param name="descriptor">What the packet says.</param>
    /// <returns>False when the bytes are malformed, or name a template that the structure does not have.</returns>
    public static bool TryRead(ReadOnlySpan<byte> extension, RtpFrameDependencyStructure? current, out RtpDependencyDescriptor descriptor)
    {
        descriptor = default;
        if (extension.Length < ShortLength)
        {
            return false;
        }

        var bits = new BitReader(extension);
        bool start = bits.ReadFlag();
        bool end = bits.ReadFlag();
        int template = bits.Read(6);
        ushort number = (ushort)bits.Read(16);

        RtpFrameDependencyStructure? attached = null;
        uint? active = null;
        bool customTargets = false;
        bool customReferences = false;
        if (extension.Length > ShortLength)
        {
            bool hasStructure = bits.ReadFlag();
            bool hasActive = bits.ReadFlag();
            customTargets = bits.ReadFlag();
            customReferences = bits.ReadFlag();

            // The chains of the frame are not read: whether a frame can be decoded follows from its references.
            bits.ReadFlag();
            if (hasStructure && (!start || !RtpFrameDependencyStructure.TryRead(ref bits, out attached)))
            {
                return false;
            }

            current = attached ?? current;
            if (hasActive)
            {
                if (current is null)
                {
                    return false;
                }

                active = bits.ReadUnsigned(current.DecodeTargetCount);
            }
        }

        if (current is null || !current.TryGetTemplate(template, out RtpFrameDependencyTemplate? chosen))
        {
            return false;
        }

        if (customTargets)
        {
            bits.Skip(2 * current.DecodeTargetCount);
        }

        RtpFrameDistances references = chosen.References;
        if (customReferences)
        {
            references = default;
            for (int size = bits.Read(2); size != 0; size = bits.Read(2))
            {
                if (!references.TryAdd(bits.Read(4 * size) + 1, out references))
                {
                    return false;
                }
            }
        }

        if (bits.Overrun)
        {
            return false;
        }

        (int width, int height) = current.ResolutionOf(chosen.SpatialId);
        descriptor = new RtpDependencyDescriptor
        {
            StartOfFrame = start,
            EndOfFrame = end,
            FrameNumber = number,
            SpatialId = chosen.SpatialId,
            TemporalId = chosen.TemporalId,
            References = references,
            AttachedStructure = attached,
            ActiveDecodeTargets = active,
            Width = width,
            Height = height,
        };
        return true;
    }
}

/// <summary>Up to eight distances in frames, inline.</summary>
public readonly record struct RtpFrameDistances
{
    /// <summary>The most distances: a frame of AV1 has seven references, and one layer below it.</summary>
    public const int Capacity = 8;

    // Twelve bits are the widest a descriptor has for one (appendix A.8.2), plus one.
    private readonly UInt128 packed;

    /// <summary>Initializes the distances.</summary>
    /// <param name="distances">Each from 1 to 4096.</param>
    public RtpFrameDistances(params ReadOnlySpan<int> distances)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(distances.Length, Capacity, nameof(distances));
        foreach (int distance in distances)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(distance, 1, nameof(distances));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(distance, 4096, nameof(distances));
            packed |= (UInt128)(uint)distance << (16 * Count++);
        }
    }

    private RtpFrameDistances(UInt128 packed, int count)
    {
        this.packed = packed;
        Count = count;
    }

    /// <summary>Gets the number of distances.</summary>
    public int Count { get; }

    /// <summary>Gets one distance.</summary>
    /// <param name="index">Its index, below <see cref="Count"/>.</param>
    public int this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
            return (int)(ushort)(packed >> (16 * index));
        }
    }

    internal bool TryAdd(int distance, out RtpFrameDistances result)
    {
        result = Count < Capacity ? new RtpFrameDistances(packed | ((UInt128)(uint)distance << (16 * Count)), Count + 1) : default;
        return Count < Capacity;
    }
}

/// <summary>What a frame has to do with a decode target (appendix A, table A.1).</summary>
public enum RtpDecodeTargetIndication
{
    /// <summary>The frame is not of the target.</summary>
    NotPresent = 0,

    /// <summary>No later frame of the target refers to it.</summary>
    Discardable = 1,

    /// <summary>A receiver that decodes the frame can go on with the target from there.</summary>
    Switch = 2,

    /// <summary>It is of the target and neither of the others.</summary>
    Required = 3
}

/// <summary>What frames of one kind have in common (appendix A.8.1).</summary>
public sealed record RtpFrameDependencyTemplate
{
    /// <summary>Gets the spatial layer.</summary>
    public int SpatialId { get; init; }

    /// <summary>Gets the temporal layer.</summary>
    public int TemporalId { get; init; }

    /// <summary>Gets what the frame has to do with each decode target.</summary>
    public required IReadOnlyList<RtpDecodeTargetIndication> Indications { get; init; }

    /// <summary>Gets how many frames back each frame is that it refers to; at most 16 each.</summary>
    public RtpFrameDistances References { get; init; }

    /// <summary>Gets how many frames back the last frame of each chain is, at most 15; zero for none.</summary>
    public IReadOnlyList<int> ChainDistances { get; init; } = [];
}

/// <summary>
/// The structure that the packets of a stream refer to until the next one: the kinds of frames there are, and the pictures a
/// receiver can choose to decode (appendix A.8).
/// </summary>
public sealed class RtpFrameDependencyStructure
{
    /// <summary>The most templates: the id has six bits.</summary>
    public const int MaxTemplates = 64;

    /// <summary>The most decode targets.</summary>
    public const int MaxDecodeTargets = 32;

    private const int MaxSpatialLayers = 8;
    private const int MaxTemporalLayers = 8;

    private readonly RtpFrameDependencyTemplate[] templates;
    private readonly (int Width, int Height)[] resolutions;

    /// <summary>Initializes a structure.</summary>
    /// <param name="templateIdOffset">The id of the first template, from 0 to 63.</param>
    /// <param name="decodeTargetCount">The decode targets, 1 to 32.</param>
    /// <param name="templates">The templates, by spatial and then by temporal layer, both going up without a gap from 0.</param>
    /// <param name="protectedBy">The chain that protects each decode target, or nothing without chains.</param>
    /// <param name="resolutions">The largest picture of each spatial layer, or nothing when it is not said.</param>
    /// <exception cref="ArgumentException">The parts do not fit together.</exception>
    public RtpFrameDependencyStructure(
        int templateIdOffset,
        int decodeTargetCount,
        IReadOnlyList<RtpFrameDependencyTemplate> templates,
        IReadOnlyList<int> protectedBy,
        IReadOnlyList<(int Width, int Height)> resolutions)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(protectedBy);
        ArgumentNullException.ThrowIfNull(resolutions);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)templateIdOffset, (uint)MaxTemplates, nameof(templateIdOffset));
        ArgumentOutOfRangeException.ThrowIfLessThan(decodeTargetCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decodeTargetCount, MaxDecodeTargets);
        if (templates.Count is < 1 or > MaxTemplates || (protectedBy.Count != 0 && protectedBy.Count != decodeTargetCount))
        {
            throw new ArgumentException("A structure has 1 to 64 templates, and a chain for each decode target or none.", nameof(templates));
        }

        ChainCount = 0;
        foreach (int chain in protectedBy)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(chain, nameof(protectedBy));
            ChainCount = Math.Max(ChainCount, chain + 1);
        }

        int spatial = 0;
        int temporal = 0;
        for (int i = 0; i < templates.Count; i++)
        {
            RtpFrameDependencyTemplate template = templates[i];
            bool follows = (template.SpatialId == spatial && (template.TemporalId == temporal || (i > 0 && template.TemporalId == temporal + 1))) ||
                (i > 0 && template.SpatialId == spatial + 1 && template.TemporalId == 0);
            if (!follows || template.Indications.Count != decodeTargetCount || template.ChainDistances.Count != ChainCount || ChainCount > decodeTargetCount)
            {
                throw new ArgumentException($"The template {i} is out of order, or has not one value for each decode target and chain.", nameof(templates));
            }

            spatial = template.SpatialId;
            temporal = template.TemporalId;
        }

        if (resolutions.Count != 0 && resolutions.Count != spatial + 1)
        {
            throw new ArgumentException("A structure has a resolution for each spatial layer or none.", nameof(resolutions));
        }

        TemplateIdOffset = templateIdOffset;
        DecodeTargetCount = decodeTargetCount;
        this.templates = [.. templates];
        ProtectedBy = [.. protectedBy];
        this.resolutions = [.. resolutions];
    }

    /// <summary>Gets the id of the first template.</summary>
    public int TemplateIdOffset { get; }

    /// <summary>Gets the number of decode targets.</summary>
    public int DecodeTargetCount { get; }

    /// <summary>Gets the number of chains.</summary>
    public int ChainCount { get; }

    /// <summary>Gets the chain that protects each decode target; nothing without chains.</summary>
    public IReadOnlyList<int> ProtectedBy { get; }

    /// <summary>Gets the templates.</summary>
    public IReadOnlyList<RtpFrameDependencyTemplate> Templates => templates;

    /// <summary>Gets the largest picture of each spatial layer; nothing when it is not said.</summary>
    public IReadOnlyList<(int Width, int Height)> Resolutions => resolutions;

    /// <summary>Gets the highest spatial layer.</summary>
    public int MaxSpatialId => templates[^1].SpatialId;

    internal bool TryGetTemplate(int id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RtpFrameDependencyTemplate? template)
    {
        int index = (id + MaxTemplates - TemplateIdOffset) % MaxTemplates;
        template = index < templates.Length ? templates[index] : null;
        return template is not null;
    }

    internal (int Width, int Height) ResolutionOf(int spatialId) => resolutions.Length == 0 ? default : resolutions[spatialId];

    internal static bool TryRead(ref BitReader bits, out RtpFrameDependencyStructure? structure)
    {
        structure = null;
        int offset = bits.Read(6);
        int targets = bits.Read(5) + 1;
        Span<(byte Spatial, byte Temporal)> layers = stackalloc (byte, byte)[MaxTemplates];
        int count = 0;
        int spatial = 0;
        int temporal = 0;
        for (int next = 0; next != 3;)
        {
            if (count == MaxTemplates || spatial >= MaxSpatialLayers || temporal >= MaxTemporalLayers || bits.Overrun)
            {
                return false;
            }

            layers[count++] = ((byte)spatial, (byte)temporal);
            next = bits.Read(2);
            temporal = next == 1 ? temporal + 1 : next == 2 ? 0 : temporal;
            spatial += next == 2 ? 1 : 0;
        }

        // What follows is at least two bits for each template and target: checked before anything is made for it.
        if (bits.Remaining < 2 * count * targets)
        {
            return false;
        }

        var indications = new RtpDecodeTargetIndication[count][];
        for (int i = 0; i < count; i++)
        {
            indications[i] = new RtpDecodeTargetIndication[targets];
            for (int target = 0; target < targets; target++)
            {
                indications[i][target] = (RtpDecodeTargetIndication)bits.Read(2);
            }
        }

        var references = new RtpFrameDistances[count];
        for (int i = 0; i < count; i++)
        {
            while (bits.ReadFlag())
            {
                if (!references[i].TryAdd(bits.Read(4) + 1, out references[i]))
                {
                    return false;
                }
            }
        }

        int chains = bits.ReadNonSymmetric(targets + 1);
        int[] protectedBy = new int[chains == 0 ? 0 : targets];
        for (int target = 0; target < protectedBy.Length; target++)
        {
            protectedBy[target] = bits.ReadNonSymmetric(chains);
        }

        var templates = new RtpFrameDependencyTemplate[count];
        for (int i = 0; i < count; i++)
        {
            int[] distances = new int[chains];
            for (int chain = 0; chain < chains; chain++)
            {
                distances[chain] = bits.Read(4);
            }

            templates[i] = new RtpFrameDependencyTemplate
            {
                SpatialId = layers[i].Spatial,
                TemporalId = layers[i].Temporal,
                Indications = indications[i],
                References = references[i],
                ChainDistances = distances,
            };
        }

        (int, int)[] resolutions = [];
        if (bits.ReadFlag())
        {
            resolutions = new (int, int)[layers[count - 1].Spatial + 1];
            for (int i = 0; i < resolutions.Length; i++)
            {
                resolutions[i] = (bits.Read(16) + 1, bits.Read(16) + 1);
            }
        }

        if (bits.Overrun)
        {
            return false;
        }

        structure = new RtpFrameDependencyStructure(offset, targets, chains, templates, protectedBy, resolutions);
        return true;
    }

    // A structure that was read: a chain that protects nothing counts too, and the order is that of the syntax.
    private RtpFrameDependencyStructure(
        int offset, int targets, int chains, RtpFrameDependencyTemplate[] templates, int[] protectedBy, (int Width, int Height)[] resolutions)
    {
        TemplateIdOffset = offset;
        DecodeTargetCount = targets;
        ChainCount = chains;
        ProtectedBy = protectedBy;
        this.templates = templates;
        this.resolutions = resolutions;
    }

    internal void Write(ref BitWriter bits)
    {
        bits.Write(TemplateIdOffset, 6);
        bits.Write(DecodeTargetCount - 1, 5);
        for (int i = 0; i < templates.Length; i++)
        {
            bits.Write(
                i == templates.Length - 1 ? 3
                : templates[i + 1].SpatialId != templates[i].SpatialId ? 2
                : templates[i + 1].TemporalId != templates[i].TemporalId ? 1 : 0,
                2);
        }

        foreach (RtpFrameDependencyTemplate template in templates)
        {
            for (int target = 0; target < DecodeTargetCount; target++)
            {
                bits.Write((int)template.Indications[target], 2);
            }
        }

        foreach (RtpFrameDependencyTemplate template in templates)
        {
            for (int i = 0; i < template.References.Count; i++)
            {
                bits.Write(1, 1);
                bits.Write(template.References[i] - 1, 4);
            }

            bits.Write(0, 1);
        }

        bits.WriteNonSymmetric(DecodeTargetCount + 1, ChainCount);
        if (ChainCount > 0)
        {
            for (int target = 0; target < DecodeTargetCount; target++)
            {
                bits.WriteNonSymmetric(ChainCount, ProtectedBy[target]);
            }

            foreach (RtpFrameDependencyTemplate template in templates)
            {
                for (int chain = 0; chain < ChainCount; chain++)
                {
                    bits.Write(template.ChainDistances[chain], 4);
                }
            }
        }

        bits.Write(resolutions.Length > 0 ? 1 : 0, 1);
        foreach ((int width, int height) in resolutions)
        {
            bits.Write(width - 1, 16);
            bits.Write(height - 1, 16);
        }
    }
}

// Reads bits from the highest of each byte down. Past the end it gives zeros and says so.
internal ref struct BitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> data = data;
    private int position;

    public readonly int Remaining => Math.Max(0, (data.Length * 8) - position);

    public readonly bool Overrun => position > data.Length * 8;

    public bool ReadFlag() => Read(1) != 0;

    public int Read(int count) => (int)ReadUnsigned(count);

    public uint ReadUnsigned(int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++, position++)
        {
            int at = position >> 3;
            uint bit = at < data.Length ? (uint)(data[at] >> (7 - (position & 7))) & 1 : 0;
            value = (value << 1) | bit;
        }

        return value;
    }

    public void Skip(int count) => position += count;

    // ns(n): values below 2^w - n take one bit less than the others.
    public int ReadNonSymmetric(int count)
    {
        int width = 32 - int.LeadingZeroCount(count);
        int shorter = (1 << width) - count;
        int value = Read(width - 1);
        return value < shorter ? value : (value << 1) - shorter + Read(1);
    }
}

// Writes bits from the highest of each byte down, into memory that is zero and large enough.
internal ref struct BitWriter(Span<byte> data)
{
    private readonly Span<byte> data = data;

    public int Position { get; private set; }

    public readonly int Length => (Position + 7) >> 3;

    public void Write(int value, int count)
    {
        for (int i = count - 1; i >= 0; i--, Position++)
        {
            data[Position >> 3] |= (byte)(((value >> i) & 1) << (7 - (Position & 7)));
        }
    }

    public void WriteNonSymmetric(int count, int value)
    {
        int width = 32 - int.LeadingZeroCount(count);
        int shorter = (1 << width) - count;
        if (value < shorter)
        {
            Write(value, width - 1);
        }
        else
        {
            Write(value + shorter, width);
        }
    }
}

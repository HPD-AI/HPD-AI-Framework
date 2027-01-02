#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Writes the dependency descriptor of a stream with one spatial layer (RTP Payload Format For AV1, appendix A), in the order of
/// temporal layers of <see cref="VideoTemporalPattern"/>. One instance serves one sending stream. It is not safe for concurrent
/// use.
/// </summary>
/// <remarks>
/// The base layer is the one chain, and protects every decode target. A frame that the templates do not describe, as an encoder of
/// another order may make, has its references written out.
/// </remarks>
public sealed class RtpDependencyDescriptorWriter
{
    /// <summary>The longest descriptor this writes, with a structure.</summary>
    public const int MaxLength = 32;

    private readonly byte[] frame = new byte[MaxLength];
    private RtpFrameDependencyStructure? structure;
    private ushort number = (ushort)Random.Shared.Next(0x10000);
    private int sinceBase;
    private int nextOffset;
    private int structureLength;
    private int plainLength;

    /// <summary>Starts a frame: what its packets will say is made once.</summary>
    /// <param name="next">The encoded frame, with its dependencies, its layers and its size.</param>
    /// <returns>False, with nothing changed, for a frame that no structure is in force for, or that cannot be described.</returns>
    public bool TryBegin(in EncodedVideoFrame next)
    {
        if (next.Dependencies is not { } dependencies || next.Layers.TemporalId >= dependencies.TemporalLayers || next.Layers.SpatialId != 0)
        {
            return false;
        }

        bool key = next.IsKeyFrame;
        if (!key && (structure is null || structure.DecodeTargetCount != dependencies.TemporalLayers || dependencies.ReferenceCount == 0))
        {
            return false;
        }

        var references = default(RtpFrameDistances);
        for (int i = 0; i < dependencies.ReferenceCount; i++)
        {
            if (dependencies.GetReference(i) > 4096 || !references.TryAdd(dependencies.GetReference(i), out references))
            {
                return false;
            }
        }

        if (key)
        {
            structure = Create(dependencies.TemporalLayers, nextOffset, next.Width, next.Height);

            // The ids of two structures in a row do not overlap, so that a packet is never read with the wrong one.
            nextOffset = (nextOffset + structure.Templates.Count) % RtpFrameDependencyStructure.MaxTemplates;
            references = default;
        }

        number++;
        int chain = key ? 0 : sinceBase;
        int template = Find(next.Layers.TemporalId, references, chain, out bool exact);
        Span<byte> written = frame;
        written.Clear();
        var bits = new BitWriter(written);
        bits.Write(0, 2);
        bits.Write((structure!.TemplateIdOffset + template) % RtpFrameDependencyStructure.MaxTemplates, 6);
        bits.Write(number, 16);
        plainLength = bits.Length;
        structureLength = 0;
        if (key)
        {
            // Every packet of the frame but the first is a short one.
            bits.Write(0b10000, 5);
            structure.Write(ref bits);
            structureLength = bits.Length;
        }
        else if (!exact)
        {
            bits.Write(0b00011, 5);
            for (int i = 0; i < references.Count; i++)
            {
                int distance = references[i] - 1;
                int size = distance < 16 ? 1 : distance < 256 ? 2 : 3;
                bits.Write(size, 2);
                bits.Write(distance, 4 * size);
            }

            bits.Write(0, 2);
            bits.Write(Math.Min(chain, 255), 8);
            plainLength = bits.Length;
        }

        sinceBase = key || next.Layers.TemporalId == 0 ? 1 : sinceBase + 1;
        return true;
    }

    /// <summary>Gets the length of what a packet of the frame says.</summary>
    /// <param name="first">Whether it is the first packet of the frame.</param>
    public int LengthOf(bool first) => first && structureLength > 0 ? structureLength : plainLength;

    /// <summary>Writes what a packet of the frame says.</summary>
    /// <param name="first">Whether it is the first packet of the frame.</param>
    /// <param name="last">Whether it is the last packet of the frame.</param>
    /// <param name="destination">Receives <see cref="LengthOf"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public int Write(bool first, bool last, Span<byte> destination)
    {
        int length = LengthOf(first);
        frame.AsSpan(0, length).CopyTo(destination);
        destination[0] |= (byte)((first ? 0x80 : 0) | (last ? 0x40 : 0));
        return length;
    }

    private static RtpFrameDependencyStructure Create(int layers, int offset, int width, int height)
    {
        var templates = new List<RtpFrameDependencyTemplate> { Template(layers, 0, 0, 0), Template(layers, 0, 1 << (layers - 1), 1 << (layers - 1)) };
        if (layers == 3)
        {
            templates.Add(Template(layers, 1, 2, 2));
        }

        if (layers > 1)
        {
            templates.Add(Template(layers, layers - 1, 1, 1));
        }

        if (layers == 3)
        {
            templates.Add(Template(layers, 2, 1, 3));
        }

        return new RtpFrameDependencyStructure(offset, layers, templates, new int[layers], width > 0 && height > 0 ? [(width, height)] : []);
    }

    // The decode targets go from every frame down to the base alone.
    private static RtpFrameDependencyTemplate Template(int layers, int temporal, int reference, int chain)
    {
        var indications = new RtpDecodeTargetIndication[layers];
        for (int target = 0; target < layers; target++)
        {
            int top = layers - 1 - target;
            indications[target] = temporal > top ? RtpDecodeTargetIndication.NotPresent
                : temporal == top && temporal > 0 ? RtpDecodeTargetIndication.Discardable
                : RtpDecodeTargetIndication.Switch;
        }

        return new RtpFrameDependencyTemplate
        {
            TemporalId = temporal,
            Indications = indications,
            References = reference == 0 ? default : new RtpFrameDistances(reference),
            ChainDistances = [chain],
        };
    }

    private int Find(int temporal, RtpFrameDistances references, int chain, out bool exact)
    {
        int similar = 0;
        IReadOnlyList<RtpFrameDependencyTemplate> templates = structure!.Templates;
        for (int i = 0; i < templates.Count; i++)
        {
            RtpFrameDependencyTemplate template = templates[i];
            if (template.TemporalId != temporal)
            {
                continue;
            }

            similar = i;
            if (template.References == references && template.ChainDistances[0] == chain)
            {
                exact = true;
                return i;
            }
        }

        exact = false;
        return similar;
    }
}

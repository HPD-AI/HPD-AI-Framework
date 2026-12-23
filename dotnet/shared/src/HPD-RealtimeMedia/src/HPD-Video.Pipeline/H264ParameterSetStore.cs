#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline;

/// <summary>
/// The H.264 parameter sets of a stream by identifier, each with the sequence number it was first seen at, so that a frame
/// gets the sets that were current where it was sent. A set that arrived in the stream replaces one of the description with
/// the same identifier.
/// </summary>
internal sealed class H264ParameterSetStore
{
    public const int SpsIdCount = 32;
    public const int PpsIdCount = 256;

    // A set longer than the sprop sets of a whole description may be (VideoSdpParameters.MaxParameterSetBytes) is not one.
    public const int MaxSetBytes = 4096;

    // Versions of one identifier: the current one and those that frames still waiting for repair may need.
    private const int Versions = 4;

    // The sets of the description are older than every packet.
    private const long FromDescription = long.MinValue;

    private readonly Entry[]?[] sequenceSets = new Entry[]?[SpsIdCount];
    private readonly Entry[]?[] pictureSets = new Entry[]?[PpsIdCount];

    public H264ParameterSetStore(IReadOnlyList<ReadOnlyMemory<byte>> descriptionSets)
    {
        foreach (ReadOnlyMemory<byte> set in descriptionSets)
        {
            Add(set.Span, FromDescription);
        }
    }

    /// <summary>
    /// Gets a value indicating whether the stream has carried a parameter set. From then on a stored set is current only
    /// while nothing was lost since it arrived.
    /// </summary>
    public bool CarriedInBand { get; private set; }

    /// <summary>The stream restarted: only the sets of the description stay.</summary>
    public void Reset()
    {
        CarriedInBand = false;
        Forget(sequenceSets);
        Forget(pictureSets);
    }

    /// <summary>A set, or a part of one, arrived in the stream.</summary>
    public void NoteInBand() => CarriedInBand = true;

    /// <summary>Remembers a parameter set NAL unit, header byte first. Anything else, and a set that cannot be read, is ignored.</summary>
    public void Add(ReadOnlySpan<byte> unit, long sequenceNumber)
    {
        if (unit.IsEmpty || unit.Length > MaxSetBytes)
        {
            return;
        }

        H264NalUnitType type = H264NalHeader.Parse(unit[0]).Type;
        CarriedInBand |= sequenceNumber != FromDescription && type is H264NalUnitType.Sps or H264NalUnitType.Pps;
        switch (type)
        {
            case H264NalUnitType.Sps when H264Sps.TryParse(unit, out H264Sps sps) && (uint)sps.Id < SpsIdCount:
                Add(sequenceSets[sps.Id] ??= NewEntries(), unit, sequenceNumber, 0, sps.Width, sps.Height);
                break;

            case H264NalUnitType.Pps when H264Pps.TryParse(unit, out H264Pps pps):
                Add(pictureSets[pps.Id] ??= NewEntries(), unit, sequenceNumber, pps.SpsId, 0, 0);
                break;
        }
    }

    /// <summary>
    /// The set of an identifier that was current at <paramref name="before"/>, and where it arrived: the newest packet before
    /// that number known to carry it. A set of the description that the stream never carried arrived before everything.
    /// </summary>
    public bool TryGetSps(int id, long before, out ReadOnlySpan<byte> unit, out int width, out int height, out long arrived)
    {
        if (Find(sequenceSets[id], before) is { } entry)
        {
            unit = entry.Unit.AsSpan(0, entry.Length);
            width = entry.Width;
            height = entry.Height;
            arrived = Arrived(entry, before);
            return true;
        }

        unit = default;
        width = 0;
        height = 0;
        arrived = 0;
        return false;
    }

    public bool TryGetPps(int id, long before, out ReadOnlySpan<byte> unit, out int spsId, out long arrived)
    {
        if (Find(pictureSets[id], before) is { } entry)
        {
            unit = entry.Unit.AsSpan(0, entry.Length);
            spsId = entry.SpsId;
            arrived = Arrived(entry, before);
            return true;
        }

        unit = default;
        spsId = 0;
        arrived = 0;
        return false;
    }

    // A repeat seen only after the frame says nothing about it: then the first arrival counts.
    private static long Arrived(Entry entry, long before) => entry.Seen < before ? entry.Seen : entry.From;

    private static Entry[] NewEntries()
    {
        var entries = new Entry[Versions];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = new Entry();
        }

        return entries;
    }

    private static Entry? Find(Entry[]? entries, long before)
    {
        Entry? found = null;
        if (entries is not null)
        {
            foreach (Entry entry in entries)
            {
                if (entry.Used && (entry.From < before) && (found is null || entry.From > found.From))
                {
                    found = entry;
                }
            }
        }

        return found;
    }

    private static void Add(Entry[] entries, ReadOnlySpan<byte> unit, long from, int spsId, int width, int height)
    {
        // The version current at this number, and the one that follows it.
        Entry? current = null;
        Entry? next = null;
        Entry? free = null;
        foreach (Entry entry in entries)
        {
            if (!entry.Used)
            {
                free ??= entry;
            }
            else if (entry.From <= from)
            {
                if (current is null || entry.From > current.From)
                {
                    current = entry;
                }
            }
            else if (next is null || entry.From < next.From)
            {
                next = entry;
            }
        }

        if (current is not null && unit.SequenceEqual(current.Unit.AsSpan(0, current.Length)))
        {
            current.Seen = Math.Max(current.Seen, from);
            return;
        }

        // Of two sets at one number the later one counts.
        if (current is not null && current.From == from)
        {
            free = current;
        }
        else if (next is not null && unit.SequenceEqual(next.Unit.AsSpan(0, next.Length)))
        {
            next.From = from;
            return;
        }

        if (free is null)
        {
            foreach (Entry entry in entries)
            {
                if (free is null || entry.From < free.From)
                {
                    free = entry;
                }
            }

            // Older than every version kept: there is no room, and no frame that waits needs it.
            if (from < free!.From)
            {
                return;
            }
        }

        if (free.Unit.Length < unit.Length)
        {
            free.Unit = new byte[unit.Length];
        }

        unit.CopyTo(free.Unit);
        free.Length = unit.Length;
        free.From = from;
        free.Seen = from;
        free.SpsId = spsId;
        free.Width = width;
        free.Height = height;
        free.Used = true;
    }

    private static void Forget(Entry[]?[] sets)
    {
        foreach (Entry[]? entries in sets)
        {
            if (entries is null)
            {
                continue;
            }

            foreach (Entry entry in entries)
            {
                entry.Used &= entry.From == FromDescription;
                entry.Seen = entry.From;
            }
        }
    }

    private sealed class Entry
    {
        public byte[] Unit = [];
        public int Length;
        public long From;
        public long Seen;
        public int SpsId;
        public int Width;
        public int Height;
        public bool Used;
    }
}

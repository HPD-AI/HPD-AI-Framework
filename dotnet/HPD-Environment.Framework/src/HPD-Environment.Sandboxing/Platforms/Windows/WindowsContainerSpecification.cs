namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Buffers.Binary;
using System.Text;

/// <summary>
/// What Windows is told about a container: a FlatBuffer in the layout that Microsoft publishes as <c>ProcessSecurityEnvironment.fbs</c>
/// (github.com/microsoft/mxc, external/windows-sdk), in its version 1.1. Only the fields that are used here, and always in this order.
/// </summary>
internal static class WindowsContainerSpecification
{
    /// <summary>Everything that a job can keep from programs: other windows, the clipboard, input for others, the screen's settings.</summary>
    internal const ulong Separate = 0x2FF;

    /// <summary>A container without a network, which its programs still have among themselves.</summary>
    public static byte[] Write(IReadOnlyList<string> write, IReadOnlyList<string> read, IReadOnlyList<string> see, ulong userInterface = Separate)
    {
        var buffer = new Writer();
        // Where the table starts, then the four letters that say what this is.
        buffer.Number32(0);
        buffer.Bytes("PSEC"u8);

        // version, capabilities, no windows at all, windows, write, read, deny, network, see
        int table = buffer.Table([4, 0, 0, 8, Given(write, 16), Given(read, 20), 0, 24, Given(see, 28)], size: 32);
        buffer.Patch32(0, table);
        buffer.Patch16(table + 4, 1);
        buffer.Patch16(table + 6, 1);
        buffer.Patch64(table + 8, userInterface);
        Paths(table + 16, write);
        Paths(table + 20, read);
        Paths(table + 28, see);

        // proxy, outward, a container that may come in, inward. A policy without anything in it denies, and so does one that is not there.
        int network = buffer.Table([0, 4, 0, 0], size: 8);
        buffer.PointAt(table + 24, network);
        int outward = buffer.Table([0], size: 4);
        buffer.PointAt(network + 4, outward);
        return buffer.ToArray();

        static ushort Given(IReadOnlyList<string> paths, ushort at) => paths.Count > 0 ? at : (ushort)0;

        void Paths(int field, IReadOnlyList<string> paths)
        {
            if (paths.Count == 0)
                return;
            buffer.Align(4);
            buffer.PointAt(field, buffer.Length);
            buffer.Number32(paths.Count);
            int first = buffer.Length;
            foreach (string _ in paths)
                buffer.Number32(0);
            for (int i = 0; i < paths.Count; i++)
            {
                byte[] text = Encoding.UTF8.GetBytes(paths[i]);
                buffer.Align(4);
                buffer.PointAt(first + (4 * i), buffer.Length);
                buffer.Number32(text.Length);
                buffer.Bytes(text);
                buffer.Bytes([0]);
            }
        }
    }

    private sealed class Writer
    {
        private readonly List<byte> _bytes = new(1024);

        public int Length => _bytes.Count;

        public byte[] ToArray() => [.. _bytes];

        public void Bytes(ReadOnlySpan<byte> bytes) => _bytes.AddRange(bytes);

        public void Align(int to)
        {
            while (_bytes.Count % to != 0)
                _bytes.Add(0);
        }

        public void Number32(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            Bytes(bytes);
        }

        /// <summary>An empty table, and before it the list that says where in it each field is, or 0 for one that is not given.</summary>
        public int Table(ReadOnlySpan<ushort> fields, int size)
        {
            Align(2);
            int list = Length, listSize = 4 + (2 * fields.Length);
            for (int i = 0; i < listSize; i++)
                _bytes.Add(0);
            Patch16(list, (ushort)listSize);
            Patch16(list + 2, (ushort)size);
            for (int i = 0; i < fields.Length; i++)
                Patch16(list + 4 + (2 * i), fields[i]);
            Align(8);
            int table = Length;
            for (int i = 0; i < size; i++)
                _bytes.Add(0);
            Patch32(table, table - list);
            return table;
        }

        /// <summary>A reference counts from the place where it stands.</summary>
        public void PointAt(int field, int target) => Patch32(field, target - field);

        public void Patch16(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(At(at, 2), value);

        public void Patch32(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(At(at, 4), value);

        public void Patch64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(At(at, 8), value);

        private Span<byte> At(int at, int length) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_bytes).Slice(at, length);
    }
}

using System.Buffers.Binary;
using System.Text;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The wire between the Host Process provider and a session launcher: one connection per process, framed as
/// <c>u8 kind | u32 length (big-endian) | payload</c>. The provider sends <see cref="SessionFrame.Start"/> first,
/// then standard input and signals; the launcher answers <see cref="SessionFrame.Started"/> (or
/// <see cref="SessionFrame.Error"/>), then output, then <see cref="SessionFrame.Exited"/>. The connection is the
/// process's lifetime: when it closes first, the launcher kills the process group.
/// </summary>
internal static class SessionLauncherProtocol
{
    public const int MaxPayload = 16 * 1024 * 1024;

    public static async ValueTask WriteAsync(Stream stream, SessionFrame kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = new byte[5];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (payload.Length > 0) await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The next frame, or null at a clean end of the connection.</summary>
    public static async ValueTask<(SessionFrame Kind, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        if (!await FillAsync(stream, header, ct).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        if (length > MaxPayload) throw new InvalidDataException($"session frame of {length} bytes");
        var payload = new byte[length];
        if (length > 0 && !await FillAsync(stream, payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException("the connection ended inside a frame");
        return ((SessionFrame)header[0], payload);
    }

    private static async ValueTask<bool> FillAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException("the connection ended inside a frame");
            }
            read += n;
        }
        return true;
    }

    public static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    public static int Int(ReadOnlySpan<byte> payload) => BinaryPrimitives.ReadInt32BigEndian(payload);

    public static byte[] Exit(int? code, int? signal)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(bytes, code ?? -1);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), signal ?? 0);
        return bytes;
    }

    public static (int? Code, int? Signal) Exit(ReadOnlySpan<byte> payload)
    {
        var code = BinaryPrimitives.ReadInt32BigEndian(payload);
        var signal = BinaryPrimitives.ReadInt32BigEndian(payload[4..]);
        return (code < 0 ? null : code, signal == 0 ? null : signal);
    }
}

internal enum SessionFrame : byte
{
    // provider -> launcher
    Start = 1,
    Stdin = 2,
    StdinEnd = 3,
    Signal = 4,

    // launcher -> provider
    Started = 10,
    Stdout = 11,
    Stderr = 12,
    Exited = 13,
    Error = 14,
}

/// <summary>
/// What to run. <see cref="Environment"/> is applied on top of the launcher's own environment, the account's
/// (HOME, USER, TMPDIR...): a null value removes a variable.
/// </summary>
internal sealed record SessionStart(
    IReadOnlyList<string> Arguments,
    IReadOnlyList<KeyValuePair<string, string?>> Environment,
    string? WorkingDirectory,
    bool RedirectStandardInput,
    bool MergeStandardError)
{
    public byte[] Encode()
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Encoding.UTF8);
        w.Write((byte)((RedirectStandardInput ? 1 : 0) | (MergeStandardError ? 2 : 0)));
        WriteString(w, WorkingDirectory ?? "");
        w.Write(Arguments.Count);
        foreach (var a in Arguments) WriteString(w, a);
        w.Write(Environment.Count);
        foreach (var (name, value) in Environment)
        {
            WriteString(w, name);
            w.Write(value is not null);
            if (value is not null) WriteString(w, value);
        }
        w.Flush();
        return buffer.ToArray();
    }

    public static SessionStart Decode(byte[] payload)
    {
        using var r = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
        var flags = r.ReadByte();
        var cwd = ReadString(r);
        var arguments = new string[Count(r)];
        for (var i = 0; i < arguments.Length; i++) arguments[i] = ReadString(r);
        var environment = new KeyValuePair<string, string?>[Count(r)];
        for (var i = 0; i < environment.Length; i++)
        {
            var name = ReadString(r);
            environment[i] = new(name, r.ReadBoolean() ? ReadString(r) : null);
        }
        if (arguments.Length == 0) throw new InvalidDataException("a session start needs a program");
        return new SessionStart(arguments, environment, cwd.Length == 0 ? null : cwd, (flags & 1) != 0, (flags & 2) != 0);
    }

    private static int Count(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n is < 0 or > 1_000_000) throw new InvalidDataException($"a count of {n}");
        return n;
    }

    private static void WriteString(BinaryWriter w, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    private static string ReadString(BinaryReader r) => Encoding.UTF8.GetString(r.ReadBytes(Count(r)));
}

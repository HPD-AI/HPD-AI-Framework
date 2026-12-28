using System.Runtime.InteropServices;

namespace HPD.Agent.ToolHarness.Computer.Linux.Wayland;

// libc calls the Wayland wire client needs: a Unix socket with SCM_RIGHTS (keymaps and shm buffers are passed as file
// descriptors, which System.Net.Sockets cannot send), memfd and mmap. Blittable signatures (glibc x86_64/aarch64 LP64).
internal static unsafe partial class Libc
{
    private const string Lib = "libc";

    public const int AfUnix = 1, SockStream = 1, SockCloexec = 0x80000, OCloexec = 0x80000, SolSocket = 1, ScmRights = 1;
    public const int ProtRead = 1, ProtWrite = 2, MapShared = 1, MfdCloexec = 1, MsgDontwait = 0x40, PollIn = 1;
    public const int Eagain = 11, Eintr = 4;

    [LibraryImport(Lib, SetLastError = true)] public static partial int socket(int domain, int type, int protocol);
    [LibraryImport(Lib, SetLastError = true)] public static partial int connect(int fd, byte* addr, uint len);
    [LibraryImport(Lib, SetLastError = true)] public static partial nint sendmsg(int fd, MsgHdr* msg, int flags);
    [LibraryImport(Lib, SetLastError = true)] public static partial nint recvmsg(int fd, MsgHdr* msg, int flags);
    [LibraryImport(Lib, SetLastError = true)] public static partial int close(int fd);
    [LibraryImport(Lib, SetLastError = true)] public static partial int poll(PollFd* fds, nuint n, int timeoutMs);
    [LibraryImport(Lib, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] public static partial int memfd_create(string name, uint flags);
    [LibraryImport(Lib, SetLastError = true)] public static partial int ftruncate(int fd, long length);
    [LibraryImport(Lib, SetLastError = true)] public static partial nint write(int fd, byte* buf, nuint count);
    [LibraryImport(Lib, SetLastError = true)] public static partial nint read(int fd, byte* buf, nuint count);
    [LibraryImport(Lib, SetLastError = true)] public static partial int pipe2(int* fds, int flags);
    [LibraryImport(Lib, SetLastError = true)] public static partial void* mmap(void* addr, nuint length, int prot, int flags, int fd, long offset);
    [LibraryImport(Lib, SetLastError = true)] public static partial int munmap(void* addr, nuint length);

    [StructLayout(LayoutKind.Sequential)] public struct IoVec { public void* Base; public nuint Len; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MsgHdr
    {
        public void* Name; public uint NameLen; public IoVec* Iov; public nuint IovLen;
        public void* Control; public nuint ControlLen; public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)] public struct PollFd { public int Fd; public short Events; public short Revents; }

    /// <summary>struct cmsghdr (LP64): size_t len; int level; int type; then data, 8-aligned.</summary>
    public const int CmsgHeader = 16;

    public static int Errno => Marshal.GetLastPInvokeError();
}

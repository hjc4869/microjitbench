using System;
using System.Runtime.InteropServices;

namespace MicroJitBench.Platform;

/// <summary>
/// OS entry points. Every OS uses a distinct library name so that NativeAOT can bind each
/// group statically (DirectPInvoke) for its own OS without dragging in symbols that do not
/// exist elsewhere. All signatures are blittable.
/// </summary>
internal static unsafe partial class Posix
{
    // Present on both Linux (glibc/musl) and macOS (libSystem).
    private const string Lib = "libc";

    public const int PROT_NONE = 0, PROT_READ = 1, PROT_WRITE = 2, PROT_EXEC = 4;
    public const int MAP_SHARED = 0x01, MAP_PRIVATE = 0x02;

    [LibraryImport(Lib, SetLastError = true)]
    public static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int munmap(nint addr, nuint length);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int mprotect(nint addr, nuint length, int prot);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int madvise(nint addr, nuint length, int advice);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int close(int fd);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int ftruncate(int fd, long length);

    [LibraryImport(Lib)]
    public static partial nint strerror(int errnum);

    public static string Error(int errno)
    {
        nint p = strerror(errno);
        string? s = p != 0 ? Marshal.PtrToStringUTF8(p) : null;
        return $"{s ?? "error"} (errno {errno})";
    }
}

internal static unsafe partial class LinuxNative
{
    private const string Lib = "libc.so.6";

    public const int MAP_ANONYMOUS = 0x20, MAP_NORESERVE = 0x4000, MAP_POPULATE = 0x8000, MAP_HUGETLB = 0x40000;
    public const int MAP_HUGE_SHIFT = 26;
    public const int MADV_HUGEPAGE = 14, MADV_NOHUGEPAGE = 15;
    public const uint MFD_CLOEXEC = 1, MFD_HUGETLB = 4;
    public const ulong AT_HWCAP = 16, AT_HWCAP2 = 26;

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int memfd_create(byte* name, uint flags);

    [LibraryImport(Lib)]
    public static partial ulong getauxval(ulong type);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int sched_setaffinity(int pid, nuint cpusetsize, ulong* mask);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int sched_getaffinity(int pid, nuint cpusetsize, ulong* mask);
}

internal static unsafe partial class MacNative
{
    private const string Lib = "/usr/lib/libSystem.B.dylib";

    public const int MAP_ANON = 0x1000, MAP_JIT = 0x800;
    public const uint QOS_CLASS_USER_INTERACTIVE = 0x21, QOS_CLASS_USER_INITIATED = 0x19, QOS_CLASS_DEFAULT = 0x15,
        QOS_CLASS_UTILITY = 0x11, QOS_CLASS_BACKGROUND = 0x09;

    [LibraryImport(Lib)]
    public static partial void pthread_jit_write_protect_np(int enabled);

    [LibraryImport(Lib)]
    public static partial int pthread_jit_write_protect_supported_np();

    [LibraryImport(Lib)]
    public static partial void sys_icache_invalidate(nint start, nuint len);

    [LibraryImport(Lib)]
    private static partial uint mach_task_self();

    [LibraryImport(Lib)]
    private static partial int mach_vm_region(uint task, ulong* address, ulong* size, int flavor, int* info, uint* infoCount, uint* objectName);

    /// <summary>Current PROT_* bits of the mapping that contains <paramref name="address"/>, or -1.</summary>
    public static int PageProtection(nint address)
    {
        const int VM_REGION_BASIC_INFO_64 = 9, InfoCount = 9;
        int* info = stackalloc int[InfoCount]; // vm_region_basic_info_64, which starts with the protection
        ulong start = (ulong)address, size;
        uint count = InfoCount, objectName;
        if (mach_vm_region(mach_task_self(), &start, &size, VM_REGION_BASIC_INFO_64, info, &count, &objectName) != 0) return -1;
        return start <= (ulong)address ? info[0] : -1; // otherwise it found the next mapping
    }

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int sysctlbyname(byte* name, void* oldp, nuint* oldlenp, void* newp, nuint newlen);

    [LibraryImport(Lib)]
    public static partial int pthread_set_qos_class_self_np(uint qosClass, int relativePriority);

    public static long SysctlInt(string name, long fallback = -1)
    {
        byte* buf = stackalloc byte[128];
        if (!Ascii(name, buf, 128)) return fallback;
        long value = 0;
        nuint len = 8;
        if (sysctlbyname(buf, &value, &len, null, 0) != 0) return fallback;
        return len == 4 ? (int)value : value;
    }

    public static string? SysctlString(string name)
    {
        byte* nbuf = stackalloc byte[128];
        if (!Ascii(name, nbuf, 128)) return null;
        byte* vbuf = stackalloc byte[256];
        nuint len = 256;
        if (sysctlbyname(nbuf, vbuf, &len, null, 0) != 0 || len == 0) return null;
        return Marshal.PtrToStringUTF8((nint)vbuf);
    }

    private static bool Ascii(string s, byte* buf, int cap)
    {
        if (s.Length + 1 > cap) return false;
        for (int i = 0; i < s.Length; i++) buf[i] = (byte)s[i];
        buf[s.Length] = 0;
        return true;
    }
}

internal static unsafe partial class WinNative
{
    private const string Kernel32 = "kernel32";
    private const string Advapi32 = "advapi32";

    public const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000, MEM_LARGE_PAGES = 0x20000000;
    public const uint PAGE_READONLY = 0x02, PAGE_READWRITE = 0x04, PAGE_EXECUTE_READ = 0x20;

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protect);

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial int VirtualProtect(nint address, nuint size, uint newProtect, uint* oldProtect);

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial int VirtualFree(nint address, nuint size, uint freeType);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_BASIC_INFORMATION
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial nuint VirtualQuery(nint address, MEMORY_BASIC_INFORMATION* buffer, nuint length);

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial int FlushInstructionCache(nint process, nint baseAddress, nuint size);

    [LibraryImport(Kernel32)]
    public static partial nint GetCurrentProcess();

    [LibraryImport(Kernel32)]
    public static partial nint GetCurrentThread();

    [LibraryImport(Kernel32)]
    public static partial nuint GetLargePageMinimum();

    [LibraryImport(Kernel32)]
    public static partial int IsProcessorFeaturePresent(uint feature);

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial nuint SetThreadAffinityMask(nint thread, nuint mask);

    [StructLayout(LayoutKind.Sequential)]
    public struct GROUP_AFFINITY
    {
        public nuint Mask;
        public ushort Group;
        public ushort Reserved0, Reserved1, Reserved2;
    }

    [LibraryImport(Kernel32, SetLastError = true)]
    public static partial int SetThreadGroupAffinity(nint thread, GROUP_AFFINITY* affinity, GROUP_AFFINITY* previous);

    [LibraryImport(Kernel32)]
    public static partial ushort GetActiveProcessorGroupCount();

    [LibraryImport(Kernel32)]
    public static partial uint GetActiveProcessorCount(ushort group);

    [LibraryImport(Kernel32)]
    public static partial int CloseHandle(nint handle);

    [LibraryImport(Advapi32, SetLastError = true)]
    public static partial int OpenProcessToken(nint process, uint desiredAccess, nint* token);

    [LibraryImport(Advapi32, SetLastError = true)]
    public static partial int LookupPrivilegeValueW(char* systemName, char* name, long* luid);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [LibraryImport(Advapi32, SetLastError = true)]
    public static partial int AdjustTokenPrivileges(nint token, int disableAll, TOKEN_PRIVILEGES* newState, uint bufferLength, void* previous, uint* returnLength);

    public const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 2;
    public const int ERROR_NOT_ALL_ASSIGNED = 1300;

    // IsProcessorFeaturePresent values for ARM64
    public const uint PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE = 30, PF_ARM_V8_CRC32_INSTRUCTIONS_AVAILABLE = 31,
        PF_ARM_V81_ATOMIC_INSTRUCTIONS_AVAILABLE = 34, PF_ARM_V82_DP_INSTRUCTIONS_AVAILABLE = 43,
        PF_ARM_V83_JSCVT_INSTRUCTIONS_AVAILABLE = 44, PF_ARM_V83_LRCPC_INSTRUCTIONS_AVAILABLE = 45,
        PF_ARM_SVE_INSTRUCTIONS_AVAILABLE = 46, PF_ARM_SVE2_INSTRUCTIONS_AVAILABLE = 47;

    public static string Error(int code) => $"Win32 error {code}";
}

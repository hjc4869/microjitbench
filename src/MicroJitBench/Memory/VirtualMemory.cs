using System;
using System.Runtime.InteropServices;
using MicroJitBench.Platform;

namespace MicroJitBench.Memory;

public enum Protection : byte { ReadWrite, ReadExecute, ReadOnly }

/// <summary>A page-aligned mapping obtained from the OS.</summary>
public readonly record struct Mapping(nint Address, nuint Size, nuint PageSize, PageKind Backing, nint ReleaseAddress, nuint ReleaseSize)
{
    public bool IsValid => Address != 0;
}

/// <summary>Thin, OS neutral wrapper over mmap/mprotect/munmap and VirtualAlloc/VirtualProtect/VirtualFree.</summary>
public static unsafe class VirtualMemory
{
    private static bool _largePagePrivilegeTried, _largePagePrivilege;

    /// <summary>
    /// Map at least <paramref name="size"/> bytes of zeroed read/write memory. Falls back to base pages
    /// (and says why through <paramref name="note"/>) when the requested page size is not available.
    /// </summary>
    public static Mapping AllocateReadWrite(nuint size, PageRequest pages, out string? note)
    {
        note = null;
        if (size == 0) size = 1;
        switch (Host.Os)
        {
            case Emit.TargetOS.Windows: return WinAllocate(size, pages, ref note);
            case Emit.TargetOS.Linux: return LinuxAllocate(size, pages, ref note);
            default:
                if (pages.Kind != PageKind.Default) note = "macOS has no user-controllable huge pages; using base pages";
                return PosixAnon(size, Posix.PROT_READ | Posix.PROT_WRITE, MacNative.MAP_ANON, (nuint)Host.PageSize, PageKind.Default)
                       ?? throw Fail("mmap");
        }
    }

    public static void Protect(in Mapping m, Protection prot) => Protect(m.Address, m.Size, prot);

    public static void Protect(nint address, nuint size, Protection prot)
    {
        if (Host.IsWindows)
        {
            uint p = prot switch
            {
                Protection.ReadWrite => WinNative.PAGE_READWRITE,
                Protection.ReadExecute => WinNative.PAGE_EXECUTE_READ,
                _ => WinNative.PAGE_READONLY,
            };
            uint old;
            if (WinNative.VirtualProtect(address, size, p, &old) == 0) throw Fail("VirtualProtect");
            return;
        }
        int pp = prot switch
        {
            Protection.ReadWrite => Posix.PROT_READ | Posix.PROT_WRITE,
            Protection.ReadExecute => Posix.PROT_READ | Posix.PROT_EXEC,
            _ => Posix.PROT_READ,
        };
        if (Posix.mprotect(address, size, pp) != 0) throw Fail("mprotect");
    }

    public static void Free(in Mapping m)
    {
        if (!m.IsValid) return;
        if (Host.IsWindows) WinNative.VirtualFree(m.ReleaseAddress, 0, WinNative.MEM_RELEASE);
        else Posix.munmap(m.ReleaseAddress, m.ReleaseSize);
    }

    internal static Exception Fail(string what)
    {
        int err = Marshal.GetLastPInvokeError();
        return new InvalidOperationException($"{what} failed: " + (Host.IsWindows ? WinNative.Error(err) : Posix.Error(err)));
    }

    // ------------------------------------------------------------------ POSIX

    private static Mapping? PosixAnon(nuint size, int prot, int flags, nuint pageSize, PageKind kind)
    {
        size = Host.RoundUp(size, pageSize);
        nint p = Posix.mmap(0, size, prot, Posix.MAP_PRIVATE | flags, -1, 0);
        if (p == -1 || p == 0) return null;
        return new Mapping(p, size, pageSize, kind, p, size);
    }

    private static Mapping LinuxAllocate(nuint size, PageRequest pages, ref string? note)
    {
        const int rw = Posix.PROT_READ | Posix.PROT_WRITE;
        nuint basePage = (nuint)Host.PageSize;
        switch (pages.Kind)
        {
            case PageKind.HugeTlb:
            {
                ulong hsize = pages.Size != 0 ? pages.Size : PageSizes.DefaultHugeTlbSize();
                if (hsize != 0)
                {
                    int shift = System.Numerics.BitOperations.Log2(hsize);
                    var m = PosixAnon(size, rw, LinuxNative.MAP_ANONYMOUS | LinuxNative.MAP_HUGETLB | (shift << LinuxNative.MAP_HUGE_SHIFT),
                        (nuint)hsize, PageKind.HugeTlb);
                    if (m is Mapping ok) return ok;
                    note = $"hugetlb {Host.FormatSize(hsize)} mmap failed ({Posix.Error(Marshal.GetLastPInvokeError())}); " +
                           $"reserve pages via /sys/kernel/mm/hugepages/hugepages-{hsize / 1024}kB/nr_hugepages. Falling back to THP";
                }
                else note = "no hugetlb page size reported by the kernel; falling back to THP";
                goto case PageKind.Huge;
            }
            case PageKind.Huge:
            {
                ulong thp = PageSizes.ThpSize;
                string mode = PageSizes.ThpMode;
                if (thp == 0 || mode == "never" || mode == "unavailable")
                {
                    note = (note != null ? note + "; " : "") + $"transparent huge pages are '{mode}'; using base pages";
                    break;
                }
                // Over-allocate so the region can be aligned to the THP size, then trim the excess.
                nuint aligned = Host.RoundUp(size, (nuint)thp);
                nuint total = aligned + (nuint)thp;
                nint raw = Posix.mmap(0, total, rw, Posix.MAP_PRIVATE | LinuxNative.MAP_ANONYMOUS, -1, 0);
                if (raw == -1) throw Fail("mmap");
                nint start = (nint)Host.RoundUp((nuint)raw, (nuint)thp);
                nuint head = (nuint)(start - raw);
                nuint tail = total - head - aligned;
                if (head != 0) Posix.munmap(raw, head);
                if (tail != 0) Posix.munmap(start + (nint)aligned, tail);
                if (Posix.madvise(start, aligned, LinuxNative.MADV_HUGEPAGE) != 0)
                    note = (note != null ? note + "; " : "") + "madvise(MADV_HUGEPAGE) failed: " + Posix.Error(Marshal.GetLastPInvokeError());
                return new Mapping(start, aligned, (nuint)thp, PageKind.Huge, start, aligned);
            }
        }
        return PosixAnon(size, rw, LinuxNative.MAP_ANONYMOUS, basePage, PageKind.Default) ?? throw Fail("mmap");
    }

    // ------------------------------------------------------------------ Windows

    private static Mapping WinAllocate(nuint size, PageRequest pages, ref string? note)
    {
        nuint basePage = (nuint)Host.PageSize;
        if (pages.Kind != PageKind.Default)
        {
            ulong large = PageSizes.WindowsLargePage;
            if (large == 0) note = "large pages are not supported on this system; using base pages";
            else if (!EnableLockMemoryPrivilege()) note = "SeLockMemoryPrivilege is not granted to this user (secpol.msc > Lock pages in memory); using base pages";
            else
            {
                nuint lsize = Host.RoundUp(size, (nuint)large);
                nint p = WinNative.VirtualAlloc(0, lsize, WinNative.MEM_RESERVE | WinNative.MEM_COMMIT | WinNative.MEM_LARGE_PAGES, WinNative.PAGE_READWRITE);
                if (p != 0) return new Mapping(p, lsize, (nuint)large, PageKind.Huge, p, lsize);
                note = $"large page VirtualAlloc failed ({WinNative.Error(Marshal.GetLastPInvokeError())}, memory may be too fragmented); using base pages";
            }
        }
        size = Host.RoundUp(size, basePage);
        nint q = WinNative.VirtualAlloc(0, size, WinNative.MEM_RESERVE | WinNative.MEM_COMMIT, WinNative.PAGE_READWRITE);
        if (q == 0) throw Fail("VirtualAlloc");
        return new Mapping(q, size, basePage, PageKind.Default, q, size);
    }

    private static bool EnableLockMemoryPrivilege()
    {
        if (_largePagePrivilegeTried) return _largePagePrivilege;
        _largePagePrivilegeTried = true;
        nint token;
        if (WinNative.OpenProcessToken(WinNative.GetCurrentProcess(), WinNative.TOKEN_ADJUST_PRIVILEGES | WinNative.TOKEN_QUERY, &token) == 0)
            return false;
        try
        {
            long luid;
            fixed (char* name = "SeLockMemoryPrivilege")
            {
                if (WinNative.LookupPrivilegeValueW(null, name, &luid) == 0) return false;
            }
            var tp = new WinNative.TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = WinNative.SE_PRIVILEGE_ENABLED };
            if (WinNative.AdjustTokenPrivileges(token, 0, &tp, 0, null, null) == 0) return false;
            _largePagePrivilege = Marshal.GetLastPInvokeError() != WinNative.ERROR_NOT_ALL_ASSIGNED;
            return _largePagePrivilege;
        }
        finally
        {
            WinNative.CloseHandle(token);
        }
    }
}

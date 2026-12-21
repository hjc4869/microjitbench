using System;
using System.Runtime.InteropServices;
using MicroJitBench.Platform;

namespace MicroJitBench.Memory;

/// <summary>How executable pages are produced. Every mode keeps pages W^X: no address is ever
/// writable and executable at the same time for the thread that executes it.</summary>
public enum JitMode : byte
{
    /// <summary>Pick the best mode for the OS (probing for restrictions such as SELinux execmem).</summary>
    Auto,
    /// <summary>Map read/write, write the code, then flip the same pages to read/execute
    /// (Linux/macOS mprotect, Windows VirtualProtect).</summary>
    Protect,
    /// <summary>Linux: a memfd mapped twice, a read/write view for writing that is unmapped before
    /// a separate read/execute view is used. Works where anonymous PROT_EXEC is denied.</summary>
    DualMap,
    /// <summary>macOS: MAP_JIT memory toggled per thread with pthread_jit_write_protect_np
    /// (hardware-enforced W^X on macOS arm64; required by the hardened runtime).</summary>
    MapJit,
}

/// <summary>
/// Executable memory for one generated code image. Lifecycle: <see cref="JitMemory.Allocate"/>,
/// write the code into <see cref="WriteSpan"/> (between <see cref="BeginWrite"/> and <see cref="Seal"/>),
/// then execute at <see cref="ExecAddress"/> until disposed.
/// </summary>
public sealed unsafe class ExecRegion : IDisposable
{
    internal Mapping Exec;
    internal Mapping Write;      // equals Exec except for DualMap
    internal int MemFd = -1;
    internal readonly JitMode Mode;
    private bool _writing, _sealed, _disposed;

    internal ExecRegion(JitMode mode) { Mode = mode; }

    public nint ExecAddress => Exec.Address;
    public nuint Size => Exec.Size;
    public nuint PageSize => Exec.PageSize;
    public PageKind Backing => Exec.Backing;
    public bool IsSealed => _sealed;

    public Span<byte> WriteSpan
    {
        get
        {
            if (!_writing) throw new InvalidOperationException("call BeginWrite() before writing code");
            return new Span<byte>((void*)Write.Address, checked((int)Write.Size));
        }
    }

    /// <summary>Make the region writable for the calling thread.</summary>
    public void BeginWrite()
    {
        if (_sealed) throw new InvalidOperationException("region is sealed; allocate a new one for new code");
        if (Mode == JitMode.MapJit) MacNative.pthread_jit_write_protect_np(0);
        _writing = true;
    }

    /// <summary>Drop write access, make the code executable and synchronize the instruction cache.</summary>
    public void Seal(nuint usedBytes) => Seal(usedBytes, true);

    internal void Seal(nuint usedBytes, bool flushICache)
    {
        if (!_writing) throw new InvalidOperationException("BeginWrite() was not called");
        _writing = false;
        if (usedBytes > Exec.Size) usedBytes = Exec.Size;
        switch (Mode)
        {
            case JitMode.MapJit:
                MacNative.pthread_jit_write_protect_np(1);
                MacNative.sys_icache_invalidate(Exec.Address, usedBytes);
                break;
            case JitMode.DualMap:
                // The writable alias disappears before anything executes from the RX alias.
                VirtualMemory.Free(Write);
                Write = default;
                Posix.close(MemFd);
                MemFd = -1;
                if (flushICache) CacheFlush.Flush(Exec.Address, usedBytes);
                break;
            default:
                VirtualMemory.Protect(Exec, Protection.ReadExecute);
                if (flushICache) CacheFlush.Flush(Exec.Address, usedBytes);
                break;
        }
        _sealed = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_writing && Mode == JitMode.MapJit) MacNative.pthread_jit_write_protect_np(1);
        if (Mode == JitMode.DualMap && Write.IsValid) VirtualMemory.Free(Write);
        if (MemFd >= 0) Posix.close(MemFd);
        VirtualMemory.Free(Exec);
    }
}

/// <summary>Allocator for W^X executable regions with selectable OS mechanism and page size.</summary>
public static unsafe class JitMemory
{
    private static JitMode _mode = JitMode.Auto;
    private static bool _resolved;

    /// <summary>The mode actually used (resolved from Auto on first use).</summary>
    public static JitMode Mode
    {
        get { Resolve(); return _mode; }
    }

    public static string? ModeNote { get; private set; }

    /// <summary>Choose the mechanism; must be called before the first allocation.</summary>
    public static void Configure(JitMode requested)
    {
        if (requested == JitMode.DualMap && !Host.IsLinux) throw new ArgumentException("dualmap is only available on Linux");
        if (requested == JitMode.MapJit && !Host.IsMacOS) throw new ArgumentException("mapjit is only available on macOS");
        _mode = requested;
        _resolved = false;
        ModeNote = null;
    }

    private static void Resolve()
    {
        if (_resolved) return;
        _resolved = true;
        if (_mode != JitMode.Auto) return;
        switch (Host.Os)
        {
            case Emit.TargetOS.MacOS:
                // Virtual machines lack the write protection: MAP_JIT pages would stay writable and executable.
                bool writeProtect = MacNative.pthread_jit_write_protect_supported_np() != 0;
                _mode = writeProtect ? JitMode.MapJit : JitMode.Protect;
                if (!writeProtect && Host.Arch == CpuArch.Arm64) ModeNote = "no per-thread JIT write protection (a virtual machine?); using mprotect";
                break;
            case Emit.TargetOS.Linux:
                _mode = ProbeAnonymousExec() ? JitMode.Protect : JitMode.DualMap;
                if (_mode == JitMode.DualMap) ModeNote = "anonymous PROT_EXEC is denied (SELinux execmem?); using memfd dual mapping";
                break;
            default:
                _mode = JitMode.Protect;
                break;
        }
    }

    private static bool ProbeAnonymousExec()
    {
        Mapping m = VirtualMemory.AllocateReadWrite((nuint)Host.PageSize, PageRequest.Default, out _);
        bool ok = Posix.mprotect(m.Address, m.Size, Posix.PROT_READ | Posix.PROT_EXEC) == 0;
        VirtualMemory.Free(m);
        return ok;
    }

    /// <summary>Allocate a writable (not yet executable) region of at least <paramref name="size"/> bytes.</summary>
    public static ExecRegion Allocate(nuint size, PageRequest pages, out string? note)
    {
        Resolve();
        note = null;
        var r = new ExecRegion(_mode);
        switch (_mode)
        {
            case JitMode.MapJit:
            {
                if (pages.Kind != PageKind.Default) note = "macOS has no user-controllable huge pages; using base pages";
                nuint sz = Host.RoundUp(size, (nuint)Host.PageSize);
                nint p = Posix.mmap(0, sz, Posix.PROT_READ | Posix.PROT_WRITE | Posix.PROT_EXEC,
                    Posix.MAP_PRIVATE | MacNative.MAP_ANON | MacNative.MAP_JIT, -1, 0);
                if (p == -1) throw VirtualMemory.Fail("mmap(MAP_JIT)");
                r.Exec = r.Write = new Mapping(p, sz, (nuint)Host.PageSize, PageKind.Default, p, sz);
                break;
            }
            case JitMode.DualMap:
                AllocateDual(r, size, pages, out note);
                break;
            default:
                r.Exec = r.Write = VirtualMemory.AllocateReadWrite(size, pages, out note);
                break;
        }
        return r;
    }

    private static void AllocateDual(ExecRegion r, nuint size, PageRequest pages, out string? note)
    {
        note = null;
        nuint page = (nuint)Host.PageSize;
        uint flags = LinuxNative.MFD_CLOEXEC;
        PageKind kind = PageKind.Default;
        if (pages.Kind == PageKind.HugeTlb)
        {
            ulong h = pages.Size != 0 ? pages.Size : PageSizes.DefaultHugeTlbSize();
            if (h != 0)
            {
                flags |= LinuxNative.MFD_HUGETLB | (uint)(System.Numerics.BitOperations.Log2(h) << LinuxNative.MAP_HUGE_SHIFT);
                page = (nuint)h;
                kind = PageKind.HugeTlb;
            }
        }
        else if (pages.Kind == PageKind.Huge)
        {
            note = "THP is not used for memfd dual mappings; use hugetlb or the protect mode";
        }

        byte* name = stackalloc byte[] { (byte)'m', (byte)'j', (byte)'b', 0 };
        int fd = LinuxNative.memfd_create(name, flags);
        if (fd < 0) throw VirtualMemory.Fail("memfd_create");
        nuint sz = Host.RoundUp(size, page);
        if (Posix.ftruncate(fd, (long)sz) != 0) { Posix.close(fd); throw VirtualMemory.Fail("ftruncate"); }
        nint w = Posix.mmap(0, sz, Posix.PROT_READ | Posix.PROT_WRITE, Posix.MAP_SHARED, fd, 0);
        if (w == -1) { Posix.close(fd); throw VirtualMemory.Fail("mmap(memfd, RW)"); }
        nint x = Posix.mmap(0, sz, Posix.PROT_READ | Posix.PROT_EXEC, Posix.MAP_SHARED, fd, 0);
        if (x == -1) { Posix.munmap(w, sz); Posix.close(fd); throw VirtualMemory.Fail("mmap(memfd, RX)"); }
        r.MemFd = fd;
        r.Write = new Mapping(w, sz, page, kind, w, sz);
        r.Exec = new Mapping(x, sz, page, kind, x, sz);
    }

    /// <summary>Human readable description of the active mechanism.</summary>
    public static string Describe() => Mode switch
    {
        JitMode.MapJit => "MAP_JIT + pthread_jit_write_protect_np (per-thread W^X) + sys_icache_invalidate",
        JitMode.DualMap => "memfd dual mapping (RW view unmapped before RX view runs)",
        _ when Host.IsWindows => "VirtualAlloc(RW) -> VirtualProtect(RX) + FlushInstructionCache",
        _ => "mmap(RW) -> mprotect(RX)" + (Host.Arch == CpuArch.Arm64 ? (Host.IsMacOS ? " + sys_icache_invalidate" : " + DC CVAU/IC IVAU") : ""),
    };
}

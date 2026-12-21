using System;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Platform;
using static MicroJitBench.Emit.Arm64.Arm64Regs;

namespace MicroJitBench.Memory;

/// <summary>
/// Make freshly written code visible to instruction fetch. x86 keeps instruction caches coherent
/// in hardware; arm64 needs explicit maintenance:
///   Windows: FlushInstructionCache, macOS: sys_icache_invalidate,
///   Linux: DC CVAU / DSB ISH / IC IVAU / DSB ISH / ISB from user space (generated stub).
/// </summary>
public static unsafe class CacheFlush
{
    private static delegate* unmanaged<nint, nint, void> _linuxStub;
    private static ExecRegion? _stubRegion;

    public static void Flush(nint address, nuint size)
    {
        if (size == 0) return;
        if (Host.IsWindows)
        {
            WinNative.FlushInstructionCache(WinNative.GetCurrentProcess(), address, size);
            return;
        }
        if (Host.Arch != CpuArch.Arm64) return;
        if (Host.IsMacOS)
        {
            MacNative.sys_icache_invalidate(address, size);
            return;
        }
        if (_linuxStub == null) CreateLinuxStub();
        _linuxStub(address, address + (nint)size);
    }

    private static void CreateLinuxStub()
    {
        var a = new Arm64Assembler(new AsmTarget(TargetOS.Linux));
        Label skipDc = a.NewLabel(), dcLoop = a.NewLabel(), skipIc = a.NewLabel(), icLoop = a.NewLabel();
        a.Mrs(X3, Arm64SysReg.CTR_EL0);
        a.Tbnz(X3, 28, skipDc);          // CTR_EL0.IDC: no D-cache clean needed for I/D coherence
        a.Ubfx(X4, X3, 16, 4);           // DminLine, log2(words)
        a.Mov(X5, 4);
        a.Lsl(X5, X5, X4);
        a.Sub(X6, X5, 1);
        a.Bic(X7, X0, X6);
        a.Bind(dcLoop);
        a.DcCvau(X7);
        a.Add(X7, X7, X5);
        a.Cmp(X7, X1);
        a.B(Cond.LO, dcLoop);
        a.Bind(skipDc);
        a.Dsb(Barrier.ISH);
        a.Tbnz(X3, 29, skipIc);          // CTR_EL0.DIC: no I-cache invalidation needed
        a.And(X4, X3, 0xFUL);            // IminLine
        a.Mov(X5, 4);
        a.Lsl(X5, X5, X4);
        a.Sub(X6, X5, 1);
        a.Bic(X7, X0, X6);
        a.Bind(icLoop);
        a.IcIvau(X7);
        a.Add(X7, X7, X5);
        a.Cmp(X7, X1);
        a.B(Cond.LO, icLoop);
        a.Dsb(Barrier.ISH);
        a.Bind(skipIc);
        a.Isb();
        a.Ret();
        CodeImage img = a.Finish();

        // The stub lives in pages that have never been executed (or mapped) before; the kernel
        // synchronizes caches when such a page first becomes executable.
        ExecRegion r = JitMemory.Allocate((nuint)img.Length, PageRequest.Default, out _);
        r.BeginWrite();
        img.CopyTo(r.WriteSpan, (ulong)r.ExecAddress);
        r.Seal((nuint)img.Length, flushICache: false);
        _stubRegion = r;
        _linuxStub = (delegate* unmanaged<nint, nint, void>)r.ExecAddress;
    }
}

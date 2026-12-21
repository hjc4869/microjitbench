using System;
using System.Collections.Generic;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Platform;
using static MicroJitBench.Emit.Arm64.Arm64Regs;
using static MicroJitBench.Emit.X64.X64Regs;
using A64Cond = MicroJitBench.Emit.Arm64.Cond;

namespace MicroJitBench.Bench;

/// <summary>
/// x86-64 half of an out-of-order structure test (AsmGen's GenerateX86AsmStructureTestFuncs).
/// Register conventions inside the loop:
/// rcx = iterations left, rdx = pointer chasing list, r8 = float array, r9 = scratch array,
/// edi / esi = the two pointer chasing chains, r11-r15 = 4, 3, 2, 1, 0, rax/rbx/rbp/r10 free.
/// </summary>
public sealed class X64Struct
{
    /// <summary>Runs once before the loop.</summary>
    public Action<X64Assembler>? Init;
    /// <summary>Right after the first / second pointer chasing load.</summary>
    public Action<X64Assembler>? PostLoad1, PostLoad2;
    /// <summary>Filler placed after the first load; cycled until <c>count</c> instructions are emitted.</summary>
    public Action<X64Assembler>[] Filler = Array.Empty<Action<X64Assembler>>();
    /// <summary>Filler after the second load (defaults to <see cref="Filler"/>); ignored when fenced.</summary>
    public Action<X64Assembler>[]? Filler2;
    /// <summary>lfence after the second load instead of a second filler block.</summary>
    public bool Fence = true;
    /// <summary>The two pointer chasing loads count towards <c>count</c> (filler = count - 2).</summary>
    public bool LoadsCount;
    public Action<X64Assembler>? Cleanup;
    public CpuFeature Requires;
}

/// <summary>
/// arm64 half (AsmGen's GenerateArmAsmStructureTestFuncs). Inside the loop:
/// x0 = iterations left, x1 = pointer chasing list, x2 = float array, x3 = scratch array,
/// w25 / w26 = the two chains, x10-x15 = 6, 5, 4, 3, 2, 1. Free: x4-x9, x16, x17, x19-x24, x27, x28, v0-v31.
/// </summary>
public sealed class Arm64Struct
{
    public Action<Arm64Assembler>? Init;
    public Action<Arm64Assembler>? PostLoad1, PostLoad2;
    public Action<Arm64Assembler>[] Filler = Array.Empty<Action<Arm64Assembler>>();
    public Action<Arm64Assembler>[]? Filler2;
    /// <summary>dsb sy; isb after the second load instead of a second filler block.</summary>
    public bool Fence = true;
    public bool LoadsCount;
    public Action<Arm64Assembler>? Cleanup;
    public CpuFeature Requires;
}

/// <summary>
/// Measures an out-of-order resource by placing <c>count</c> filler instructions between two
/// independent cache-missing pointer chasing loads: while the filler fits, both misses overlap;
/// once the resource fills, they serialize and the time per iteration jumps (Henry Wong's method).
/// </summary>
public sealed class StructureTest : SweepBenchmark
{
    public X64Struct? X64 { get; init; }
    public Arm64Struct? Arm64 { get; init; }

    /// <summary>Pass the scratch array in r9/x3 (for tests that store to memory).</summary>
    public bool UsesScratch { get; init; }

    public StructureTest(string name, string description, string category, int[] defaultCounts)
        : base(name, description, category, defaultCounts) { }

    private static readonly ParamInfo[] ParamList =
    {
        new("depbranch", "0", "add a never-taken branch that depends on each pointer chasing load (AsmGen's *db variants)"),
    };

    public override IReadOnlyList<ParamInfo> Params => ParamList;

    protected override bool HasX64 => X64 != null;
    protected override bool HasArm64 => Arm64 != null;

    public override bool IsSupported(out string? reason)
    {
        if (!base.IsSupported(out reason)) return false;
        CpuFeature req = Host.Arch == CpuArch.X64 ? X64!.Requires : Arm64!.Requires;
        return req == CpuFeature.None || Need(req, out reason);
    }

    protected override (nint, nint, nint) Args(BenchContext ctx) => (ctx.Data.A, ctx.Data.Fp, UsesScratch ? ctx.Data.B : 0);

    protected override void EmitX64(X64Assembler a, int count, BenchContext ctx) =>
        EmitX64Kernel(a, X64!, count, ctx.Options.LoopAlign, ctx.ParamBool("depbranch", false));

    protected override void EmitArm64(Arm64Assembler a, int count, BenchContext ctx) =>
        EmitArm64Kernel(a, Arm64!, count, ctx.Options.LoopAlign, ctx.ParamBool("depbranch", false));

    public static void EmitX64Kernel(X64Assembler a, X64Struct s, int count, int loopAlign, bool depBranch)
    {
        a.FuncEnter();
        a.Xor(R15, R15);
        a.Mov(R14, 1);
        a.Mov(R13, 2);
        a.Mov(R12, 3);
        a.Mov(R11, 4);
        s.Init?.Invoke(a);
        a.Xor(EDI, EDI);
        a.Mov(ESI, TestData.SecondChainStart);
        a.Mov(EDI, Mem(RDX, RDI, 4));
        a.Mov(ESI, Mem(RDX, RSI, 4));
        a.Align(loopAlign);
        var loop = a.Here("loop");
        int n = s.LoadsCount ? Math.Max(0, count - 2) : count;

        a.Mov(EDI, Mem(RDX, RDI, 4));
        if (depBranch) { a.Cmp(EDI, ESI); a.Je(a.Trap); }
        s.PostLoad1?.Invoke(a);
        Repeat(a, s.Filler, n);

        a.Mov(ESI, Mem(RDX, RSI, 4));
        if (s.Fence)
        {
            a.Lfence();
        }
        else
        {
            if (depBranch) { a.Cmp(EDI, ESI); a.Je(a.Trap); }
            s.PostLoad2?.Invoke(a);
            Repeat(a, s.Filler2 ?? s.Filler, n);
        }
        a.Dec(RCX);
        a.Jne(loop);
        s.Cleanup?.Invoke(a);
        a.FuncExit();
    }

    public static void EmitArm64Kernel(Arm64Assembler a, Arm64Struct s, int count, int loopAlign, bool depBranch)
    {
        a.FuncEnter();
        a.Mov(X15, 1);
        a.Mov(X14, 2);
        a.Mov(X13, 3);
        a.Mov(X12, 4);
        a.Mov(X11, 5);
        a.Mov(X10, 6);
        s.Init?.Invoke(a);
        a.Mov(W25, 0);
        a.Mov(W26, TestData.SecondChainStart);
        a.Align(loopAlign);
        var loop = a.Here("loop");
        int n = s.LoadsCount ? Math.Max(0, count - 2) : count;

        a.Ldr(W25, Mem(X1, W25, Ext.Uxtw, 2));
        if (depBranch) { a.Cmp(X25, X26); a.B(A64Cond.EQ, a.Trap); }
        s.PostLoad1?.Invoke(a);
        Repeat(a, s.Filler, n);

        a.Ldr(W26, Mem(X1, W26, Ext.Uxtw, 2));
        if (s.Fence)
        {
            a.Dsb(Barrier.SY);
            a.Isb();
        }
        else
        {
            if (depBranch) { a.Cmp(X25, X26); a.B(A64Cond.EQ, a.Trap); }
            s.PostLoad2?.Invoke(a);
            Repeat(a, s.Filler2 ?? s.Filler, n);
        }
        a.Sub(X0, X0, 1);
        a.Cbnz(X0, loop);
        s.Cleanup?.Invoke(a);
        a.FuncExit();
    }
}

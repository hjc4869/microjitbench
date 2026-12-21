using System;
using System.Collections.Generic;
using MicroJitBench.Bench;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using static MicroJitBench.Emit.Arm64.Arm64Regs;
using static MicroJitBench.Emit.X64.X64Regs;

namespace MicroJitBench.Tests;

/// <summary>AsmGen BtbTest: a chain of always-taken branches; time per branch shows BTB capacity and latency.</summary>
public sealed class BtbTest : SweepBenchmark
{
    public enum BranchType { Unconditional, Conditional, Mixed }

    private static readonly int[] DefaultBranchCounts =
    {
        1, 2, 4, 8, 16, 32, 48, 56, 64, 128, 256, 512, 768, 1024, 1536, 2048, 3072, 4096, 4608, 5120, 6144,
        7168, 8192, 10240, 12288, 14336, 16384, 20480, 24576, 28672, 32768, 40960, 49152,
    };

    private static readonly ParamInfo[] ParamList =
    {
        new("spacing", "16", "bytes between branches: 4, 8, 16, 32 or 64"),
        new("type", "unconditional", "unconditional, conditional (always taken) or mixed (alternating)"),
        new("vary", "0", "x86: add 0-6 extra nops after each branch to vary spacing"),
    };

    public BtbTest() : base("btb", "Branch Target Buffer: taken branch chain (time per branch)", "frontend", DefaultBranchCounts)
    {
        DivideTimeByCount = true;
        CountLabel = "branches";
    }

    public override IReadOnlyList<ParamInfo> Params => ParamList;

    /// <summary>Accept AsmGen style names such as btb16unconditional, btb4conditional.
    /// Its name for the mixed type ends in "mix".</summary>
    public static bool TryParseAlias(string name, RunOptions o)
    {
        string n = name.ToLowerInvariant();
        if (!n.StartsWith("btb") || n == "btb") return false;
        int i = 3;
        while (i < n.Length && char.IsDigit(n[i])) i++;
        if (i == 3) return false;
        string spacing = n.Substring(3, i - 3);
        bool vary = i < n.Length && n[i] == 'v';
        if (vary) i++;
        string rest = n.Substring(i);
        string? type = rest.Length == 0 ? "unconditional"
            : "unconditional".StartsWith(rest) ? "unconditional"
            : "conditional".StartsWith(rest) ? "conditional"
            : "mixed".StartsWith(rest) || rest.EndsWith("mix") ? "mixed" : null;
        if (type == null) return false;
        o.Params.TryAdd("spacing", spacing);
        o.Params.TryAdd("type", type);
        if (vary) o.Params.TryAdd("vary", "1");
        return true;
    }

    private static (int spacing, BranchType type, bool vary) Read(BenchContext ctx)
    {
        int spacing = ctx.ParamInt("spacing", 16);
        if (spacing is not (4 or 8 or 16 or 32 or 64)) throw new ArgumentException("spacing must be 4, 8, 16, 32 or 64");
        BranchType type = ctx.Param("type", "unconditional").ToLowerInvariant() switch
        {
            "unconditional" or "u" or "jmp" => BranchType.Unconditional,
            "conditional" or "c" or "cond" => BranchType.Conditional,
            "mixed" or "m" => BranchType.Mixed,
            string t when t.EndsWith("mix") => BranchType.Mixed,
            string t => throw new ArgumentException($"unknown branch type '{t}'"),
        };
        return (spacing, type, ctx.ParamBool("vary", false));
    }

    protected override string Title(BenchContext ctx)
    {
        var (spacing, type, vary) = Read(ctx);
        return $"Branch Target Buffer, {type.ToString().ToLowerInvariant()} branch every {spacing} bytes{(vary ? " (varied spacing)" : "")} (time per branch)";
    }

    protected override (nint, nint, nint) Args(BenchContext ctx) => (0, 0, 0);

    protected override void EmitX64(X64Assembler a, int count, BenchContext ctx)
    {
        var (spacing, type, vary) = Read(ctx);
        a.FuncEnter();
        a.Align(Math.Max(ctx.Options.LoopAlign, spacing));
        Label loop = a.Here("loop");
        a.Xor(RAX, RAX);
        if (type == BranchType.Mixed) a.Align(64);
        int spacingNops = 0;
        for (int i = 1; i < count; i++)
        {
            Label next = a.NewLabel();
            bool cond = type == BranchType.Conditional || (type == BranchType.Mixed && (i & 1) != 0);
            if (cond)
            {
                a.Test(RAX, RAX);
                a.Jz(next, JumpSize.Short);
            }
            else
            {
                a.Jmp(next, JumpSize.Short);
            }
            a.Align(spacing);
            if (vary)
            {
                a.Nop(spacingNops);
                if (++spacingNops > 6) spacingNops = 0;
            }
            a.Bind(next);
        }
        a.Dec(RCX);
        a.Jne(loop);
        a.FuncExit();
    }

    protected override void EmitArm64(Arm64Assembler a, int count, BenchContext ctx)
    {
        var (spacing, type, _) = Read(ctx);
        int pad = spacing / 4 - 1;
        a.FuncEnter();
        a.Mov(X9, 1);
        a.Align(Math.Max(ctx.Options.LoopAlign, 16));
        Label loop = a.Here("loop");
        for (int i = 1; i < count; i++)
        {
            Label next = a.NewLabel();
            bool cond = type == BranchType.Conditional || (type == BranchType.Mixed && (i & 1) != 0);
            if (cond) a.Cbnz(X9, next);
            else a.B(next);
            a.Nop(pad);
            a.Bind(next);
        }
        a.Nop(pad);
        a.Sub(X0, X0, 1);
        a.CbnzLoop(X0, loop);
        a.FuncExit();
    }
}

/// <summary>AsmGen ReturnStackTest: nested calls of increasing depth; time per call+return pair.</summary>
public sealed class ReturnStackTest : SweepBenchmark
{
    public ReturnStackTest() : base("returnstack", "Return stack depth (time per call/return pair)", "frontend", Counts.Range(1, 256, 1))
    {
        DivideTimeByCount = true;
        CountLabel = "depth";
    }

    protected override (nint, nint, nint) Args(BenchContext ctx) => (0, 0, 0);

    protected override void EmitX64(X64Assembler a, int depth, BenchContext ctx)
    {
        var funcs = new Label[depth];
        for (int i = 0; i < depth; i++) funcs[i] = a.NewLabel("f" + i);
        a.FuncEnter();
        a.Xor(RAX, RAX);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        a.Call(funcs[0]);
        a.Dec(RCX);
        a.Jne(loop);
        a.FuncExit();
        // A distinct function per level so a single-entry predictor cannot cover it;
        // 128-byte alignment between call sites and returns (AsmGen issue #14).
        for (int i = 0; i < depth; i++)
        {
            a.Align(128);
            a.Bind(funcs[i]);
            if (i < depth - 1)
            {
                a.Add(RAX, RCX);
                a.Call(funcs[i + 1]);
            }
            a.Align(128);
            a.Ret();
        }
    }

    protected override void EmitArm64(Arm64Assembler a, int depth, BenchContext ctx)
    {
        var funcs = new Label[depth];
        for (int i = 0; i < depth; i++) funcs[i] = a.NewLabel("f" + i);
        a.FuncEnter();
        a.Mov(X9, 0);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        a.Bl(funcs[0]);
        a.Sub(X0, X0, 1);
        a.Cbnz(X0, loop);
        a.FuncExit();
        for (int i = 0; i < depth; i++)
        {
            a.Bind(funcs[i]);
            a.Add(X9, X9, X0);
            if (i < depth - 1)
            {
                a.Stp(X29, X30, PreIndex(SP, -16));
                a.Bl(funcs[i + 1]);
                a.Ldp(X29, X30, PostIndex(SP, 16));
            }
            a.Ret();
        }
    }
}

/// <summary>AsmGen AddLoopTest / NopLoopTest: loop body size sweep; time per instruction shows
/// frontend bandwidth from each cache level (loop buffer, op cache, L1i, L2...).</summary>
public sealed class LoopTest : SweepBenchmark
{
    private readonly bool _nops;

    public LoopTest(bool nops)
        : base(nops ? "noploop" : "addloop",
            nops ? "NOP throughput for various loop sizes (time per instruction)" : "ADD throughput for various loop sizes, avoids NOP fusion (time per instruction)",
            "frontend", Counts.Range(4, 2048, 16))
    {
        _nops = nops;
        DivideTimeByCount = true;
        CountLabel = "instructions";
    }

    protected override (nint, nint, nint) Args(BenchContext ctx) => (0, 0, 0);

    protected override void EmitX64(X64Assembler a, int count, BenchContext ctx)
    {
        a.FuncEnter();
        a.Mov(R11, 1);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        Gp[] regs = { R15, R14, R13, R12 };
        for (int i = 0; i < count - 2; i++)
        {
            if (_nops) a.Nop();
            else a.Add(regs[i & 3], R11);
        }
        a.Dec(RCX);
        a.Jnz(loop);
        a.FuncExit();
    }

    protected override void EmitArm64(Arm64Assembler a, int count, BenchContext ctx)
    {
        a.FuncEnter();
        a.Mov(X11, 1);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        XReg[] regs = { X15, X14, X13, X12 };
        for (int i = 0; i < count - 2; i++)
        {
            if (_nops) a.Nop();
            else a.Add(regs[i & 3], regs[i & 3], X11);
        }
        a.Sub(X0, X0, 1);
        a.CbnzLoop(X0, loop);
        a.FuncExit();
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using MicroJitBench.Bench;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Jit;
using MicroJitBench.Platform;
using static MicroJitBench.Emit.Arm64.Arm64Regs;
using static MicroJitBench.Emit.X64.X64Regs;
using A64Cond = MicroJitBench.Emit.Arm64.Cond;

namespace MicroJitBench.Tests;

/// <summary>Writes a matrix (rows = branch counts, columns = x values) the way AsmGen's printResultFloatArr does.</summary>
internal sealed class Matrix
{
    private readonly StringBuilder _sb = new();
    public readonly string Name, Title, Header;

    public Matrix(string name, string title, string corner, int[] columns)
    {
        Name = name;
        Title = title;
        var h = new StringBuilder(corner);
        foreach (int c in columns) h.Append(',').Append(c);
        Header = h.ToString();
    }

    public static string Row(int rowKey, double[] values)
    {
        var sb = new StringBuilder();
        sb.Append(rowKey);
        foreach (double v in values) sb.Append(',').Append(ResultWriter.F(v));
        return sb.ToString();
    }

    public void Buffer(string row) => _sb.AppendLine(row);

    public void Flush(ResultWriter w)
    {
        w.Begin(Name, Title, Header);
        foreach (string line in _sb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)) w.Row(line.TrimEnd('\r'));
        w.End();
    }
}

/// <summary>
/// AsmGen BranchHistoryTest: each of N branches follows its own random taken/not-taken pattern of
/// length L. Time per branch rises once the predictor cannot track N patterns of length L.
/// Compared against all-zero (perfectly predictable) patterns.
/// </summary>
public sealed unsafe class BranchHistoryTest : Benchmark
{
    private static readonly int[] DefaultHistory =
    {
        2, 4, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256, 512, 600, 768, 1024, 1536, 2048, 3072, 4096,
        5120, 6144, 8192, 10240, 12288, 16384, 24576, 32768,
    };

    private static readonly int[] DefaultBranches = { 1, 2, 4, 8, 16, 32, 64, 128, 256, 512 };

    private static readonly ParamInfo[] ParamList =
    {
        new("branches", "1,2,4,...,512", "branch counts (matrix rows); counts/--range set the history lengths (columns)"),
    };

    public BranchHistoryTest() : base("branchhist", "Branch predictor pattern recognition (ns per branch)", "branch") { }

    public override IReadOnlyList<ParamInfo> Params => ParamList;
    public override string DefaultCountsText => "history " + Counts.Describe(DefaultHistory);

    public override bool IsSupported(out string? reason) { reason = null; return true; }

    public override void Run(BenchContext ctx)
    {
        int[] history = ctx.ResolveCounts(DefaultHistory);
        int[] branches = ctx.ParamCounts("branches", DefaultBranches);
        var random = new Matrix("branchhist", "Branch history, random patterns (ns per branch)", "branches\\history", history);
        var predictable = new Matrix("branchhist_predictable", "Branch history, all not-taken (ns per branch)", "branches\\history", history);
        var rng = new Rng(ctx.Options.Seed);
        ctx.Out.Begin("branchhist_points", "Branch history (per point)", "branches,history,random_ns,predictable_ns");
        foreach (int b in branches)
        {
            using JitFunction f = ctx.Compile($"branchhist{b}", a => EmitX64(a, b, ctx), a => EmitArm64(a, b, ctx));
            ulong iterations = Math.Max(1, ctx.Scaled(320_000_000) / (ulong)b);
            var rowR = new double[history.Length];
            var rowP = new double[history.Length];
            for (int h = 0; h < history.Length; h++)
            {
                rowR[h] = Measure(ctx, f, b, history[h], iterations, ref rng, randomize: true);
                rowP[h] = Measure(ctx, f, b, history[h], iterations, ref rng, randomize: false);
                ctx.Out.Row($"{b},{history[h]},{ResultWriter.F(rowR[h])},{ResultWriter.F(rowP[h])}");
            }
            random.Buffer(Matrix.Row(b, rowR));
            predictable.Buffer(Matrix.Row(b, rowP));
        }
        ctx.Out.End();
        random.Flush(ctx.Out);
        predictable.Flush(ctx.Out);
    }

    private static double Measure(BenchContext ctx, JitFunction f, int branches, int historyLen, ulong iterations, ref Rng rng, bool randomize)
    {
        // uint32_t** arr: branches pointers, then branches * historyLen pattern entries
        nuint ptrBytes = (nuint)branches * 8;
        nuint total = ptrBytes + (nuint)branches * (nuint)historyLen * 4;
        byte* mem = (byte*)NativeMemory.AlignedAlloc(total, 64);
        try
        {
            ulong* ptrs = (ulong*)mem;
            uint* patterns = (uint*)(mem + ptrBytes);
            long ones = 0;
            for (int i = 0; i < branches; i++)
            {
                uint* p = patterns + (long)i * historyLen;
                ptrs[i] = (ulong)p;
                for (int j = 0; j < historyLen; j++)
                {
                    p[j] = randomize ? (uint)(rng.Next() >> 63) : 0;
                    ones += p[j];
                }
            }
            double sec = ctx.Measure(f, iterations, (nint)mem, historyLen);
            if (ctx.Options.Verbose && randomize)
                Log.Debug($"  branches {branches}, history {historyLen}: {100.0 * ones / ((double)branches * historyLen):F1}% taken-pattern ones, " +
                          $"{100.0 * ctx.LastResult / ((double)iterations * branches):F1}% counted");
            return sec * 1e9 / ((double)iterations * branches);
        }
        finally
        {
            NativeMemory.AlignedFree(mem);
        }
    }

    // rcx = iterations, rdx = pattern array pointers, r8 = history length
    private static void EmitX64(X64Assembler a, int branches, BenchContext ctx)
    {
        a.FuncEnter();
        a.Xor(EBX, EBX);   // index into the pattern arrays
        a.Xor(EAX, EAX);   // count of non-zero pattern entries (keeps the work observable)
        a.Xor(R9D, R9D);   // zero for the branchless wrap-around
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        a.Xor(R11D, R11D);
        for (int i = 0; i < branches; i++)
        {
            Label zero = a.NewLabel();
            a.Mov(R10, Mem(RDX, R11, 8));
            a.Inc(R11);
            a.Mov(ESI, Mem(R10, RBX, 4));
            a.Test(ESI, ESI);
            a.Jz(zero, JumpSize.Short);
            a.Inc(RAX);
            a.Bind(zero);
        }
        // wrap the pattern index without a branch so the loop adds no history noise
        a.Inc(RBX);
        a.Cmp(RBX, R8);
        a.Cmov(Emit.X64.Cond.E, RBX, R9);
        a.Dec(RCX);
        a.Jnz(loop);
        a.FuncExit();
    }

    // x0 = iterations, x1 = pattern array pointers, x2 = history length
    private static void EmitArm64(Arm64Assembler a, int branches, BenchContext ctx)
    {
        a.FuncEnter();
        a.Mov(W16, 0);
        a.Mov(X12, 0);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        a.Mov(W14, 0);
        for (int i = 0; i < branches; i++)
        {
            Label zero = a.NewLabel();
            a.Ldr(X15, Mem(X1, W14, Ext.Uxtw, 3));
            a.Add(W14, W14, 1);
            a.Ldr(W13, Mem(X15, W16, Ext.Uxtw, 2));
            a.Cbnz(X13, zero);
            a.Add(X12, X12, 1);
            a.Bind(zero);
        }
        a.Add(W16, W16, 1);
        a.Cmp(W16, W2);
        a.Csel(W16, WZR, W16, A64Cond.EQ);
        a.Sub(X0, X0, 1);
        a.CbnzLoop(X0, loop);
        a.Mov(X0, X12);
        a.FuncExit();
    }
}

/// <summary>
/// AsmGen IndirectBranchTest: N indirect branches each cycling through T targets. Since the code
/// is generated in-process, jump tables are filled with the real target addresses directly.
/// The reference run sends every branch to the same (middle) target.
/// </summary>
public sealed unsafe class IndirectBranchTest : Benchmark
{
    private static readonly int[] DefaultTargets = { 2, 4, 8, 12, 16, 24, 32, 48, 64, 96, 128, 160, 192, 256, 384, 512 };
    private static readonly int[] DefaultBranches = { 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024 };

    private static readonly ParamInfo[] ParamList =
    {
        new("branches", "1,2,4,...,1024", "indirect branch counts (matrix rows); counts/--range set the target counts (columns)"),
        new("assist", "0", "add global-history assist branches that correlate with the target index"),
        new("random", "0", "pick targets randomly instead of cycling through them"),
    };

    public IndirectBranchTest() : base("indirectbranch", "Indirect branch prediction (ns per branch)", "branch") { }

    public override IReadOnlyList<ParamInfo> Params => ParamList;
    public override string DefaultCountsText => "targets " + Counts.Describe(DefaultTargets);

    public override bool IsSupported(out string? reason) { reason = null; return true; }

    public override void Run(BenchContext ctx)
    {
        int[] targets = ctx.ResolveCounts(DefaultTargets);
        int[] branches = ctx.ParamCounts("branches", DefaultBranches);
        bool assist = ctx.ParamBool("assist", false);
        bool random = ctx.ParamBool("random", false);
        var rng = new Rng(ctx.Options.Seed);
        var main = new Matrix("indirectbranch", $"Indirect branch, {(random ? "random" : "cycling")} targets (ns per branch)", "branches\\targets", targets);
        var reference = new Matrix("indirectbranch_reference", "Indirect branch, single target (ns per branch)", "branches\\targets", targets);
        ctx.Out.Begin("indirectbranch_points", "Indirect branch (per point)", "branches,targets,ns,reference_ns");
        foreach (int b in branches)
        {
            ulong iterations = Math.Max(1, ctx.Scaled(80_000_000) / (ulong)b);
            var rowM = new double[targets.Length];
            var rowR = new double[targets.Length];
            for (int t = 0; t < targets.Length; t++)
            {
                int tc = targets[t];
                Label[][] labels = new Label[b][];
                using JitFunction f = ctx.Compile($"indirect{b}x{tc}",
                    a => EmitX64(a, b, tc, assist, labels, ctx),
                    a => EmitArm64(a, b, tc, assist, labels, ctx));
                rowM[t] = Measure(ctx, f, labels, b, tc, iterations, random ? 1 : 0, ref rng);
                rowR[t] = Measure(ctx, f, labels, b, tc, iterations, 2, ref rng);
                ctx.Out.Row($"{b},{tc},{ResultWriter.F(rowM[t])},{ResultWriter.F(rowR[t])}");
            }
            main.Buffer(Matrix.Row(b, rowM));
            reference.Buffer(Matrix.Row(b, rowR));
        }
        ctx.Out.End();
        main.Flush(ctx.Out);
        reference.Flush(ctx.Out);
    }

    /// <param name="mode">0 = cycle through targets, 1 = random, 2 = always the middle target.</param>
    private static double Measure(BenchContext ctx, JitFunction f, Label[][] labels, int branches, int targets, ulong iterations, int mode, ref Rng rng)
    {
        // layout: select ptrs[branches], table ptrs[branches], select[branches][targets] (u32), tables[branches][targets] (u64)
        nuint total = (nuint)branches * 16 + (nuint)branches * (nuint)targets * 12 + 64;
        byte* mem = (byte*)NativeMemory.AlignedAlloc(total, 64);
        try
        {
            ulong* selPtrs = (ulong*)mem;
            ulong* tablePtrs = selPtrs + branches;
            ulong* tables = tablePtrs + branches;
            uint* select = (uint*)(tables + (long)branches * targets);
            for (int i = 0; i < branches; i++)
            {
                ulong* table = tables + (long)i * targets;
                uint* sel = select + (long)i * targets;
                selPtrs[i] = (ulong)sel;
                tablePtrs[i] = (ulong)table;
                for (int j = 0; j < targets; j++)
                {
                    table[j] = (ulong)f.AddressOf(labels[i][j]);
                    sel[j] = mode switch { 0 => (uint)j, 1 => rng.Below((uint)targets), _ => (uint)(targets / 2) };
                }
            }
            double sec = ctx.Measure(f, iterations, (nint)selPtrs, targets, (nint)tablePtrs);
            return sec * 1e9 / ((double)iterations * branches);
        }
        finally
        {
            NativeMemory.AlignedFree(mem);
        }
    }

    // rcx = iterations, rdx = target selection arrays, r8 = pattern length, r9 = jump tables
    private static void EmitX64(X64Assembler a, int branches, int targets, bool assist, Label[][] labels, BenchContext ctx)
    {
        a.FuncEnter();
        a.Xor(EBX, EBX);
        a.Xor(R12D, R12D);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        a.Xor(R11D, R11D);
        for (int i = 0; i < branches; i++)
        {
            a.Mov(R15, Mem(R9, R11, 8));     // jump table
            a.Mov(R10, Mem(RDX, R11, 8));    // target selection array
            a.Inc(R11);
            a.Mov(EAX, Mem(R10, RBX, 4));    // target index for this iteration
            a.Mov(R14, Mem(R15, RAX, 8));    // target address
            if (assist)
            {
                a.Mov(ESI, 1);
                for (int bit = 0; bit < 7; bit++)
                {
                    Label skip = a.NewLabel();
                    a.Test(EAX, ESI);
                    a.Jnz(skip, JumpSize.Short);
                    a.Nop();
                    a.Bind(skip);
                    a.Shl(ESI, 1);
                }
            }
            a.Jmp(R14);
            labels[i] = new Label[targets];
            for (int t = 0; t < targets; t++)
            {
                labels[i][t] = a.Here();
                a.Nop();
            }
        }
        a.Inc(RBX);
        a.Cmp(R8, RBX);
        a.Cmov(Emit.X64.Cond.E, RBX, R12);
        a.Dec(RCX);
        a.Jnz(loop);
        a.FuncExit();
    }

    // x0 = iterations, x1 = target selection arrays, x2 = pattern length, x3 = jump tables
    private static void EmitArm64(Arm64Assembler a, int branches, int targets, bool assist, Label[][] labels, BenchContext ctx)
    {
        a.FuncEnter();
        a.Mov(W16, 0);
        a.Align(ctx.Options.LoopAlign);
        Label loop = a.Here("loop");
        a.Mov(W14, 0);
        for (int i = 0; i < branches; i++)
        {
            a.Ldr(X9, Mem(X3, W14, Ext.Uxtw, 3));     // jump table
            a.Ldr(X15, Mem(X1, W14, Ext.Uxtw, 3));    // target selection array
            a.Add(W14, W14, 1);
            a.Ldr(W13, Mem(X15, W16, Ext.Uxtw, 2));   // target index
            a.Ldr(X17, Mem(X9, W13, Ext.Uxtw, 3));    // target address
            if (assist)
            {
                a.Mov(W8, 1);
                for (int bit = 0; bit < 4; bit++)
                {
                    Label skip = a.NewLabel();
                    a.And(W12, W13, W8);
                    a.Cbnz(W12, skip);
                    a.Nop();
                    a.Bind(skip);
                    a.Lsl(W8, W8, 1);
                }
            }
            a.Br(X17);
            a.Nop();
            labels[i] = new Label[targets];
            for (int t = 0; t < targets; t++)
            {
                labels[i][t] = a.Here();
                a.Nop();
            }
        }
        a.Add(W16, W16, 1);
        a.Cmp(W16, W2);
        a.Csel(W16, WZR, W16, A64Cond.EQ);
        a.Sub(X0, X0, 1);
        a.CbnzLoop(X0, loop);
        a.FuncExit();
    }
}

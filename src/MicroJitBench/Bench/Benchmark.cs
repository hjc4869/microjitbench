using System;
using System.Collections.Generic;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Jit;
using MicroJitBench.Platform;

namespace MicroJitBench.Bench;

public sealed record ParamInfo(string Name, string Default, string Help);

/// <summary>A measurement. Implement <see cref="Run"/> directly for unusual tests, or derive from
/// <see cref="SweepBenchmark"/> / <see cref="StructureTest"/> for the common count sweep.</summary>
public abstract class Benchmark
{
    public string Name { get; }
    public string Description { get; }
    public string Category { get; }

    protected Benchmark(string name, string description, string category)
    {
        Name = name;
        Description = description;
        Category = category;
    }

    public virtual IReadOnlyList<ParamInfo> Params => Array.Empty<ParamInfo>();

    /// <summary>Default data points, for listings.</summary>
    public virtual string DefaultCountsText => "";

    /// <summary>Whether the host CPU can run this test; <paramref name="reason"/> explains a no.</summary>
    public abstract bool IsSupported(out string? reason);

    public abstract void Run(BenchContext ctx);

    protected static bool Need(CpuFeature f, out string? reason)
    {
        if (Cpu.Has(f)) { reason = null; return true; }
        reason = "needs " + f.ToString().ToLowerInvariant().Replace(", ", "+");
        return false;
    }
}

/// <summary>
/// One generated function per data point (count), each timed separately: the shape of almost every
/// AsmGen test. Subclasses only emit code.
/// </summary>
public abstract class SweepBenchmark : Benchmark
{
    protected SweepBenchmark(string name, string description, string category, int[] defaultCounts)
        : base(name, description, category)
    {
        DefaultCounts = defaultCounts;
    }

    public int[] DefaultCounts { get; }

    public override string DefaultCountsText => Counts.Describe(DefaultCounts);

    /// <summary>Report time per count unit (e.g. per branch) instead of per loop iteration; total work
    /// is <see cref="BenchContext.TotalUnits"/> units.</summary>
    public bool DivideTimeByCount { get; init; }

    public string CountLabel { get; init; } = "count";

    /// <summary>Required CPU features per architecture (checked by <see cref="IsSupported"/>).</summary>
    public CpuFeature X64Requires { get; init; }
    public CpuFeature Arm64Requires { get; init; }

    protected virtual bool HasX64 => true;
    protected virtual bool HasArm64 => true;

    public override bool IsSupported(out string? reason)
    {
        bool x64 = Host.Arch == CpuArch.X64;
        if (!(x64 ? HasX64 : HasArm64))
        {
            reason = x64 ? "no x86-64 implementation" : "no arm64 implementation";
            return false;
        }
        CpuFeature req = x64 ? X64Requires : Arm64Requires;
        if (req == CpuFeature.None) { reason = null; return true; }
        return Need(req, out reason);
    }

    /// <summary>Emit a complete function (FuncEnter ... FuncExit). Arguments after FuncEnter:
    /// rcx/x0 = iterations, rdx/x1 = arg1, r8/x2 = arg2, r9/x3 = arg3.</summary>
    protected abstract void EmitX64(X64Assembler a, int count, BenchContext ctx);
    protected abstract void EmitArm64(Arm64Assembler a, int count, BenchContext ctx);

    /// <summary>Arguments 1-3 (default: pointer chasing list, float array, nothing).</summary>
    protected virtual (nint, nint, nint) Args(BenchContext ctx) => (ctx.Data.A, ctx.Data.Fp, 0);

    /// <summary>Table title (defaults to the description; override to show parameters).</summary>
    protected virtual string Title(BenchContext ctx) => Description;

    public override void Run(BenchContext ctx)
    {
        int[] counts = ctx.ResolveCounts(DefaultCounts);
        (nint a1, nint a2, nint a3) = Args(ctx);
        ctx.Out.Begin(Name, Title(ctx), CountLabel + ",ns" + ctx.CyclesHeader);
        foreach (int count in counts)
        {
            using JitFunction f = ctx.Compile(Name + count, a => EmitX64(a, count, ctx), a => EmitArm64(a, count, ctx));
            ulong iters = DivideTimeByCount ? Math.Max(1, ctx.TotalUnits / (ulong)Math.Max(1, count)) : ctx.Iterations;
            double sec = ctx.Measure(f, iters, a1, a2, a3);
            double units = DivideTimeByCount ? (double)iters * count : iters;
            ctx.Out.Row($"{count},{ctx.FormatTime(sec * 1e9 / units)}");
        }
        ctx.Out.End();
    }

    /// <summary>Emit <paramref name="n"/> instructions cycling through <paramref name="ops"/>.</summary>
    protected static void Repeat<TAsm>(TAsm a, Action<TAsm>[] ops, int n)
    {
        if (n > 0 && ops.Length == 0) throw new InvalidOperationException("filler instruction list is empty");
        for (int i = 0; i < n; i++) ops[i % ops.Length](a);
    }
}

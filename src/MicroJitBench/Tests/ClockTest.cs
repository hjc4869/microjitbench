using System;
using System.Collections.Generic;
using MicroJitBench.Bench;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Jit;
using static MicroJitBench.Emit.Arm64.Arm64Regs;
using static MicroJitBench.Emit.X64.X64Regs;

namespace MicroJitBench.Tests;

/// <summary>
/// Estimates the core clock from a chain of dependent integer adds (1 cycle latency on every
/// x86-64 and arm64 core this targets). Used by --cycles to add a cycles column.
/// </summary>
public sealed class ClockTest : Benchmark
{
    private const int ChainLength = 256;

    public ClockTest() : base("clock", "Core clock estimate from a dependent add chain", "misc") { }

    public override bool IsSupported(out string? reason) { reason = null; return true; }

    public override IReadOnlyList<ParamInfo> Params => Array.Empty<ParamInfo>();

    public static JitFunction Compile(BenchContext ctx) => ctx.Compile("clock",
        a =>
        {
            a.FuncEnter();
            a.Xor(EAX, EAX);
            a.Mov(R8, 1);
            a.Align(64);
            Label loop = a.Here();
            for (int i = 0; i < ChainLength; i++) a.Add(RAX, R8);
            a.Dec(RCX);
            a.Jnz(loop);
            a.FuncExit();
        },
        a =>
        {
            a.FuncEnter();
            a.Mov(X9, 0);
            a.Mov(X10, 1);
            a.Align(64);
            Label loop = a.Here();
            for (int i = 0; i < ChainLength; i++) a.Add(X9, X9, X10);
            a.Sub(X0, X0, 1);
            a.Cbnz(X0, loop);
            a.Mov(X0, X9);
            a.FuncExit();
        });

    /// <summary>Best of several ~20 ms runs, in GHz.</summary>
    public static double Estimate(BenchContext ctx)
    {
        using JitFunction f = Compile(ctx);
        ulong iterations = ctx.Options.Smoke ? 1000UL : 400_000UL;
        f.Call(iterations / 10); // warm up / ramp the clock
        double best = double.MaxValue;
        for (int i = 0; i < 7; i++)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            f.Call(iterations);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            best = Math.Min(best, (t1 - t0) / (double)System.Diagnostics.Stopwatch.Frequency);
        }
        return iterations * (double)ChainLength / best / 1e9;
    }

    public override void Run(BenchContext ctx)
    {
        double ghz = Estimate(ctx);
        ctx.Out.Begin(Name, Description, "ghz,ns_per_add");
        ctx.Out.Row($"{ResultWriter.F(ghz)},{ResultWriter.F(1 / ghz)}");
        ctx.Out.End();
    }
}

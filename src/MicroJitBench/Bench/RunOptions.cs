using System;
using System.Collections.Generic;
using MicroJitBench.Memory;

namespace MicroJitBench.Bench;

/// <summary>Everything the user can change at run time (no recompilation needed).</summary>
public sealed class RunOptions
{
    public const ulong DefaultIterations = 5_000_000;
    public const uint DefaultListSize = 128 * 1024 * 1024 / 4; // 128 MiB of int32

    /// <summary>Loop iterations for structure tests (AsmGen's structIterations). Tests that divide
    /// time by count run <c>100 * Iterations</c> units in total.</summary>
    public ulong Iterations = DefaultIterations;

    /// <summary>Pointer chasing list size in 32-bit elements.</summary>
    public uint ListSize = DefaultListSize;

    /// <summary>Data points; null means the test's default range.</summary>
    public int[]? Counts;

    /// <summary>Run the same generated function on this many threads at once.</summary>
    public int Threads = 1;

    /// <summary>CPUs to pin to; thread i uses Affinity[i % Length]. Null = no pinning.</summary>
    public int[]? Affinity;

    /// <summary>Measure each point this many times and report the fastest.</summary>
    public int Repeat = 1;

    /// <summary>Untimed calls (with Iterations/16) before the first timed one.</summary>
    public int Warmup;

    public PageRequest CodePages = PageRequest.Default;
    public PageRequest DataPages = PageRequest.Default;

    /// <summary>Alignment of the measured loop entry (bytes).</summary>
    public int LoopAlign = 64;

    public ulong Seed = (ulong)DateTime.UtcNow.Ticks;

    /// <summary>Known core clock in GHz, or 0. Enables a cycles column.</summary>
    public double ClockGhz;

    /// <summary>Estimate the clock with a dependent add chain before running tests.</summary>
    public bool MeasureClock;

    /// <summary>Call every function through a harness that verifies callee-saved registers.</summary>
    public bool AbiCheck;

    /// <summary>Tiny iteration counts and sampled data points: a fast "does every test run" check.</summary>
    public bool Smoke;

    public bool Verbose;
    public bool Quiet;

    /// <summary>Also write one CSV per test into this directory.</summary>
    public string? OutDir;

    /// <summary>Test specific parameters (-p key=value).</summary>
    public Dictionary<string, string> Params = new(StringComparer.OrdinalIgnoreCase);

    public RunOptions Clone()
    {
        var o = (RunOptions)MemberwiseClone();
        o.Params = new Dictionary<string, string>(Params, StringComparer.OrdinalIgnoreCase);
        return o;
    }
}

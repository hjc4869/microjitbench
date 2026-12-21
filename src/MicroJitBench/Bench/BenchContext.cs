using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Jit;
using MicroJitBench.Platform;

namespace MicroJitBench.Bench;

/// <summary>Services available to a running benchmark: options, shared data, compilation and timing.</summary>
public sealed class BenchContext : IDisposable
{
    public RunOptions Options { get; }
    public TestData Data { get; }
    public ResultWriter Out { get; }

    /// <summary>Core clock in GHz if known (from --clock or --cycles), else 0.</summary>
    public double ClockGhz { get; set; }

    private readonly bool _ownsData;

    /// <param name="sharedData">Reuse another context's arrays (they are only built once per process).</param>
    public BenchContext(RunOptions options, ResultWriter output, TestData? sharedData = null)
    {
        Options = options;
        _ownsData = sharedData == null;
        Data = sharedData ?? new TestData(options);
        Out = output;
        ClockGhz = options.ClockGhz;
    }

    /// <summary>Structure test loop iterations (AsmGen structIterations).</summary>
    public ulong Iterations => Options.Iterations;

    /// <summary>Total work units for tests that divide time by count (AsmGen: 100 * structIterations).</summary>
    public ulong TotalUnits => 100 * Options.Iterations;

    /// <summary>Scale an AsmGen hard-coded iteration count (tuned for the default 5M) by -iterations.</summary>
    public ulong Scaled(ulong atDefault) => Math.Max(1, (ulong)((double)atDefault * Options.Iterations / RunOptions.DefaultIterations));

    public int[] ResolveCounts(int[] defaults)
    {
        int[] c = Options.Counts ?? defaults;
        return Options.Smoke && Options.Counts == null ? Counts.Sample(c) : c;
    }

    // ------------------------------------------------------------------ parameters

    public string Param(string key, string def) => Options.Params.TryGetValue(key, out string? v) ? v : def;

    public int ParamInt(string key, int def)
    {
        if (!Options.Params.TryGetValue(key, out string? v)) return def;
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : throw new ArgumentException($"parameter {key}={v} is not an integer");
    }

    public bool ParamBool(string key, bool def)
    {
        if (!Options.Params.TryGetValue(key, out string? v)) return def;
        return v.ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" or "" => true,
            "0" or "false" or "no" or "off" => false,
            _ => throw new ArgumentException($"parameter {key}={v} is not a boolean"),
        };
    }

    public int[] ParamCounts(string key, int[] def)
    {
        if (!Options.Params.TryGetValue(key, out string? v)) return Options.Smoke ? Counts.Sample(def) : def;
        if (!Counts.TryParse(v, out int[] c, out string? err)) throw new ArgumentException($"parameter {key}: {err}");
        return c;
    }

    // ------------------------------------------------------------------ compilation

    /// <summary>Generate a function for the host architecture.</summary>
    public JitFunction Compile(string name, Action<X64Assembler>? x64, Action<Arm64Assembler>? arm64)
    {
        if (Host.Arch == CpuArch.X64)
        {
            if (x64 == null) throw new NotSupportedException($"{name} has no x86-64 implementation");
            X64Assembler a = JitCompiler.NewX64();
            x64(a);
            return Finish(a, name);
        }
        else
        {
            if (arm64 == null) throw new NotSupportedException($"{name} has no arm64 implementation");
            Arm64Assembler a = JitCompiler.NewArm64();
            arm64(a);
            return Finish(a, name);
        }
    }

    private JitFunction Finish(Emit.AssemblerBase a, string name)
    {
        JitFunction f = JitCompiler.Compile(a, name, Options.CodePages);
        if (f.PageNote != null) Log.Warn($"{name}: {f.PageNote}");
        if (Options.Verbose)
        {
            string huge = Host.IsLinux && f.Backing != Memory.PageKind.Default
                ? $", {Host.FormatSize(Memory.PageSizes.LinuxHugeBackedBytes(f.RegionAddress))} huge-backed" : "";
            Log.Debug($"  {name}: {f.CodeSize} bytes at 0x{f.Address:x} ({Host.FormatSize(f.PageSize)} pages{huge})");
        }
        return f;
    }

    // ------------------------------------------------------------------ timing

    /// <summary>Run <paramref name="f"/> and return the elapsed seconds (best of --repeat).</summary>
    public double Measure(JitFunction f, ulong iterations, nint a1, nint a2 = 0, nint a3 = 0)
    {
        if (Options.Warmup > 0)
        {
            ulong w = Math.Max(1, iterations / 16);
            for (int i = 0; i < Options.Warmup; i++)
            {
                Data.StartChains(w);
                Invoke(f, w, a1, a2, a3);
            }
        }
        double best = double.MaxValue;
        for (int r = 0; r < Math.Max(1, Options.Repeat); r++)
        {
            Data.StartChains(iterations);
            best = Math.Min(best, Options.Threads <= 1 ? MeasureSingle(f, iterations, a1, a2, a3) : MeasureThreads(f, iterations, a1, a2, a3));
        }
        return best;
    }

    /// <summary>Last return value of the generated function (first thread when multi-threaded).</summary>
    public ulong LastResult { get; private set; }

    private ulong Invoke(JitFunction f, ulong a0, nint a1, nint a2, nint a3) =>
        Options.AbiCheck ? AbiHarness.Call(f, a0, a1, a2, a3) : f.Call(a0, a1, a2, a3);

    private double MeasureSingle(JitFunction f, ulong it, nint a1, nint a2, nint a3)
    {
        long t0 = Stopwatch.GetTimestamp();
        LastResult = Invoke(f, it, a1, a2, a3);
        long t1 = Stopwatch.GetTimestamp();
        return (t1 - t0) / (double)Stopwatch.Frequency;
    }

    private double MeasureThreads(JitFunction f, ulong it, nint a1, nint a2, nint a3)
    {
        int n = Options.Threads;
        var threads = new Thread[n];
        var results = new ulong[n];
        Exception? failure = null;
        int ready = 0;
        int go = 0;
        for (int i = 0; i < n; i++)
        {
            int idx = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    if (Options.Affinity is { Length: > 0 } aff) Affinity.PinCurrentThread(aff[idx % aff.Length]);
                    Interlocked.Increment(ref ready);
                    while (Volatile.Read(ref go) == 0) Thread.SpinWait(32);
                    results[idx] = Invoke(f, it, a1, a2, a3);
                }
                catch (Exception e)
                {
                    failure = e;
                }
            }, 1 << 20) { IsBackground = true, Name = "mjb-worker" + i };
            threads[i].Start();
        }
        while (Volatile.Read(ref ready) < n) Thread.Sleep(0);
        long t0 = Stopwatch.GetTimestamp();
        Volatile.Write(ref go, 1);
        foreach (Thread t in threads) t.Join();
        long t1 = Stopwatch.GetTimestamp();
        if (failure != null) throw new InvalidOperationException("worker thread failed: " + failure.Message, failure);
        LastResult = results[0];
        return (t1 - t0) / (double)Stopwatch.Frequency;
    }

    // ------------------------------------------------------------------ result rows

    public string CyclesHeader => ClockGhz > 0 ? ",cycles" : "";

    public string FormatTime(double ns) => ClockGhz > 0 ? $"{ResultWriter.F(ns)},{ResultWriter.F(ns * ClockGhz)}" : ResultWriter.F(ns);

    public void Dispose()
    {
        if (_ownsData) Data.Dispose();
    }
}

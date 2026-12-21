using System;
using System.Collections.Generic;
using MicroJitBench.Bench;

namespace MicroJitBench.Tests;

/// <summary>Every available measurement. To add one, write a Benchmark (usually a StructureTest
/// entry or a SweepBenchmark subclass) and list it here.</summary>
public static class Registry
{
    private static List<Benchmark>? _all;

    public static IReadOnlyList<Benchmark> All
    {
        get
        {
            if (_all != null) return _all;
            var list = new List<Benchmark>();
            list.AddRange(StructureTests.All());
            list.Add(new BtbTest());
            list.Add(new ReturnStackTest());
            list.Add(new LoopTest(nops: false));
            list.Add(new LoopTest(nops: true));
            list.Add(new BranchHistoryTest());
            list.Add(new IndirectBranchTest());
            list.Add(new ClockTest());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Benchmark b in list)
                if (!seen.Add(b.Name)) throw new InvalidOperationException("duplicate test name " + b.Name);
            _all = list;
            return list;
        }
    }

    /// <summary>Find a test by name. AsmGen style aliases (btb16conditional) set parameters in <paramref name="o"/>.</summary>
    public static Benchmark? Find(string name, RunOptions o)
    {
        foreach (Benchmark b in All)
            if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) return b;
        if (BtbTest.TryParseAlias(name, o)) return Find("btb", o);
        return null;
    }
}

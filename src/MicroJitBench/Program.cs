using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MicroJitBench.Bench;
using MicroJitBench.Jit;
using MicroJitBench.Memory;
using MicroJitBench.Platform;
using MicroJitBench.SelfTest;
using MicroJitBench.Tests;

namespace MicroJitBench;

public static class Program
{
    public const string Version = "0.1.0";

    private const string Usage = """
        microjitbench (mjb) - CPU microarchitecture benchmarks generated at run time (AsmGen, JIT edition)

        usage: mjb [command] [tests] [options]

        commands:
          run <test[,test...]>   run tests (default when the first word is a test name)
          list                   list tests, their default ranges and support on this CPU
          help <test>            describe one test and its parameters
          info                   platform, CPU features, page sizes, JIT memory mechanism
          selftest [--smoke]     verify W^X JIT memory, ABI shim and (with --smoke) every test
          encodings x64|arm64    dump the encoder test table (for tools/verify_encodings.py)

        data points (all ranges inclusive, AsmGen GenerateCountArray style):
          -r, --range LIST       e.g. 64:800:1   16:64:4,80:512:16   1,2,4,8   1:65536:x2
              --counts LIST      same as --range
          --plan FILE            run "test [range] [key=value...]" lines from a file; iterations=N
                                 and repeat=N override the options for that line. "-" runs lines
                                 from stdin as they arrive, each answered by "# done" or "# skipped"

        measurement:
          -i, --iterations N     structure test loop iterations (default 5000000; tests that
                                 divide time by count run 100*N units)
          -l, --listsize N       pointer chasing list size in 32-bit elements (default 33554432 =
                                 128 MiB); a byte size such as 512M is also accepted
          -T, --threads N        run the same code on N threads at once
          -a, --affinity LIST    pin to CPUs (thread i -> LIST[i % len]), e.g. 0  or  0,16  or 0-3
              --qos CLASS        macOS: user-interactive (P cores) ... background (E cores)
              --repeat N         best of N runs per point (default 1)
              --warmup N         untimed warmup calls per point (default 0)
              --cycles           estimate the core clock and add a cycles column
              --clock GHZ        known core clock in GHz (adds a cycles column)
          -p, --param K=V        test parameter (also accepted as a bare K=V word)

        code generation and memory:
              --code-pages P     default | huge (Linux THP / Windows large pages) | hugetlb[:2M|1G]
              --data-pages P     same choices for the pointer chasing and data arrays
              --pages P          both of the above
              --jit-mode M       auto | protect | dualmap (Linux memfd) | mapjit (macOS)
              --align N          loop entry alignment in bytes (default 64)
              --seed N           RNG seed for pointer chasing and branch patterns
              --no-feature F     pretend a CPU feature is missing (e.g. avx512f)
              --abi-check        call every function through the callee-saved register checker
              --dump DIR         write every generated function to DIR/*.bin (raw machine code)

        output:
              --out DIR          also write one CSV per table to DIR
          -v, --verbose          addresses, page backing, progress
          -q, --quiet            only results

        AsmGen compatible spellings work too: mjb -test rob -iterations 1000000 -listsize 8388608
        """;

    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or IOException or FormatException or PlatformNotSupportedException)
        {
            Log.Error(e.Message);
            return 2;
        }
    }

    private sealed class Cli
    {
        public string? Command;
        public readonly List<string> Words = new();
        public readonly RunOptions Options = new();
        public string? Plan;
        public string? Qos;
        public JitMode JitMode = JitMode.Auto;
        public string? Dump;
        public CpuFeature Masked;
        public bool SmokeFlag;
    }

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase) { "run", "list", "help", "info", "selftest", "encodings", "version" };

    private static int Run(string[] args)
    {
        Cli cli = Parse(args);
        RunOptions o = cli.Options;
        Log.Quiet = o.Quiet;
        Log.Verbose = o.Verbose;
        if (cli.JitMode != JitMode.Auto) JitMemory.Configure(cli.JitMode);
        if (cli.Masked != CpuFeature.None) Cpu.Mask(cli.Masked);
        JitCompiler.DumpDirectory = cli.Dump;

        string command = cli.Command ?? (cli.Words.Count > 0 || cli.Plan != null ? "run" : "usage");
        switch (command.ToLowerInvariant())
        {
            case "usage":
                Console.WriteLine(Usage);
                Console.WriteLine();
                ListTests(false);
                return 0;
            case "version":
                Console.WriteLine("microjitbench " + Version);
                return 0;
            case "list":
                ListTests(o.Verbose);
                return 0;
            case "help":
                if (cli.Words.Count == 0) { Console.WriteLine(Usage); return 0; }
                return HelpTest(cli.Words[0], o);
            case "info":
                Info();
                return 0;
            case "selftest":
                return SelfTests.Run(o, cli.SmokeFlag || o.Smoke);
            case "encodings":
                string arch = cli.Words.Count > 0 ? cli.Words[0].ToLowerInvariant() : (Host.Arch == CpuArch.X64 ? "x64" : "arm64");
                foreach (var (hex, asm) in arch is "x64" or "x86" or "amd64" ? EncodingCases.X64() : EncodingCases.Arm64())
                    Console.WriteLine(hex + "\t" + asm);
                return 0;
            default:
                return RunTests(cli);
        }
    }

    // ------------------------------------------------------------------ argument parsing

    private static Cli Parse(string[] args)
    {
        var cli = new Cli();
        RunOptions o = cli.Options;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith('-') || arg == "-")
            {
                if (cli.Command == null && cli.Words.Count == 0 && Commands.Contains(arg)) cli.Command = arg;
                else if (arg.Contains('=') && !arg.StartsWith('=')) AddParam(o, arg);
                else cli.Words.Add(arg);
                continue;
            }
            string name = arg.TrimStart('-');
            string? inline = null;
            int eq = name.IndexOf('=');
            if (eq > 0) { inline = name.Substring(eq + 1); name = name.Substring(0, eq); }
            string Value()
            {
                if (inline != null) return inline;
                if (i + 1 >= args.Length) throw new ArgumentException($"option {arg} needs a value");
                return args[++i];
            }
            switch (name.Length == 1 ? name : name.ToLowerInvariant())
            {
                case "t": case "test": case "tests": cli.Words.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries)); break;
                case "r": case "range": case "counts": case "count":
                    if (!Counts.TryParse(Value(), out int[] c, out string? err)) throw new ArgumentException(err);
                    o.Counts = c;
                    break;
                case "i": case "iterations": o.Iterations = ParseULong(Value(), "iterations"); break;
                case "l": case "listsize": case "list-size": o.ListSize = ParseListSize(Value()); break;
                case "T": case "threads": o.Threads = (int)ParseULong(Value(), "threads"); break;
                case "a": case "affinity": o.Affinity = ParseCpuList(Value()); break;
                case "qos": cli.Qos = Value(); break;
                case "repeat": o.Repeat = Math.Max(1, (int)ParseULong(Value(), "repeat")); break;
                case "warmup": o.Warmup = (int)ParseULong(Value(), "warmup"); break;
                case "cycles": o.MeasureClock = true; break;
                case "clock": o.ClockGhz = double.Parse(Value(), CultureInfo.InvariantCulture); break;
                case "p": case "param": AddParam(o, Value()); break;
                case "code-pages": o.CodePages = ParsePages(Value()); break;
                case "data-pages": o.DataPages = ParsePages(Value()); break;
                case "pages": o.CodePages = o.DataPages = ParsePages(Value()); break;
                case "jit-mode":
                    cli.JitMode = Value().ToLowerInvariant() switch
                    {
                        "auto" => JitMode.Auto,
                        "protect" or "mprotect" or "virtualprotect" => JitMode.Protect,
                        "dualmap" or "dual" or "memfd" => JitMode.DualMap,
                        "mapjit" or "map_jit" => JitMode.MapJit,
                        string m => throw new ArgumentException($"unknown jit mode '{m}'"),
                    };
                    break;
                case "align": o.LoopAlign = (int)ParseULong(Value(), "align"); break;
                case "seed": o.Seed = ParseULong(Value(), "seed"); break;
                case "no-feature":
                    foreach (string f in Value().Split(',', StringSplitOptions.RemoveEmptyEntries))
                        cli.Masked |= Cpu.TryParseFeature(f, out CpuFeature cf) ? cf : throw new ArgumentException($"unknown CPU feature '{f}'");
                    break;
                case "abi-check": o.AbiCheck = true; break;
                case "smoke": o.Smoke = true; cli.SmokeFlag = true; break;
                case "dump": cli.Dump = Value(); break;
                case "out": o.OutDir = Value(); break;
                case "plan": cli.Plan = Value(); break;
                case "v": case "verbose": o.Verbose = true; break;
                case "q": case "quiet": o.Quiet = true; break;
                case "h": case "help": cli.Command = "help"; break;
                case "version": cli.Command = "version"; break;
                default: throw new ArgumentException($"unknown option {arg} (see mjb help)");
            }
        }
        if (o.LoopAlign <= 0 || (o.LoopAlign & (o.LoopAlign - 1)) != 0) throw new ArgumentException("--align must be a power of two");
        if (o.Threads < 1) throw new ArgumentException("--threads must be at least 1");
        return cli;
    }

    private static void AddParam(RunOptions o, string kv)
    {
        int eq = kv.IndexOf('=');
        if (eq <= 0) throw new ArgumentException($"parameter '{kv}' must look like key=value");
        o.Params[kv.Substring(0, eq).Trim()] = kv.Substring(eq + 1).Trim();
    }

    private static ulong ParseULong(string s, string what)
    {
        s = s.Replace("_", "");
        if (s.Length > 1 && char.IsLetter(s[^1]) && Host.TryParseSize(s, out ulong sized)) return sized; // 5M style
        return ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v)
            ? v : throw new ArgumentException($"{what} '{s}' is not a non-negative integer");
    }

    private static uint ParseListSize(string s)
    {
        ulong elements;
        if (char.IsLetter(s[^1]))
        {
            if (!Host.TryParseSize(s, out ulong bytes)) throw new ArgumentException($"bad list size '{s}'");
            elements = bytes / 4;
        }
        else elements = ParseULong(s, "listsize");
        if (elements < 1024 || elements > int.MaxValue) throw new ArgumentException("list size must be between 1024 and 2^31-1 elements");
        return (uint)elements;
    }

    private static PageRequest ParsePages(string s) =>
        PageRequest.TryParse(s, out PageRequest p) ? p : throw new ArgumentException($"unknown page size '{s}' (default, huge, hugetlb, hugetlb:2M, hugetlb:1G)");

    private static int[] ParseCpuList(string s)
    {
        var list = new List<int>();
        foreach (string part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0)
            {
                int lo = int.Parse(part.Substring(0, dash), CultureInfo.InvariantCulture), hi = int.Parse(part.Substring(dash + 1), CultureInfo.InvariantCulture);
                for (int c = lo; c <= hi; c++) list.Add(c);
            }
            else list.Add(int.Parse(part, CultureInfo.InvariantCulture));
        }
        if (list.Count == 0) throw new ArgumentException("empty affinity list");
        return list.ToArray();
    }

    // ------------------------------------------------------------------ commands

    private static void ListTests(bool verbose)
    {
        Console.WriteLine($"tests for {Host.Describe()} ({Cpu.Name}):");
        string[] order = { "structure", "scheduler", "frontend", "branch", "misc" };
        foreach (string category in order)
        {
            bool header = false;
            foreach (Benchmark b in Registry.All)
            {
                if (b.Category != category) continue;
                if (!header) { Console.WriteLine($"  [{category}]"); header = true; }
                bool ok = b.IsSupported(out string? why);
                string support = ok ? "" : $"  (unavailable: {why})";
                Console.WriteLine($"    {b.Name,-16} {b.Description}{support}");
                if (verbose && b.DefaultCountsText.Length > 0) Console.WriteLine($"    {"",-16} default: {b.DefaultCountsText}");
            }
        }
        Console.WriteLine("  btb also accepts AsmGen names such as btb4unconditional, btb16conditional, btb8vmix");
    }

    private static int HelpTest(string name, RunOptions o)
    {
        Benchmark? b = Registry.Find(name, o);
        if (b == null) { Log.Error($"unknown test '{name}' (see mjb list)"); return 2; }
        Console.WriteLine($"{b.Name}: {b.Description}");
        Console.WriteLine($"  category: {b.Category}");
        if (b.DefaultCountsText.Length > 0) Console.WriteLine($"  default points: {b.DefaultCountsText}");
        Console.WriteLine(b.IsSupported(out string? why) ? "  supported on this CPU" : $"  unavailable here: {why}");
        if (b.Params.Count > 0)
        {
            Console.WriteLine("  parameters (-p key=value):");
            foreach (ParamInfo p in b.Params) Console.WriteLine($"    {p.Name,-12} default {p.Default,-14} {p.Help}");
        }
        return 0;
    }

    private static void Info()
    {
        Console.WriteLine($"microjitbench {Version}");
        Console.WriteLine($"platform:    {Host.Describe()}, {Host.LogicalCpus} logical CPUs");
        Console.WriteLine($"cpu:         {Cpu.Name}");
        Console.WriteLine($"features:    {Cpu.FeatureList()}");
        Console.WriteLine($"base page:   {Host.FormatSize((ulong)Host.PageSize)}");
        if (Host.IsLinux)
        {
            Console.WriteLine($"THP:         {Host.FormatSize(PageSizes.ThpSize)} ({PageSizes.ThpMode})");
            var pools = PageSizes.HugeTlbPools();
            foreach (var p in pools) Console.WriteLine($"hugetlb:     {Host.FormatSize(p.Size)}: {p.Total} reserved, {p.Free} free");
            if (pools.Count == 0) Console.WriteLine("hugetlb:     none");
        }
        else if (Host.IsWindows)
        {
            ulong lp = PageSizes.WindowsLargePage;
            Console.WriteLine($"large page:  {(lp == 0 ? "unsupported" : Host.FormatSize(lp))} (needs the 'Lock pages in memory' privilege)");
        }
        Console.WriteLine($"JIT memory:  {JitMemory.Describe()}");
        if (JitMemory.ModeNote != null) Console.WriteLine($"             {JitMemory.ModeNote}");
        Console.WriteLine($"ABI:         {(Host.IsWindows ? "Microsoft x64/ARM64" : Host.IsMacOS ? "macOS arm64 / SysV" : "SysV x86-64 / AAPCS64")} " +
                          $"(generated code uses {(Host.Arch == CpuArch.X64 ? "rcx, rdx, r8, r9" : "x0-x3")} for arguments on every OS)");
    }

    private static int RunTests(Cli cli)
    {
        RunOptions o = cli.Options;
        var jobs = new List<(Benchmark Test, RunOptions Options)>();
        bool stream = cli.Plan == "-";
        if (stream && cli.Words.Count > 0) throw new ArgumentException("--plan - takes its tests from stdin only");
        if (cli.Plan != null && !stream)
        {
            // Plans (like AsmGen's test sets) mix ISA specific tests: skip what this CPU cannot run.
            foreach (var (b, jo) in ReadPlan(File.ReadLines(cli.Plan), cli.Plan, o))
            {
                if (b.IsSupported(out string? why)) jobs.Add((b, jo));
                else Log.Warn($"{cli.Plan}: skipping {b.Name} ({why})");
            }
        }
        foreach (string w in cli.Words)
        {
            foreach (string name in w.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                RunOptions jo = o.Clone();
                Benchmark? b = Registry.Find(name, jo) ?? throw new ArgumentException($"unknown test '{name}' (see mjb list)");
                jobs.Add((b, jo));
            }
        }
        if (jobs.Count == 0 && !stream) throw new ArgumentException("no tests given (see mjb list)");

        foreach (var (test, _) in jobs)
            if (!test.IsSupported(out string? why)) throw new NotSupportedException($"{test.Name} cannot run here: {why}");

        if (cli.Qos != null && !Affinity.SetQos(cli.Qos)) Log.Warn("--qos is only supported on macOS");
        if (o.Affinity is { Length: > 0 } && o.Threads == 1 && !Affinity.PinCurrentThread(o.Affinity[0]) && !Host.IsMacOS)
            Log.Warn($"could not pin to CPU {o.Affinity[0]}");

        Log.Info($"microjitbench {Version} | {Host.Describe()} | {Cpu.Name} | {Host.FormatSize((ulong)Host.PageSize)} pages | JIT: {JitMemory.Describe()}");
        Log.Info($"iterations {o.Iterations}, list {o.ListSize} x 4 B ({Host.FormatSize((ulong)o.ListSize * 4)}), threads {o.Threads}" +
                 (o.Affinity != null ? $", affinity {string.Join(",", o.Affinity)}" : "") +
                 (o.CodePages.Kind != PageKind.Default ? $", code pages {o.CodePages}" : "") +
                 (o.DataPages.Kind != PageKind.Default ? $", data pages {o.DataPages}" : ""));

        using var output = new ResultWriter(o.OutDir);
        using var shared = new BenchContext(o, output);
        if (o.MeasureClock && o.ClockGhz <= 0)
        {
            shared.ClockGhz = ClockTest.Estimate(shared);
            Log.Info($"estimated core clock: {shared.ClockGhz:F3} GHz");
        }

        void RunJob(Benchmark test, RunOptions jo)
        {
            // Each job may carry its own counts/params (plan files, btb aliases) but shares data arrays.
            using var ctx = new BenchContext(jo, output, shared.Data) { ClockGhz = shared.ClockGhz };
            if (jo.Counts != null) Log.Debug($"{test.Name}: {Counts.Describe(jo.Counts)}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            test.Run(ctx);
            Log.Debug($"{test.Name} finished in {sw.Elapsed.TotalSeconds:F1} s");
        }

        foreach (var (test, jo) in jobs) RunJob(test, jo);
        if (stream)
        {
            foreach (var (test, jo) in ReadPlan(StdinLines(), "stdin", o))
            {
                bool ok = test.IsSupported(out string? why);
                if (ok) RunJob(test, jo);
                output.Comment(ok ? $"done {test.Name}" : $"skipped {test.Name}: {why}");
            }
        }
        return 0;
    }

    private static IEnumerable<string> StdinLines()
    {
        while (Console.In.ReadLine() is { } line) yield return line;
    }

    private static IEnumerable<(Benchmark, RunOptions)> ReadPlan(IEnumerable<string> lines, string source, RunOptions o)
    {
        int lineNo = 0;
        foreach (string raw in lines)
        {
            lineNo++;
            string line = raw;
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line.Substring(0, hash);
            string[] words = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            RunOptions jo = o.Clone();
            Benchmark b = Registry.Find(words[0], jo) ?? throw new ArgumentException($"{source}:{lineNo}: unknown test '{words[0]}'");
            for (int i = 1; i < words.Length; i++)
            {
                if (words[i].StartsWith("iterations=", StringComparison.OrdinalIgnoreCase)) jo.Iterations = ParseULong(words[i].Substring(11), "iterations");
                else if (words[i].StartsWith("repeat=", StringComparison.OrdinalIgnoreCase)) jo.Repeat = Math.Max(1, (int)ParseULong(words[i].Substring(7), "repeat"));
                else if (words[i].Contains('=')) AddParam(jo, words[i]);
                else if (Counts.TryParse(words[i], out int[] c, out string? err)) jo.Counts = c;
                else throw new ArgumentException($"{source}:{lineNo}: {err}");
            }
            yield return (b, jo);
        }
    }
}

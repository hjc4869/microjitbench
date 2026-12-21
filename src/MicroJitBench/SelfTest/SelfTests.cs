using System;
using System.Collections.Generic;
using System.IO;
using MicroJitBench.Bench;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Jit;
using MicroJitBench.Memory;
using MicroJitBench.Platform;
using MicroJitBench.Tests;
using A = MicroJitBench.Emit.Arm64.Arm64Regs;
using X = MicroJitBench.Emit.X64.X64Regs;

namespace MicroJitBench.SelfTest;

/// <summary>
/// Verifies, on the machine at hand, everything the benchmarks rely on: W^X executable memory,
/// instruction cache maintenance, the calling convention shim, callee-saved register
/// preservation, threads, page size handling, and finally that every supported test generates
/// and runs (tiny iteration counts, every call through the ABI checking harness).
/// </summary>
public static unsafe class SelfTests
{
    private static int _pass, _fail;

    public static int Run(RunOptions baseOptions, bool smoke)
    {
        Console.WriteLine($"microjitbench self test on {Host.Describe()}, {Cpu.Name}");
        Console.WriteLine($"  page size {Host.FormatSize((ulong)Host.PageSize)}, JIT memory: {JitMemory.Describe()}");
        if (JitMemory.ModeNote != null) Console.WriteLine("  note: " + JitMemory.ModeNote);

        Check("constant return", ConstantReturn);
        Check("argument passing (4 integer args)", ArgumentPassing);
        Check("labels, loops and backward branches", LoopSum);
        Check("memory operands", MemoryRead);
        Check("pointer chasing list: one cycle, chains half a cycle apart", PatternCycle);
        Check("code is W^X after sealing", WxCheck);
        Check("regenerating code at a recycled address", Regenerate);
        Check("FuncEnter/FuncExit preserve callee-saved registers", PreserveAll);
        Check("ABI harness detects a clobbered register", HarnessDetects);
        Check("multi-threaded execution", Threads);
        Check("huge page code and data allocation (best effort)", HugePages);

        if (smoke)
        {
            Console.WriteLine("smoke run of every supported test (tiny iteration counts, ABI checked):");
            SmokeAll(baseOptions);
        }

        Console.WriteLine($"{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(string name, Func<string?> test)
    {
        string? detail;
        bool ok;
        try
        {
            detail = test();
            ok = detail == null || !detail.StartsWith("FAIL");
        }
        catch (Exception e)
        {
            detail = "FAIL: " + e.Message;
            ok = false;
        }
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {name}{(detail != null ? " - " + detail.Replace("FAIL: ", "") : "")}");
    }

    private static JitFunction Build(string name, Action<X64Assembler> x64, Action<Arm64Assembler> arm64)
    {
        if (Host.Arch == CpuArch.X64)
        {
            X64Assembler a = JitCompiler.NewX64();
            x64(a);
            return JitCompiler.Compile(a, name, PageRequest.Default);
        }
        Arm64Assembler b = JitCompiler.NewArm64();
        arm64(b);
        return JitCompiler.Compile(b, name, PageRequest.Default);
    }

    private static string? Expect(ulong got, ulong want) => got == want ? null : $"FAIL: got 0x{got:x}, expected 0x{want:x}";

    private static string? ConstantReturn()
    {
        using JitFunction f = Build("const", a => { a.Mov(X.EAX, 42); a.Ret(); }, a => { a.Mov(A.X0, 42); a.Ret(); });
        return Expect(f.Call(0), 42);
    }

    private static string? ArgumentPassing()
    {
        using JitFunction f = Build("args",
            a =>
            {
                a.FuncEnter();
                a.Lea(X.RAX, X.Mem(X.RCX, X.RDX, 2));
                a.Imul(X.R8, X.R8, 3);
                a.Add(X.RAX, X.R8);
                a.Lea(X.RAX, X.Mem(X.RAX, X.R9, 4));
                a.FuncExit();
            },
            a =>
            {
                a.FuncEnter();
                a.Add(A.X0, A.X0, A.X1, Shift.Lsl, 1);
                a.Mov(A.X4, 3);
                a.Madd(A.X0, A.X2, A.X4, A.X0);
                a.Add(A.X0, A.X0, A.X3, Shift.Lsl, 2);
                a.FuncExit();
            });
        return Expect(f.Call(1, 10, 100, 1000), 1 + 20 + 300 + 4000);
    }

    private static string? LoopSum()
    {
        using JitFunction f = Build("loop",
            a =>
            {
                a.FuncEnter();
                a.Xor(X.EAX, X.EAX);
                Label l = a.Here();
                a.Add(X.RAX, X.RCX);
                a.Dec(X.RCX);
                a.Jnz(l);
                a.FuncExit();
            },
            a =>
            {
                a.FuncEnter();
                a.Mov(A.X9, 0);
                Label l = a.Here();
                a.Add(A.X9, A.X9, A.X0);
                a.Sub(A.X0, A.X0, 1);
                a.Cbnz(A.X0, l);
                a.Mov(A.X0, A.X9);
                a.FuncExit();
            });
        return Expect(f.Call(1000), 1000 * 1001 / 2);
    }

    private static string? MemoryRead()
    {
        ulong* data = stackalloc ulong[4] { 5, 7, 11, 13 };
        using JitFunction f = Build("mem",
            a =>
            {
                a.FuncEnter();
                a.Mov(X.RAX, X.Mem(X.RDX, X.RCX, 8));
                a.Add(X.RAX, X.Mem(X.RDX, 24));
                a.FuncExit();
            },
            a =>
            {
                a.FuncEnter();
                a.Ldr(A.X9, A.Mem(A.X1, A.X0, Ext.Lsl, 3));
                a.Ldr(A.X10, A.Mem(A.X1, 24));
                a.Add(A.X0, A.X9, A.X10);
                a.FuncExit();
            });
        return Expect(f.Call(1, (nint)data), 7 + 13);
    }

    private static string? PatternCycle()
    {
        const uint size = 1 << 16, inc = 16, lines = size / inc - 2; // the two heads are outside the cycle
        var arr = new uint[size];
        var starts = TestData.FillPattern(arr, size, 64, 12345);
        if (starts[0] != (arr[0], arr[TestData.SecondChainStart])) return "FAIL: heads do not match the first start pair";
        var position = new Dictionary<uint, uint>();
        for (uint idx = arr[0]; position.TryAdd(idx, (uint)position.Count); idx = arr[idx])
        {
            if (idx % inc != 0 || idx >= size) return $"FAIL: bad index {idx}";
            if (idx is 0 or TestData.SecondChainStart) return $"FAIL: head element {idx} is part of the cycle";
        }
        if (position.Count != lines) return $"FAIL: cycle length {position.Count}, expected {lines}";
        foreach (var (first, second) in starts)
        {
            uint apart = (position[second] + lines - position[first]) % lines;
            if (apart != lines / 2) return $"FAIL: second chain {apart} steps from the first, expected {lines / 2}";
        }
        return null;
    }

    private static string? WxCheck()
    {
        using JitFunction f = Build("wx", a => { a.Mov(X.EAX, 1); a.Ret(); }, a => { a.Mov(A.X0, 1); a.Ret(); });
        switch (Host.Os)
        {
            case TargetOS.Linux:
            {
                string? perms = LinuxPerms(f.RegionAddress);
                if (perms == null) return "could not read /proc/self/maps";
                if (perms.Contains('w')) return $"FAIL: executable mapping is writable ({perms})";
                if (!perms.Contains('x')) return $"FAIL: mapping not executable ({perms})";
                return $"mapping {perms}, {JitMemory.Mode}";
            }
            case TargetOS.Windows:
            {
                WinNative.MEMORY_BASIC_INFORMATION mbi;
                if (WinNative.VirtualQuery(f.RegionAddress, &mbi, (nuint)sizeof(WinNative.MEMORY_BASIC_INFORMATION)) == 0) return "VirtualQuery failed";
                return mbi.Protect == WinNative.PAGE_EXECUTE_READ ? "PAGE_EXECUTE_READ" : $"FAIL: protection 0x{mbi.Protect:x}";
            }
            default:
            {
                if (JitMemory.Mode == JitMode.MapJit)
                    return MacNative.pthread_jit_write_protect_supported_np() != 0 ? "MAP_JIT, per-thread write protection active" : "FAIL: pthread_jit_write_protect not supported";
                int prot = MacNative.PageProtection(f.RegionAddress);
                if (prot < 0) return "mach_vm_region failed";
                return prot == (Posix.PROT_READ | Posix.PROT_EXEC) ? $"PROT_READ|PROT_EXEC, {JitMemory.Mode}" : $"FAIL: protection 0x{prot:x}";
            }
        }
    }

    private static string? LinuxPerms(nint address)
    {
        foreach (string line in File.ReadAllLines("/proc/self/maps"))
        {
            int dash = line.IndexOf('-'), sp = line.IndexOf(' ');
            if (dash < 0 || sp < dash) continue;
            ulong lo = Convert.ToUInt64(line.Substring(0, dash), 16), hi = Convert.ToUInt64(line.Substring(dash + 1, sp - dash - 1), 16);
            if ((ulong)address >= lo && (ulong)address < hi) return line.Substring(sp + 1, 4);
        }
        return null;
    }

    /// <summary>Generate different code repeatedly; with recycled addresses stale instruction cache
    /// lines would return an old value on arm64 if maintenance were wrong.</summary>
    private static string? Regenerate()
    {
        for (int i = 0; i < 200; i++)
        {
            int v = i * 7 + 3;
            using JitFunction f = Build("regen", a => { a.Mov(X.EAX, v); a.Ret(); }, a => { a.Mov(A.X0, v); a.Ret(); });
            ulong r = f.Call(0);
            if (r != (ulong)v) return $"FAIL: iteration {i} returned {r}, expected {v}";
        }
        return "200 functions";
    }

    private static string? PreserveAll()
    {
        bool avx = Cpu.Has(CpuFeature.Avx), avx512 = Cpu.Has(CpuFeature.Avx512F);
        using JitFunction f = Build("clobber",
            a =>
            {
                a.FuncEnter();
                foreach (Gp g in new[] { X.RAX, X.RBX, X.RBP, X.RSI, X.RDI, X.R8, X.R9, X.R10, X.R11, X.R12, X.R13, X.R14, X.R15 })
                    a.Mov(g, unchecked((long)0xDEADBEEFCAFEF00DUL));
                for (int i = 0; i < 16; i++) a.Pcmpeqd(X.Xmm(i), X.Xmm(i));
                if (avx) a.Vaddps(X.YMM15, X.YMM14, X.YMM13);
                if (avx512) for (int i = 16; i < 32; i++) a.Vpxord(X.Zmm(i), X.Zmm(i), X.Zmm(i));
                a.Mov(X.EAX, 7);
                a.FuncExit();
            },
            a =>
            {
                a.FuncEnter();
                for (int i = 0; i <= 28; i++)
                    if (i != 18) a.Mov(A.Xn(i), unchecked((long)0xDEADBEEFCAFEF00DUL));
                for (int i = 0; i < 32; i++) a.Dup(A.Vn(i).S4, A.W9);
                a.Mov(A.X0, 7);
                a.FuncExit();
            });
        ulong r = AbiHarness.Call(f, 0, 0, 0, 0);
        return Expect(r, 7) ?? (Host.Arch == CpuArch.X64 ? (Host.IsWindows ? "rbx rbp rdi rsi r12-r15 xmm6-15" : "rbx rbp r12-r15") : "x19-x29 d8-d15");
    }

    private static string? HarnessDetects()
    {
        using JitFunction f = Build("bad",
            a => { a.Mov(X.RBX, 1); a.Ret(); },
            a => { a.Mov(A.X19, 1); a.Ret(); });
        try
        {
            AbiHarness.Call(f, 0, 0, 0, 0);
            return "FAIL: clobbered register not reported";
        }
        catch (InvalidOperationException e) when (e.Message.Contains("did not preserve"))
        {
            return null;
        }
    }

    private static string? Threads()
    {
        var o = new RunOptions { Threads = 4, Iterations = 1000 };
        using var ctx = new BenchContext(o, new ResultWriter(null, TextWriter.Null));
        using JitFunction f = Build("threads",
            a => { a.FuncEnter(); Label l = a.Here(); a.Dec(X.RCX); a.Jnz(l); a.Mov(X.EAX, 99); a.FuncExit(); },
            a => { a.FuncEnter(); Label l = a.Here(); a.Sub(A.X0, A.X0, 1); a.Cbnz(A.X0, l); a.Mov(A.X0, 99); a.FuncExit(); });
        ctx.Measure(f, 100000, 0);
        return Expect(ctx.LastResult, 99) ?? "4 threads";
    }

    private static string? HugePages()
    {
        var notes = new List<string>();
        var req = new PageRequest(PageKind.Huge);
        Mapping m = VirtualMemory.AllocateReadWrite(4 << 20, req, out string? note);
        try
        {
            new Span<byte>((void*)m.Address, (int)m.Size).Fill(1);
            string backed = Host.IsLinux ? $", {Host.FormatSize(PageSizes.LinuxHugeBackedBytes(m.Address))} huge-backed" : "";
            notes.Add($"data: {Host.FormatSize(m.PageSize)} pages{backed}");
            if (note != null) notes.Add(note);
        }
        finally
        {
            VirtualMemory.Free(m);
        }

        var a = Host.Arch == CpuArch.X64 ? (AssemblerBase)JitCompiler.NewX64() : JitCompiler.NewArm64();
        if (a is X64Assembler x) { x.Mov(X.EAX, 5); x.Ret(); x.Nop(4 << 20); }
        else if (a is Arm64Assembler r) { r.Mov(A.X0, 5); r.Ret(); r.Nop(1 << 20); }
        using JitFunction f = JitCompiler.Compile(a, "hugecode", req);
        if (f.Call(0) != 5) return "FAIL: huge page code returned the wrong value";
        string cb = Host.IsLinux ? $", {Host.FormatSize(PageSizes.LinuxHugeBackedBytes(f.RegionAddress))} huge-backed" : "";
        notes.Add($"code: {Host.FormatSize(f.PageSize)} pages{cb}");
        if (f.PageNote != null) notes.Add(f.PageNote);
        return string.Join("; ", notes);
    }

    private static void SmokeAll(RunOptions baseOptions)
    {
        foreach (Benchmark b in Registry.All)
        {
            if (!b.IsSupported(out string? why))
            {
                Console.WriteLine($"  [skip] {b.Name}: {why}");
                continue;
            }
            RunOptions o = baseOptions.Clone();
            o.Smoke = true;
            o.AbiCheck = true;
            o.Iterations = Math.Min(o.Iterations, 2000);
            o.ListSize = Math.Min(o.ListSize, 1u << 20);
            o.Repeat = 1;
            o.Threads = 1;
            o.Counts = null;
            o.OutDir = null;
            Check(b.Name, () =>
            {
                using var ctx = new BenchContext(o, new ResultWriter(null, baseOptions.Verbose ? Console.Out : TextWriter.Null));
                b.Run(ctx);
                return null;
            });
        }
    }
}

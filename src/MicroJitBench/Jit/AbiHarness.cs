using System;
using System.Collections.Generic;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Memory;
using MicroJitBench.Platform;
using A = MicroJitBench.Emit.Arm64.Arm64Regs;
using X = MicroJitBench.Emit.X64.X64Regs;

namespace MicroJitBench.Jit;

/// <summary>
/// Calls a generated function from generated code that first loads sentinel values into every
/// callee-saved register of the platform ABI and afterwards reports which ones changed. This
/// catches prologue/epilogue bugs (or a test clobbering a register it must not) that would
/// otherwise corrupt the managed caller in subtle ways.
/// </summary>
public static unsafe class AbiHarness
{
    // block layout: [0] target, [8..32] a0..a3, [40] result
    private static JitFunction? _harness;
    private static string[] _names = Array.Empty<string>();

    private static ulong Sentinel(int i) => 0x5A17_0000_0000_0000UL ^ ((ulong)(i + 1) * 0x0001_0203_0405_0607UL);

    public static ulong Call(JitFunction target, ulong a0, nint a1, nint a2, nint a3)
    {
        _harness ??= Build();
        ulong* block = stackalloc ulong[6];
        block[0] = (ulong)target.Address;
        block[1] = a0;
        block[2] = (ulong)a1;
        block[3] = (ulong)a2;
        block[4] = (ulong)a3;
        block[5] = 0;
        ulong mask = ((delegate* unmanaged<ulong*, ulong>)_harness.Address)(block);
        if (mask != 0)
        {
            var bad = new List<string>();
            for (int i = 0; i < _names.Length; i++)
                if ((mask & (1UL << i)) != 0) bad.Add(_names[i]);
            throw new InvalidOperationException($"{target.Name} did not preserve callee-saved registers: {string.Join(", ", bad)}");
        }
        return block[5];
    }

    private static JitFunction Build() => Host.Arch == CpuArch.X64 ? BuildX64() : BuildArm64();

    private static JitFunction BuildX64()
    {
        X64Assembler a = JitCompiler.NewX64();
        bool win = Host.IsWindows;
        var gprs = new List<Gp> { X.RBX, X.RBP, X.R12, X.R13, X.R14, X.R15 };
        if (win) { gprs.Add(X.RDI); gprs.Add(X.RSI); }
        var names = new List<string>();
        foreach (Gp g in gprs) names.Add(g.ToString());
        int xmmFirst = names.Count;
        if (win) for (int i = 6; i < 16; i++) names.Add("xmm" + i);
        _names = names.ToArray();

        a.FuncEnter();               // rcx = block
        a.Sub(X.RSP, 16);
        a.Mov(X.Mem(X.RSP), X.RCX);  // keep the block pointer on the stack
        for (int i = 0; i < gprs.Count; i++) a.Mov(gprs[i], (long)Sentinel(i));
        if (win)
        {
            for (int i = 0; i < 10; i++)
            {
                a.Mov(X.RAX, (long)Sentinel(xmmFirst + i));
                a.Movd(X.Xmm(6 + i), X.RAX); // movq: low half = sentinel, high half = 0
            }
        }
        a.Mov(X.R10, X.RCX);
        a.Mov(X.RAX, X.Mem(X.R10));
        for (int i = 0; i < 4; i++) a.Mov(a.PlatformArg(i), X.Mem(X.R10, 8 + 8 * i));
        if (win) a.Sub(X.RSP, 32);   // Win64 shadow space
        a.Call(X.RAX);
        if (win) a.Add(X.RSP, 32);
        a.Mov(X.R10, X.Mem(X.RSP));
        a.Mov(X.Mem(X.R10, 40), X.RAX);
        a.Xor(X.EAX, X.EAX);
        for (int i = 0; i < gprs.Count; i++)
        {
            Label ok = a.NewLabel();
            a.Mov(X.R11, (long)Sentinel(i));
            a.Cmp(gprs[i], X.R11);
            a.Je(ok);
            a.Or(X.RAX, 1 << i);
            a.Bind(ok);
        }
        if (win)
        {
            for (int i = 0; i < 10; i++)
            {
                Label bad = a.NewLabel(), ok = a.NewLabel();
                a.Movd(X.R11, X.Xmm(6 + i));
                a.Mov(X.RDX, (long)Sentinel(xmmFirst + i));
                a.Cmp(X.R11, X.RDX);
                a.Jne(bad);
                a.Pshufd(X.XMM0, X.Xmm(6 + i), 0x4E); // high half must still be zero
                a.Movd(X.R11, X.XMM0);
                a.Test(X.R11, X.R11);
                a.Je(ok);
                a.Bind(bad);
                a.Or(X.RAX, 1 << (xmmFirst + i));
                a.Bind(ok);
            }
        }
        a.Add(X.RSP, 16);
        a.FuncExit();
        return JitCompiler.Compile(a, "abi-harness", PageRequest.Default);
    }

    private static JitFunction BuildArm64()
    {
        Arm64Assembler a = JitCompiler.NewArm64();
        var gprs = new List<XReg>();
        for (int i = 19; i <= 29; i++) gprs.Add(A.Xn(i));
        var names = new List<string>();
        foreach (XReg g in gprs) names.Add(g.ToString());
        int dFirst = names.Count;
        for (int i = 8; i < 16; i++) names.Add("d" + i);
        _names = names.ToArray();

        a.FuncEnter();                               // x0 = block
        a.Str(A.X0, A.PreIndex(A.SP, -16));
        for (int i = 0; i < gprs.Count; i++) a.Mov(gprs[i], (long)Sentinel(i));
        for (int i = 0; i < 8; i++)
        {
            a.Mov(A.X9, (long)Sentinel(dFirst + i));
            a.Fmov(A.Dn(8 + i), A.X9);
        }
        a.Ldr(A.X9, A.Mem(A.X0));
        a.Ldr(A.X1, A.Mem(A.X0, 16));
        a.Ldr(A.X2, A.Mem(A.X0, 24));
        a.Ldr(A.X3, A.Mem(A.X0, 32));
        a.Ldr(A.X0, A.Mem(A.X0, 8));
        a.Blr(A.X9);
        a.Ldr(A.X9, A.Mem(A.SP));
        a.Str(A.X0, A.Mem(A.X9, 40));
        a.Mov(A.X0, 0);
        for (int i = 0; i < gprs.Count; i++)
        {
            Label ok = a.NewLabel();
            a.Mov(A.X10, (long)Sentinel(i));
            a.Cmp(gprs[i], A.X10);
            a.Beq(ok);
            a.Orr(A.X0, A.X0, 1UL << i);
            a.Bind(ok);
        }
        for (int i = 0; i < 8; i++)
        {
            Label ok = a.NewLabel();
            a.Fmov(A.X11, A.Dn(8 + i));
            a.Mov(A.X10, (long)Sentinel(dFirst + i));
            a.Cmp(A.X11, A.X10);
            a.Beq(ok);
            a.Orr(A.X0, A.X0, 1UL << (dFirst + i));
            a.Bind(ok);
        }
        a.Add(A.SP, A.SP, 16);
        a.FuncExit();
        return JitCompiler.Compile(a, "abi-harness", PageRequest.Default);
    }
}

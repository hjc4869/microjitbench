using System;
using System.Collections.Generic;
using MicroJitBench.Bench;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Platform;
using static MicroJitBench.Emit.Arm64.Arm64Regs;
using static MicroJitBench.Emit.X64.X64Regs;
using A64 = MicroJitBench.Emit.Arm64.Arm64Assembler;
using X64 = MicroJitBench.Emit.X64.X64Assembler;

namespace MicroJitBench.Tests;

/// <summary>
/// Ports of AsmGen's out-of-order structure and scheduler tests. Each entry only describes the
/// filler instructions; <see cref="StructureTest"/> supplies the pointer chasing skeleton.
/// Default ranges are AsmGen's "calib" set; override with --range at run time.
/// </summary>
public static class StructureTests
{
    private static int[] R(int low, int high, int step) => Counts.Range(low, high, step);

    // Helpers for instruction lists that only differ by register.
    private static Action<X64>[] X4(Func<Gp, Action<X64>> f) => new[] { f(R15), f(R14), f(R13), f(R12) };
    private static Action<A64>[] A4(Func<XReg, Action<A64>> f) => new[] { f(X15), f(X14), f(X13), f(X12) };
    private static Action<X64>[] XmmN(int first, int count, Func<Vec, Action<X64>> f)
    {
        var list = new Action<X64>[count];
        for (int i = 0; i < count; i++) list[i] = f(Xmm(first + i));
        return list;
    }

    private static readonly CpuFeature Avx512Mask = CpuFeature.Avx512F | CpuFeature.Avx512DQ;

    public static IEnumerable<Benchmark> All()
    {
        // ---------------------------------------------------------- reorder buffer & register files
        yield return new StructureTest("rob", "Reorder Buffer Test (nops)", "structure", R(16, 1024, 8))
        {
            X64 = new() { Filler = new Action<X64>[] { a => a.Nop() }, LoadsCount = true },
            Arm64 = new() { Filler = new Action<A64>[] { a => a.Nop() }, LoadsCount = true },
        };
        yield return new StructureTest("zerorob", "Reorder Buffer Test (zeroing idioms)", "structure", R(16, 1024, 8))
        {
            X64 = new() { Filler = new Action<X64>[] { a => a.Xor(R11, R11) }, LoadsCount = true },
            Arm64 = new() { Filler = new Action<A64>[] { a => a.Mov(X10, 0) }, LoadsCount = true },
        };
        yield return new StructureTest("intrf", "Integer Register File", "structure", R(16, 640, 8))
        {
            X64 = new() { Filler = X4(r => a => a.Add(r, R11)), LoadsCount = true },
            Arm64 = new() { Filler = A4(r => a => a.Add(r, r, X11)), LoadsCount = true },
        };
        yield return new StructureTest("fprf", "FP (32-bit) Register File", "structure", R(16, 768, 8))
        {
            X64 = new()
            {
                Init = a => { for (int i = 0; i < 5; i++) a.Movss(Xmm(1 + i), Mem(R8, 4 * i)); },
                Filler = XmmN(2, 4, x => a => a.Addss(x, XMM1)),
            },
            Arm64 = new()
            {
                Init = a => { for (int i = 0; i < 5; i++) a.Ldr(Sn(17 + i), Mem(X2, 4 * i)); },
                Filler = new Action<A64>[] { a => a.Fadd(S18, S18, S17), a => a.Fadd(S19, S19, S17), a => a.Fadd(S20, S20, S17), a => a.Fadd(S21, S21, S17) },
            },
        };
        yield return new StructureTest("flagrf", "Flags Register File", "structure", R(16, 640, 8))
        {
            X64 = new() { Filler = new Action<X64>[] { a => a.Test(R14, R15) }, LoadsCount = true },
            Arm64 = new() { Filler = new Action<A64>[] { a => a.Cmp(X14, X15) }, LoadsCount = true },
        };
        yield return new StructureTest("mixintvec128", "Integer and 128-bit vector register files, mixed", "structure", R(16, 1024, 8))
        {
            X64 = new()
            {
                Init = MixedVecInit,
                Filler = new Action<X64>[] { a => a.Add(R15, R11), a => a.Addss(XMM2, XMM5), a => a.Add(R14, R11), a => a.Addss(XMM4, XMM5) },
                LoadsCount = true,
                Requires = CpuFeature.Avx,
            },
            Arm64 = new()
            {
                Init = LoadQ0toQ4,
                Filler = new Action<A64>[] { a => a.Add(V1.S4, V1.S4, V0.S4), a => a.Add(X15, X15, X11), a => a.Add(V2.S4, V2.S4, V0.S4), a => a.Add(X14, X14, X11) },
            },
        };
        yield return new StructureTest("fadd128rf", "Vector register file (AsmGen: ymm adds on x86, 128-bit adds on arm64)", "structure", R(16, 768, 8))
        {
            X64 = new()
            {
                Init = a => { a.Vmovups(YMM0, Mem(R8)); for (int i = 1; i < 16; i++) a.Vmovups(Ymm(i), YMM0); },
                Filler = YmmAdds(),
                LoadsCount = true,
                Requires = CpuFeature.Avx,
            },
            Arm64 = new()
            {
                Init = LoadQ0toQ4,
                Filler = new Action<A64>[] { a => a.Add(V1.S4, V1.S4, V0.S4), a => a.Add(V2.S4, V2.S4, V0.S4), a => a.Add(V3.S4, V3.S4, V0.S4), a => a.Add(V4.S4, V4.S4, V0.S4) },
            },
        };
        yield return new StructureTest("fadd256rf", "256-bit FP/vector register file", "structure", R(16, 768, 8))
        {
            X64 = new()
            {
                Init = a => { a.Vmovups(YMM0, Mem(R8)); for (int i = 1; i <= 4; i++) a.Vmovups(Ymm(i), YMM0); },
                Filler = new Action<X64>[] { a => a.Vaddps(YMM1, YMM1, YMM0), a => a.Vaddps(YMM2, YMM2, YMM0), a => a.Vaddps(YMM3, YMM3, YMM0), a => a.Vaddps(YMM3, YMM4, YMM0) },
                LoadsCount = true,
                Requires = CpuFeature.Avx,
            },
        };
        yield return new StructureTest("fadd256and32rf", "256-bit and 32-bit FP register files, mixed", "structure", R(16, 768, 8))
        {
            X64 = new()
            {
                Init = MixedVecInit,
                Filler = new Action<X64>[] { a => a.Vaddps(YMM1, YMM1, YMM0), a => a.Addss(XMM2, XMM5), a => a.Vaddps(YMM3, YMM3, YMM0), a => a.Addss(XMM4, XMM5) },
                LoadsCount = true,
                Requires = CpuFeature.Avx,
            },
        };
        yield return new StructureTest("vec512rf", "512-bit vector register file", "structure", R(16, 768, 8))
        {
            X64 = new()
            {
                Init = a =>
                {
                    for (int i = 0; i < 5; i++) a.Vmovups(Zmm(1 + i), Mem(R8, 64 * i));
                    for (int i = 6; i < 32; i++) a.Vmovups(Zmm(i), ZMM5);
                },
                Filler = Zmm512Adds(),
                Requires = CpuFeature.Avx512F,
            },
        };
        yield return new StructureTest("maskrf", "AVX-512 mask register file", "structure", R(8, 256, 4))
        {
            X64 = new()
            {
                Filler = new Action<X64>[] { a => a.Kaddb(K1, K1, K0), a => a.Kaddb(K2, K2, K0), a => a.Kaddb(K3, K3, K0), a => a.Kaddb(K4, K4, K0) },
                Requires = Avx512Mask,
            },
        };

        // ---------------------------------------------------------- memory ordering queues
        yield return new StructureTest("ldq", "Load Queue", "structure", R(8, 512, 8))
        {
            X64 = new() { Filler = X4(r => a => a.Mov(r, Mem(R8))), LoadsCount = true },
            Arm64 = new() { Filler = A4(r => a => a.Ldr(r, Mem(X2))), LoadsCount = true },
        };
        yield return new StructureTest("stq", "Store Queue (each store to a different cache line)", "structure", R(8, 384, 4))
        {
            UsesScratch = true,
            X64 = new()
            {
                PostLoad1 = a => a.Mov(R11, R9),
                PostLoad2 = a => a.Mov(R11, R9),
                Filler = new Action<X64>[] { a => { a.Mov(Mem(R11), R15); a.Add(R11, 64); } },
            },
            Arm64 = new() { Filler = A4(r => a => a.Str(r, Mem(X3))) },
        };
        yield return new StructureTest("stq512", "Store Queue, 512-bit stores to different lines", "structure", R(8, 384, 4))
        {
            UsesScratch = true,
            X64 = new()
            {
                Init = a => { a.Vmovaps(ZMM0, Mem(R8)); a.Vmovaps(ZMM1, ZMM0); },
                Filler = Stq512Stores(),
                Requires = CpuFeature.Avx512F,
            },
        };
        yield return new StructureTest("bob", "Branch Order Buffer (not-taken branches)", "structure", R(8, 512, 8))
        {
            X64 = new() { Filler = new Action<X64>[] { a => { Label l = a.NewLabel(); a.Cmp(R14, R11); a.Je(l, JumpSize.Short); a.Bind(l); } }, Fence = false },
            Arm64 = new() { Filler = new Action<A64>[] { a => { Label l = a.NewLabel(); a.Cmp(X15, X10); a.Beq(l); a.Bind(l); } }, Fence = false },
        };

        // ---------------------------------------------------------- schedulers
        yield return new StructureTest("addsched", "Scheduler, integer adds", "scheduler", R(4, 256, 4))
        {
            X64 = new() { Filler = X4(r => a => a.Add(r, RDI)) },
            Arm64 = new() { Filler = A4(r => a => a.Add(r, r, X25)) },
        };
        yield return new StructureTest("mulsched", "Scheduler, integer multiplies", "scheduler", R(4, 192, 4))
        {
            X64 = new() { Filler = X4(r => a => a.Imul(r, RDI)) },
            Arm64 = new() { Filler = A4(r => a => a.Mul(r, r, X25)) },
        };
        yield return new StructureTest("maddsched", "Scheduler, integer multiply-adds", "scheduler", R(4, 192, 4))
        {
            Arm64 = new() { Filler = A4(r => a => a.Madd(r, r, X25, X10)) },
        };
        yield return new StructureTest("leasched", "Scheduler, lea with base+index+disp", "scheduler", R(4, 192, 4))
        {
            X64 = new() { Filler = X4(r => a => a.Lea(r, Mem(r, RDI, 1, 128))) },
        };
        yield return new StructureTest("pdepsched", "Scheduler, pdep (BMI2)", "scheduler", R(4, 192, 4))
        {
            X64 = new() { Filler = X4(r => a => a.Pdep(r, r, RDI)), Requires = CpuFeature.Bmi2 },
        };
        yield return new StructureTest("rorsched", "Scheduler, dependent rotate chain", "scheduler", R(4, 192, 4))
        {
            X64 = new() { PostLoad1 = a => a.Mov(R15, RDI), PostLoad2 = a => a.Mov(R15, RSI), Filler = new Action<X64>[] { a => a.Ror(R15, 1) }, Fence = false },
        };
        yield return new StructureTest("shlsched", "Scheduler, dependent shift chain", "scheduler", R(4, 192, 4))
        {
            X64 = new() { PostLoad1 = a => a.Mov(R15, RDI), PostLoad2 = a => a.Mov(R15, RSI), Filler = new Action<X64>[] { a => a.Shl(R15, 1) }, Fence = false },
        };
        yield return new StructureTest("jumpsched", "Scheduler, not-taken jumps", "scheduler", R(4, 192, 4))
        {
            X64 = new() { Filler = new Action<X64>[] { a => { a.Cmp(RSI, RDI); a.Je(a.Trap); } }, LoadsCount = true },
            Arm64 = new() { Filler = new Action<A64>[] { a => { a.Cmp(X25, X26); a.Beq(a.Trap); } }, LoadsCount = true },
        };
        yield return new StructureTest("takenjumpsched", "Scheduler, taken jumps", "scheduler", R(4, 384, 4))
        {
            X64 = new()
            {
                Filler = new Action<X64>[] { a => { Label l = a.NewLabel(); a.Cmp(RSI, RDI); a.Jne(l, JumpSize.Short); a.Inc(RAX); a.Align(16); a.Bind(l); } },
            },
            Arm64 = new()
            {
                Filler = new Action<A64>[] { a => { Label l = a.NewLabel(); a.Cmp(W25, W26); a.Bne(l); a.Add(X15, X15, 1); a.Nop(3); a.Bind(l); } },
            },
        };
        yield return new StructureTest("mixaddjumpsched", "Scheduler, mixed adds and not-taken jumps", "scheduler", R(8, 640, 8))
        {
            X64 = new()
            {
                Filler = new Action<X64>[] { a => { a.Cmp(RSI, RDI); a.Je(a.Trap); }, a => a.Add(R15, RSI), a => a.Add(R14, RSI), a => a.Add(R14, RSI) },
                LoadsCount = true,
            },
            Arm64 = new()
            {
                Filler = new Action<A64>[] { a => { a.Cmp(X25, X26); a.Beq(a.Trap); }, a => a.Add(X15, X15, X25), a => a.Add(X14, X14, X25), a => a.Add(X14, X14, X25) },
                LoadsCount = true,
            },
        };
        yield return new StructureTest("loadsched", "Scheduler, loads with an address dependent on the pointer chase", "scheduler", R(4, 192, 4))
        {
            X64 = new()
            {
                Filler = X4(r => a => a.Mov(r, Mem(R8, RDI, 4))),
                Filler2 = X4(r => a => a.Mov(r, Mem(R8, RSI, 4))),
                LoadsCount = true,
            },
            Arm64 = new()
            {
                Filler = A4(r => a => a.Ldr(r.W, Mem(X2, W25, Ext.Uxtw, 2))),
                Filler2 = A4(r => a => a.Ldr(r.W, Mem(X2, W26, Ext.Uxtw, 2))),
                LoadsCount = true,
            },
        };
        yield return new StructureTest("storesched", "Scheduler, stores with an address dependent on the pointer chase", "scheduler", R(4, 192, 4))
        {
            UsesScratch = true,
            X64 = new()
            {
                Filler = X4(r => a => a.Mov(Mem(R9, RDI, 4), r)),
                Filler2 = X4(r => a => a.Mov(Mem(R9, RSI, 4), r)),
                LoadsCount = true,
            },
            Arm64 = new()
            {
                Filler = A4(r => a => a.Str(r.W, Mem(X3, W25, Ext.Uxtw, 2))),
                Filler2 = A4(r => a => a.Str(r.W, Mem(X3, W26, Ext.Uxtw, 2))),
                LoadsCount = true,
            },
        };
        yield return new StructureTest("storedatasched", "Scheduler, stores with data dependent on the pointer chase", "scheduler", R(4, 192, 4))
        {
            UsesScratch = true,
            X64 = new()
            {
                Filler = new Action<X64>[] { a => a.Mov(Mem(R9), RDI), a => a.Mov(Mem(R9, 8), RDI), a => a.Mov(Mem(R9, 16), RDI), a => a.Mov(Mem(R9, 24), RDI) },
                Filler2 = new Action<X64>[] { a => a.Mov(Mem(R9), RSI), a => a.Mov(Mem(R9, 8), RSI), a => a.Mov(Mem(R9, 16), RSI), a => a.Mov(Mem(R9, 24), RSI) },
                LoadsCount = true,
            },
            Arm64 = new()
            {
                Filler = new Action<A64>[] { a => a.Str(W25, Mem(X3, 8)), a => a.Str(W25, Mem(X3, 16)), a => a.Str(W25, Mem(X3, 24)), a => a.Str(W25, Mem(X3, 32)) },
                Filler2 = new Action<A64>[] { a => a.Str(W26, Mem(X3, 8)), a => a.Str(W26, Mem(X3, 16)), a => a.Str(W26, Mem(X3, 24)), a => a.Str(W26, Mem(X3, 32)) },
                LoadsCount = true,
            },
        };
        yield return FpSched("faddsched", "Scheduler, scalar FP adds", R(4, 512, 8), XmmN(1, 4, x => a => a.Addss(x, XMM0)),
            new Action<A64>[] { a => a.Fadd(S17, S17, S16), a => a.Fadd(S18, S18, S16), a => a.Fadd(S19, S19, S16), a => a.Fadd(S20, S20, S16) });
        yield return FpSched("fmulsched", "Scheduler, scalar FP multiplies", R(4, 512, 8), XmmN(1, 4, x => a => a.Mulss(x, XMM0)),
            new Action<A64>[] { a => a.Fmul(S17, S17, S16), a => a.Fmul(S18, S18, S16), a => a.Fmul(S19, S19, S16), a => a.Fmul(S20, S20, S16) });
        yield return FpSched("fcmpsched", "Scheduler, FP compares", R(4, 256, 4), null,
            new Action<A64>[] { a => a.Fcmp(S17, S16), a => a.Fcmp(S19, S16), a => a.Fcmp(S19, S16), a => a.Fcmp(S20, S16) });
        yield return new StructureTest("fadd128sched", "Scheduler, 128-bit vector adds", "scheduler", R(4, 256, 4))
        {
            X64 = FpSchedX64(XmmN(1, 4, x => a => a.Addps(x, XMM0))),
            Arm64 = new()
            {
                PostLoad1 = a => a.Ldr(Q0, Mem(X2, W25, Ext.Uxtw)),
                PostLoad2 = a => a.Ldr(Q0, Mem(X2, W26, Ext.Uxtw)),
                Filler = new Action<A64>[] { a => a.Add(V1.S4, V1.S4, V0.S4), a => a.Add(V2.S4, V2.S4, V0.S4), a => a.Add(V3.S4, V3.S4, V0.S4), a => a.Add(V4.S4, V4.S4, V0.S4) },
            },
        };
        yield return new StructureTest("fadd256sched", "Scheduler, 256-bit FP adds", "scheduler", R(4, 256, 4))
        {
            X64 = Fp256SchedX64(new Action<X64>[] { a => a.Vaddps(YMM1, YMM1, YMM0), a => a.Vaddps(YMM2, YMM2, YMM0), a => a.Vaddps(YMM3, YMM3, YMM0), a => a.Vaddps(YMM3, YMM4, YMM0) }, CpuFeature.Avx),
        };
        yield return new StructureTest("fma256sched", "Scheduler, 256-bit FMAs", "scheduler", R(4, 256, 4))
        {
            X64 = Fp256SchedX64(new Action<X64>[] { a => a.Vfmadd231ps(YMM1, YMM0, YMM5), a => a.Vfmadd231ps(YMM2, YMM0, YMM5), a => a.Vfmadd231ps(YMM3, YMM0, YMM5), a => a.Vfmadd231ps(YMM4, YMM0, YMM5) }, CpuFeature.Fma),
        };
        yield return new StructureTest("cvtsched", "Scheduler, int to FP conversions", "scheduler", R(4, 256, 4))
        {
            X64 = new()
            {
                Filler = XmmN(1, 4, x => a => a.Cvtsi2ss(x, RDI)),
                Filler2 = XmmN(1, 4, x => a => a.Cvtsi2ss(x, RSI)),
                LoadsCount = true,
            },
            Arm64 = new()
            {
                Filler = new Action<A64>[] { a => a.Scvtf(S0, W25), a => a.Scvtf(S1, W25), a => a.Scvtf(S2, W25), a => a.Scvtf(S3, W25) },
                Filler2 = new Action<A64>[] { a => a.Scvtf(S0, W26), a => a.Scvtf(S1, W26), a => a.Scvtf(S2, W26), a => a.Scvtf(S3, W26) },
            },
        };
        yield return new StructureTest("aesesched", "Scheduler, AES rounds", "scheduler", R(4, 256, 4))
        {
            X64 = FpSchedX64(XmmN(1, 4, x => a => a.Aesenc(x, XMM0)), CpuFeature.Aes),
            Arm64 = new()
            {
                PostLoad1 = a => a.Ldr(Q0, Mem(X2, W25, Ext.Uxtw)),
                PostLoad2 = a => a.Ldr(Q0, Mem(X2, W26, Ext.Uxtw)),
                Filler = new Action<A64>[] { a => a.Aese(V1, V0), a => a.Aese(V2, V0), a => a.Aese(V3, V0), a => a.Aese(V4, V0) },
                Requires = CpuFeature.ArmAes,
            },
        };
        yield return new StructureTest("jscvtsched", "Scheduler, FJCVTZS (JavaScript FP to int)", "scheduler", R(4, 256, 4))
        {
            Arm64 = new()
            {
                PostLoad1 = a => a.Ldr(Dn(16), Mem(X2, W25, Ext.Sxtw)),
                PostLoad2 = a => a.Ldr(Dn(16), Mem(X2, W25, Ext.Sxtw)),
                Filler = A4(r => a => a.Fjcvtzs(r.W, Dn(16))),
                Requires = CpuFeature.ArmJscvt,
            },
        };
        yield return new StructureTest("fmovsched", "Scheduler, FP to GPR moves", "scheduler", R(4, 256, 4))
        {
            Arm64 = new()
            {
                PostLoad1 = a => a.Ldr(Dn(16), Mem(X2, W25, Ext.Sxtw)),
                PostLoad2 = a => a.Ldr(Dn(16), Mem(X2, W25, Ext.Sxtw)),
                Filler = A4(r => a => a.Fmov(r, Dn(16))),
            },
        };
    }

    // ------------------------------------------------------------------ shared pieces

    private static void MixedVecInit(X64 a)
    {
        a.Vmovups(YMM0, Mem(R8));
        a.Movss(XMM1, Mem(R8));
        a.Vmovups(YMM2, YMM0);
        a.Movss(XMM3, Mem(R8));
        a.Vmovups(YMM4, YMM0);
        a.Movss(XMM5, Mem(R8));
    }

    private static void LoadQ0toQ4(A64 a)
    {
        for (int i = 0; i < 5; i++) a.Ldr(Qn(i), Mem(X1, 16 * i));
    }

    private static Action<X64>[] YmmAdds()
    {
        var l = new Action<X64>[15];
        for (int i = 1; i < 16; i++) { Vec y = Ymm(i); l[i - 1] = a => a.Vaddps(y, y, YMM0); }
        return l;
    }

    private static Action<X64>[] Zmm512Adds()
    {
        var l = new Action<X64>[31];
        for (int i = 1; i < 32; i++) { Vec z = Zmm(i); l[i - 1] = a => a.Vaddps(z, z, ZMM1); }
        return l;
    }

    private static Action<X64>[] Stq512Stores()
    {
        // AsmGen's differentLines variant: alternate a walking offset (0..512) with offset 0.
        var l = new List<Action<X64>>();
        int offset = 0;
        for (int i = 0; i < 9; i++)
        {
            int o = offset;
            l.Add(a => a.Vmovaps(Mem(R9, o), ZMM0));
            l.Add(a => a.Vmovaps(Mem(R9), ZMM0));
            offset = offset >= 512 ? 0 : offset + 64;
        }
        return l.ToArray();
    }

    /// <summary>AsmGen's GenerateX86AsmFpSchedTestFuncs: xmm0 = cvtsi2ss(chain), xmm1-5 from the float array, no fence.</summary>
    private static X64Struct FpSchedX64(Action<X64>[] filler, CpuFeature requires = CpuFeature.None) => new()
    {
        Init = a => { for (int i = 0; i < 5; i++) a.Movss(Xmm(1 + i), Mem(R8, 4 * i)); },
        PostLoad1 = a => a.Cvtsi2ss(XMM0, RDI),
        PostLoad2 = a => a.Cvtsi2ss(XMM0, RSI),
        Filler = filler,
        Fence = false,
        Requires = requires,
    };

    /// <summary>AsmGen's GenerateX86AsmFp256SchedTestFuncs: ymm0 = broadcast(fp[chain]).</summary>
    private static X64Struct Fp256SchedX64(Action<X64>[] filler, CpuFeature requires) => new()
    {
        Init = a => { for (int i = 0; i < 5; i++) a.Vmovups(Ymm(1 + i), Mem(R8, 32 * i)); },
        PostLoad1 = a => a.Vbroadcastss(YMM0, Mem(R8, RDI, 4)),
        PostLoad2 = a => a.Vbroadcastss(YMM0, Mem(R8, RSI, 4)),
        Filler = filler,
        Fence = false,
        Requires = requires,
    };

    /// <summary>AsmGen's GenerateArmAsmFpSchedTestFuncs: s16 = fp[chain] after each load.</summary>
    private static Arm64Struct FpSchedArm64(Action<A64>[] filler) => new()
    {
        PostLoad1 = a => a.Ldr(Sn(16), Mem(X2, W25, Ext.Uxtw, 2)),
        PostLoad2 = a => a.Ldr(Sn(16), Mem(X2, W26, Ext.Uxtw, 2)),
        Filler = filler,
    };

    private static StructureTest FpSched(string name, string desc, int[] counts, Action<X64>[]? x64, Action<A64>[] arm64) =>
        new(name, desc, "scheduler", counts)
        {
            X64 = x64 != null ? FpSchedX64(x64) : null,
            Arm64 = FpSchedArm64(arm64),
        };
}

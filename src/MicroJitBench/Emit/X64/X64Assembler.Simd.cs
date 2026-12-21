using System;

namespace MicroJitBench.Emit.X64;

public sealed partial class X64Assembler
{
    // ------------------------------------------------------------------ legacy SSE

    private static void Legacy(Vec v)
    {
        if (v.Id >= 16 || v.Width != VecWidth.X128) throw new ArgumentException($"{v} cannot be used with a legacy SSE encoding");
    }

    private void Sse(int pfx, uint op, Vec d, Vec s, bool w = false) { Legacy(d); Legacy(s); RR(pfx, w, op, d.Id, s.Id); }
    private void Sse(int pfx, uint op, Vec d, MemOp m, bool w = false) { Legacy(d); RM(pfx, w, op, d.Id, m); }

    public void Movss(Vec d, Vec s) => Sse(0xF3, 0x0F10, d, s);
    public void Movss(Vec d, MemOp m) => Sse(0xF3, 0x0F10, d, m);
    public void Movss(MemOp m, Vec s) => Sse(0xF3, 0x0F11, s, m);
    public void Movsd(Vec d, Vec s) => Sse(0xF2, 0x0F10, d, s);
    public void Movsd(Vec d, MemOp m) => Sse(0xF2, 0x0F10, d, m);
    public void Movsd(MemOp m, Vec s) => Sse(0xF2, 0x0F11, s, m);
    public void Movups(Vec d, Vec s) => Sse(0, 0x0F10, d, s);
    public void Movups(Vec d, MemOp m) => Sse(0, 0x0F10, d, m);
    public void Movups(MemOp m, Vec s) => Sse(0, 0x0F11, s, m);
    public void Movaps(Vec d, Vec s) => Sse(0, 0x0F28, d, s);
    public void Movaps(Vec d, MemOp m) => Sse(0, 0x0F28, d, m);
    public void Movaps(MemOp m, Vec s) => Sse(0, 0x0F29, s, m);
    public void Movdqu(Vec d, MemOp m) => Sse(0xF3, 0x0F6F, d, m);
    public void Movdqu(MemOp m, Vec s) => Sse(0xF3, 0x0F7F, s, m);
    public void Movdqa(Vec d, Vec s) => Sse(0x66, 0x0F6F, d, s);
    public void Movdqa(Vec d, MemOp m) => Sse(0x66, 0x0F6F, d, m);
    public void Movdqa(MemOp m, Vec s) => Sse(0x66, 0x0F7F, s, m);

    public void Addss(Vec d, Vec s) => Sse(0xF3, 0x0F58, d, s);
    public void Addss(Vec d, MemOp m) => Sse(0xF3, 0x0F58, d, m);
    public void Addsd(Vec d, Vec s) => Sse(0xF2, 0x0F58, d, s);
    public void Addps(Vec d, Vec s) => Sse(0, 0x0F58, d, s);
    public void Addps(Vec d, MemOp m) => Sse(0, 0x0F58, d, m);
    public void Addpd(Vec d, Vec s) => Sse(0x66, 0x0F58, d, s);
    public void Subss(Vec d, Vec s) => Sse(0xF3, 0x0F5C, d, s);
    public void Subps(Vec d, Vec s) => Sse(0, 0x0F5C, d, s);
    public void Mulss(Vec d, Vec s) => Sse(0xF3, 0x0F59, d, s);
    public void Mulsd(Vec d, Vec s) => Sse(0xF2, 0x0F59, d, s);
    public void Mulps(Vec d, Vec s) => Sse(0, 0x0F59, d, s);
    public void Mulpd(Vec d, Vec s) => Sse(0x66, 0x0F59, d, s);
    public void Divss(Vec d, Vec s) => Sse(0xF3, 0x0F5E, d, s);
    public void Divsd(Vec d, Vec s) => Sse(0xF2, 0x0F5E, d, s);
    public void Divps(Vec d, Vec s) => Sse(0, 0x0F5E, d, s);
    public void Sqrtss(Vec d, Vec s) => Sse(0xF3, 0x0F51, d, s);
    public void Sqrtsd(Vec d, Vec s) => Sse(0xF2, 0x0F51, d, s);
    public void Minss(Vec d, Vec s) => Sse(0xF3, 0x0F5D, d, s);
    public void Maxss(Vec d, Vec s) => Sse(0xF3, 0x0F5F, d, s);
    public void Andps(Vec d, Vec s) => Sse(0, 0x0F54, d, s);
    public void Orps(Vec d, Vec s) => Sse(0, 0x0F56, d, s);
    public void Xorps(Vec d, Vec s) => Sse(0, 0x0F57, d, s);
    public void Ucomiss(Vec a, Vec b) => Sse(0, 0x0F2E, a, b);
    public void Comiss(Vec a, Vec b) => Sse(0, 0x0F2F, a, b);

    public void Pxor(Vec d, Vec s) => Sse(0x66, 0x0FEF, d, s);
    public void Pand(Vec d, Vec s) => Sse(0x66, 0x0FDB, d, s);
    public void Por(Vec d, Vec s) => Sse(0x66, 0x0FEB, d, s);
    public void Paddd(Vec d, Vec s) => Sse(0x66, 0x0FFE, d, s);
    public void Paddq(Vec d, Vec s) => Sse(0x66, 0x0FD4, d, s);
    public void Psubd(Vec d, Vec s) => Sse(0x66, 0x0FFA, d, s);
    public void Pcmpeqd(Vec d, Vec s) => Sse(0x66, 0x0F76, d, s);
    public void Pmuludq(Vec d, Vec s) => Sse(0x66, 0x0FF4, d, s);
    public void Pmulld(Vec d, Vec s) => Sse(0x66, 0x0F3840, d, s);
    public void Pshufb(Vec d, Vec s) => Sse(0x66, 0x0F3800, d, s);
    public void Pshufd(Vec d, Vec s, int imm) { Sse(0x66, 0x0F70, d, s); C.Byte(imm); }
    public void Aesenc(Vec d, Vec s) => Sse(0x66, 0x0F38DC, d, s);
    public void Aesenclast(Vec d, Vec s) => Sse(0x66, 0x0F38DD, d, s);
    public void Aesdec(Vec d, Vec s) => Sse(0x66, 0x0F38DE, d, s);
    public void Aesdeclast(Vec d, Vec s) => Sse(0x66, 0x0F38DF, d, s);
    public void Pclmulqdq(Vec d, Vec s, int imm) { Sse(0x66, 0x0F3A44, d, s); C.Byte(imm); }

    /// <summary>cvtsi2ss xmm, r32/r64</summary>
    public void Cvtsi2ss(Vec d, Gp s) { Legacy(d); RR(0xF3, s.Size == 8, 0x0F2A, d.Id, s.Id); }
    public void Cvtsi2sd(Vec d, Gp s) { Legacy(d); RR(0xF2, s.Size == 8, 0x0F2A, d.Id, s.Id); }
    public void Cvttss2si(Gp d, Vec s) { Legacy(s); RR(0xF3, d.Size == 8, 0x0F2C, d.Id, s.Id); }
    public void Cvtss2sd(Vec d, Vec s) => Sse(0xF3, 0x0F5A, d, s);

    /// <summary>movd/movq xmm, r32/r64</summary>
    public void Movd(Vec d, Gp s) { Legacy(d); RR(0x66, s.Size == 8, 0x0F6E, d.Id, s.Id); }
    /// <summary>movd/movq r32/r64, xmm</summary>
    public void Movd(Gp d, Vec s) { Legacy(s); RR(0x66, d.Size == 8, 0x0F7E, s.Id, d.Id); }

    // ------------------------------------------------------------------ VEX / EVEX

    private readonly struct VOp
    {
        public readonly byte Pp, Map, Opc, Elem;
        public readonly bool VexW, EvexW, VexOk, EvexOk;

        /// <param name="elem">EVEX disp8*N tuple: 0 = full vector, 4/8 = scalar element size.</param>
        public VOp(int pp, int map, int opc, bool vexW = false, bool evexW = false, bool vexOk = true, bool evexOk = true, int elem = 0)
        {
            Pp = (byte)pp; Map = (byte)map; Opc = (byte)opc; Elem = (byte)elem;
            VexW = vexW; EvexW = evexW; VexOk = vexOk; EvexOk = evexOk;
        }
    }

    private const int PP66 = 1, PPF3 = 2, PPF2 = 3;
    private const int M0F = 1, M0F38 = 2, M0F3A = 3;

    private void Vex(int pp, int map, bool w, int l, int reg, int vvvv, int rmB, int rmX)
    {
        int r = ((reg >> 3) & 1) ^ 1, x = ((rmX >> 3) & 1) ^ 1, b = ((rmB >> 3) & 1) ^ 1;
        int v = (~vvvv) & 0xF;
        if (map == M0F && !w && x == 1 && b == 1)
        {
            C.Byte(0xC5);
            C.Byte((r << 7) | (v << 3) | (l << 2) | pp);
        }
        else
        {
            C.Byte(0xC4);
            C.Byte((r << 7) | (x << 6) | (b << 5) | map);
            C.Byte((w ? 0x80 : 0) | (v << 3) | (l << 2) | pp);
        }
    }

    private void Evex(int pp, int map, bool w, int ll, int reg, int vvvv, int rmB, int rmX, int aaa = 0, bool z = false)
    {
        int r = ((reg >> 3) & 1) ^ 1, r2 = ((reg >> 4) & 1) ^ 1;
        int x = ((rmX >> 3) & 1) ^ 1, b = ((rmB >> 3) & 1) ^ 1;
        int v = (~vvvv) & 0xF, v2 = ((vvvv >> 4) & 1) ^ 1;
        C.Byte(0x62);
        C.Byte((r << 7) | (x << 6) | (b << 5) | (r2 << 4) | map);
        C.Byte((w ? 0x80 : 0) | (v << 3) | 0x04 | pp);
        C.Byte((z ? 0x80 : 0) | (ll << 5) | (v2 << 3) | aaa);
    }

    private static bool NeedsEvex(Vec v) => v.Id >= 16 || v.Width == VecWidth.Z512;

    private bool PickEvex(in VOp o, bool needEvex, int aaa)
    {
        bool evex = needEvex || aaa != 0;
        if (evex && !o.EvexOk) throw new ArgumentException("instruction has no EVEX form (zmm, xmm16-31 or masking)");
        if (!evex && !o.VexOk) evex = true;
        return evex;
    }

    /// <summary>reg, vvvv, rm all vector registers.</summary>
    private void VRRR(in VOp o, Vec reg, Vec vvvv, Vec rm, bool hasVvvv, int aaa = 0, bool z = false)
    {
        bool evex = PickEvex(o, NeedsEvex(reg) || (hasVvvv && NeedsEvex(vvvv)) || NeedsEvex(rm), aaa);
        int vv = hasVvvv ? vvvv.Id : 0;
        if (evex) Evex(o.Pp, o.Map, o.EvexW, reg.L, reg.Id, vv, rm.Id, rm.Id >> 1, aaa, z); // X carries bit 4 of rm
        else Vex(o.Pp, o.Map, o.VexW, reg.L, reg.Id, vv, rm.Id, 0);
        C.Byte(o.Opc);
        C.Byte(0xC0 | ((reg.Id & 7) << 3) | (rm.Id & 7));
    }

    /// <summary>reg (vector), vvvv (vector or none), rm = memory.</summary>
    private void VRRM(in VOp o, Vec reg, Vec vvvv, MemOp m, bool hasVvvv, int trailing = 0, int aaa = 0, bool z = false)
    {
        bool evex = PickEvex(o, NeedsEvex(reg) || (hasVvvv && NeedsEvex(vvvv)), aaa);
        int vv = hasVvvv ? vvvv.Id : 0;
        if (evex)
        {
            Evex(o.Pp, o.Map, o.EvexW, reg.L, reg.Id, vv, m.BaseId, m.IndexId, aaa, z);
            C.Byte(o.Opc);
            ModRm(reg.Id, m, o.Elem != 0 ? o.Elem : 16 << reg.L, trailing);
        }
        else
        {
            Vex(o.Pp, o.Map, o.VexW, reg.L, reg.Id, vv, m.BaseId, m.IndexId);
            C.Byte(o.Opc);
            ModRm(reg.Id, m, 1, trailing);
        }
    }

    private void V3(in VOp o, Vec d, Vec s1, Vec s2) => VRRR(o, d, s1, s2, true);
    private void V3(in VOp o, Vec d, Vec s1, MemOp m) => VRRM(o, d, s1, m, true);
    private void V2(in VOp o, Vec d, Vec s) => VRRR(o, d, default, s, false);
    private void V2(in VOp o, Vec d, MemOp m) => VRRM(o, d, default, m, false);

    // Packed/scalar FP arithmetic. EVEX forms are AVX-512F (vxorps/vandps/vorps need AVX512DQ for EVEX).
    private static readonly VOp OpAddPs = new(0, M0F, 0x58), OpAddPd = new(PP66, M0F, 0x58, evexW: true),
        OpAddSs = new(PPF3, M0F, 0x58, elem: 4), OpAddSd = new(PPF2, M0F, 0x58, evexW: true, elem: 8),
        OpMulPs = new(0, M0F, 0x59), OpMulPd = new(PP66, M0F, 0x59, evexW: true),
        OpMulSs = new(PPF3, M0F, 0x59, elem: 4), OpMulSd = new(PPF2, M0F, 0x59, evexW: true, elem: 8),
        OpSubPs = new(0, M0F, 0x5C), OpDivPs = new(0, M0F, 0x5E), OpMinPs = new(0, M0F, 0x5D), OpMaxPs = new(0, M0F, 0x5F),
        OpSqrtPs = new(0, M0F, 0x51), OpAndPs = new(0, M0F, 0x54), OpOrPs = new(0, M0F, 0x56), OpXorPs = new(0, M0F, 0x57),
        OpFma231Ps = new(PP66, M0F38, 0xB8), OpFma231Pd = new(PP66, M0F38, 0xB8, vexW: true, evexW: true),
        OpFma231Ss = new(PP66, M0F38, 0xB9, elem: 4), OpFma231Sd = new(PP66, M0F38, 0xB9, vexW: true, evexW: true, elem: 8),
        OpPaddD = new(PP66, M0F, 0xFE), OpPaddQ = new(PP66, M0F, 0xD4, evexW: true), OpPsubD = new(PP66, M0F, 0xFA),
        OpPmullD = new(PP66, M0F38, 0x40), OpPmuludq = new(PP66, M0F, 0xF4, evexW: true),
        OpPxor = new(PP66, M0F, 0xEF, evexOk: false), OpPand = new(PP66, M0F, 0xDB, evexOk: false), OpPor = new(PP66, M0F, 0xEB, evexOk: false),
        OpPxorD = new(PP66, M0F, 0xEF, vexOk: false), OpPxorQ = new(PP66, M0F, 0xEF, evexW: true, vexOk: false),
        OpMovUps = new(0, M0F, 0x10), OpMovUpsSt = new(0, M0F, 0x11), OpMovAps = new(0, M0F, 0x28), OpMovApsSt = new(0, M0F, 0x29),
        OpMovDqu = new(PPF3, M0F, 0x6F, evexOk: false), OpMovDquSt = new(PPF3, M0F, 0x7F, evexOk: false),
        OpMovDqu32 = new(PPF3, M0F, 0x6F, vexOk: false), OpMovDqu32St = new(PPF3, M0F, 0x7F, vexOk: false),
        OpMovDqu64 = new(PPF3, M0F, 0x6F, evexW: true, vexOk: false), OpMovDqu64St = new(PPF3, M0F, 0x7F, evexW: true, vexOk: false),
        OpBcstSs = new(PP66, M0F38, 0x18, elem: 4), OpBcstSd = new(PP66, M0F38, 0x19, vexW: false, evexW: true, elem: 8),
        OpAesEnc = new(PP66, M0F38, 0xDC), OpAesEncLast = new(PP66, M0F38, 0xDD),
        OpCvtSi2Ss = new(PPF3, M0F, 0x2A, elem: 4);

    public void Vaddps(Vec d, Vec a, Vec b) => V3(OpAddPs, d, a, b);
    public void Vaddps(Vec d, Vec a, MemOp m) => V3(OpAddPs, d, a, m);
    public void Vaddpd(Vec d, Vec a, Vec b) => V3(OpAddPd, d, a, b);
    public void Vaddss(Vec d, Vec a, Vec b) => V3(OpAddSs, d, a, b);
    public void Vaddsd(Vec d, Vec a, Vec b) => V3(OpAddSd, d, a, b);
    public void Vsubps(Vec d, Vec a, Vec b) => V3(OpSubPs, d, a, b);
    public void Vmulps(Vec d, Vec a, Vec b) => V3(OpMulPs, d, a, b);
    public void Vmulpd(Vec d, Vec a, Vec b) => V3(OpMulPd, d, a, b);
    public void Vmulss(Vec d, Vec a, Vec b) => V3(OpMulSs, d, a, b);
    public void Vmulsd(Vec d, Vec a, Vec b) => V3(OpMulSd, d, a, b);
    public void Vdivps(Vec d, Vec a, Vec b) => V3(OpDivPs, d, a, b);
    public void Vminps(Vec d, Vec a, Vec b) => V3(OpMinPs, d, a, b);
    public void Vmaxps(Vec d, Vec a, Vec b) => V3(OpMaxPs, d, a, b);
    public void Vsqrtps(Vec d, Vec s) => V2(OpSqrtPs, d, s);
    public void Vandps(Vec d, Vec a, Vec b) => V3(OpAndPs, d, a, b);
    public void Vorps(Vec d, Vec a, Vec b) => V3(OpOrPs, d, a, b);
    public void Vxorps(Vec d, Vec a, Vec b) => V3(OpXorPs, d, a, b);
    /// <summary>d = a * b + d</summary>
    public void Vfmadd231ps(Vec d, Vec a, Vec b) => V3(OpFma231Ps, d, a, b);
    public void Vfmadd231ps(Vec d, Vec a, MemOp m) => V3(OpFma231Ps, d, a, m);
    public void Vfmadd231pd(Vec d, Vec a, Vec b) => V3(OpFma231Pd, d, a, b);
    public void Vfmadd231ss(Vec d, Vec a, Vec b) => V3(OpFma231Ss, d, a, b);
    public void Vfmadd231sd(Vec d, Vec a, Vec b) => V3(OpFma231Sd, d, a, b);

    public void Vpaddd(Vec d, Vec a, Vec b) => V3(OpPaddD, d, a, b);
    public void Vpaddq(Vec d, Vec a, Vec b) => V3(OpPaddQ, d, a, b);
    public void Vpsubd(Vec d, Vec a, Vec b) => V3(OpPsubD, d, a, b);
    public void Vpmulld(Vec d, Vec a, Vec b) => V3(OpPmullD, d, a, b);
    public void Vpmuludq(Vec d, Vec a, Vec b) => V3(OpPmuludq, d, a, b);
    public void Vpxor(Vec d, Vec a, Vec b) => V3(OpPxor, d, a, b);
    public void Vpand(Vec d, Vec a, Vec b) => V3(OpPand, d, a, b);
    public void Vpor(Vec d, Vec a, Vec b) => V3(OpPor, d, a, b);
    public void Vpxord(Vec d, Vec a, Vec b) => V3(OpPxorD, d, a, b);
    public void Vpxorq(Vec d, Vec a, Vec b) => V3(OpPxorQ, d, a, b);

    public void Vmovups(Vec d, Vec s) => V2(OpMovUps, d, s);
    public void Vmovups(Vec d, MemOp m) => V2(OpMovUps, d, m);
    public void Vmovups(MemOp m, Vec s) => V2(OpMovUpsSt, s, m);
    public void Vmovaps(Vec d, Vec s) => V2(OpMovAps, d, s);
    public void Vmovaps(Vec d, MemOp m) => V2(OpMovAps, d, m);
    public void Vmovaps(MemOp m, Vec s) => V2(OpMovApsSt, s, m);
    public void Vmovdqu(Vec d, MemOp m) => V2(OpMovDqu, d, m);
    public void Vmovdqu(MemOp m, Vec s) => V2(OpMovDquSt, s, m);
    public void Vmovdqu32(Vec d, MemOp m) => V2(OpMovDqu32, d, m);
    public void Vmovdqu32(MemOp m, Vec s) => V2(OpMovDqu32St, s, m);
    public void Vmovdqu64(Vec d, MemOp m) => V2(OpMovDqu64, d, m);
    public void Vmovdqu64(MemOp m, Vec s) => V2(OpMovDqu64St, s, m);

    /// <summary>Broadcast a float from memory (AVX) or from the low lane of an xmm register (AVX2).</summary>
    public void Vbroadcastss(Vec d, MemOp m) => V2(OpBcstSs, d, m);
    public void Vbroadcastss(Vec d, Vec s) => V2(OpBcstSs, d, s.X);
    public void Vbroadcastsd(Vec d, MemOp m) => V2(OpBcstSd, d, m);

    /// <summary>AES round on 128-bit (AES+AVX) or 256/512-bit (VAES) vectors.</summary>
    public void Vaesenc(Vec d, Vec a, Vec b) => V3(OpAesEnc, d, a, b);
    public void Vaesenclast(Vec d, Vec a, Vec b) => V3(OpAesEncLast, d, a, b);

    /// <summary>vcvtsi2ss xmm, xmm, r32/r64</summary>
    public void Vcvtsi2ss(Vec d, Vec a, Gp s)
    {
        bool w = s.Size == 8;
        if (NeedsEvex(d) || NeedsEvex(a)) Evex(PPF3, M0F, w, 0, d.Id, a.Id, s.Id, 0);
        else Vex(PPF3, M0F, w, 0, d.Id, a.Id, s.Id, 0);
        C.Byte(0x2A);
        C.Byte(0xC0 | ((d.Id & 7) << 3) | (s.Id & 7));
    }

    // ------------------------------------------------------------------ AVX-512 opmask registers

    private void KOp(int pp, bool w, int l, int opc, int reg, int vvvv, int rm)
    {
        Vex(pp, M0F, w, l, reg, vvvv, rm, 0);
        C.Byte(opc);
        C.Byte(0xC0 | ((reg & 7) << 3) | (rm & 7));
    }

    public void Kaddb(KReg d, KReg a, KReg b) => KOp(PP66, false, 1, 0x4A, d.Id, a.Id, b.Id);
    public void Kaddw(KReg d, KReg a, KReg b) => KOp(0, false, 1, 0x4A, d.Id, a.Id, b.Id);
    public void Kaddd(KReg d, KReg a, KReg b) => KOp(PP66, true, 1, 0x4A, d.Id, a.Id, b.Id);
    public void Kaddq(KReg d, KReg a, KReg b) => KOp(0, true, 1, 0x4A, d.Id, a.Id, b.Id);
    public void Kandw(KReg d, KReg a, KReg b) => KOp(0, false, 1, 0x41, d.Id, a.Id, b.Id);
    public void Korw(KReg d, KReg a, KReg b) => KOp(0, false, 1, 0x45, d.Id, a.Id, b.Id);
    public void Kxorw(KReg d, KReg a, KReg b) => KOp(0, false, 1, 0x47, d.Id, a.Id, b.Id);
    public void Knotw(KReg d, KReg s) => KOp(0, false, 0, 0x44, d.Id, 0, s.Id);
    public void Kmovw(KReg d, Gp s) => KOp(0, false, 0, 0x92, d.Id, 0, s.Id);
    public void Kmovw(Gp d, KReg s) => KOp(0, false, 0, 0x93, d.Id, 0, s.Id);
    public void Kmovb(KReg d, Gp s) => KOp(PP66, false, 0, 0x92, d.Id, 0, s.Id);
    public void Kmovq(KReg d, Gp s) => KOp(PPF2, true, 0, 0x92, d.Id, 0, s.Id);
}

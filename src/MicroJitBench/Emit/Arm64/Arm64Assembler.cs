using System;
using System.Numerics;
using static MicroJitBench.Emit.Arm64.Arm64Regs;

namespace MicroJitBench.Emit.Arm64;

/// <summary>
/// AArch64 (A64) machine code emitter. Operand order follows the ARM syntax (destination first).
/// Unknown instructions can be emitted with <see cref="Word"/>.
/// </summary>
public sealed class Arm64Assembler : AssemblerBase
{
    /// <summary>Canonical argument registers after <see cref="FuncEnter"/> (same as AAPCS64).</summary>
    public static readonly XReg Arg0 = X0, Arg1 = X1, Arg2 = X2, Arg3 = X3;

    private const int FrameSize = 160;

    public Arm64Assembler(AsmTarget target) : base(target) { }

    /// <summary>x18 is the platform register on Windows (TEB) and macOS; never touch it there.</summary>
    private bool X18Reserved => Target.Os != TargetOS.Linux;

    public void Word(uint instr) => Code.U32(instr);

    private void Emit(uint instr) => Code.U32(instr);

    private uint R(XReg r)
    {
        if (r.Id == 18 && X18Reserved) throw new ArgumentException("x18 is reserved by the platform ABI on Windows and macOS");
        return r.Id;
    }

    private static uint V(VReg v) => v.Id;

    private static void SameWidth(XReg a, XReg b)
    {
        if (a.Is64 != b.Is64) throw new ArgumentException($"register width mismatch: {a}, {b}");
    }

    private static void SameWidth(XReg a, XReg b, XReg c) { SameWidth(a, b); SameWidth(a, c); }

    // ------------------------------------------------------------------ arithmetic

    private void AddSubShifted(uint op, XReg d, XReg n, XReg m, Shift sh, int amount)
    {
        SameWidth(d, n, m);
        if (sh == Shift.Ror) throw new ArgumentException("ROR is not valid for add/sub");
        Emit(op | d.Sf | ((uint)sh << 22) | (R(m) << 16) | ((uint)amount << 10) | (R(n) << 5) | R(d));
    }

    private void AddSubExtended(uint op, XReg d, XReg n, XReg m, int amount)
    {
        // option = UXTX (64-bit) / UXTW (32-bit), used when sp is an operand
        uint option = d.Is64 ? 3u : 2u;
        Emit(op | 0x00200000 | d.Sf | (R(m) << 16) | (option << 13) | ((uint)amount << 10) | (R(n) << 5) | R(d));
    }

    private void AddSubImm(bool sub, bool setFlags, XReg d, XReg n, long imm)
    {
        SameWidth(d, n);
        if (imm < 0) { sub = !sub; imm = -imm; }
        uint sh = 0;
        if (imm > 4095)
        {
            if ((imm & 0xFFF) != 0 || (imm >> 12) > 4095) throw new ArgumentException($"immediate {imm} cannot be encoded in add/sub");
            sh = 1;
            imm >>= 12;
        }
        uint op = (sub ? 0x51000000u : 0x11000000u) | (setFlags ? 0x20000000u : 0);
        Emit(op | d.Sf | (sh << 22) | ((uint)imm << 10) | (R(n) << 5) | R(d));
    }

    public void Add(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0)
    {
        if (d.IsSp || n.IsSp) AddSubExtended(0x0B000000, d, n, m, amount);
        else AddSubShifted(0x0B000000, d, n, m, sh, amount);
    }

    public void Add(XReg d, XReg n, long imm) => AddSubImm(false, false, d, n, imm);
    public void Adds(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => AddSubShifted(0x2B000000, d, n, m, sh, amount);
    public void Adds(XReg d, XReg n, long imm) => AddSubImm(false, true, d, n, imm);

    public void Sub(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0)
    {
        if (d.IsSp || n.IsSp) AddSubExtended(0x4B000000, d, n, m, amount);
        else AddSubShifted(0x4B000000, d, n, m, sh, amount);
    }

    public void Sub(XReg d, XReg n, long imm) => AddSubImm(true, false, d, n, imm);
    public void Subs(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => AddSubShifted(0x6B000000, d, n, m, sh, amount);
    public void Subs(XReg d, XReg n, long imm) => AddSubImm(true, true, d, n, imm);

    public void Cmp(XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => Subs(n.Is64 ? XZR : WZR, n, m, sh, amount);
    public void Cmp(XReg n, long imm) => Subs(n.Is64 ? XZR : WZR, n, imm);
    public void Cmn(XReg n, XReg m) => Adds(n.Is64 ? XZR : WZR, n, m);
    public void Cmn(XReg n, long imm) => Adds(n.Is64 ? XZR : WZR, n, imm);
    public void Neg(XReg d, XReg m) => Sub(d, d.Is64 ? XZR : WZR, m);

    // ------------------------------------------------------------------ logical

    private void LogicalShifted(uint op, XReg d, XReg n, XReg m, Shift sh, int amount)
    {
        SameWidth(d, n, m);
        Emit(op | d.Sf | ((uint)sh << 22) | (R(m) << 16) | ((uint)amount << 10) | (R(n) << 5) | R(d));
    }

    private void LogicalImm(uint op, XReg d, XReg n, ulong imm)
    {
        SameWidth(d, n);
        if (!TryEncodeLogicalImm(imm, d.Is64 ? 64 : 32, out uint nbit, out uint immr, out uint imms))
            throw new ArgumentException($"0x{imm:X} is not a valid logical immediate");
        Emit(op | d.Sf | (nbit << 22) | (immr << 16) | (imms << 10) | (R(n) << 5) | R(d));
    }

    public void And(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x0A000000, d, n, m, sh, amount);
    public void Bic(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x0A200000, d, n, m, sh, amount);
    public void Orr(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x2A000000, d, n, m, sh, amount);
    public void Orn(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x2A200000, d, n, m, sh, amount);
    public void Eor(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x4A000000, d, n, m, sh, amount);
    public void Eon(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x4A200000, d, n, m, sh, amount);
    public void Ands(XReg d, XReg n, XReg m, Shift sh = Shift.Lsl, int amount = 0) => LogicalShifted(0x6A000000, d, n, m, sh, amount);
    public void Tst(XReg n, XReg m) => Ands(n.Is64 ? XZR : WZR, n, m);
    public void Mvn(XReg d, XReg m) => Orn(d, d.Is64 ? XZR : WZR, m);

    public void And(XReg d, XReg n, ulong imm) => LogicalImm(0x12000000, d, n, imm);
    public void Orr(XReg d, XReg n, ulong imm) => LogicalImm(0x32000000, d, n, imm);
    public void Eor(XReg d, XReg n, ulong imm) => LogicalImm(0x52000000, d, n, imm);
    public void Ands(XReg d, XReg n, ulong imm) => LogicalImm(0x72000000, d, n, imm);
    public void Tst(XReg n, ulong imm) => Ands(n.Is64 ? XZR : WZR, n, imm);

    /// <summary>Encode a bitmask immediate (N:immr:imms) for logical instructions.</summary>
    public static bool TryEncodeLogicalImm(ulong value, int regSize, out uint n, out uint immr, out uint imms)
    {
        n = immr = imms = 0;
        if (regSize == 32)
        {
            value &= 0xFFFFFFFFUL;
            value |= value << 32;
        }
        if (value == 0 || value == ulong.MaxValue) return false;

        int size = 64;
        while (size > 2)
        {
            int half = size / 2;
            ulong mask = (1UL << half) - 1;
            if ((value & mask) != ((value >> half) & mask)) break;
            size = half;
        }
        ulong emask = size == 64 ? ulong.MaxValue : (1UL << size) - 1;
        ulong elem = value & emask;
        int ones = BitOperations.PopCount(elem);
        ulong run = ones == 64 ? ulong.MaxValue : (1UL << ones) - 1;
        for (int r = 0; r < size; r++)
        {
            ulong rotated = r == 0 ? run : ((run >> r) | (run << (size - r))) & emask;
            if (rotated == elem)
            {
                immr = (uint)r;
                imms = (uint)((~(size * 2 - 1) & 0x3F) | (ones - 1));
                n = size == 64 ? 1u : 0u;
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ moves

    /// <summary>Register move (uses ADD #0 when sp is involved).</summary>
    public void Mov(XReg d, XReg m)
    {
        SameWidth(d, m);
        if (d.IsSp || m.IsSp) AddSubImm(false, false, d, m, 0);
        else Orr(d, d.Is64 ? XZR : WZR, m);
    }

    public void Movz(XReg d, uint imm16, int shift = 0) => MovWide(0x52800000, d, imm16, shift);
    public void Movn(XReg d, uint imm16, int shift = 0) => MovWide(0x12800000, d, imm16, shift);
    public void Movk(XReg d, uint imm16, int shift = 0) => MovWide(0x72800000, d, imm16, shift);

    private void MovWide(uint op, XReg d, uint imm16, int shift)
    {
        if (imm16 > 0xFFFF || shift % 16 != 0 || shift < 0 || shift >= (d.Is64 ? 64 : 32))
            throw new ArgumentException("invalid move-wide immediate");
        Emit(op | d.Sf | ((uint)(shift / 16) << 21) | (imm16 << 5) | R(d));
    }

    /// <summary>Materialize any immediate with the shortest MOVZ/MOVN/ORR/MOVK sequence.</summary>
    public void Mov(XReg d, long value)
    {
        int width = d.Is64 ? 64 : 32;
        ulong v = d.Is64 ? (ulong)value : (uint)value;
        int chunks = width / 16;
        int nonZero = 0, nonOnes = 0;
        for (int i = 0; i < chunks; i++)
        {
            uint c = (uint)(v >> (16 * i)) & 0xFFFF;
            if (c != 0) nonZero++;
            if (c != 0xFFFF) nonOnes++;
        }
        if (nonZero <= 1)
        {
            int hw = 0;
            for (int i = 0; i < chunks; i++) if (((v >> (16 * i)) & 0xFFFF) != 0) hw = i;
            Movz(d, (uint)(v >> (16 * hw)) & 0xFFFF, hw * 16);
            return;
        }
        if (nonOnes <= 1)
        {
            int hw = 0;
            for (int i = 0; i < chunks; i++) if (((v >> (16 * i)) & 0xFFFF) != 0xFFFF) hw = i;
            Movn(d, ~(uint)(v >> (16 * hw)) & 0xFFFF, hw * 16);
            return;
        }
        if (TryEncodeLogicalImm(v, width, out _, out _, out _))
        {
            Orr(d, d.Is64 ? XZR : WZR, v);
            return;
        }
        bool first = true;
        for (int i = 0; i < chunks; i++)
        {
            uint c = (uint)(v >> (16 * i)) & 0xFFFF;
            if (c == 0) continue;
            if (first) { Movz(d, c, i * 16); first = false; }
            else Movk(d, c, i * 16);
        }
    }

    // ------------------------------------------------------------------ multiply / divide / shifts / bitfield

    public void Madd(XReg d, XReg n, XReg m, XReg a) { SameWidth(d, n, m); SameWidth(d, a); Emit(0x1B000000 | d.Sf | (R(m) << 16) | (R(a) << 10) | (R(n) << 5) | R(d)); }
    public void Msub(XReg d, XReg n, XReg m, XReg a) { SameWidth(d, n, m); SameWidth(d, a); Emit(0x1B008000 | d.Sf | (R(m) << 16) | (R(a) << 10) | (R(n) << 5) | R(d)); }
    public void Mul(XReg d, XReg n, XReg m) => Madd(d, n, m, d.Is64 ? XZR : WZR);
    public void Smulh(XReg d, XReg n, XReg m) => Emit(0x9B407C00 | (R(m) << 16) | (R(n) << 5) | R(d));
    public void Umulh(XReg d, XReg n, XReg m) => Emit(0x9BC07C00 | (R(m) << 16) | (R(n) << 5) | R(d));

    private void DataProc2(uint op, XReg d, XReg n, XReg m) { SameWidth(d, n, m); Emit(op | d.Sf | (R(m) << 16) | (R(n) << 5) | R(d)); }
    public void Udiv(XReg d, XReg n, XReg m) => DataProc2(0x1AC00800, d, n, m);
    public void Sdiv(XReg d, XReg n, XReg m) => DataProc2(0x1AC00C00, d, n, m);
    public void Lsl(XReg d, XReg n, XReg m) => DataProc2(0x1AC02000, d, n, m);
    public void Lsr(XReg d, XReg n, XReg m) => DataProc2(0x1AC02400, d, n, m);
    public void Asr(XReg d, XReg n, XReg m) => DataProc2(0x1AC02800, d, n, m);
    public void Ror(XReg d, XReg n, XReg m) => DataProc2(0x1AC02C00, d, n, m);

    private void Bitfield(uint op, XReg d, XReg n, int immr, int imms)
    {
        SameWidth(d, n);
        uint nbit = d.Is64 ? 1u << 22 : 0u;
        Emit(op | d.Sf | nbit | ((uint)immr << 16) | ((uint)imms << 10) | (R(n) << 5) | R(d));
    }

    public void Ubfm(XReg d, XReg n, int immr, int imms) => Bitfield(0x53000000, d, n, immr, imms);
    public void Sbfm(XReg d, XReg n, int immr, int imms) => Bitfield(0x13000000, d, n, immr, imms);
    public void Lsl(XReg d, XReg n, int sh) { int w = d.Is64 ? 64 : 32; Ubfm(d, n, (w - sh) % w, w - 1 - sh); }
    public void Lsr(XReg d, XReg n, int sh) => Ubfm(d, n, sh, (d.Is64 ? 64 : 32) - 1);
    public void Asr(XReg d, XReg n, int sh) => Sbfm(d, n, sh, (d.Is64 ? 64 : 32) - 1);
    public void Ubfx(XReg d, XReg n, int lsb, int width) => Ubfm(d, n, lsb, lsb + width - 1);
    public void Sbfx(XReg d, XReg n, int lsb, int width) => Sbfm(d, n, lsb, lsb + width - 1);

    public void Extr(XReg d, XReg n, XReg m, int lsb)
    {
        SameWidth(d, n, m);
        uint nbit = d.Is64 ? 1u << 22 : 0u;
        Emit(0x13800000 | d.Sf | nbit | (R(m) << 16) | ((uint)lsb << 10) | (R(n) << 5) | R(d));
    }

    public void Ror(XReg d, XReg n, int sh) => Extr(d, n, n, sh);

    // ------------------------------------------------------------------ conditional select

    private void CondSel(uint op, XReg d, XReg n, XReg m, Cond c) { SameWidth(d, n, m); Emit(op | d.Sf | (R(m) << 16) | ((uint)c << 12) | (R(n) << 5) | R(d)); }
    public void Csel(XReg d, XReg n, XReg m, Cond c) => CondSel(0x1A800000, d, n, m, c);
    public void Csinc(XReg d, XReg n, XReg m, Cond c) => CondSel(0x1A800400, d, n, m, c);
    public void Csinv(XReg d, XReg n, XReg m, Cond c) => CondSel(0x5A800000, d, n, m, c);
    public void Csneg(XReg d, XReg n, XReg m, Cond c) => CondSel(0x5A800400, d, n, m, c);
    public void Cset(XReg d, Cond c) { XReg z = d.Is64 ? XZR : WZR; Csinc(d, z, z, (Cond)((int)c ^ 1)); }
    public void Cinc(XReg d, XReg n, Cond c) => Csinc(d, n, n, (Cond)((int)c ^ 1));

    // ------------------------------------------------------------------ loads and stores

    private static int Log2(int v) => BitOperations.Log2((uint)v);

    /// <param name="size">0=8b 1=16b 2=32b 3=64b (00 for Q with opc bit 1 set)</param>
    private void LdSt(uint size, bool simd, uint opc, uint rt, A64Mem m, int bytes)
    {
        uint vbit = simd ? 1u << 26 : 0u;
        uint baseOp = (size << 30) | (7u << 27) | vbit | (opc << 22);
        uint rn = R(m.Base);
        switch (m.Mode)
        {
            case AddrMode.RegOffset:
            {
                uint s;
                if (m.Amount == 0) s = 0;
                else if (m.Amount == Log2(bytes)) s = 1;
                else throw new ArgumentException($"shift amount must be 0 or {Log2(bytes)} for {bytes}-byte accesses");
                if ((m.Extend == Ext.Uxtw || m.Extend == Ext.Sxtw) == m.Index.Is64)
                    throw new ArgumentException("uxtw/sxtw need a w index register; lsl/sxtx need an x index register");
                Emit(baseOp | (1u << 21) | (R(m.Index) << 16) | ((uint)m.Extend << 13) | (s << 12) | (2u << 10) | (rn << 5) | rt);
                break;
            }
            case AddrMode.Offset:
                if (m.Offset >= 0 && m.Offset % bytes == 0 && m.Offset / bytes < 4096)
                    Emit(baseOp | (1u << 24) | ((uint)(m.Offset / bytes) << 10) | (rn << 5) | rt);
                else if (m.Offset >= -256 && m.Offset <= 255)
                    Emit(baseOp | (((uint)m.Offset & 0x1FF) << 12) | (rn << 5) | rt); // LDUR/STUR
                else
                    throw new ArgumentException($"offset {m.Offset} cannot be encoded for a {bytes}-byte access");
                break;
            default:
                if (m.Offset < -256 || m.Offset > 255) throw new ArgumentException("pre/post-index offset must be in [-256, 255]");
                uint mode = m.Mode == AddrMode.PreIndex ? 3u : 1u;
                Emit(baseOp | (((uint)m.Offset & 0x1FF) << 12) | (mode << 10) | (rn << 5) | rt);
                break;
        }
    }

    public void Ldr(XReg t, A64Mem m) => LdSt(t.Is64 ? 3u : 2u, false, 1, R(t), m, t.Is64 ? 8 : 4);
    public void Str(XReg t, A64Mem m) => LdSt(t.Is64 ? 3u : 2u, false, 0, R(t), m, t.Is64 ? 8 : 4);
    public void Ldrb(XReg t, A64Mem m) => LdSt(0, false, 1, R(t), m, 1);
    public void Strb(XReg t, A64Mem m) => LdSt(0, false, 0, R(t), m, 1);
    public void Ldrh(XReg t, A64Mem m) => LdSt(1, false, 1, R(t), m, 2);
    public void Strh(XReg t, A64Mem m) => LdSt(1, false, 0, R(t), m, 2);
    public void Ldrsw(XReg t, A64Mem m) => LdSt(2, false, 2, R(t), m, 4);

    private static (uint size, uint opcLoad, int bytes) VLdSt(VReg t) => t.Kind switch
    {
        VKind.B => (0u, 1u, 1),
        VKind.H => (1u, 1u, 2),
        VKind.S => (2u, 1u, 4),
        VKind.D => (3u, 1u, 8),
        VKind.Q => (0u, 3u, 16),
        _ => throw new ArgumentException($"use a scalar view (b/h/s/d/q) of {t} for loads/stores"),
    };

    public void Ldr(VReg t, A64Mem m) { var (s, o, b) = VLdSt(t); LdSt(s, true, o, V(t), m, b); }
    public void Str(VReg t, A64Mem m) { var (s, o, b) = VLdSt(t); LdSt(s, true, o - 1, V(t), m, b); }

    private void Pair(uint opc, bool simd, bool load, uint rt, uint rt2, A64Mem m, int scale)
    {
        if (m.Mode == AddrMode.RegOffset) throw new ArgumentException("ldp/stp do not support register offsets");
        if (m.Offset % scale != 0 || m.Offset / scale < -64 || m.Offset / scale > 63) throw new ArgumentException("ldp/stp offset out of range");
        uint mode = m.Mode switch { AddrMode.PostIndex => 1u, AddrMode.Offset => 2u, _ => 3u };
        uint imm7 = (uint)(m.Offset / scale) & 0x7F;
        Emit((opc << 30) | (5u << 27) | (simd ? 1u << 26 : 0) | (mode << 23) | (load ? 1u << 22 : 0) | (imm7 << 15) | (rt2 << 10) | (R(m.Base) << 5) | rt);
    }

    public void Stp(XReg t1, XReg t2, A64Mem m) { SameWidth(t1, t2); Pair(t1.Is64 ? 2u : 0u, false, false, R(t1), R(t2), m, t1.Is64 ? 8 : 4); }
    public void Ldp(XReg t1, XReg t2, A64Mem m) { SameWidth(t1, t2); Pair(t1.Is64 ? 2u : 0u, false, true, R(t1), R(t2), m, t1.Is64 ? 8 : 4); }

    private static (uint opc, int scale) VPair(VReg t) => t.Kind switch
    {
        VKind.S => (0u, 4),
        VKind.D => (1u, 8),
        VKind.Q => (2u, 16),
        _ => throw new ArgumentException("ldp/stp need s, d or q registers"),
    };

    public void Stp(VReg t1, VReg t2, A64Mem m) { var (o, s) = VPair(t1); Pair(o, true, false, V(t1), V(t2), m, s); }
    public void Ldp(VReg t1, VReg t2, A64Mem m) { var (o, s) = VPair(t1); Pair(o, true, true, V(t1), V(t2), m, s); }

    // ------------------------------------------------------------------ branches

    private void BranchFixup(uint op, Label l, FixupKind kind)
    {
        int at = Code.Position;
        Emit(op);
        Code.AddFixup(at, l, kind);
    }

    public void B(Label l) => BranchFixup(0x14000000, l, FixupKind.A64Imm26);
    public void Bl(Label l) => BranchFixup(0x94000000, l, FixupKind.A64Imm26);
    public void B(Cond c, Label l) => BranchFixup(0x54000000 | (uint)c, l, FixupKind.A64Imm19);
    public void Beq(Label l) => B(Cond.EQ, l);
    public void Bne(Label l) => B(Cond.NE, l);
    public void Cbz(XReg t, Label l) => BranchFixup(0x34000000 | t.Sf | R(t), l, FixupKind.A64Imm19);
    public void Cbnz(XReg t, Label l) => BranchFixup(0x35000000 | t.Sf | R(t), l, FixupKind.A64Imm19);
    public void Tbz(XReg t, int bit, Label l) => BranchFixup(0x36000000 | ((uint)(bit >> 5) << 31) | ((uint)(bit & 31) << 19) | R(t), l, FixupKind.A64Imm14);
    public void Tbnz(XReg t, int bit, Label l) => BranchFixup(0x37000000 | ((uint)(bit >> 5) << 31) | ((uint)(bit & 31) << 19) | R(t), l, FixupKind.A64Imm14);
    /// <summary>
    /// Loop back while <paramref name="t"/> != 0 to an already bound label at any distance:
    /// CBNZ when within +-1 MiB, otherwise CBZ over an unconditional B (+-128 MiB).
    /// </summary>
    public void CbnzLoop(XReg t, Label loop)
    {
        long d = Code.OffsetOf(loop) - Code.Position;
        if (d >= -(1L << 20) + 8)
        {
            Cbnz(t, loop);
            return;
        }
        Label skip = NewLabel();
        Cbz(t, skip);
        B(loop);
        Bind(skip);
    }

    public void Br(XReg n) => Emit(0xD61F0000 | (R(n) << 5));
    public void Blr(XReg n) => Emit(0xD63F0000 | (R(n) << 5));
    public void Ret() => Emit(0xD65F03C0);
    public void Ret(XReg n) => Emit(0xD65F0000 | (R(n) << 5));

    /// <summary>d = address of label (+-1 MiB).</summary>
    public void Adr(XReg d, Label l) => BranchFixup(0x10000000 | R(d), l, FixupKind.A64Adr);

    /// <summary>d = 4 KiB page of label (+-4 GiB); combine with <c>Add(d, d, lo12)</c>.</summary>
    public void Adrp(XReg d, Label l) => BranchFixup(0x90000000 | R(d), l, FixupKind.A64Adrp);

    // ------------------------------------------------------------------ system

    public void Nop() => Emit(0xD503201F);
    public void Nop(int count) { for (int i = 0; i < count; i++) Nop(); }
    public void Yield() => Emit(0xD503203F);
    public void Dsb(Barrier b = Barrier.SY) => Emit(0xD503309F | ((uint)b << 8));
    public void Dmb(Barrier b = Barrier.ISH) => Emit(0xD50330BF | ((uint)b << 8));
    public void Isb() => Emit(0xD5033FDF);
    public void Brk(int imm = 0) => Emit(0xD4200000 | ((uint)imm & 0xFFFF) << 5);
    public void Udf(int imm = 0) => Emit((uint)imm & 0xFFFF);
    protected override void EmitTrapInstruction() => Brk(0xBAD);
    /// <summary>Read a system register; use the constants in <see cref="Arm64SysReg"/>.</summary>
    public void Mrs(XReg t, uint sysRegEncoding) => Emit((sysRegEncoding & ~0x1Fu) | R(t));
    public void DcCvau(XReg t) => Emit(0xD50B7B20 | R(t));
    public void IcIvau(XReg t) => Emit(0xD50B7520 | R(t));

    public override void Align(int alignment)
    {
        CheckAlignment(alignment);
        if ((Position & 3) != 0) throw new InvalidOperationException("arm64 code position is not word aligned");
        while ((Position & (alignment - 1)) != 0) Nop();
    }

    // ------------------------------------------------------------------ scalar floating point

    private static void SameFp(VReg a, VReg b)
    {
        if (a.Kind != b.Kind) throw new ArgumentException($"register type mismatch: {a}, {b}");
    }

    private void Fp2(uint op, VReg d, VReg n, VReg m) { SameFp(d, n); SameFp(d, m); Emit(op | (d.FType << 22) | (V(m) << 16) | (V(n) << 5) | V(d)); }
    private void Fp1(uint op, VReg d, VReg n) { SameFp(d, n); Emit(op | (d.FType << 22) | (V(n) << 5) | V(d)); }

    public void Fadd(VReg d, VReg n, VReg m) { if (d.IsVector) VecFp(0x0E20D400, d, n, m); else Fp2(0x1E202800, d, n, m); }
    public void Fsub(VReg d, VReg n, VReg m) { if (d.IsVector) VecFp(0x0EA0D400, d, n, m); else Fp2(0x1E203800, d, n, m); }
    public void Fmul(VReg d, VReg n, VReg m) { if (d.IsVector) VecFp(0x2E20DC00, d, n, m); else Fp2(0x1E200800, d, n, m); }
    public void Fdiv(VReg d, VReg n, VReg m) { if (d.IsVector) VecFp(0x2E20FC00, d, n, m); else Fp2(0x1E201800, d, n, m); }
    public void Fmax(VReg d, VReg n, VReg m) => Fp2(0x1E204800, d, n, m);
    public void Fmin(VReg d, VReg n, VReg m) => Fp2(0x1E205800, d, n, m);
    public void Fnmul(VReg d, VReg n, VReg m) => Fp2(0x1E208800, d, n, m);
    public void Fabs(VReg d, VReg n) => Fp1(0x1E20C000, d, n);
    public void Fneg(VReg d, VReg n) => Fp1(0x1E214000, d, n);
    public void Fsqrt(VReg d, VReg n) => Fp1(0x1E21C000, d, n);

    /// <summary>d = n * m + a</summary>
    public void Fmadd(VReg d, VReg n, VReg m, VReg a) { SameFp(d, n); SameFp(d, m); SameFp(d, a); Emit(0x1F000000 | (d.FType << 22) | (V(m) << 16) | (V(a) << 10) | (V(n) << 5) | V(d)); }
    public void Fmsub(VReg d, VReg n, VReg m, VReg a) { SameFp(d, n); SameFp(d, m); SameFp(d, a); Emit(0x1F008000 | (d.FType << 22) | (V(m) << 16) | (V(a) << 10) | (V(n) << 5) | V(d)); }

    public void Fmov(VReg d, VReg n)
    {
        if (d.IsVector) { Mov(d, n); return; }
        Fp1(0x1E204000, d, n);
    }

    /// <summary>fmov s/d, w/x (bit copy from a general register)</summary>
    public void Fmov(VReg d, XReg n)
    {
        if (d.Kind == VKind.S && !n.Is64) Emit(0x1E270000 | (R(n) << 5) | V(d));
        else if (d.Kind == VKind.D && n.Is64) Emit(0x9E670000 | (R(n) << 5) | V(d));
        else throw new ArgumentException("fmov needs s<-w or d<-x");
    }

    /// <summary>fmov w/x, s/d (bit copy to a general register)</summary>
    public void Fmov(XReg d, VReg n)
    {
        if (n.Kind == VKind.S && !d.Is64) Emit(0x1E260000 | (V(n) << 5) | R(d));
        else if (n.Kind == VKind.D && d.Is64) Emit(0x9E660000 | (V(n) << 5) | R(d));
        else throw new ArgumentException("fmov needs w<-s or x<-d");
    }

    public void Fcmp(VReg n, VReg m) { SameFp(n, m); Emit(0x1E202000 | (n.FType << 22) | (V(m) << 16) | (V(n) << 5)); }
    public void Scvtf(VReg d, XReg n) => Emit(0x1E220000 | n.Sf | (d.FType << 22) | (R(n) << 5) | V(d));
    public void Ucvtf(VReg d, XReg n) => Emit(0x1E230000 | n.Sf | (d.FType << 22) | (R(n) << 5) | V(d));
    public void Fcvtzs(XReg d, VReg n) => Emit(0x1E380000 | d.Sf | (n.FType << 22) | (V(n) << 5) | R(d));
    public void Fcvtzu(XReg d, VReg n) => Emit(0x1E390000 | d.Sf | (n.FType << 22) | (V(n) << 5) | R(d));

    /// <summary>FJCVTZS wd, dn (ARMv8.3 JSCVT).</summary>
    public void Fjcvtzs(XReg d, VReg n)
    {
        if (d.Is64 || n.Kind != VKind.D) throw new ArgumentException("fjcvtzs needs w <- d");
        Emit(0x1E7E0000 | (V(n) << 5) | R(d));
    }

    // ------------------------------------------------------------------ Advanced SIMD

    private static void SameArr(VReg a, VReg b)
    {
        if (a.Kind != b.Kind || !a.IsVector) throw new ArgumentException($"vector arrangement mismatch: {a}, {b}");
    }

    private void VecInt(uint op, VReg d, VReg n, VReg m) { SameArr(d, n); SameArr(d, m); Emit(op | d.QBit | (d.SizeField << 22) | (V(m) << 16) | (V(n) << 5) | V(d)); }

    private void VecFp(uint op, VReg d, VReg n, VReg m)
    {
        SameArr(d, n); SameArr(d, m);
        uint sz = d.Kind switch { VKind.V2S or VKind.V4S => 0u, VKind.V2D => 1u, _ => throw new ArgumentException("FP vectors need 2s, 4s or 2d") };
        Emit(op | d.QBit | (sz << 22) | (V(m) << 16) | (V(n) << 5) | V(d));
    }

    private void VecBits(uint op, VReg d, VReg n, VReg m)
    {
        SameArr(d, n); SameArr(d, m);
        if (d.Kind != VKind.V8B && d.Kind != VKind.V16B) throw new ArgumentException("bitwise vector ops need 8b or 16b");
        Emit(op | d.QBit | (V(m) << 16) | (V(n) << 5) | V(d));
    }

    /// <summary>Integer add: vector arrangements; or scalar d registers is not supported (use x registers).</summary>
    public void Add(VReg d, VReg n, VReg m) => VecInt(0x0E208400, d, n, m);
    public void Sub(VReg d, VReg n, VReg m) => VecInt(0x2E208400, d, n, m);
    public void Mul(VReg d, VReg n, VReg m) => VecInt(0x0E209C00, d, n, m);
    public void Mla(VReg d, VReg n, VReg m) => VecInt(0x0E209400, d, n, m);
    public void Cmeq(VReg d, VReg n, VReg m) => VecInt(0x2E208C00, d, n, m);
    /// <summary>d += n * m (vector)</summary>
    public void Fmla(VReg d, VReg n, VReg m) => VecFp(0x0E20CC00, d, n, m);
    public void And(VReg d, VReg n, VReg m) => VecBits(0x0E201C00, d, n, m);
    public void Orr(VReg d, VReg n, VReg m) => VecBits(0x0EA01C00, d, n, m);
    public void Eor(VReg d, VReg n, VReg m) => VecBits(0x2E201C00, d, n, m);
    public void Bic(VReg d, VReg n, VReg m) => VecBits(0x0E601C00, d, n, m);

    /// <summary>Vector register move (ORR alias). Any arrangement is copied as bytes.</summary>
    public void Mov(VReg d, VReg n)
    {
        VReg d8 = d.Q || d.Kind == VKind.Q ? d.B16 : d.B8;
        VReg n8 = d.Q || d.Kind == VKind.Q ? n.B16 : n.B8;
        Orr(d8, n8, n8);
    }

    /// <summary>dup vd.T, wn/xn</summary>
    public void Dup(VReg d, XReg n)
    {
        uint imm5 = d.SizeField switch { 0 => 1u, 1 => 2u, 2 => 4u, _ => 8u };
        Emit(0x0E000C00 | d.QBit | (imm5 << 16) | (R(n) << 5) | V(d));
    }

    /// <summary>movi vd.2d, #0 (zero a whole vector register).</summary>
    public void MoviZero(VReg d) => Emit(0x6F00E400 | V(d));

    public void Aese(VReg d, VReg n) => Emit(0x4E284800 | (V(n) << 5) | V(d));
    public void Aesd(VReg d, VReg n) => Emit(0x4E285800 | (V(n) << 5) | V(d));
    public void Aesmc(VReg d, VReg n) => Emit(0x4E286800 | (V(n) << 5) | V(d));
    public void Aesimc(VReg d, VReg n) => Emit(0x4E287800 | (V(n) << 5) | V(d));

    // ------------------------------------------------------------------ function frame

    /// <summary>
    /// Save x19-x30 and d8-d15 in a 160-byte frame (sp stays 16-byte aligned). The four integer
    /// arguments stay in x0-x3. Between FuncEnter and FuncExit, x0-x17 and x19-x28 plus all
    /// vector registers may be clobbered; x18 must not be used on Windows/macOS.
    /// </summary>
    public override void FuncEnter()
    {
        Stp(X29, X30, PreIndex(SP, -FrameSize));
        Mov(X29, SP);
        Stp(X19, X20, Mem(SP, 16));
        Stp(X21, X22, Mem(SP, 32));
        Stp(X23, X24, Mem(SP, 48));
        Stp(X25, X26, Mem(SP, 64));
        Stp(X27, X28, Mem(SP, 80));
        Stp(D8, D9, Mem(SP, 96));
        Stp(D10, D11, Mem(SP, 112));
        Stp(D12, D13, Mem(SP, 128));
        Stp(D14, D15, Mem(SP, 144));
    }

    public override void FuncExit()
    {
        Ldp(D14, D15, Mem(SP, 144));
        Ldp(D12, D13, Mem(SP, 128));
        Ldp(D10, D11, Mem(SP, 112));
        Ldp(D8, D9, Mem(SP, 96));
        Ldp(X27, X28, Mem(SP, 80));
        Ldp(X25, X26, Mem(SP, 64));
        Ldp(X23, X24, Mem(SP, 48));
        Ldp(X21, X22, Mem(SP, 32));
        Ldp(X19, X20, Mem(SP, 16));
        Ldp(X29, X30, PostIndex(SP, FrameSize));
        Ret();
    }
}

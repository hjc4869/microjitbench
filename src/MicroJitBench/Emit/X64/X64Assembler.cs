using System;
using static MicroJitBench.Emit.X64.X64Regs;

namespace MicroJitBench.Emit.X64;

public enum OpSize : byte { Byte = 1, Word = 2, Dword = 4, Qword = 8 }

/// <summary>
/// x86-64 machine code emitter. Operand order is Intel style (destination first).
/// Covers the general purpose, SSE, AVX/AVX2/FMA, BMI and AVX-512 (EVEX) instructions the
/// benchmarks need; anything else can be emitted with <see cref="AssemblerBase.Db"/>.
/// </summary>
public sealed partial class X64Assembler : AssemblerBase
{
    /// <summary>Canonical argument registers after <see cref="FuncEnter"/>, identical on SysV and Win64.</summary>
    public static readonly Gp Arg0 = RCX, Arg1 = RDX, Arg2 = R8, Arg3 = R9;

    private const int WinXmmSaveFrame = 10 * 16 + 8;

    public X64Assembler(AsmTarget target) : base(target) { }

    private bool IsWin64 => Target.Os == TargetOS.Windows;
    private CodeBuffer C => Code;

    // ------------------------------------------------------------------ encoding core

    private void Rex(bool w, int r, int x, int b, bool force)
    {
        int rex = 0x40 | (w ? 8 : 0) | (((r >> 3) & 1) << 2) | (((x >> 3) & 1) << 1) | ((b >> 3) & 1);
        if (rex != 0x40 || force) C.Byte(rex);
    }

    private void Op(uint op)
    {
        if (op > 0xFFFF) C.Byte((int)(op >> 16));
        if (op > 0xFF) C.Byte((int)(op >> 8));
        C.Byte((int)op);
    }

    private void RR(int pfx, bool w, uint op, int reg, int rm, bool force = false)
    {
        if (pfx != 0) C.Byte(pfx);
        Rex(w, reg, 0, rm, force);
        Op(op);
        C.Byte(0xC0 | ((reg & 7) << 3) | (rm & 7));
    }

    private void RM(int pfx, bool w, uint op, int reg, MemOp m, bool force = false, int trailing = 0)
    {
        if (pfx != 0) C.Byte(pfx);
        Rex(w, reg, m.IndexId, m.BaseId, force);
        Op(op);
        ModRm(reg, m, 1, trailing);
    }

    /// <param name="n">disp8 scale (EVEX compressed displacement); 1 for legacy/VEX.</param>
    /// <param name="trailing">immediate bytes after the displacement (for rip-relative fixups).</param>
    private void ModRm(int reg, MemOp m, int n, int trailing)
    {
        int r = (reg & 7) << 3;
        if (m.IsRip)
        {
            C.Byte(0x05 | r);
            int at = C.Position;
            C.U32(0);
            C.AddFixup(at, m.Rip, FixupKind.X64Rel32, at + 4 + trailing);
            return;
        }
        if (!m.HasBase)
        {
            C.Byte(0x04 | r);
            C.Byte((m.ScaleBits << 6) | ((m.HasIndex ? m.Index & 7 : 4) << 3) | 5);
            C.I32(m.Disp);
            return;
        }
        int b = m.Base & 7;
        int mod, disp8 = 0;
        if (m.Disp == 0 && b != 5) mod = 0;
        else if (m.Disp % n == 0 && m.Disp / n >= -128 && m.Disp / n <= 127) { mod = 1; disp8 = m.Disp / n; }
        else mod = 2;
        if (m.HasIndex || b == 4)
        {
            C.Byte((mod << 6) | r | 4);
            C.Byte((m.ScaleBits << 6) | ((m.HasIndex ? m.Index & 7 : 4) << 3) | b);
        }
        else
        {
            C.Byte((mod << 6) | r | b);
        }
        if (mod == 1) C.Byte(disp8);
        else if (mod == 2) C.I32(m.Disp);
    }

    private void Imm(long v, int size)
    {
        switch (size)
        {
            case 1: C.Byte((int)v); break;
            case 2: C.U16((int)v); break;
            case 4: C.I32((int)v); break;
            default: C.U64((ulong)v); break;
        }
    }

    private static int P16(int size) => size == 2 ? 0x66 : 0;

    private static void Same(Gp a, Gp b)
    {
        if (a.Size != b.Size) throw new ArgumentException($"operand size mismatch: {a}, {b}");
    }

    private static bool IsI8(long v) => v >= -128 && v <= 127;

    // ------------------------------------------------------------------ ALU group

    private void Alu(int n, Gp d, Gp s)
    {
        Same(d, s);
        RR(P16(d.Size), d.Size == 8, (uint)((n << 3) | (d.Size == 1 ? 0 : 1)), s.Id, d.Id, d.NeedsRex || s.NeedsRex);
    }

    private void Alu(int n, Gp d, MemOp m) =>
        RM(P16(d.Size), d.Size == 8, (uint)((n << 3) | (d.Size == 1 ? 2 : 3)), d.Id, m, d.NeedsRex);

    private void Alu(int n, MemOp m, Gp s) =>
        RM(P16(s.Size), s.Size == 8, (uint)((n << 3) | (s.Size == 1 ? 0 : 1)), s.Id, m, s.NeedsRex);

    private void Alu(int n, Gp d, int imm)
    {
        if (d.Size == 1)
        {
            if (d.Id == 0) { C.Byte((n << 3) | 4); C.Byte(imm); }
            else { RR(0, false, 0x80, n, d.Id, d.NeedsRex); C.Byte(imm); }
            return;
        }
        int pfx = P16(d.Size);
        bool w = d.Size == 8;
        if (IsI8(imm)) { RR(pfx, w, 0x83, n, d.Id); C.Byte(imm); return; }
        if (d.Id == 0)
        {
            if (pfx != 0) C.Byte(pfx);
            Rex(w, 0, 0, 0, false);
            C.Byte((n << 3) | 5);
        }
        else
        {
            RR(pfx, w, 0x81, n, d.Id);
        }
        Imm(imm, d.Size == 2 ? 2 : 4);
    }

    private void Alu(int n, MemOp m, int imm, OpSize size)
    {
        int sz = (int)size;
        if (sz == 1) { RM(0, false, 0x80, n, m, false, 1); C.Byte(imm); return; }
        int pfx = P16(sz);
        bool w = sz == 8;
        if (IsI8(imm)) { RM(pfx, w, 0x83, n, m, false, 1); C.Byte(imm); return; }
        int isz = sz == 2 ? 2 : 4;
        RM(pfx, w, 0x81, n, m, false, isz);
        Imm(imm, isz);
    }

    public void Add(Gp d, Gp s) => Alu(0, d, s);
    public void Add(Gp d, MemOp m) => Alu(0, d, m);
    public void Add(MemOp m, Gp s) => Alu(0, m, s);
    public void Add(Gp d, int imm) => Alu(0, d, imm);
    public void Add(MemOp m, int imm, OpSize size) => Alu(0, m, imm, size);
    public void Or(Gp d, Gp s) => Alu(1, d, s);
    public void Or(Gp d, MemOp m) => Alu(1, d, m);
    public void Or(Gp d, int imm) => Alu(1, d, imm);
    public void Adc(Gp d, Gp s) => Alu(2, d, s);
    public void Adc(Gp d, int imm) => Alu(2, d, imm);
    public void Sbb(Gp d, Gp s) => Alu(3, d, s);
    public void And(Gp d, Gp s) => Alu(4, d, s);
    public void And(Gp d, MemOp m) => Alu(4, d, m);
    public void And(Gp d, int imm) => Alu(4, d, imm);
    public void Sub(Gp d, Gp s) => Alu(5, d, s);
    public void Sub(Gp d, MemOp m) => Alu(5, d, m);
    public void Sub(MemOp m, Gp s) => Alu(5, m, s);
    public void Sub(Gp d, int imm) => Alu(5, d, imm);
    public void Sub(MemOp m, int imm, OpSize size) => Alu(5, m, imm, size);
    public void Xor(Gp d, Gp s) => Alu(6, d, s);
    public void Xor(Gp d, MemOp m) => Alu(6, d, m);
    public void Xor(Gp d, int imm) => Alu(6, d, imm);
    public void Cmp(Gp d, Gp s) => Alu(7, d, s);
    public void Cmp(Gp d, MemOp m) => Alu(7, d, m);
    public void Cmp(MemOp m, Gp s) => Alu(7, m, s);
    public void Cmp(Gp d, int imm) => Alu(7, d, imm);
    public void Cmp(MemOp m, int imm, OpSize size) => Alu(7, m, imm, size);

    public void Test(Gp a, Gp b)
    {
        Same(a, b);
        RR(P16(a.Size), a.Size == 8, a.Size == 1 ? 0x84u : 0x85u, b.Id, a.Id, a.NeedsRex || b.NeedsRex);
    }

    public void Test(Gp a, int imm)
    {
        int isz = a.Size == 1 ? 1 : a.Size == 2 ? 2 : 4;
        if (a.Id == 0)
        {
            if (a.Size == 2) C.Byte(0x66);
            Rex(a.Size == 8, 0, 0, 0, false);
            C.Byte(a.Size == 1 ? 0xA8 : 0xA9);
        }
        else
        {
            RR(P16(a.Size), a.Size == 8, a.Size == 1 ? 0xF6u : 0xF7u, 0, a.Id, a.NeedsRex);
        }
        Imm(imm, isz);
    }

    public void Test(MemOp m, Gp r) => RM(P16(r.Size), r.Size == 8, r.Size == 1 ? 0x84u : 0x85u, r.Id, m, r.NeedsRex);

    // ------------------------------------------------------------------ moves

    public void Mov(Gp d, Gp s)
    {
        Same(d, s);
        RR(P16(d.Size), d.Size == 8, d.Size == 1 ? 0x88u : 0x89u, s.Id, d.Id, d.NeedsRex || s.NeedsRex);
    }

    public void Mov(Gp d, MemOp m) => RM(P16(d.Size), d.Size == 8, d.Size == 1 ? 0x8Au : 0x8Bu, d.Id, m, d.NeedsRex);

    public void Mov(MemOp m, Gp s) => RM(P16(s.Size), s.Size == 8, s.Size == 1 ? 0x88u : 0x89u, s.Id, m, s.NeedsRex);

    /// <summary>Load an immediate. 64-bit destinations use the shortest of mov r32,imm32 (zero
    /// extending), mov r/m64,simm32 and movabs.</summary>
    public void Mov(Gp d, long imm)
    {
        switch (d.Size)
        {
            case 8:
                if (imm >= 0 && imm <= uint.MaxValue)
                {
                    Rex(false, 0, 0, d.Id, false);
                    C.Byte(0xB8 + (d.Id & 7));
                    C.U32((uint)imm);
                }
                else if (imm >= int.MinValue && imm <= int.MaxValue)
                {
                    RR(0, true, 0xC7, 0, d.Id);
                    C.I32((int)imm);
                }
                else
                {
                    Rex(true, 0, 0, d.Id, false);
                    C.Byte(0xB8 + (d.Id & 7));
                    C.U64((ulong)imm);
                }
                break;
            case 4:
                Rex(false, 0, 0, d.Id, false);
                C.Byte(0xB8 + (d.Id & 7));
                C.U32((uint)imm);
                break;
            case 2:
                C.Byte(0x66);
                Rex(false, 0, 0, d.Id, false);
                C.Byte(0xB8 + (d.Id & 7));
                C.U16((int)imm);
                break;
            default:
                Rex(false, 0, 0, d.Id, d.NeedsRex);
                C.Byte(0xB0 + (d.Id & 7));
                C.Byte((int)imm);
                break;
        }
    }

    /// <summary>mov [m], imm (sign extended to the operand size for qwords).</summary>
    public void Mov(MemOp m, int imm, OpSize size)
    {
        int sz = (int)size;
        if (sz == 1) { RM(0, false, 0xC6, 0, m, false, 1); C.Byte(imm); return; }
        int isz = sz == 2 ? 2 : 4;
        RM(P16(sz), sz == 8, 0xC7, 0, m, false, isz);
        Imm(imm, isz);
    }

    public void Movzx(Gp d, Gp s)
    {
        if (s.Size >= d.Size || s.Size > 2) throw new ArgumentException("movzx needs an 8 or 16-bit source");
        RR(P16(d.Size), d.Size == 8, s.Size == 1 ? 0x0FB6u : 0x0FB7u, d.Id, s.Id, s.NeedsRex);
    }

    public void Movzx(Gp d, MemOp m, OpSize srcSize) =>
        RM(P16(d.Size), d.Size == 8, srcSize == OpSize.Byte ? 0x0FB6u : 0x0FB7u, d.Id, m);

    public void Movsx(Gp d, Gp s)
    {
        if (s.Size == 4 && d.Size == 8) { RR(0, true, 0x63, d.Id, s.Id); return; }
        if (s.Size >= d.Size || s.Size > 2) throw new ArgumentException("movsx needs a smaller source");
        RR(P16(d.Size), d.Size == 8, s.Size == 1 ? 0x0FBEu : 0x0FBFu, d.Id, s.Id, s.NeedsRex);
    }

    public void Lea(Gp d, MemOp m) => RM(P16(d.Size), d.Size == 8, 0x8D, d.Id, m);

    /// <summary>lea d, [rip + label]: position independent address of generated code or data.</summary>
    public void Lea(Gp d, Label l) => RM(0, d.Size == 8, 0x8D, d.Id, Mem(l));

    public void Cmov(Cond cc, Gp d, Gp s) { Same(d, s); RR(P16(d.Size), d.Size == 8, 0x0F40u | (uint)cc, d.Id, s.Id); }
    public void Cmov(Cond cc, Gp d, MemOp m) => RM(P16(d.Size), d.Size == 8, 0x0F40u | (uint)cc, d.Id, m);

    public void Set(Cond cc, Gp d8)
    {
        if (d8.Size != 1) throw new ArgumentException("setcc needs an 8-bit register");
        RR(0, false, 0x0F90u | (uint)cc, 0, d8.Id, d8.NeedsRex);
    }

    public void Xchg(Gp a, Gp b) { Same(a, b); RR(P16(a.Size), a.Size == 8, a.Size == 1 ? 0x86u : 0x87u, b.Id, a.Id); }

    public void Push(Gp r) { Rex(false, 0, 0, r.Id, false); C.Byte(0x50 + (r.Id & 7)); }
    public void Pop(Gp r) { Rex(false, 0, 0, r.Id, false); C.Byte(0x58 + (r.Id & 7)); }

    // ------------------------------------------------------------------ multiply, divide, unary, shifts

    public void Imul(Gp d, Gp s) { Same(d, s); RR(P16(d.Size), d.Size == 8, 0x0FAF, d.Id, s.Id); }
    public void Imul(Gp d, MemOp m) => RM(P16(d.Size), d.Size == 8, 0x0FAF, d.Id, m);

    public void Imul(Gp d, Gp s, int imm)
    {
        Same(d, s);
        if (IsI8(imm)) { RR(P16(d.Size), d.Size == 8, 0x6B, d.Id, s.Id); C.Byte(imm); }
        else { RR(P16(d.Size), d.Size == 8, 0x69, d.Id, s.Id); Imm(imm, d.Size == 2 ? 2 : 4); }
    }

    private void Unary(int n, Gp r) => RR(P16(r.Size), r.Size == 8, r.Size == 1 ? 0xF6u : 0xF7u, n, r.Id, r.NeedsRex);
    public void Not(Gp r) => Unary(2, r);
    public void Neg(Gp r) => Unary(3, r);
    /// <summary>Unsigned rdx:rax = rax * r.</summary>
    public void Mul(Gp r) => Unary(4, r);
    /// <summary>Unsigned divide rdx:rax by r.</summary>
    public void Div(Gp r) => Unary(6, r);
    /// <summary>Signed divide rdx:rax by r.</summary>
    public void Idiv(Gp r) => Unary(7, r);

    public void Inc(Gp r) => RR(P16(r.Size), r.Size == 8, r.Size == 1 ? 0xFEu : 0xFFu, 0, r.Id, r.NeedsRex);
    public void Dec(Gp r) => RR(P16(r.Size), r.Size == 8, r.Size == 1 ? 0xFEu : 0xFFu, 1, r.Id, r.NeedsRex);
    public void Inc(MemOp m, OpSize size) => RM(P16((int)size), size == OpSize.Qword, size == OpSize.Byte ? 0xFEu : 0xFFu, 0, m);

    private void Shift(int n, Gp r, int count)
    {
        bool b = r.Size == 1;
        if (count == 1) { RR(P16(r.Size), r.Size == 8, b ? 0xD0u : 0xD1u, n, r.Id, r.NeedsRex); return; }
        RR(P16(r.Size), r.Size == 8, b ? 0xC0u : 0xC1u, n, r.Id, r.NeedsRex);
        C.Byte(count);
    }

    private void ShiftCl(int n, Gp r) => RR(P16(r.Size), r.Size == 8, r.Size == 1 ? 0xD2u : 0xD3u, n, r.Id, r.NeedsRex);

    public void Rol(Gp r, int count) => Shift(0, r, count);
    public void Ror(Gp r, int count) => Shift(1, r, count);
    public void Shl(Gp r, int count) => Shift(4, r, count);
    public void Shr(Gp r, int count) => Shift(5, r, count);
    public void Sar(Gp r, int count) => Shift(7, r, count);
    public void RolCl(Gp r) => ShiftCl(0, r);
    public void RorCl(Gp r) => ShiftCl(1, r);
    public void ShlCl(Gp r) => ShiftCl(4, r);
    public void ShrCl(Gp r) => ShiftCl(5, r);
    public void SarCl(Gp r) => ShiftCl(7, r);

    public void Popcnt(Gp d, Gp s) { Same(d, s); RR(0xF3, d.Size == 8, 0x0FB8, d.Id, s.Id); }
    public void Lzcnt(Gp d, Gp s) { Same(d, s); RR(0xF3, d.Size == 8, 0x0FBD, d.Id, s.Id); }
    public void Tzcnt(Gp d, Gp s) { Same(d, s); RR(0xF3, d.Size == 8, 0x0FBC, d.Id, s.Id); }
    public void Bswap(Gp r) { Rex(r.Size == 8, 0, 0, r.Id, false); C.Byte(0x0F); C.Byte(0xC8 + (r.Id & 7)); }

    // BMI1/BMI2 (VEX encoded GPR instructions): reg = dest, vvvv = first source, rm = second source
    private void VexGp(int pp, int map, bool w, int opc, int reg, int vvvv, int rm)
    {
        Vex(pp, map, w, 0, reg, vvvv, rm, 0);
        C.Byte(opc);
        C.Byte(0xC0 | ((reg & 7) << 3) | (rm & 7));
    }

    public void Pdep(Gp d, Gp s1, Gp s2) => VexGp(3, 2, d.Size == 8, 0xF5, d.Id, s1.Id, s2.Id);
    public void Pext(Gp d, Gp s1, Gp s2) => VexGp(2, 2, d.Size == 8, 0xF5, d.Id, s1.Id, s2.Id);
    public void Andn(Gp d, Gp s1, Gp s2) => VexGp(0, 2, d.Size == 8, 0xF2, d.Id, s1.Id, s2.Id);
    /// <summary>d = src &lt;&lt; count (BMI2, flags untouched).</summary>
    public void Shlx(Gp d, Gp src, Gp count) => VexGp(1, 2, d.Size == 8, 0xF7, d.Id, count.Id, src.Id);
    public void Shrx(Gp d, Gp src, Gp count) => VexGp(3, 2, d.Size == 8, 0xF7, d.Id, count.Id, src.Id);
    public void Rorx(Gp d, Gp src, int imm)
    {
        Vex(3, 3, d.Size == 8, 0, d.Id, 0, src.Id, 0);
        C.Byte(0xF0);
        C.Byte(0xC0 | ((d.Id & 7) << 3) | (src.Id & 7));
        C.Byte(imm);
    }

    // ------------------------------------------------------------------ control flow

    private bool UseShort(Label l, JumpSize size, int shortLen)
    {
        if (size == JumpSize.Short) return true;
        if (size == JumpSize.Near || !C.IsBound(l)) return false;
        long d = C.OffsetOf(l) - (C.Position + shortLen);
        return IsI8(d);
    }

    public void Jmp(Label l, JumpSize size = JumpSize.Auto)
    {
        if (UseShort(l, size, 2))
        {
            C.Byte(0xEB);
            int at = C.Position;
            C.Byte(0);
            C.AddFixup(at, l, FixupKind.X64Rel8, at + 1);
        }
        else
        {
            C.Byte(0xE9);
            int at = C.Position;
            C.U32(0);
            C.AddFixup(at, l, FixupKind.X64Rel32, at + 4);
        }
    }

    public void J(Cond cc, Label l, JumpSize size = JumpSize.Auto)
    {
        if (UseShort(l, size, 2))
        {
            C.Byte(0x70 | (int)cc);
            int at = C.Position;
            C.Byte(0);
            C.AddFixup(at, l, FixupKind.X64Rel8, at + 1);
        }
        else
        {
            C.Byte(0x0F);
            C.Byte(0x80 | (int)cc);
            int at = C.Position;
            C.U32(0);
            C.AddFixup(at, l, FixupKind.X64Rel32, at + 4);
        }
    }

    public void Je(Label l, JumpSize size = JumpSize.Auto) => J(Cond.E, l, size);
    public void Jne(Label l, JumpSize size = JumpSize.Auto) => J(Cond.NE, l, size);
    public void Jz(Label l, JumpSize size = JumpSize.Auto) => J(Cond.E, l, size);
    public void Jnz(Label l, JumpSize size = JumpSize.Auto) => J(Cond.NE, l, size);

    public void Call(Label l)
    {
        C.Byte(0xE8);
        int at = C.Position;
        C.U32(0);
        C.AddFixup(at, l, FixupKind.X64Rel32, at + 4);
    }

    public void Call(Gp r) => RR(0, false, 0xFF, 2, r.Id);
    public void Call(MemOp m) => RM(0, false, 0xFF, 2, m);
    public void Jmp(Gp r) => RR(0, false, 0xFF, 4, r.Id);
    public void Jmp(MemOp m) => RM(0, false, 0xFF, 4, m);
    public void Ret() => C.Byte(0xC3);

    // ------------------------------------------------------------------ misc

    private static readonly byte[][] NopTable =
    {
        Array.Empty<byte>(),
        new byte[] { 0x90 },
        new byte[] { 0x66, 0x90 },
        new byte[] { 0x0F, 0x1F, 0x00 },
        new byte[] { 0x0F, 0x1F, 0x40, 0x00 },
        new byte[] { 0x0F, 0x1F, 0x44, 0x00, 0x00 },
        new byte[] { 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00 },
        new byte[] { 0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00 },
        new byte[] { 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00 },
        new byte[] { 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00 },
        new byte[] { 0x66, 0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00 },
        new byte[] { 0x66, 0x66, 0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00 },
    };

    /// <summary>Single byte nop (0x90).</summary>
    public void Nop() => C.Byte(0x90);

    /// <summary>Pad with the fewest recommended multi-byte nops (at most 11 bytes each).</summary>
    public void Nop(int bytes)
    {
        while (bytes > 0)
        {
            int n = Math.Min(bytes, NopTable.Length - 1);
            C.Bytes(NopTable[n]);
            bytes -= n;
        }
    }

    public override void Align(int alignment)
    {
        CheckAlignment(alignment);
        Nop((-C.Position) & (alignment - 1));
    }

    /// <summary>Pad with int3 instead of nops (for padding that must never execute).</summary>
    public void AlignInt3(int alignment)
    {
        CheckAlignment(alignment);
        C.Fill(0xCC, (-C.Position) & (alignment - 1));
    }

    public void Int3() => C.Byte(0xCC);
    protected override void EmitTrapInstruction() { Int3(); Ud2(); }
    public void Ud2() { C.Byte(0x0F); C.Byte(0x0B); }
    public void Lfence() => Db(0x0F, 0xAE, 0xE8);
    public void Mfence() => Db(0x0F, 0xAE, 0xF0);
    public void Sfence() => Db(0x0F, 0xAE, 0xF8);
    public void Pause() => Db(0xF3, 0x90);
    public void Cpuid() => Db(0x0F, 0xA2);
    public void Rdtsc() => Db(0x0F, 0x31);
    public void Rdtscp() => Db(0x0F, 0x01, 0xF9);
    /// <summary>edx:eax = XCR[ecx]. Requires CPUID.1:ECX.OSXSAVE.</summary>
    public void Xgetbv() => Db(0x0F, 0x01, 0xD0);
    public void Vzeroupper() => Db(0xC5, 0xF8, 0x77);
    public void Vzeroall() => Db(0xC5, 0xFC, 0x77);
    public void Dd(uint v) => C.U32(v);
    public void Dq(ulong v) => C.U64(v);

    // ------------------------------------------------------------------ function frame

    /// <summary>
    /// Save rbx, rbp, rdi, rsi, r12-r15 (and xmm6-15 on Windows), keep rsp 16-byte aligned and
    /// move the platform's first four integer arguments into rcx, rdx, r8, r9. Between
    /// FuncEnter and FuncExit every register except rsp may be clobbered.
    /// </summary>
    public override void FuncEnter()
    {
        Push(RBX); Push(RBP); Push(RDI); Push(RSI);
        Push(R12); Push(R13); Push(R14); Push(R15);
        if (IsWin64)
        {
            Sub(RSP, WinXmmSaveFrame);
            for (int i = 0; i < 10; i++) Movups(Mem(RSP, i * 16), Xmm(6 + i));
        }
        else
        {
            Sub(RSP, 8);
            // SysV passes rdi, rsi, rdx, rcx; Win64 already uses rcx, rdx, r8, r9.
            Mov(R9, RCX);
            Mov(R8, RDX);
            Mov(RDX, RSI);
            Mov(RCX, RDI);
        }
    }

    public override void FuncExit()
    {
        if (Target.HasAvx) Vzeroupper();
        if (IsWin64)
        {
            for (int i = 0; i < 10; i++) Movups(Xmm(6 + i), Mem(RSP, i * 16));
            Add(RSP, WinXmmSaveFrame);
        }
        else
        {
            Add(RSP, 8);
        }
        Pop(R15); Pop(R14); Pop(R13); Pop(R12);
        Pop(RSI); Pop(RDI); Pop(RBP); Pop(RBX);
        Ret();
    }

    /// <summary>Platform integer argument register <paramref name="i"/> on entry, before FuncEnter.</summary>
    public Gp PlatformArg(int i) => IsWin64
        ? i switch { 0 => RCX, 1 => RDX, 2 => R8, 3 => R9, _ => throw new ArgumentOutOfRangeException(nameof(i)) }
        : i switch { 0 => RDI, 1 => RSI, 2 => RDX, 3 => RCX, 4 => R8, 5 => R9, _ => throw new ArgumentOutOfRangeException(nameof(i)) };
}

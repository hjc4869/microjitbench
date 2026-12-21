using System;

namespace MicroJitBench.Emit.X64;

/// <summary>General purpose register with an operand size (1, 2, 4 or 8 bytes).</summary>
public readonly struct Gp : IEquatable<Gp>
{
    public readonly byte Id;
    public readonly byte Size;

    internal Gp(int id, int size) { Id = (byte)id; Size = (byte)size; }

    public Gp Q => new(Id, 8);
    public Gp D => new(Id, 4);
    public Gp W => new(Id, 2);
    public Gp B => new(Id, 1);

    /// <summary>SPL/BPL/SIL/DIL need a REX prefix to be distinguished from AH/CH/DH/BH.</summary>
    internal bool NeedsRex => Size == 1 && Id >= 4 && Id <= 7;

    public bool Equals(Gp o) => o.Id == Id && o.Size == Size;
    public override bool Equals(object? obj) => obj is Gp g && Equals(g);
    public override int GetHashCode() => Id | (Size << 8);

    private static readonly string[] N64 = { "rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15" };
    private static readonly string[] N32 = { "eax", "ecx", "edx", "ebx", "esp", "ebp", "esi", "edi" };
    private static readonly string[] N16 = { "ax", "cx", "dx", "bx", "sp", "bp", "si", "di" };
    private static readonly string[] N8 = { "al", "cl", "dl", "bl", "spl", "bpl", "sil", "dil" };

    public override string ToString() => Size switch
    {
        8 => N64[Id],
        4 => Id < 8 ? N32[Id] : N64[Id] + "d",
        2 => Id < 8 ? N16[Id] : N64[Id] + "w",
        _ => Id < 8 ? N8[Id] : N64[Id] + "b",
    };
}

public enum VecWidth : byte { X128 = 0, Y256 = 1, Z512 = 2 }

/// <summary>SIMD register: xmm/ymm/zmm 0-31.</summary>
public readonly struct Vec : IEquatable<Vec>
{
    public readonly byte Id;
    public readonly VecWidth Width;

    internal Vec(int id, VecWidth width) { Id = (byte)id; Width = width; }

    public Vec X => new(Id, VecWidth.X128);
    public Vec Y => new(Id, VecWidth.Y256);
    public Vec Z => new(Id, VecWidth.Z512);
    public int Bits => 128 << (int)Width;
    internal int L => (int)Width;

    public bool Equals(Vec o) => o.Id == Id && o.Width == Width;
    public override bool Equals(object? obj) => obj is Vec v && Equals(v);
    public override int GetHashCode() => Id | ((int)Width << 8);
    public override string ToString() => (Width == VecWidth.X128 ? "xmm" : Width == VecWidth.Y256 ? "ymm" : "zmm") + Id;
}

/// <summary>AVX-512 opmask register k0-k7.</summary>
public readonly struct KReg : IEquatable<KReg>
{
    public readonly byte Id;
    internal KReg(int id) { Id = (byte)id; }
    public bool Equals(KReg o) => o.Id == Id;
    public override bool Equals(object? obj) => obj is KReg k && Equals(k);
    public override int GetHashCode() => Id;
    public override string ToString() => "k" + Id;
}

/// <summary>Memory operand: [base + index*scale + disp] or [rip + label].</summary>
public readonly struct MemOp
{
    internal const byte None = 0xFF;
    internal readonly byte Base;
    internal readonly byte Index;
    internal readonly byte Scale;
    internal readonly int Disp;
    internal readonly Label Rip;

    internal MemOp(int baseId, int indexId, int scale, int disp, Label rip = default)
    {
        if (indexId == 4) throw new ArgumentException("rsp cannot be used as an index register");
        if (scale != 1 && scale != 2 && scale != 4 && scale != 8) throw new ArgumentException("scale must be 1, 2, 4 or 8");
        Base = (byte)baseId;
        Index = (byte)indexId;
        Scale = (byte)scale;
        Disp = disp;
        Rip = rip;
    }

    internal bool HasBase => Base != None;
    internal bool HasIndex => Index != None;
    internal bool IsRip => Rip.IsValid;
    internal int ScaleBits => Scale switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
    internal int BaseId => HasBase ? Base : 0;
    internal int IndexId => HasIndex ? Index : 0;

    public MemOp Offset(int delta) => new(Base, Index, Scale, Disp + delta, Rip);

    public override string ToString()
    {
        if (IsRip) return $"[rip + {Rip}]";
        string s = "[";
        if (HasBase) s += new Gp(Base, 8).ToString();
        if (HasIndex) s += (HasBase ? " + " : "") + new Gp(Index, 8) + "*" + Scale;
        if (Disp != 0 || (!HasBase && !HasIndex)) s += (Disp < 0 ? " - " : " + ") + Math.Abs((long)Disp);
        return s + "]";
    }
}

public enum Cond : byte
{
    O = 0, NO = 1, B = 2, C = 2, AE = 3, NB = 3, NC = 3, E = 4, Z = 4, NE = 5, NZ = 5,
    BE = 6, A = 7, S = 8, NS = 9, P = 10, NP = 11, L = 12, GE = 13, LE = 14, G = 15,
}

/// <summary>Jump encoding selection. Auto picks rel8 for backward jumps in range and rel32 otherwise.</summary>
public enum JumpSize : byte { Auto, Short, Near }

/// <summary>Register names and operand constructors. Use with <c>using static MicroJitBench.Emit.X64.X64Regs;</c>.</summary>
public static class X64Regs
{
    public static readonly Gp RAX = new(0, 8), RCX = new(1, 8), RDX = new(2, 8), RBX = new(3, 8),
        RSP = new(4, 8), RBP = new(5, 8), RSI = new(6, 8), RDI = new(7, 8),
        R8 = new(8, 8), R9 = new(9, 8), R10 = new(10, 8), R11 = new(11, 8),
        R12 = new(12, 8), R13 = new(13, 8), R14 = new(14, 8), R15 = new(15, 8);

    public static readonly Gp EAX = new(0, 4), ECX = new(1, 4), EDX = new(2, 4), EBX = new(3, 4),
        ESP = new(4, 4), EBP = new(5, 4), ESI = new(6, 4), EDI = new(7, 4),
        R8D = new(8, 4), R9D = new(9, 4), R10D = new(10, 4), R11D = new(11, 4),
        R12D = new(12, 4), R13D = new(13, 4), R14D = new(14, 4), R15D = new(15, 4);

    public static readonly Gp AX = new(0, 2), CX = new(1, 2), DX = new(2, 2), BX = new(3, 2);

    public static readonly Gp AL = new(0, 1), CL = new(1, 1), DL = new(2, 1), BL = new(3, 1),
        SPL = new(4, 1), BPL = new(5, 1), SIL = new(6, 1), DIL = new(7, 1),
        R8B = new(8, 1), R9B = new(9, 1), R10B = new(10, 1), R11B = new(11, 1),
        R12B = new(12, 1), R13B = new(13, 1), R14B = new(14, 1), R15B = new(15, 1);

    public static Vec Xmm(int i) => Check(new Vec(i, VecWidth.X128));
    public static Vec Ymm(int i) => Check(new Vec(i, VecWidth.Y256));
    public static Vec Zmm(int i) => Check(new Vec(i, VecWidth.Z512));
    public static KReg K(int i) => i is >= 0 and < 8 ? new KReg(i) : throw new ArgumentOutOfRangeException(nameof(i));
    private static Vec Check(Vec v) => v.Id < 32 ? v : throw new ArgumentOutOfRangeException("vector register index must be 0-31");

    public static readonly Vec XMM0 = Xmm(0), XMM1 = Xmm(1), XMM2 = Xmm(2), XMM3 = Xmm(3), XMM4 = Xmm(4), XMM5 = Xmm(5),
        XMM6 = Xmm(6), XMM7 = Xmm(7), XMM8 = Xmm(8), XMM9 = Xmm(9), XMM10 = Xmm(10), XMM11 = Xmm(11),
        XMM12 = Xmm(12), XMM13 = Xmm(13), XMM14 = Xmm(14), XMM15 = Xmm(15);

    public static readonly Vec YMM0 = Ymm(0), YMM1 = Ymm(1), YMM2 = Ymm(2), YMM3 = Ymm(3), YMM4 = Ymm(4), YMM5 = Ymm(5),
        YMM6 = Ymm(6), YMM7 = Ymm(7), YMM8 = Ymm(8), YMM9 = Ymm(9), YMM10 = Ymm(10), YMM11 = Ymm(11),
        YMM12 = Ymm(12), YMM13 = Ymm(13), YMM14 = Ymm(14), YMM15 = Ymm(15);

    public static readonly Vec ZMM0 = Zmm(0), ZMM1 = Zmm(1), ZMM2 = Zmm(2), ZMM3 = Zmm(3), ZMM4 = Zmm(4), ZMM5 = Zmm(5),
        ZMM6 = Zmm(6), ZMM7 = Zmm(7), ZMM8 = Zmm(8), ZMM16 = Zmm(16), ZMM31 = Zmm(31);

    public static readonly KReg K0 = new(0), K1 = new(1), K2 = new(2), K3 = new(3), K4 = new(4), K5 = new(5), K6 = new(6), K7 = new(7);

    /// <summary>[base + disp]</summary>
    public static MemOp Mem(Gp @base, int disp = 0) => new(@base.Id, MemOp.None, 1, disp);

    /// <summary>[base + index*scale + disp]</summary>
    public static MemOp Mem(Gp @base, Gp index, int scale, int disp = 0) => new(@base.Id, index.Id, scale, disp);

    /// <summary>[index*scale + disp] (no base register)</summary>
    public static MemOp MemIndex(Gp index, int scale, int disp = 0) => new(MemOp.None, index.Id, scale, disp);

    /// <summary>[rip + label]</summary>
    public static MemOp Mem(Label label) => new(MemOp.None, MemOp.None, 1, 0, label);
}

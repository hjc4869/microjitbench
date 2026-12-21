using System;

namespace MicroJitBench.Emit.Arm64;

/// <summary>General purpose register. Id 31 is either SP or the zero register depending on <see cref="IsSp"/>.</summary>
public readonly struct XReg : IEquatable<XReg>
{
    public readonly byte Id;
    public readonly bool Is64;
    public readonly bool IsSp;

    internal XReg(int id, bool is64, bool isSp = false) { Id = (byte)id; Is64 = is64; IsSp = isSp; }

    public XReg X => new(Id, true, IsSp);
    public XReg W => new(Id, false, IsSp);
    internal uint Sf => Is64 ? 1u << 31 : 0u;

    public bool Equals(XReg o) => o.Id == Id && o.Is64 == Is64 && o.IsSp == IsSp;
    public override bool Equals(object? obj) => obj is XReg r && Equals(r);
    public override int GetHashCode() => Id | (Is64 ? 0x100 : 0) | (IsSp ? 0x200 : 0);

    public override string ToString() => Id == 31
        ? (IsSp ? (Is64 ? "sp" : "wsp") : (Is64 ? "xzr" : "wzr"))
        : (Is64 ? "x" : "w") + Id;
}

public enum VKind : byte
{
    B, H, S, D, Q,               // scalar views
    V8B, V16B, V4H, V8H, V2S, V4S, V1D, V2D, // vector arrangements
}

/// <summary>SIMD/FP register v0-v31 viewed as a scalar (b/h/s/d/q) or a vector arrangement.</summary>
public readonly struct VReg : IEquatable<VReg>
{
    public readonly byte Id;
    public readonly VKind Kind;

    internal VReg(int id, VKind kind) { Id = (byte)id; Kind = kind; }

    public VReg B8 => new(Id, VKind.V8B);
    public VReg B16 => new(Id, VKind.V16B);
    public VReg H4 => new(Id, VKind.V4H);
    public VReg H8 => new(Id, VKind.V8H);
    public VReg S2 => new(Id, VKind.V2S);
    public VReg S4 => new(Id, VKind.V4S);
    public VReg D1 => new(Id, VKind.V1D);
    public VReg D2 => new(Id, VKind.V2D);
    public VReg Sv => new(Id, VKind.S);
    public VReg Dv => new(Id, VKind.D);
    public VReg Qv => new(Id, VKind.Q);

    internal bool IsVector => Kind >= VKind.V8B;
    internal bool Q => Kind is VKind.V16B or VKind.V8H or VKind.V4S or VKind.V2D;
    internal uint QBit => Q ? 1u << 30 : 0u;

    /// <summary>Element size field (0=8b .. 3=64b) for vector arrangements.</summary>
    internal uint SizeField => Kind switch
    {
        VKind.V8B or VKind.V16B => 0,
        VKind.V4H or VKind.V8H => 1,
        VKind.V2S or VKind.V4S => 2,
        VKind.V1D or VKind.V2D => 3,
        _ => throw new ArgumentException($"{this} is not a vector arrangement"),
    };

    /// <summary>FP "type"/"ftype" field for scalar FP: S=0, D=1, H=3.</summary>
    internal uint FType => Kind switch
    {
        VKind.S => 0,
        VKind.D => 1,
        VKind.H => 3,
        _ => throw new ArgumentException($"{this} is not a scalar h/s/d register"),
    };

    public bool Equals(VReg o) => o.Id == Id && o.Kind == Kind;
    public override bool Equals(object? obj) => obj is VReg r && Equals(r);
    public override int GetHashCode() => Id | ((int)Kind << 8);

    public override string ToString() => Kind switch
    {
        VKind.B => "b" + Id, VKind.H => "h" + Id, VKind.S => "s" + Id, VKind.D => "d" + Id, VKind.Q => "q" + Id,
        VKind.V8B => $"v{Id}.8b", VKind.V16B => $"v{Id}.16b", VKind.V4H => $"v{Id}.4h", VKind.V8H => $"v{Id}.8h",
        VKind.V2S => $"v{Id}.2s", VKind.V4S => $"v{Id}.4s", VKind.V1D => $"v{Id}.1d", _ => $"v{Id}.2d",
    };
}

public enum Shift : byte { Lsl = 0, Lsr = 1, Asr = 2, Ror = 3 }

/// <summary>Index register extension for register-offset addressing.</summary>
public enum Ext : byte { Uxtw = 2, Lsl = 3, Sxtw = 6, Sxtx = 7 }

public enum Cond : byte
{
    EQ = 0, NE = 1, HS = 2, CS = 2, LO = 3, CC = 3, MI = 4, PL = 5, VS = 6, VC = 7,
    HI = 8, LS = 9, GE = 10, LT = 11, GT = 12, LE = 13, AL = 14,
}

public enum Barrier : byte { OSHLD = 1, OSHST = 2, OSH = 3, NSHLD = 5, NSHST = 6, NSH = 7, ISHLD = 9, ISHST = 10, ISH = 11, LD = 13, ST = 14, SY = 15 }

internal enum AddrMode : byte { Offset, PreIndex, PostIndex, RegOffset }

/// <summary>Load/store address.</summary>
public readonly struct A64Mem
{
    internal readonly XReg Base;
    internal readonly XReg Index;
    internal readonly int Offset;
    internal readonly AddrMode Mode;
    internal readonly Ext Extend;
    internal readonly byte Amount;

    internal A64Mem(XReg @base, int offset, AddrMode mode, XReg index = default, Ext ext = Ext.Lsl, int amount = 0)
    {
        if (!@base.Is64) throw new ArgumentException("base register must be a 64-bit register or sp");
        if (@base.Id == 31 && !@base.IsSp) throw new ArgumentException("xzr cannot be a base register");
        Base = @base; Offset = offset; Mode = mode; Index = index; Extend = ext; Amount = (byte)amount;
    }

    public override string ToString() => Mode switch
    {
        AddrMode.Offset => Offset == 0 ? $"[{Base}]" : $"[{Base}, #{Offset}]",
        AddrMode.PreIndex => $"[{Base}, #{Offset}]!",
        AddrMode.PostIndex => $"[{Base}], #{Offset}",
        _ => $"[{Base}, {Index}, {Extend.ToString().ToLowerInvariant()} #{Amount}]",
    };
}

/// <summary>Register names and operand constructors. Use with <c>using static MicroJitBench.Emit.Arm64.Arm64Regs;</c>.</summary>
public static class Arm64Regs
{
    public static XReg Xn(int i) => i is >= 0 and <= 30 ? new XReg(i, true) : throw new ArgumentOutOfRangeException(nameof(i));
    public static XReg Wn(int i) => i is >= 0 and <= 30 ? new XReg(i, false) : throw new ArgumentOutOfRangeException(nameof(i));
    public static VReg Vn(int i) => i is >= 0 and <= 31 ? new VReg(i, VKind.V16B) : throw new ArgumentOutOfRangeException(nameof(i));
    public static VReg Sn(int i) => new(Vn(i).Id, VKind.S);
    public static VReg Dn(int i) => new(Vn(i).Id, VKind.D);
    public static VReg Qn(int i) => new(Vn(i).Id, VKind.Q);

    public static readonly XReg X0 = Xn(0), X1 = Xn(1), X2 = Xn(2), X3 = Xn(3), X4 = Xn(4), X5 = Xn(5), X6 = Xn(6), X7 = Xn(7),
        X8 = Xn(8), X9 = Xn(9), X10 = Xn(10), X11 = Xn(11), X12 = Xn(12), X13 = Xn(13), X14 = Xn(14), X15 = Xn(15),
        X16 = Xn(16), X17 = Xn(17), X18 = Xn(18), X19 = Xn(19), X20 = Xn(20), X21 = Xn(21), X22 = Xn(22), X23 = Xn(23),
        X24 = Xn(24), X25 = Xn(25), X26 = Xn(26), X27 = Xn(27), X28 = Xn(28), X29 = Xn(29), X30 = Xn(30);

    public static readonly XReg W0 = Wn(0), W1 = Wn(1), W2 = Wn(2), W3 = Wn(3), W4 = Wn(4), W5 = Wn(5), W6 = Wn(6), W7 = Wn(7),
        W8 = Wn(8), W9 = Wn(9), W10 = Wn(10), W11 = Wn(11), W12 = Wn(12), W13 = Wn(13), W14 = Wn(14), W15 = Wn(15),
        W16 = Wn(16), W17 = Wn(17), W19 = Wn(19), W20 = Wn(20), W21 = Wn(21), W22 = Wn(22), W23 = Wn(23),
        W24 = Wn(24), W25 = Wn(25), W26 = Wn(26), W27 = Wn(27), W28 = Wn(28);

    public static readonly XReg XZR = new(31, true), WZR = new(31, false), SP = new(31, true, true), LR = X30, FP = X29;

    public static readonly VReg V0 = Vn(0), V1 = Vn(1), V2 = Vn(2), V3 = Vn(3), V4 = Vn(4), V5 = Vn(5), V6 = Vn(6), V7 = Vn(7),
        V8 = Vn(8), V9 = Vn(9), V10 = Vn(10), V11 = Vn(11), V12 = Vn(12), V13 = Vn(13), V14 = Vn(14), V15 = Vn(15),
        V16 = Vn(16), V17 = Vn(17), V18 = Vn(18), V19 = Vn(19), V20 = Vn(20), V21 = Vn(21), V22 = Vn(22), V23 = Vn(23),
        V24 = Vn(24), V25 = Vn(25), V26 = Vn(26), V27 = Vn(27), V28 = Vn(28), V29 = Vn(29), V30 = Vn(30), V31 = Vn(31);

    public static readonly VReg S0 = Sn(0), S1 = Sn(1), S2 = Sn(2), S3 = Sn(3), S4 = Sn(4), S5 = Sn(5), S16 = Sn(16), S17 = Sn(17),
        S18 = Sn(18), S19 = Sn(19), S20 = Sn(20), S21 = Sn(21);

    public static readonly VReg D0 = Dn(0), D1 = Dn(1), D2 = Dn(2), D3 = Dn(3), D8 = Dn(8), D9 = Dn(9), D10 = Dn(10), D11 = Dn(11),
        D12 = Dn(12), D13 = Dn(13), D14 = Dn(14), D15 = Dn(15);

    public static readonly VReg Q0 = Qn(0), Q1 = Qn(1), Q2 = Qn(2), Q3 = Qn(3), Q4 = Qn(4);

    /// <summary>[base, #offset]</summary>
    public static A64Mem Mem(XReg @base, int offset = 0) => new(@base, offset, AddrMode.Offset);

    /// <summary>[base, index{, extend #amount}] (amount is 0 or log2 of the access size)</summary>
    public static A64Mem Mem(XReg @base, XReg index, Ext ext = Ext.Lsl, int amount = 0) => new(@base, 0, AddrMode.RegOffset, index, ext, amount);

    /// <summary>[base, #offset]! (base updated before the access)</summary>
    public static A64Mem PreIndex(XReg @base, int offset) => new(@base, offset, AddrMode.PreIndex);

    /// <summary>[base], #offset (base updated after the access)</summary>
    public static A64Mem PostIndex(XReg @base, int offset) => new(@base, offset, AddrMode.PostIndex);
}

public static class Arm64SysReg
{
    /// <summary>MRS encodings (op0:op1:CRn:CRm:op2 in bits 19..5).</summary>
    public const uint CTR_EL0 = 0xD53B0020, DCZID_EL0 = 0xD53B00E0, CNTVCT_EL0 = 0xD53BE040, CNTFRQ_EL0 = 0xD53BE000, MIDR_EL1 = 0xD5380000;
}

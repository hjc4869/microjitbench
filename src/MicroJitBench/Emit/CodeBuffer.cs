using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace MicroJitBench.Emit;

/// <summary>A position in generated code. Create with an assembler, then Bind it once.</summary>
public readonly struct Label : IEquatable<Label>
{
    internal readonly int Id;
    internal Label(int id) { Id = id; }
    public bool IsValid => Id > 0;
    public bool Equals(Label other) => Id == other.Id;
    public override bool Equals(object? obj) => obj is Label l && l.Id == Id;
    public override int GetHashCode() => Id;
    public override string ToString() => "L" + Id;
}

internal enum FixupKind : byte
{
    X64Rel8,
    X64Rel32,
    A64Imm26,   // B, BL
    A64Imm19,   // B.cond, CBZ, CBNZ, LDR literal
    A64Imm14,   // TBZ, TBNZ
    A64Adr,     // ADR (+-1 MiB)
    A64Adrp,    // ADRP (+-4 GiB, page granular; image base is always >= 4 KiB aligned)
}

internal struct Fixup
{
    public int At;        // offset of the field (x64) or of the instruction word (arm64)
    public int LabelId;
    public FixupKind Kind;
    public int RelTo;     // x64: offset the displacement is relative to (end of instruction)
}

/// <summary>
/// Architecture neutral byte buffer with labels and relocations. Assemblers write into it;
/// <see cref="Finish"/> resolves every label reference and produces a position independent
/// <see cref="CodeImage"/> (absolute references are patched when the image is linked to its
/// final executable address).
/// </summary>
public sealed class CodeBuffer
{
    private byte[] _buf = new byte[4096];
    private int _pos;
    private readonly List<int> _labelOffsets = new() { -1 };
    private readonly List<string?> _labelNames = new() { null };
    private readonly List<Fixup> _fixups = new();
    private readonly List<(int At, int LabelId)> _abs64 = new();

    public int Position => _pos;
    public ReadOnlySpan<byte> Written => _buf.AsSpan(0, _pos);

    private void Ensure(int n)
    {
        if (_pos + n > _buf.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _pos + n));
    }

    public void Byte(int b) { Ensure(1); _buf[_pos++] = (byte)b; }

    public void U16(int v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_pos), (ushort)v); _pos += 2; }

    public void U32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_pos), v); _pos += 4; }

    public void I32(int v) => U32((uint)v);

    public void U64(ulong v) { Ensure(8); BinaryPrimitives.WriteUInt64LittleEndian(_buf.AsSpan(_pos), v); _pos += 8; }

    public void Bytes(ReadOnlySpan<byte> data) { Ensure(data.Length); data.CopyTo(_buf.AsSpan(_pos)); _pos += data.Length; }

    public void Fill(byte value, int count) { Ensure(count); _buf.AsSpan(_pos, count).Fill(value); _pos += count; }

    internal uint ReadU32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(at));
    internal void WriteU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(at), v);

    public Label CreateLabel(string? name = null)
    {
        _labelOffsets.Add(-1);
        _labelNames.Add(name);
        return new Label(_labelOffsets.Count - 1);
    }

    public void Bind(Label label)
    {
        CheckLabel(label);
        if (_labelOffsets[label.Id] >= 0)
            throw new InvalidOperationException($"Label {Name(label.Id)} is already bound");
        _labelOffsets[label.Id] = _pos;
    }

    public bool IsBound(Label label) { CheckLabel(label); return _labelOffsets[label.Id] >= 0; }

    public int OffsetOf(Label label)
    {
        CheckLabel(label);
        int off = _labelOffsets[label.Id];
        if (off < 0) throw new InvalidOperationException($"Label {Name(label.Id)} is not bound");
        return off;
    }

    private void CheckLabel(Label label)
    {
        if (label.Id <= 0 || label.Id >= _labelOffsets.Count)
            throw new ArgumentException("Label does not belong to this code buffer");
    }

    private string Name(int id) => _labelNames[id] ?? ("L" + id);

    internal void AddFixup(int at, Label label, FixupKind kind, int relTo = 0)
    {
        CheckLabel(label);
        _fixups.Add(new Fixup { At = at, LabelId = label.Id, Kind = kind, RelTo = relTo });
    }

    /// <summary>Reserve 8 bytes that will hold the absolute (executable) address of a label.</summary>
    internal void AddAbs64(Label label)
    {
        CheckLabel(label);
        _abs64.Add((_pos, label.Id));
        U64(0);
    }

    public CodeImage Finish()
    {
        foreach (Fixup f in _fixups)
        {
            int target = _labelOffsets[f.LabelId];
            if (target < 0) throw new InvalidOperationException($"Label {Name(f.LabelId)} is referenced but never bound");
            long d;
            switch (f.Kind)
            {
                case FixupKind.X64Rel8:
                    d = target - f.RelTo;
                    if (d < sbyte.MinValue || d > sbyte.MaxValue)
                        throw new InvalidOperationException($"Short jump to {Name(f.LabelId)} out of range ({d} bytes); use a near jump");
                    _buf[f.At] = (byte)(sbyte)d;
                    break;
                case FixupKind.X64Rel32:
                    d = target - f.RelTo;
                    WriteU32(f.At, (uint)(int)d);
                    break;
                case FixupKind.A64Imm26:
                    d = A64Delta(f, target, 26);
                    WriteU32(f.At, ReadU32(f.At) | (uint)((d >> 2) & 0x3FFFFFF));
                    break;
                case FixupKind.A64Imm19:
                    d = A64Delta(f, target, 19);
                    WriteU32(f.At, ReadU32(f.At) | (uint)(((d >> 2) & 0x7FFFF) << 5));
                    break;
                case FixupKind.A64Imm14:
                    d = A64Delta(f, target, 14);
                    WriteU32(f.At, ReadU32(f.At) | (uint)(((d >> 2) & 0x3FFF) << 5));
                    break;
                case FixupKind.A64Adr:
                    d = target - f.At;
                    if (d < -(1 << 20) || d >= (1 << 20))
                        throw new InvalidOperationException($"ADR to {Name(f.LabelId)} out of range; use ADRP+ADD");
                    WriteU32(f.At, ReadU32(f.At) | (uint)((d & 3) << 29) | (uint)(((d >> 2) & 0x7FFFF) << 5));
                    break;
                case FixupKind.A64Adrp:
                    d = (target >> 12) - (f.At >> 12);
                    WriteU32(f.At, ReadU32(f.At) | (uint)((d & 3) << 29) | (uint)(((d >> 2) & 0x7FFFF) << 5));
                    break;
            }
        }

        byte[] code = _buf.AsSpan(0, _pos).ToArray();
        return new CodeImage(code, _abs64.ToArray(), _labelOffsets.ToArray());
    }

    private long A64Delta(in Fixup f, int target, int bits)
    {
        long d = target - f.At;
        long limit = 1L << (bits + 1); // imm is in words: +-2^(bits-1) words = +-2^(bits+1) bytes
        if (d < -limit || d >= limit)
            throw new InvalidOperationException($"Branch to {Name(f.LabelId)} out of range ({d} bytes, imm{bits})");
        return d;
    }
}

/// <summary>Assembled, label-resolved machine code ready to be copied into executable memory.</summary>
public sealed class CodeImage
{
    public byte[] Code { get; }
    private readonly (int At, int LabelId)[] _abs64;
    private readonly int[] _labelOffsets;

    internal CodeImage(byte[] code, (int, int)[] abs64, int[] labelOffsets)
    {
        Code = code;
        _abs64 = abs64;
        _labelOffsets = labelOffsets;
    }

    public int Length => Code.Length;

    public int OffsetOf(Label label)
    {
        int off = label.Id > 0 && label.Id < _labelOffsets.Length ? _labelOffsets[label.Id] : -1;
        if (off < 0) throw new InvalidOperationException("Label is not bound in this image");
        return off;
    }

    /// <summary>Copy the code to <paramref name="dest"/>, patching absolute label addresses for <paramref name="execBase"/>.</summary>
    public void CopyTo(Span<byte> dest, ulong execBase)
    {
        Code.CopyTo(dest);
        foreach ((int at, int id) in _abs64)
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(at), execBase + (ulong)_labelOffsets[id]);
    }
}

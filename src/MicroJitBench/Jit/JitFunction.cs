using System;
using System.IO;
using MicroJitBench.Emit;
using MicroJitBench.Emit.Arm64;
using MicroJitBench.Emit.X64;
using MicroJitBench.Memory;
using MicroJitBench.Platform;

namespace MicroJitBench.Jit;

/// <summary>
/// Generated code living in sealed (read/execute) memory. All benchmark functions share one
/// signature: <c>ulong f(ulong a0, nint a1, nint a2, nint a3)</c> in the platform C ABI.
/// </summary>
public sealed unsafe class JitFunction : IDisposable
{
    private readonly ExecRegion _region;
    private readonly CodeImage _image;
    private readonly int _entryOffset;

    public string Name { get; }
    public string? PageNote { get; }

    internal JitFunction(string name, CodeImage image, ExecRegion region, int entryOffset, string? pageNote)
    {
        Name = name;
        _image = image;
        _region = region;
        _entryOffset = entryOffset;
        PageNote = pageNote;
    }

    public nint Address => _region.ExecAddress + _entryOffset;
    public nint RegionAddress => _region.ExecAddress;
    public int CodeSize => _image.Length;
    public nuint RegionSize => _region.Size;
    public nuint PageSize => _region.PageSize;
    public PageKind Backing => _region.Backing;
    public ReadOnlySpan<byte> Code => _image.Code;

    /// <summary>Executable address of a label inside this function's image.</summary>
    public nint AddressOf(Label label) => _region.ExecAddress + _image.OffsetOf(label);

    public ulong Call(ulong a0, nint a1 = 0, nint a2 = 0, nint a3 = 0) =>
        ((delegate* unmanaged<ulong, nint, nint, nint, ulong>)Address)(a0, a1, a2, a3);

    public void Dispose() => _region.Dispose();
}

/// <summary>Creates assemblers for the host and turns finished code into callable functions.</summary>
public static class JitCompiler
{
    /// <summary>Directory to write every compiled image to (raw .bin, for objdump), or null.</summary>
    public static string? DumpDirectory { get; set; }

    public static AsmTarget HostTarget => new(Host.Os, Host.Arch == CpuArch.X64 && Cpu.Has(CpuFeature.Avx));

    public static X64Assembler NewX64() => new(HostTarget);
    public static Arm64Assembler NewArm64() => new(HostTarget);

    public static JitFunction Compile(AssemblerBase asm, string name, PageRequest pages, Label entry = default)
    {
        CodeImage img = asm.Finish();
        ExecRegion region = JitMemory.Allocate((nuint)img.Length, pages, out string? note);
        try
        {
            region.BeginWrite();
            img.CopyTo(region.WriteSpan, (ulong)region.ExecAddress);
            region.Seal((nuint)img.Length);
        }
        catch
        {
            region.Dispose();
            throw;
        }
        if (DumpDirectory != null) Dump(name, img);
        return new JitFunction(name, img, region, entry.IsValid ? img.OffsetOf(entry) : 0, note);
    }

    private static void Dump(string name, CodeImage img)
    {
        Directory.CreateDirectory(DumpDirectory!);
        File.WriteAllBytes(Path.Combine(DumpDirectory!, Sanitize(name) + ".bin"), img.Code);
    }

    private static string Sanitize(string s)
    {
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '-' && chars[i] != '_' && chars[i] != '.') chars[i] = '_';
        return new string(chars);
    }

    public static string DisassembleHint(string file) => Host.Arch == CpuArch.X64
        ? $"objdump -D -b binary -m i386:x86-64 -M intel {file}"
        : $"objdump -D -b binary -m aarch64 {file}   (or aarch64-linux-gnu-objdump)";
}

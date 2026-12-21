using System;
using System.Collections.Generic;
using MicroJitBench.Memory;
using MicroJitBench.Platform;

namespace MicroJitBench.Bench;

/// <summary>Small, fast, seedable PRNG (xorshift64*).</summary>
public struct Rng
{
    private ulong _s;
    public Rng(ulong seed) { _s = seed == 0 ? 0x9E3779B97F4A7C15UL : seed; }

    public ulong Next()
    {
        _s ^= _s >> 12;
        _s ^= _s << 25;
        _s ^= _s >> 27;
        return _s * 0x2545F4914F6CDD1DUL;
    }

    /// <summary>Uniform in [0, n).</summary>
    public uint Below(uint n) => (uint)((Next() >> 32) * n >> 32);
}

/// <summary>Native memory buffer from <see cref="VirtualMemory"/> (never moved by the GC).</summary>
public sealed unsafe class NativeBuffer : IDisposable
{
    private Mapping _m;
    public nint Address => _m.Address;
    public nuint Size => _m.Size;
    public PageKind Backing => _m.Backing;
    public nuint PageSize => _m.PageSize;
    public string? Note { get; }

    public NativeBuffer(nuint bytes, PageRequest pages)
    {
        _m = VirtualMemory.AllocateReadWrite(bytes, pages, out string? note);
        Note = note;
    }

    public Span<T> As<T>(int count) where T : unmanaged => new((void*)_m.Address, count);

    public void Dispose()
    {
        VirtualMemory.Free(_m);
        _m = default;
    }
}

/// <summary>
/// The arrays AsmGen's generated C main() passes to tests, allocated lazily and shared:
/// <list type="bullet">
/// <item>A: pointer chasing list (int32 indices) forming one random cycle with a 64-byte stride,
/// entered through two head elements (see <see cref="StartChains"/>).</item>
/// <item>Fp: floats i + 0.1 (normal numbers, so FP tests never hit denormal assists).</item>
/// <item>B: ints B[i] = i, scratch target for store tests (keeps A and Fp pristine).</item>
/// </list>
/// </summary>
public sealed unsafe class TestData : IDisposable
{
    private readonly RunOptions _o;
    private NativeBuffer? _a, _fp, _b;
    private (uint First, uint Second)[] _starts = Array.Empty<(uint, uint)>();
    private int _nextStart;
    private readonly List<NativeBuffer> _extra = new();

    public TestData(RunOptions o) { _o = o; }

    public uint ListSize => _o.ListSize;

    public nint A
    {
        get
        {
            if (_a == null)
            {
                _a = Alloc(_o.ListSize, "pointer chasing list");
                _starts = FillPattern(_a.As<uint>((int)_o.ListSize), _o.ListSize, 64, _o.Seed);
            }
            return _a.Address;
        }
    }

    public nint Fp
    {
        get
        {
            if (_fp == null)
            {
                _fp = Alloc(_o.ListSize, "float array");
                Span<float> f = _fp.As<float>((int)_o.ListSize);
                for (int i = 0; i < f.Length; i++) f[i] = i + 0.1f;
            }
            return _fp.Address;
        }
    }

    public nint B
    {
        get
        {
            if (_b == null)
            {
                _b = Alloc(_o.ListSize, "scratch array");
                Span<int> b = _b.As<int>((int)_o.ListSize);
                for (int i = 0; i < b.Length; i++) b[i] = i;
            }
            return _b.Address;
        }
    }

    /// <summary>Extra native memory owned by this context (freed at exit).</summary>
    public NativeBuffer Allocate(nuint bytes, PageRequest pages)
    {
        var buf = new NativeBuffer(bytes, pages);
        _extra.Add(buf);
        return buf;
    }

    private NativeBuffer Alloc(uint elements, string what)
    {
        if (elements < 1024) throw new ArgumentException("list size must be at least 1024 elements");
        var buf = new NativeBuffer((nuint)elements * 4, _o.DataPages);
        if (buf.Note != null) Log.Warn($"{what}: {buf.Note}");
        if (_o.Verbose) Log.Info($"{what}: {Host.FormatSize(buf.Size)} at 0x{buf.Address:x}, {Host.FormatSize(buf.PageSize)} pages ({buf.Backing})");
        return buf;
    }

    /// <summary>Index of the second pointer chasing chain's head element (AsmGen starts it at 0x40).</summary>
    public const uint SecondChainStart = 0x40;

    /// <summary>Distance in the cycle between the places where a run can start.</summary>
    private const int StartSpacing = 1024;

    /// <summary>
    /// Point the two chains at the part of the cycle that follows the previous run, then reserve the
    /// next <paramref name="iterations"/> steps. Call before every timed run. If each run started at
    /// the same element, a run too short to walk the whole list would replay lines the previous run
    /// had just cached, and the misses that structure tests rely on would disappear.
    /// Generated code always starts at elements 0 and <see cref="SecondChainStart"/>; only the
    /// values stored there change.
    /// </summary>
    public void StartChains(ulong iterations)
    {
        if (_a == null) return; // no pointer chasing test has run yet
        Span<uint> list = _a.As<uint>((int)_o.ListSize);
        (list[0], list[(int)SecondChainStart]) = _starts[_nextStart];
        ulong advance = iterations / StartSpacing + 1;
        _nextStart = (int)(((ulong)_nextStart + advance) % (ulong)_starts.Length);
    }

    /// <summary>
    /// Like AsmGen's FillPatternArr: one random cycle through every <paramref name="byteStride"/>-th
    /// element, each element holding the index of the next. Unlike AsmGen, elements 0 and
    /// <see cref="SecondChainStart"/> are not part of the cycle: they are the heads that the two
    /// chains of a structure test start from, and they point half a cycle apart. The two chains
    /// then never touch a line the other fetched less than a whole list's worth of accesses
    /// earlier, so neither can hit in cache by riding behind the other (with a random offset this
    /// happened for a large fraction of seeds whenever the list was not much bigger than the last
    /// level cache, hiding the structure size).
    /// </summary>
    /// <returns>Pairs of head values, <see cref="StartSpacing"/> steps apart, for <see cref="StartChains"/>.</returns>
    public static (uint First, uint Second)[] FillPattern(Span<uint> arr, uint listSize, uint byteStride, ulong seed)
    {
        uint inc = byteStride / 4;
        uint second = SecondChainStart / inc;
        int count = (int)(listSize / inc) - 2; // all lines but the two heads
        var order = new uint[count];
        for (uint i = 1, n = 0; n < count; i++)
            if (i != second) order[n++] = i * inc;
        var rng = new Rng(seed);
        for (int i = count - 1; i > 0; i--) // Fisher-Yates
        {
            int j = (int)rng.Below((uint)i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
        for (int k = 0; k < count; k++)
            arr[(int)order[k]] = order[k + 1 < count ? k + 1 : 0];

        var starts = new (uint, uint)[Math.Max(1, count / StartSpacing)];
        for (int s = 0; s < starts.Length; s++)
            starts[s] = (order[s * StartSpacing], order[(s * StartSpacing + count / 2) % count]);
        (arr[0], arr[(int)SecondChainStart]) = starts[0];
        return starts;
    }

    public void Dispose()
    {
        _a?.Dispose();
        _fp?.Dispose();
        _b?.Dispose();
        foreach (var e in _extra) e.Dispose();
        _extra.Clear();
        _a = _fp = _b = null;
    }
}

using System;

namespace MicroJitBench.Emit;

public enum TargetOS : byte { Linux, Windows, MacOS }

/// <summary>What the generated code will run on; selects the calling convention and optional epilogue work.</summary>
public readonly record struct AsmTarget(TargetOS Os, bool HasAvx = false);

/// <summary>Shared label/position plumbing for the architecture specific assemblers.</summary>
public abstract class AssemblerBase
{
    public CodeBuffer Code { get; } = new();
    public AsmTarget Target { get; }

    protected AssemblerBase(AsmTarget target) { Target = target; }

    public int Position => Code.Position;

    public Label NewLabel(string? name = null) => Code.CreateLabel(name);

    public void Bind(Label label) => Code.Bind(label);

    /// <summary>Create a label and bind it at the current position.</summary>
    public Label Here(string? name = null)
    {
        Label l = Code.CreateLabel(name);
        Code.Bind(l);
        return l;
    }

    /// <summary>Raw bytes, for instructions the assembler does not know yet.</summary>
    public void Db(params byte[] bytes) => Code.Bytes(bytes);

    /// <summary>8-byte absolute address of a label (patched when the code is placed in memory).</summary>
    public void DqLabel(Label label) => Code.AddAbs64(label);

    /// <summary>Pad to <paramref name="alignment"/> bytes with the architecture's no-op.</summary>
    public abstract void Align(int alignment);

    /// <summary>Emit the standard function prologue: save every callee-saved register of the platform
    /// ABI and move the four integer arguments into the architecture's canonical registers.</summary>
    public abstract void FuncEnter();

    /// <summary>Restore what <see cref="FuncEnter"/> saved and return.</summary>
    public abstract void FuncExit();

    protected static void CheckAlignment(int alignment)
    {
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentException("alignment must be a power of two");
    }

    private Label _trap;

    /// <summary>
    /// A label bound to a trapping instruction placed after the function body. Use it as the target
    /// of branches that must never be taken (e.g. compares in scheduler tests); taking one crashes
    /// loudly instead of silently measuring the wrong thing.
    /// </summary>
    public Label Trap
    {
        get
        {
            if (!_trap.IsValid) _trap = NewLabel("trap");
            return _trap;
        }
    }

    protected abstract void EmitTrapInstruction();

    public CodeImage Finish()
    {
        if (_trap.IsValid && !Code.IsBound(_trap))
        {
            Bind(_trap);
            EmitTrapInstruction();
        }
        return Code.Finish();
    }
}

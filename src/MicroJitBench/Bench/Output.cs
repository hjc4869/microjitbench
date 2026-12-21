using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace MicroJitBench.Bench;

/// <summary>Diagnostics go to stderr so stdout stays clean CSV.</summary>
public static class Log
{
    public static bool Quiet, Verbose;

    public static void Info(string msg) { if (!Quiet) Console.Error.WriteLine(msg); }
    public static void Debug(string msg) { if (Verbose && !Quiet) Console.Error.WriteLine(msg); }
    public static void Warn(string msg) => Console.Error.WriteLine("warning: " + msg);
    public static void Error(string msg) => Console.Error.WriteLine("error: " + msg);
}

/// <summary>
/// Writes result tables. stdout gets "# name: description" followed by CSV; with --out each table
/// also goes to its own CSV file.
/// </summary>
public sealed class ResultWriter : IDisposable
{
    private readonly string? _dir;
    private StreamWriter? _file;
    private readonly TextWriter _out;
    private bool _first = true;

    public ResultWriter(string? dir, TextWriter? output = null)
    {
        _out = output ?? Console.Out;
        _dir = dir;
        if (dir != null) Directory.CreateDirectory(dir);
    }

    public static string F(double v) => double.IsFinite(v) ? v.ToString(v >= 100 ? "F2" : "F4", CultureInfo.InvariantCulture) : "nan";

    public void Begin(string name, string title, string header)
    {
        if (!_first) _out.WriteLine();
        _first = false;
        _out.WriteLine($"# {name}: {title}");
        _out.WriteLine(header);
        _out.Flush();
        if (_dir != null)
        {
            _file = new StreamWriter(Path.Combine(_dir, name + ".csv"), false, new UTF8Encoding(false));
            _file.WriteLine(header);
        }
    }

    public void Row(string line)
    {
        _out.WriteLine(line);
        _out.Flush();
        _file?.WriteLine(line);
        _file?.Flush();
    }

    public void Comment(string line)
    {
        _out.WriteLine("# " + line);
        _out.Flush();
    }

    public void End()
    {
        _file?.Dispose();
        _file = null;
    }

    public void Dispose() => End();
}

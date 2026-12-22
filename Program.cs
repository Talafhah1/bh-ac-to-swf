using System.Collections.Concurrent;
using System.Diagnostics;
using AcToSwf;
using Path = System.IO.Path;

const string Usage = """
    ac2swf - converts Brawlhalla .ac files back to .swf

    usage: ac2swf <file.ac | folder> [more inputs...] [options]

      -o, --out <folder>    where to write the .swf files (default: next to a file, or "<folder>_swf" for a folder)
          --fonts <folder>  folder with the game's .ttf files (default: a "fonts" folder in or above the input)
      -v, --verbose         list what could not be recovered for each file
    """;

var inputs = new List<string>();
string? outDir = null, fontDir = null;
bool verbose = false;
for (int i = 0; i < args.Length; i++)
{
    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
    try
    {
        switch (args[i])
        {
            case "-o" or "--out": outDir = Next(); break;
            case "--fonts": fontDir = Next(); break;
            case "-v" or "--verbose": verbose = true; break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            case var a when a.StartsWith('-'): throw new ArgumentException($"unknown option {a}");
            default: inputs.Add(args[i]); break;
        }
    }
    catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
}
if (inputs.Count == 0) { Console.WriteLine(Usage); return 2; }

var jobs = new List<(string In, string Out)>();
foreach (var raw in inputs)
{
    var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
    if (File.Exists(input))
        jobs.Add((input, Path.Combine(outDir ?? Path.GetDirectoryName(input)!, Path.GetFileNameWithoutExtension(input) + ".swf")));
    else if (Directory.Exists(input))
        foreach (var f in Directory.EnumerateFiles(input, "*.ac", SearchOption.AllDirectories))
            jobs.Add((f, Path.Combine(outDir ?? input + "_swf", Path.ChangeExtension(Path.GetRelativePath(input, f), ".swf"))));
    else { Console.Error.WriteLine($"not found: {raw}"); return 2; }
}
if (jobs.Count == 0) { Console.Error.WriteLine("no .ac files found"); return 2; }

if (fontDir != null && !Directory.Exists(fontDir)) { Console.Error.WriteLine($"not found: {fontDir}"); return 2; }
for (var d = Path.GetFullPath(inputs[0]); fontDir == null && d != null; d = Path.GetDirectoryName(d))
    if (Directory.Exists(Path.Combine(d, "fonts"))) fontDir = Path.Combine(d, "fonts");
if (fontDir == null) Console.WriteLine("note: no fonts folder found, text will use device fonts (see --fonts)");

var converter = new Converter(new FontLibrary(fontDir));
var timer = Stopwatch.StartNew();
var failed = new ConcurrentBag<string>();
int withWarnings = 0;
Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, job =>
{
    try
    {
        var result = converter.Convert(File.ReadAllBytes(job.In));
        Directory.CreateDirectory(Path.GetDirectoryName(job.Out)!);
        File.WriteAllBytes(job.Out, result.Swf);
        if (result.Warnings.Count == 0) return;
        Interlocked.Increment(ref withWarnings);
        if (verbose) Console.WriteLine(string.Join(Environment.NewLine, result.Warnings.Select(w => $"{Path.GetFileName(job.In)}: {w}")));
    }
    catch (Exception e)
    {
        failed.Add(job.In);
        Console.Error.WriteLine($"{job.In}: FAILED: {e.Message}");
    }
});
Console.WriteLine($"converted {jobs.Count - failed.Count}/{jobs.Count} file(s) in {timer.Elapsed.TotalSeconds:0.0}s"
    + (withWarnings > 0 ? $", {withWarnings} with data the .ac no longer has{(verbose ? "" : " (use -v to list)")}" : ""));
return failed.IsEmpty ? 0 : 1;

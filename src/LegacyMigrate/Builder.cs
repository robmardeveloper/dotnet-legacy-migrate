using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LegacyMigrate;

public sealed record BuildError(string? File, int Line, string Code, string Message)
{
    public override string ToString() => File is null ? $"error {Code}: {Message}" : $"{File}({Line}): error {Code}: {Message}";
}

public sealed record TestResult(string Name, string Outcome, string? Message, string? StackTrace);

/// <summary>Runs dotnet build and dotnet test and returns facts: errors with file and line, and the outcome of each test.</summary>
public static partial class Builder
{
    [GeneratedRegex(@"^\s*(?<file>[^\r\n(]+?)\((?<line>\d+),\d+\): error(?: (?<code>[A-Z]+\d+))? ?: (?<msg>.+?)(?: \[[^\]]+\])?$", RegexOptions.Multiline)]
    private static partial Regex WithFile();
    [GeneratedRegex(@"^\s*(?:(?<src>[^\r\n]+?) : )?error(?: (?<code>[A-Z]+\d+))? ?: (?<msg>.+?)(?: \[[^\]]+\])?$", RegexOptions.Multiline)]
    private static partial Regex WithoutFile();

    public static (bool Ok, List<BuildError> Errors, string Output) Build(string project)
    {
        var (code, output) = Run("dotnet", ["build", project, "-nologo", "-v", "q", "-clp:NoSummary", "-p:RunAnalyzers=false"], Path.GetDirectoryName(project)!);
        var errors = new List<BuildError>();
        var seen = new HashSet<string>();
        foreach (Match m in WithFile().Matches(output))
        {
            var e = new BuildError(Path.GetFullPath(m.Groups["file"].Value.Trim()), int.Parse(m.Groups["line"].Value), m.Groups["code"].Value, m.Groups["msg"].Value.Trim());
            if (seen.Add(e.ToString())) errors.Add(e);
        }
        foreach (Match m in WithoutFile().Matches(output))
        {
            if (m.Value.Contains("): error ")) continue;
            var e = new BuildError(null, 0, m.Groups["code"].Value, m.Groups["msg"].Value.Trim());
            if (seen.Add(e.ToString())) errors.Add(e);
        }
        // If the build fails and no error is recognised, it does not count as a success: the end of the output goes to the model.
        if (code != 0 && errors.Count == 0)
            errors.Add(new BuildError(null, 0, "BUILD", string.Join("\n", output.Split('\n').TakeLast(30))));
        return (code == 0 && errors.Count == 0, errors, output);
    }

    /// <summary>
    /// The build failed because the machine ran out of memory, not because of the code: MSBuild or NuGet throw
    /// OutOfMemoryException, or Windows cannot grow the paging file. The model cannot fix that.
    /// </summary>
    public static bool MachineOutOfMemory(IEnumerable<BuildError> errors) =>
        errors.Any(e => e.Message.Contains("System.OutOfMemoryException") || e.Message.Contains("paging file is too small", StringComparison.OrdinalIgnoreCase));

    public static (bool Ok, List<TestResult> Results, string Output) Test(string testProject, string resultsFolder)
    {
        if (Directory.Exists(resultsFolder)) Directory.Delete(resultsFolder, true);
        var (code, output) = Run("dotnet", ["test", testProject, "--no-build", "-nologo", "-v", "q",
            "--logger", "trx;LogFileName=r.trx", "--results-directory", resultsFolder], Path.GetDirectoryName(testProject)!, minutes: 20);
        var trx = Directory.Exists(resultsFolder) ? Directory.GetFiles(resultsFolder, "*.trx", SearchOption.AllDirectories).FirstOrDefault() : null;
        return (code == 0, trx is null ? [] : ReadTrx(trx), output);
    }

    public static List<TestResult> ReadTrx(string trx)
    {
        var doc = XDocument.Load(trx);
        XNamespace ns = doc.Root!.Name.Namespace;
        // Full name: class + method, to compare with the baseline.
        var classes = doc.Descendants(ns + "UnitTest").ToDictionary(
            u => u.Attribute("id")!.Value,
            u => u.Element(ns + "TestMethod")?.Attribute("className")?.Value ?? "");
        return doc.Descendants(ns + "UnitTestResult").Select(r =>
        {
            var cls = classes.GetValueOrDefault(r.Attribute("testId")!.Value, "");
            var name = r.Attribute("testName")!.Value;
            if (cls != "" && !name.StartsWith(cls)) name = cls.Split(',')[0] + "." + name;
            var err = r.Descendants(ns + "ErrorInfo").FirstOrDefault();
            return new TestResult(CanonicalName(name), r.Attribute("outcome")!.Value, err?.Element(ns + "Message")?.Value, err?.Element(ns + "StackTrace")?.Value);
        }).ToList();
    }

    // Each xUnit version writes list arguments differently: "System.String[]" (xUnit 1) or ["a", "b"] (xUnit 2).
    // To compare with the baseline, any list is written the same way.
    public static string CanonicalName(string name) =>
        Regex.Replace(Regex.Replace(name, @"System\.[\w.`]+\[\]", "[…]"), @"\[[^\[\]]*\]", "[…]");

    public static (int Code, string Output) Run(string exe, IEnumerable<string> args, string cwd, int minutes = 10)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromMinutes(minutes))) { p.Kill(true); return (-1, so.Result + se.Result + "\n(timed out)"); }
        return (p.ExitCode, so.Result + se.Result);
    }
}

using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LegacyMigrate;

/// <summary>
/// The baseline: which tests pass on .NET Framework before anything is touched. It is computed on a copy of the repository
/// in a temporary folder, with the Visual Studio MSBuild and vstest.console: it restores the packages, builds the test
/// projects for .NET Framework 4.8 and runs them. If something fails, it returns the explanation so the user can give the list by hand.
/// </summary>
public static partial class Baseline
{
    public sealed record Result(HashSet<string>? Passing, string Explanation);

    public static Result Compute(Git git, string commit, IReadOnlyList<string> projects, IReadOnlyList<string> tests, string folder, Action<string> log)
    {
        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return Fail("Visual Studio or its Build Tools not found (its MSBuild is needed to build on .NET Framework)");
        string? Find(params string[] args) => Builder.Run(vswhere, ["-latest", "-products", "*", .. args], folder).Output
            .Split('\n').Select(l => l.Trim()).FirstOrDefault(File.Exists);
        var msbuild = Find("-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\**\Bin\MSBuild.exe");
        var vstest = Find("-find", @"**\TestWindow\vstest.console.exe");
        if (msbuild is null) return Fail("Visual Studio does not have MSBuild installed");
        if (vstest is null) return Fail("Visual Studio does not have vstest.console.exe (the testing component)");

        // A copy of the starting commit: the .NET Framework build leaves bin, obj and packages, and they must not touch the repository.
        var copy = Path.Combine(folder, "baseline");
        var (code, output) = Builder.Run("git", ["clone", "-q", "--no-hardlinks", git.Root, copy], folder);
        if (code != 0) return Fail("could not copy the repository: " + output.Trim());
        Builder.Run("git", ["checkout", "-q", commit], copy);
        string InCopy(string p) => Path.Combine(copy, Path.GetRelativePath(git.Root, p));

        var props = new List<string> { "-p:Configuration=Debug", "-p:TargetFrameworkVersion=v4.8", "-p:TargetFrameworkProfile=",
            "-p:TreatWarningsAsErrors=false", "-p:RestorePackages=false", "-p:BuildPackage=false", "-p:RunCodeAnalysis=false" };
        var solution = SolutionFolder(projects.Select(InCopy).ToList(), copy);
        props.Add($"-p:SolutionDir={solution.TrimEnd('\\')}\\");

        // 1. Packages from packages.config, and the ones the project expects in packages\ without listing them.
        foreach (var p in projects.Select(InCopy))
        {
            if (!CompletePackagesConfig(p, log)) continue;
            log($"  restoring packages for {Path.GetFileName(p)}");
            var (c, s) = Builder.Run(msbuild, [p, "-nologo", "-v:q", "-t:restore", "-p:RestorePackagesConfig=true", .. props], copy);
            if (c != 0) return Fail($"could not restore the packages for {Path.GetFileName(p)}:\n{Tail(s)}");
        }

        var passing = new HashSet<string>();
        var adapters = Path.Combine(folder, "adapters");
        foreach (var t in tests.Select(InCopy))
        {
            // 2. Build for .NET Framework 4.8.
            log($"  building {Path.GetFileName(t)} on .NET Framework 4.8");
            var (c, s) = Builder.Run(msbuild, [t, "-nologo", "-v:m", .. props], copy, minutes: 20);
            if (c != 0) return Fail($"{Path.GetFileName(t)} does not build on .NET Framework 4.8:\n{Tail(s)}");
            var dll = Builder.Run(msbuild, [t, "-nologo", "-getProperty:TargetPath", .. props], copy).Output.Trim();
            if (!File.Exists(dll)) return Fail($"cannot find the build output of {Path.GetFileName(t)} ({dll})");

            // 3. Run the tests with the adapter for their framework.
            var adapter = Adapter(Path.GetDirectoryName(dll)!);
            string? adapterPath = null;
            if (adapter is { } ad && ad.Id != "")
            {
                adapterPath = DownloadAdapter(ad.Id, ad.Version, ad.Sub, adapters, log);
                if (adapterPath is null) return Fail($"could not download the test adapter {ad.Id} {ad.Version}");
            }
            else if (adapter is null) return Fail($"unrecognised test framework in {Path.GetFileName(t)} (NUnit, xUnit or MSTest)");
            var results = Path.Combine(folder, "baseline-trx", Path.GetFileNameWithoutExtension(t));
            log($"  running the tests in {Path.GetFileName(dll)}");
            List<string> args = [dll, "/logger:trx", $"/ResultsDirectory:{results}"];
            if (adapterPath is not null) args.Add($"/TestAdapterPath:{adapterPath}");
            var (cv, sv) = Builder.Run(vstest, args, Path.GetDirectoryName(dll)!, minutes: 30);
            if (sv.Contains("(timed out)")) return Fail($"the tests in {Path.GetFileName(dll)} did not finish within 30 minutes");
            var trx = Directory.Exists(results) ? Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories).FirstOrDefault() : null;
            if (trx is null) return Fail($"vstest left no results for {Path.GetFileName(dll)}:\n{Tail(sv)}");
            var rs = Builder.ReadTrx(trx);
            var these = rs.Where(r => r.Outcome == "Passed").Select(r => r.Name).ToHashSet();
            these.ExceptWith(rs.Where(r => r.Outcome == "Failed").Select(r => r.Name));
            log($"  {these.Count} of {rs.Count} tests pass in {Path.GetFileName(dll)}");
            if (rs.Count == 0) return Fail($"vstest found no tests in {Path.GetFileName(dll)}");
            passing.UnionWith(these);
        }
        return new(passing, $"{Measurement.Plural(passing.Count, "test passes", "tests pass")} on .NET Framework 4.8");
    }

    static Result Fail(string reason) => new(null, reason);
    static string Tail(string s) => string.Join("\n", s.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(15)) is { Length: > 0 } e
        ? e : string.Join("\n", s.Split('\n').TakeLast(15));

    /// <summary>
    /// The folder the projects take as SolutionDir: the one containing the packages folder their HintPaths point to.
    /// If they point to none, the folder of the nearest .sln. If there is none, the root of the copy.
    /// </summary>
    static string SolutionFolder(List<string> projects, string root)
    {
        foreach (var p in projects)
            foreach (var h in HintPaths(p))
            {
                var m = PackagesFolder().Match(h);
                if (m.Success) return Path.GetDirectoryName(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(p)!, m.Groups["d"].Value)))!;
            }
        foreach (var p in projects)
            for (var d = Path.GetDirectoryName(p); d is not null && d.StartsWith(root, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
                if (Directory.EnumerateFiles(d, "*.sln").Any()) return d;
        return root;
    }

    static IEnumerable<string> HintPaths(string csproj) =>
        XDocument.Load(csproj).Descendants().Where(e => e.Name.LocalName == "HintPath").Select(e => e.Value.Trim().Replace('/', '\\'));

    [GeneratedRegex(@"^(?<d>(?:.*\\)?packages)\\(?<pkg>[^\\]+)\\", RegexOptions.IgnoreCase)]
    private static partial Regex PackagesFolder();

    [GeneratedRegex(@"^(?<id>[A-Za-z][\w.-]*?)\.(?<v>\d+(?:\.\d+){1,3}(?:-[\w.-]+)?)$")]
    private static partial Regex IdAndVersion();

    /// <summary>
    /// Adds to packages.config the packages the project looks for in packages\Id.Version\ without listing them (some repositories
    /// kept those folders by hand). Returns true if there is something to restore. Only the temporary copy is touched.
    /// </summary>
    static bool CompletePackagesConfig(string csproj, Action<string> log)
    {
        var pc = Path.Combine(Path.GetDirectoryName(csproj)!, "packages.config");
        var doc = File.Exists(pc) ? XDocument.Load(pc) : new XDocument(new XElement("packages"));
        var listed = doc.Root!.Elements("package").Select(e => e.Attribute("id")?.Value + "." + e.Attribute("version")?.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var h in HintPaths(csproj))
        {
            var m = PackagesFolder().Match(h);
            if (!m.Success) continue;
            var folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(csproj)!, m.Groups["d"].Value, m.Groups["pkg"].Value));
            if (Directory.Exists(folder) || listed.Contains(m.Groups["pkg"].Value)) continue;
            var iv = IdAndVersion().Match(m.Groups["pkg"].Value);
            if (!iv.Success) continue;
            doc.Root.Add(new XElement("package", new XAttribute("id", iv.Groups["id"].Value), new XAttribute("version", iv.Groups["v"].Value), new XAttribute("targetFramework", "net48")));
            listed.Add(m.Groups["pkg"].Value);
            added.Add(m.Groups["pkg"].Value);
        }
        if (added.Count > 0)
        {
            log($"  {Path.GetFileName(csproj)} uses packages missing from its packages.config: {string.Join(", ", added)}");
            doc.Save(pc);
        }
        return doc.Root.Elements("package").Any();
    }

    /// <summary>
    /// The vstest adapter for the test framework next to the dll: (id, version, subfolder), ("", "", "") if
    /// vstest already includes it (old MSTest), or null if it is not recognised.
    /// </summary>
    static (string Id, string Version, string Sub)? Adapter(string outputFolder)
    {
        int? Major(string dll) { var f = Path.Combine(outputFolder, dll); return File.Exists(f) ? AssemblyName.GetAssemblyName(f).Version?.Major : null; }
        if (Major("nunit.framework.dll") is int n) return n >= 3 ? ("NUnit3TestAdapter", "4.5.0", @"build\net462") : ("NUnitTestAdapter", "2.3.0", "build");
        if (Major("xunit.core.dll") is not null || Major("xunit.dll") is not null) return ("xunit.runner.visualstudio", "2.4.5", @"build\net462");
        if (Major("Microsoft.VisualStudio.TestPlatform.TestFramework.dll") is not null) return ("MSTest.TestAdapter", "2.2.10", @"build\_common");
        if (Major("Microsoft.VisualStudio.QualityTools.UnitTestFramework.dll") is not null) return ("", "", "");
        return null;
    }

    /// <summary>Downloads the adapter from nuget.org with dotnet restore of a temporary project and returns its folder.</summary>
    static string? DownloadAdapter(string id, string version, string sub, string folder, Action<string> log)
    {
        var packages = Path.Combine(folder, "packages");
        var target = Path.Combine(packages, id.ToLowerInvariant(), version, sub);
        if (Directory.Exists(target)) return target;
        var project = Path.Combine(folder, id);
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "adapter.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="{id}" Version="{version}" /></ItemGroup>
            </Project>
            """);
        log($"  downloading the test adapter {id} {version} from nuget.org");
        var (code, _) = Builder.Run("dotnet", ["restore", project, "--packages", packages], project);
        return code == 0 && Directory.Exists(target) ? target : null;
    }
}

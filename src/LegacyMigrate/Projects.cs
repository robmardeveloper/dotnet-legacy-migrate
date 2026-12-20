using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LegacyMigrate;

/// <summary>
/// Which projects are migrated: the ones given (a .sln brings all of its own) and the ones they reference.
/// Which are test projects and which are out of scope for this version (web, server-side WCF, WinForms, WPF and databases).
/// </summary>
public static partial class Projects
{
    /// <summary>The .csproj files of a .sln, with full paths.</summary>
    public static List<string> FromSolution(string sln)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(sln))!;
        return ProjectLine().Matches(File.ReadAllText(sln))
            .Select(m => m.Groups["p"].Value.Replace('\\', Path.DirectorySeparatorChar))
            .Where(p => new[] { ".csproj", ".vbproj", ".fsproj" }.Any(x => p.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
            .Select(p => Path.GetFullPath(Path.Combine(folder, p)))
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [GeneratedRegex(@"^Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*"",\s*""(?<p>[^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ProjectLine();

    /// <summary>The ProjectReference items of a .csproj, with full paths (only those that exist).</summary>
    public static List<string> References(string csproj)
    {
        var folder = Path.GetDirectoryName(csproj)!;
        return XDocument.Load(csproj).Descendants().Where(e => e.Name.LocalName == "ProjectReference")
            .Select(e => e.Attribute("Include")?.Value).OfType<string>()
            .Select(p => Path.GetFullPath(Path.Combine(folder, p.Replace('\\', Path.DirectorySeparatorChar))))
            .Where(File.Exists).ToList();
    }

    /// <summary>The projects and every project they reference, directly or indirectly.</summary>
    public static List<string> WithReferences(IEnumerable<string> projects)
    {
        var seen = new List<string>();
        var pending = new Queue<string>(projects.Select(Path.GetFullPath));
        while (pending.TryDequeue(out var p))
        {
            if (seen.Contains(p, StringComparer.OrdinalIgnoreCase)) continue;
            seen.Add(p);
            foreach (var r in References(p)) pending.Enqueue(r);
        }
        return seen;
    }

    /// <summary>A project is a test project if it uses NUnit, xUnit or MSTest.</summary>
    public static bool IsTestProject(string csproj)
    {
        var text = File.ReadAllText(csproj);
        var pc = Path.Combine(Path.GetDirectoryName(csproj)!, "packages.config");
        if (File.Exists(pc)) text += File.ReadAllText(pc);
        return TestFramework().IsMatch(text);
    }

    [GeneratedRegex(@"nunit\.framework|""NUnit""|""xunit""|xunit\.core|""xunit,|""xunit\.dll|QualityTools\.UnitTestFramework|MSTest\.TestFramework", RegexOptions.IgnoreCase)]
    private static partial Regex TestFramework();

    // Visual Studio project types (ProjectTypeGuids) that give away a web or WPF application.
    static readonly Dictionary<string, string> OutOfScopeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["349C5851-65DF-11DA-9384-00065B846F21"] = "ASP.NET web application (System.Web)",
        ["E3E379DF-F4C6-4180-9B81-6769533ABE47"] = "ASP.NET MVC 4 application (System.Web)",
        ["E53F8FEA-EAE0-44A6-8774-FFD645390401"] = "ASP.NET MVC 3 application (System.Web)",
        ["F85E285D-A4E0-4152-9332-AB1D724D3325"] = "ASP.NET MVC 2 application (System.Web)",
        ["603C0E0B-DB56-11DC-BE95-000D561079B0"] = "ASP.NET MVC 1 application (System.Web)",
        ["E24C65DC-7377-472B-9ABA-BC803B73C61A"] = "ASP.NET web site (System.Web)",
        ["3D9AD99F-2412-4246-B90B-4EAA41C64699"] = "WCF service",
        ["60DC8134-EBA5-43B8-BCC9-BB4BC16C2548"] = "WPF application",
    };

    /// <summary>
    /// Why a project is out of scope for this version, or null if it can be migrated. It looks at strong signals (project type,
    /// pages, services, windows), not a single reference: libraries that only use HttpUtility from System.Web or one
    /// System.Windows.Forms type migrate fine.
    /// </summary>
    public static string? OutOfScopeReason(string csproj)
    {
        if (!csproj.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return $"{Path.GetExtension(csproj)} project: the tool only migrates C#";
        var doc = XDocument.Load(csproj);
        var elements = doc.Descendants().ToList();
        string Value(string name) => string.Join(";", elements.Where(e => e.Name.LocalName == name).Select(e => e.Value));

        if (doc.Root?.Attribute("Sdk")?.Value is string sdk && sdk.Contains("Web", StringComparison.OrdinalIgnoreCase))
            return "web project (" + sdk + ")";
        foreach (var guid in Value("ProjectTypeGuids").Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (OutOfScopeTypes.TryGetValue(guid.Trim().Trim('{', '}'), out var reason)) return reason;

        var included = elements.Where(e => e.Attribute("Include") is not null)
            .Select(e => (Type: e.Name.LocalName, Path: e.Attribute("Include")!.Value)).ToList();
        string? FileWith(params string[] extensions) =>
            included.Select(i => i.Path).FirstOrDefault(r => extensions.Any(x => r.EndsWith(x, StringComparison.OrdinalIgnoreCase)));

        if (FileWith(".aspx", ".ascx", ".asmx", ".ashx", ".master", ".cshtml", ".vbhtml", "Global.asax") is string web)
            return $"web project: it has ASP.NET pages ({web})";
        if (FileWith(".svc") is string svc) return $"WCF service: it has {svc}";
        var references = included.Where(i => i.Type == "Reference").Select(i => i.Path.Split(',')[0].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (new[] { "System.Web.Mvc", "System.Web.WebPages", "System.Web.Razor" }.FirstOrDefault(references.Contains) is string asp)
            return $"ASP.NET MVC ({asp}), which only exists on .NET Framework";
        if (references.Contains("System.ServiceModel.Activation")) return "WCF service hosted in IIS (System.ServiceModel.Activation)";
        if (included.Any(i => i.Type is "Page" or "ApplicationDefinition" && i.Path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)))
            return "WPF application: it has XAML windows";
        var outputType = Value("OutputType").Trim();
        if (outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase) && references.Contains("System.Windows.Forms"))
            return "WinForms desktop application";
        if (FileWith(".edmx") is string edmx) return $"Entity Framework designer model ({edmx})";
        if (references.Contains("System.Data.Linq")) return "LINQ to SQL (System.Data.Linq), which does not exist on modern .NET";
        return null;
    }
}

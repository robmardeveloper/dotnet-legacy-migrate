using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LegacyMigrate;

/// <summary>
/// Converts an old .NET Framework .csproj to the SDK format, without the model.
/// Keeps the explicit file list (EnableDefaultItems=false) so files the original project excluded are not compiled.
/// </summary>
public static class Converter
{
    static readonly XNamespace Ms = "http://schemas.microsoft.com/developer/msbuild/2003";

    // .NET Framework assemblies that come as a package on modern .NET.
    static readonly Dictionary<string, (string Id, string Version)> FrameworkPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.Configuration"] = ("System.Configuration.ConfigurationManager", "8.0.1"),
        ["System.Drawing"] = ("System.Drawing.Common", "8.0.10"),
        ["System.Runtime.Caching"] = ("System.Runtime.Caching", "8.0.1"),
        ["System.ComponentModel.Composition"] = ("System.ComponentModel.Composition", "8.0.0"),
        ["System.Data.SqlClient"] = ("System.Data.SqlClient", "4.8.6"),
        ["System.ServiceModel"] = ("System.ServiceModel.Primitives", "8.1.0"),
        ["System.Security"] = ("System.Security.Cryptography.Xml", "8.0.2"),
        ["System.Management"] = ("System.Management", "8.0.0"),
        ["System.DirectoryServices"] = ("System.DirectoryServices", "8.0.0"),
    };

    static readonly string[] ItemsToCopy = ["Compile", "EmbeddedResource", "None", "Content"];

    public static bool IsOldFormat(string csproj) => XDocument.Load(csproj).Root?.Attribute("Sdk") is null;

    public static List<string> Convert(string csproj, string target, Action<string> log, bool keepOriginals = true)
    {
        var changes = new List<string>();
        var doc = XDocument.Load(csproj);
        var root = doc.Root!;
        if (root.Attribute("Sdk") is not null) return changes;
        var dir = Path.GetDirectoryName(csproj)!;

        string? Prop(string n) => root.Descendants(Ms + n).Select(e => e.Value.Trim()).FirstOrDefault(v => v != "");
        var symbols = root.Descendants(Ms + "DefineConstants").SelectMany(e => e.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s is not "DEBUG" and not "TRACE" && !s.StartsWith("$(")).Distinct().ToList();

        var pg = new XElement("PropertyGroup",
            new XElement("TargetFramework", target),
            new XElement("EnableDefaultItems", "false"),
            new XElement("GenerateAssemblyInfo", "false"),
            new XElement("Nullable", "disable"),
            new XElement("ImplicitUsings", "disable"),
            new XElement("TreatWarningsAsErrors", "false"),
            new XElement("NoWarn", "$(NoWarn);NU1701;CS0618;SYSLIB0011;SYSLIB0014"));
        // A .pfx key has a password and dotnet build does not ask for it: the project would not build. Signing is removed
        // and reported (the assembly has no strong name). An .snk key has no password and is kept.
        var key = Prop("AssemblyOriginatorKeyFile");
        var unsigned = key is not null && key.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase);
        if (unsigned) changes.Add($"{Path.GetFileName(csproj)}: unsigned (the key {key} has a password and dotnet build does not ask for it), so the assembly has no strong name");
        foreach (var n in new[] { "AssemblyName", "RootNamespace", "AllowUnsafeBlocks", "SignAssembly", "AssemblyOriginatorKeyFile" })
            if (Prop(n) is { } v && !(unsigned && n is "SignAssembly" or "AssemblyOriginatorKeyFile")) pg.Add(new XElement(n, v));
        if (Prop("OutputType") is { } ot && !ot.Equals("Library", StringComparison.OrdinalIgnoreCase)) pg.Add(new XElement("OutputType", ot));
        if (symbols.Count > 0) pg.Add(new XElement("DefineConstants", "$(DefineConstants);" + string.Join(';', symbols)));

        var items = new XElement("ItemGroup");
        foreach (var e in root.Descendants().Where(e => e.Parent?.Name == Ms + "ItemGroup" && ItemsToCopy.Contains(e.Name.LocalName)))
        {
            var inc = e.Attribute("Include")?.Value;
            if (inc is null) continue;
            if (e.Name.LocalName is "None" or "Content" && !e.Elements().Any(m => m.Name.LocalName == "CopyToOutputDirectory")) continue;
            if (inc.EndsWith("packages.config", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(WithoutNamespace(e));
        }
        var refs = new XElement("ItemGroup");
        foreach (var e in root.Descendants(Ms + "ProjectReference"))
            refs.Add(new XElement("ProjectReference", new XAttribute("Include", e.Attribute("Include")!.Value)));

        // Packages: packages.config and, if there is none, references with a HintPath into the packages folder.
        var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pc = Path.Combine(dir, "packages.config");
        if (File.Exists(pc))
            foreach (var p in XDocument.Load(pc).Descendants("package"))
                if (p.Attribute("developmentDependency")?.Value != "true")
                    packages[p.Attribute("id")!.Value] = p.Attribute("version")!.Value;
        var otherRefs = new List<XElement>();
        foreach (var r in root.Descendants(Ms + "Reference"))
        {
            var name = r.Attribute("Include")!.Value.Split(',')[0].Trim();
            var hint = r.Element(Ms + "HintPath")?.Value;
            if (FrameworkPackages.TryGetValue(name, out var pk)) { packages.TryAdd(pk.Id, pk.Version); changes.Add($"{name} → package {pk.Id}"); }
            // xUnit 1 linked as a DLL in the repo (no packages.config): it becomes a package, and further down moves to xUnit 2.
            else if (name.Equals("xunit", StringComparison.OrdinalIgnoreCase) || name.Equals("xunit.extensions", StringComparison.OrdinalIgnoreCase))
                packages.TryAdd(name.ToLowerInvariant(), "1.x");
            else if (hint is not null && !hint.Contains("packages", StringComparison.OrdinalIgnoreCase))
                otherRefs.Add(new XElement("Reference", new XAttribute("Include", name), new XElement("HintPath", hint)));
        }
        // Test project: what dotnet test needs.
        var tests = packages.Keys.FirstOrDefault(k => k.Equals("NUnit", StringComparison.OrdinalIgnoreCase) || k.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) || k.Equals("MSTest.TestFramework", StringComparison.OrdinalIgnoreCase))
                    ?? (root.Descendants(Ms + "Reference").Any(r => r.Attribute("Include")!.Value.StartsWith("nunit.framework", StringComparison.OrdinalIgnoreCase)) ? "NUnit" : null)
                    ?? (root.Descendants(Ms + "Reference").Any(r => r.Attribute("Include")!.Value.StartsWith("Microsoft.VisualStudio.QualityTools.UnitTestFramework", StringComparison.OrdinalIgnoreCase)) ? "MSTest" : null);
        if (tests is not null)
        {
            pg.Add(new XElement("IsPackable", "false"), new XElement("IsTestProject", "true"));
            packages.TryAdd("Microsoft.NET.Test.Sdk", "17.12.0");
            if (tests.Equals("NUnit", StringComparison.OrdinalIgnoreCase))
            {
                packages.TryAdd("NUnit", "3.14.0");
                if (packages["NUnit"].StartsWith("2."))
                {
                    changes.Add($"NUnit {packages["NUnit"]} → 3.14.0 (NUnit 2 does not work with dotnet test)");
                    packages["NUnit"] = "3.14.0";
                    // NUnit 3 removed [ExpectedException]. The compatibility attribute suggested by the NUnit documentation is added,
                    // with NUnit 2 semantics (exact type), so the tests are not rewritten.
                    if (Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("ExpectedException")))
                    {
                        File.WriteAllText(Path.Combine(dir, NUnit2CompatFile), NUnit2Compat);
                        items.Add(new XElement("Compile", new XAttribute("Include", NUnit2CompatFile)));
                        changes.Add($"{NUnit2CompatFile}: [ExpectedException] attribute for NUnit 2 compatibility");
                    }
                    // NUnit 3 changed [TestCase(..., Result = x)] to ExpectedResult: renamed without the model, it does not change what is checked.
                    var renamed = RenameResult(dir);
                    if (renamed > 0) changes.Add($"[TestCase(Result = ...)] → ExpectedResult in {renamed} file{(renamed == 1 ? "" : "s")}");
                }
                packages.TryAdd("NUnit3TestAdapter", "4.6.0");
            }
            else if (tests.StartsWith("xunit", StringComparison.OrdinalIgnoreCase))
            {
                // xUnit 1 does not work with dotnet test. In xUnit 2, [Theory] and [InlineData] moved from xunit.extensions to the xunit
                // package: leftover "using Xunit.Extensions;" lines are fixed by the loop like any other build error.
                var xunit = packages.Keys.FirstOrDefault(k => k.Equals("xunit", StringComparison.OrdinalIgnoreCase));
                if (xunit is not null && packages[xunit].StartsWith("1."))
                {
                    changes.Add($"xunit {packages[xunit]} → 2.9.2 (xUnit 1 does not work with dotnet test)");
                    packages[xunit] = "2.9.2";
                    var extensions = packages.Keys.FirstOrDefault(k => k.Equals("xunit.extensions", StringComparison.OrdinalIgnoreCase));
                    if (extensions is not null) { packages.Remove(extensions); changes.Add("removed xunit.extensions (included in xunit 2)"); }
                }
                packages["xunit.runner.visualstudio"] = "2.8.2"; // the old runners (0.99, 1.x) do not work on modern .NET
            }
            else { packages.Remove("MSTest"); packages.TryAdd("MSTest.TestFramework", "3.6.4"); packages.TryAdd("MSTest.TestAdapter", "3.6.4"); changes.Add("old MSTest → MSTest.TestFramework 3.6.4"); }
        }
        var pkgs = new XElement("ItemGroup", packages.OrderBy(p => p.Key).Select(p =>
            new XElement("PackageReference", new XAttribute("Include", p.Key), new XAttribute("Version", p.Value))));

        var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), pg, items, refs, pkgs);
        if (otherRefs.Count > 0) project.Add(new XElement("ItemGroup", otherRefs));
        foreach (var g in project.Elements("ItemGroup").Where(g => !g.HasElements).ToList()) g.Remove();

        // With git no copies are needed: the original is in the starting commit.
        if (keepOriginals) File.Copy(csproj, csproj + ".original", overwrite: true);
        new XDocument(project).Save(csproj);
        if (File.Exists(pc)) { if (keepOriginals) File.Move(pc, pc + ".original", overwrite: true); else File.Delete(pc); }
        changes.Insert(0, $"{Path.GetFileName(csproj)}: SDK format, target {target}, {Measurement.Plural(packages.Count, "package", "packages")}");
        foreach (var c in changes) log(c);
        return changes;
    }

    const string NUnit2CompatFile = "LegacyMigrateNUnit2Compat.cs";

    const string NUnit2Compat = """
        // Added by legacy-migrate: NUnit 3 removed [ExpectedException]. Same behaviour as in NUnit 2.
        // Based on the example in the NUnit documentation that brings the attribute back with IWrapTestMethod.
        using System;
        using System.Text.RegularExpressions;
        using NUnit.Framework.Interfaces;
        using NUnit.Framework.Internal;
        using NUnit.Framework.Internal.Commands;

        namespace NUnit.Framework
        {
            public enum MessageMatch { Exact, Contains, Regex, StartsWith }

            [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
            public sealed class ExpectedExceptionAttribute : NUnitAttribute, IWrapTestMethod
            {
                // With no type or name any exception will do, as in NUnit 2. With a type or name, it has to be exactly that one.
                public ExpectedExceptionAttribute() { }
                public ExpectedExceptionAttribute(Type exceptionType) { ExpectedException = exceptionType; }
                public ExpectedExceptionAttribute(string exceptionName) { ExpectedExceptionName = exceptionName; }
                public ExpectedExceptionAttribute(Type exceptionType, string expectedMessage) { ExpectedException = exceptionType; ExpectedMessage = expectedMessage; }

                public Type ExpectedException { get; set; }
                public string ExpectedExceptionName { get; set; }
                public string ExpectedMessage { get; set; }
                public MessageMatch MatchType { get; set; }
                public string UserMessage { get; set; }

                public TestCommand Wrap(TestCommand command) => new Command(command, this);

                private sealed class Command : DelegatingTestCommand
                {
                    private readonly ExpectedExceptionAttribute _a;
                    public Command(TestCommand inner, ExpectedExceptionAttribute a) : base(inner) { _a = a; }

                    public override TestResult Execute(TestExecutionContext context)
                    {
                        Exception caught = null;
                        try { innerCommand.Execute(context); }
                        catch (Exception ex) { caught = ex is NUnitException && ex.InnerException != null ? ex.InnerException : ex; }

                        var expected = _a.ExpectedException?.FullName ?? _a.ExpectedExceptionName ?? "an exception";
                        var prefix = _a.UserMessage != null ? _a.UserMessage + ": " : "";
                        if (caught == null)
                            context.CurrentResult.SetResult(ResultState.Failure, $"{prefix}Expected {expected} but no exception was thrown");
                        else if ((_a.ExpectedException != null && caught.GetType() != _a.ExpectedException)
                                 || (_a.ExpectedException == null && _a.ExpectedExceptionName != null && caught.GetType().FullName != _a.ExpectedExceptionName))
                            context.CurrentResult.SetResult(ResultState.Failure, $"{prefix}Expected {expected} but {caught} was thrown");
                        else if (_a.ExpectedMessage != null && !Matches(caught.Message))
                            context.CurrentResult.SetResult(ResultState.Failure, $"{prefix}Expected the message \"{_a.ExpectedMessage}\" ({_a.MatchType}) but got \"{caught.Message}\"");
                        else
                            context.CurrentResult.SetResult(ResultState.Success);
                        return context.CurrentResult;
                    }

                    private bool Matches(string message)
                    {
                        switch (_a.MatchType)
                        {
                            case MessageMatch.Contains: return message.Contains(_a.ExpectedMessage);
                            case MessageMatch.Regex: return Regex.IsMatch(message, _a.ExpectedMessage);
                            case MessageMatch.StartsWith: return message.StartsWith(_a.ExpectedMessage, StringComparison.Ordinal);
                            default: return message == _a.ExpectedMessage;
                        }
                    }
                }
            }
        }
        """;

    // "Result =" inside a one-line [TestCase(...)] attribute becomes "ExpectedResult =". Keeps each file's encoding.
    static int RenameResult(string dir)
    {
        var n = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            var enc = Fixer.FileEncoding(f);
            var text = File.ReadAllText(f, enc);
            var updated = Regex.Replace(text, @"(?<=\[\s*TestCase\s*\([^\r\n]*?)\bResult(?=\s*=[^=])", "ExpectedResult");
            if (updated == text) continue;
            File.WriteAllText(f, updated, enc);
            n++;
        }
        return n;
    }

    // NU1605 (package downgrade): the direct reference with the lower version moves to the higher one another dependency asks for.
    public static List<string> FixDowngrades(IEnumerable<string> messages, IEnumerable<string> projects)
    {
        var changes = new List<string>();
        foreach (var m in messages)
        {
            var d = Regex.Match(m, @"downgrade: (?<id>[\w.\-]+) from (?<high>[\w.\-]+) to (?<low>[\w.\-]+)");
            if (!d.Success) continue;
            var (id, high, low) = (d.Groups["id"].Value, d.Groups["high"].Value.TrimEnd('.'), d.Groups["low"].Value.TrimEnd('.'));
            foreach (var p in projects)
            {
                var doc = XDocument.Load(p, LoadOptions.PreserveWhitespace);
                var refs = doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"
                    && string.Equals(e.Attribute("Include")?.Value, id, StringComparison.OrdinalIgnoreCase)
                    && e.Attribute("Version")?.Value == low).ToList();
                if (refs.Count == 0) continue;
                foreach (var r in refs) r.SetAttributeValue("Version", high);
                doc.Save(p);
                changes.Add($"{Path.GetFileName(p)}: {id} {low} → {high} (NU1605)");
            }
        }
        return changes.Distinct().ToList();
    }

    static XElement WithoutNamespace(XElement e) =>
        new(e.Name.LocalName, e.Attributes(), e.Nodes().Select(n => n is XElement c ? WithoutNamespace(c) : n));
}

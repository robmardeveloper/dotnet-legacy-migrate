using System.Xml.Linq;

namespace Migrador;

/// <summary>
/// Pasa un .csproj antiguo de .NET Framework al formato SDK, sin modelo.
/// Conserva la lista explícita de ficheros (EnableDefaultItems=false) para no compilar ficheros que el proyecto original excluía.
/// </summary>
public static class Convertidor
{
    static readonly XNamespace Ms = "http://schemas.microsoft.com/developer/msbuild/2003";

    // Ensamblados de .NET Framework que en .NET moderno vienen en un paquete.
    static readonly Dictionary<string, (string Id, string Version)> PaquetesDeMarco = new(StringComparer.OrdinalIgnoreCase)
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

    static readonly string[] Copiar = ["Compile", "EmbeddedResource", "None", "Content"];

    public static bool EsAntiguo(string csproj) => XDocument.Load(csproj).Root?.Attribute("Sdk") is null;

    public static List<string> Convertir(string csproj, string destino, Action<string> log, bool guardarOriginales = true)
    {
        var cambios = new List<string>();
        var doc = XDocument.Load(csproj);
        var root = doc.Root!;
        if (root.Attribute("Sdk") is not null) return cambios;
        var dir = Path.GetDirectoryName(csproj)!;

        string? Prop(string n) => root.Descendants(Ms + n).Select(e => e.Value.Trim()).FirstOrDefault(v => v != "");
        var simbolos = root.Descendants(Ms + "DefineConstants").SelectMany(e => e.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s is not "DEBUG" and not "TRACE" && !s.StartsWith("$(")).Distinct().ToList();

        var pg = new XElement("PropertyGroup",
            new XElement("TargetFramework", destino),
            new XElement("EnableDefaultItems", "false"),
            new XElement("GenerateAssemblyInfo", "false"),
            new XElement("Nullable", "disable"),
            new XElement("ImplicitUsings", "disable"),
            new XElement("TreatWarningsAsErrors", "false"),
            new XElement("NoWarn", "$(NoWarn);NU1701;CS0618;SYSLIB0011;SYSLIB0014"));
        // Una clave .pfx tiene contraseña y dotnet build no la pide: el proyecto no compilaría. Se quita la firma y se avisa
        // (el ensamblado sale sin nombre seguro). Una .snk no tiene contraseña y se conserva.
        var clave = Prop("AssemblyOriginatorKeyFile");
        var sinFirma = clave is not null && clave.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase);
        if (sinFirma) cambios.Add($"{Path.GetFileName(csproj)}: unsigned (the key {clave} has a password and dotnet build does not ask for it), so the assembly has no strong name");
        foreach (var n in new[] { "AssemblyName", "RootNamespace", "AllowUnsafeBlocks", "SignAssembly", "AssemblyOriginatorKeyFile" })
            if (Prop(n) is { } v && !(sinFirma && n is "SignAssembly" or "AssemblyOriginatorKeyFile")) pg.Add(new XElement(n, v));
        if (Prop("OutputType") is { } ot && !ot.Equals("Library", StringComparison.OrdinalIgnoreCase)) pg.Add(new XElement("OutputType", ot));
        if (simbolos.Count > 0) pg.Add(new XElement("DefineConstants", "$(DefineConstants);" + string.Join(';', simbolos)));

        var items = new XElement("ItemGroup");
        foreach (var e in root.Descendants().Where(e => e.Parent?.Name == Ms + "ItemGroup" && Copiar.Contains(e.Name.LocalName)))
        {
            var inc = e.Attribute("Include")?.Value;
            if (inc is null) continue;
            if (e.Name.LocalName is "None" or "Content" && !e.Elements().Any(m => m.Name.LocalName == "CopyToOutputDirectory")) continue;
            if (inc.EndsWith("packages.config", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(SinEspacio(e));
        }
        var refs = new XElement("ItemGroup");
        foreach (var e in root.Descendants(Ms + "ProjectReference"))
            refs.Add(new XElement("ProjectReference", new XAttribute("Include", e.Attribute("Include")!.Value)));

        // Paquetes: packages.config y, si no hay, referencias con HintPath a la carpeta packages.
        var paquetes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pc = Path.Combine(dir, "packages.config");
        if (File.Exists(pc))
            foreach (var p in XDocument.Load(pc).Descendants("package"))
                if (p.Attribute("developmentDependency")?.Value != "true")
                    paquetes[p.Attribute("id")!.Value] = p.Attribute("version")!.Value;
        var otras = new List<XElement>();
        foreach (var r in root.Descendants(Ms + "Reference"))
        {
            var nombre = r.Attribute("Include")!.Value.Split(',')[0].Trim();
            var hint = r.Element(Ms + "HintPath")?.Value;
            if (PaquetesDeMarco.TryGetValue(nombre, out var pk)) { paquetes.TryAdd(pk.Id, pk.Version); cambios.Add($"{nombre} → package {pk.Id}"); }
            // xUnit 1 enlazado como DLL del repo (sin packages.config): pasa a paquete, y más abajo se sube a xUnit 2.
            else if (nombre.Equals("xunit", StringComparison.OrdinalIgnoreCase) || nombre.Equals("xunit.extensions", StringComparison.OrdinalIgnoreCase))
                paquetes.TryAdd(nombre.ToLowerInvariant(), "1.x");
            else if (hint is not null && !hint.Contains("packages", StringComparison.OrdinalIgnoreCase))
                otras.Add(new XElement("Reference", new XAttribute("Include", nombre), new XElement("HintPath", hint)));
        }
        // Proyecto de tests: lo que necesita dotnet test.
        var tests = paquetes.Keys.FirstOrDefault(k => k.Equals("NUnit", StringComparison.OrdinalIgnoreCase) || k.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) || k.Equals("MSTest.TestFramework", StringComparison.OrdinalIgnoreCase))
                    ?? (root.Descendants(Ms + "Reference").Any(r => r.Attribute("Include")!.Value.StartsWith("nunit.framework", StringComparison.OrdinalIgnoreCase)) ? "NUnit" : null)
                    ?? (root.Descendants(Ms + "Reference").Any(r => r.Attribute("Include")!.Value.StartsWith("Microsoft.VisualStudio.QualityTools.UnitTestFramework", StringComparison.OrdinalIgnoreCase)) ? "MSTest" : null);
        if (tests is not null)
        {
            pg.Add(new XElement("IsPackable", "false"), new XElement("IsTestProject", "true"));
            paquetes.TryAdd("Microsoft.NET.Test.Sdk", "17.12.0");
            if (tests.Equals("NUnit", StringComparison.OrdinalIgnoreCase))
            {
                paquetes.TryAdd("NUnit", "3.14.0");
                if (paquetes["NUnit"].StartsWith("2."))
                {
                    cambios.Add($"NUnit {paquetes["NUnit"]} → 3.14.0 (NUnit 2 does not work with dotnet test)");
                    paquetes["NUnit"] = "3.14.0";
                    // NUnit 3 quitó [ExpectedException]. Se añade el atributo de compatibilidad que propone la propia documentación de NUnit,
                    // con la semántica de NUnit 2 (tipo exacto), para no reescribir los tests.
                    if (Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("ExpectedException")))
                    {
                        File.WriteAllText(Path.Combine(dir, CompatNUnit2Fichero), CompatNUnit2);
                        items.Add(new XElement("Compile", new XAttribute("Include", CompatNUnit2Fichero)));
                        cambios.Add($"{CompatNUnit2Fichero}: [ExpectedException] attribute for NUnit 2 compatibility");
                    }
                    // NUnit 3 cambió [TestCase(..., Result = x)] por ExpectedResult: se renombra sin modelo, no cambia lo que comprueba.
                    var renombrados = RenombrarResult(dir);
                    if (renombrados > 0) cambios.Add($"[TestCase(Result = ...)] → ExpectedResult in {renombrados} file{(renombrados == 1 ? "" : "s")}");
                }
                paquetes.TryAdd("NUnit3TestAdapter", "4.6.0");
            }
            else if (tests.StartsWith("xunit", StringComparison.OrdinalIgnoreCase))
            {
                // xUnit 1 no funciona con dotnet test. En xUnit 2, [Theory] y [InlineData] pasaron de xunit.extensions al paquete xunit:
                // los "using Xunit.Extensions;" que sobren los corrige el bucle como cualquier error de compilación.
                var xunit = paquetes.Keys.FirstOrDefault(k => k.Equals("xunit", StringComparison.OrdinalIgnoreCase));
                if (xunit is not null && paquetes[xunit].StartsWith("1."))
                {
                    cambios.Add($"xunit {paquetes[xunit]} → 2.9.2 (xUnit 1 does not work with dotnet test)");
                    paquetes[xunit] = "2.9.2";
                    var extensions = paquetes.Keys.FirstOrDefault(k => k.Equals("xunit.extensions", StringComparison.OrdinalIgnoreCase));
                    if (extensions is not null) { paquetes.Remove(extensions); cambios.Add("removed xunit.extensions (included in xunit 2)"); }
                }
                paquetes["xunit.runner.visualstudio"] = "2.8.2"; // los ejecutores antiguos (0.99, 1.x) no sirven en .NET moderno
            }
            else { paquetes.Remove("MSTest"); paquetes.TryAdd("MSTest.TestFramework", "3.6.4"); paquetes.TryAdd("MSTest.TestAdapter", "3.6.4"); cambios.Add("old MSTest → MSTest.TestFramework 3.6.4"); }
        }
        var pkgs = new XElement("ItemGroup", paquetes.OrderBy(p => p.Key).Select(p =>
            new XElement("PackageReference", new XAttribute("Include", p.Key), new XAttribute("Version", p.Value))));

        var nuevo = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), pg, items, refs, pkgs);
        if (otras.Count > 0) nuevo.Add(new XElement("ItemGroup", otras));
        foreach (var g in nuevo.Elements("ItemGroup").Where(g => !g.HasElements).ToList()) g.Remove();

        // Con git no hacen falta copias: el original está en el commit de partida.
        if (guardarOriginales) File.Copy(csproj, csproj + ".original", overwrite: true);
        new XDocument(nuevo).Save(csproj);
        if (File.Exists(pc)) { if (guardarOriginales) File.Move(pc, pc + ".original", overwrite: true); else File.Delete(pc); }
        cambios.Insert(0, $"{Path.GetFileName(csproj)}: SDK format, target {destino}, {paquetes.Count} packages");
        foreach (var c in cambios) log(c);
        return cambios;
    }

    const string CompatNUnit2Fichero = "MigradorCompatNUnit2.cs";

    const string CompatNUnit2 = """
        // Añadido por el migrador: NUnit 3 quitó [ExpectedException]. Mismo comportamiento que en NUnit 2.
        // Basado en el ejemplo de la documentación de NUnit para recuperar el atributo con IWrapTestMethod.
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
                // Sin tipo ni nombre vale cualquier excepción, como en NUnit 2. Con tipo o nombre, tiene que ser exactamente esa.
                public ExpectedExceptionAttribute() { }
                public ExpectedExceptionAttribute(Type exceptionType) { ExpectedException = exceptionType; }
                public ExpectedExceptionAttribute(string exceptionName) { ExpectedExceptionName = exceptionName; }
                public ExpectedExceptionAttribute(Type exceptionType, string expectedMessage) { ExpectedException = exceptionType; ExpectedMessage = expectedMessage; }

                public Type ExpectedException { get; set; }
                public string ExpectedExceptionName { get; set; }
                public string ExpectedMessage { get; set; }
                public MessageMatch MatchType { get; set; }
                public string UserMessage { get; set; }

                public TestCommand Wrap(TestCommand command) => new Comando(command, this);

                private sealed class Comando : DelegatingTestCommand
                {
                    private readonly ExpectedExceptionAttribute _a;
                    public Comando(TestCommand inner, ExpectedExceptionAttribute a) : base(inner) { _a = a; }

                    public override TestResult Execute(TestExecutionContext context)
                    {
                        Exception capturada = null;
                        try { innerCommand.Execute(context); }
                        catch (Exception ex) { capturada = ex is NUnitException && ex.InnerException != null ? ex.InnerException : ex; }

                        var esperada = _a.ExpectedException?.FullName ?? _a.ExpectedExceptionName ?? "una excepción";
                        var prefijo = _a.UserMessage != null ? _a.UserMessage + ": " : "";
                        if (capturada == null)
                            context.CurrentResult.SetResult(ResultState.Failure, $"{prefijo}Se esperaba {esperada} y no se lanzó ninguna excepción");
                        else if ((_a.ExpectedException != null && capturada.GetType() != _a.ExpectedException)
                                 || (_a.ExpectedException == null && _a.ExpectedExceptionName != null && capturada.GetType().FullName != _a.ExpectedExceptionName))
                            context.CurrentResult.SetResult(ResultState.Failure, $"{prefijo}Se esperaba {esperada} y se lanzó {capturada}");
                        else if (_a.ExpectedMessage != null && !Coincide(capturada.Message))
                            context.CurrentResult.SetResult(ResultState.Failure, $"{prefijo}Se esperaba el mensaje \"{_a.ExpectedMessage}\" ({_a.MatchType}) y llegó \"{capturada.Message}\"");
                        else
                            context.CurrentResult.SetResult(ResultState.Success);
                        return context.CurrentResult;
                    }

                    private bool Coincide(string mensaje)
                    {
                        switch (_a.MatchType)
                        {
                            case MessageMatch.Contains: return mensaje.Contains(_a.ExpectedMessage);
                            case MessageMatch.Regex: return Regex.IsMatch(mensaje, _a.ExpectedMessage);
                            case MessageMatch.StartsWith: return mensaje.StartsWith(_a.ExpectedMessage, StringComparison.Ordinal);
                            default: return mensaje == _a.ExpectedMessage;
                        }
                    }
                }
            }
        }
        """;

    // "Result =" dentro de un atributo [TestCase(...)] de una línea pasa a "ExpectedResult =". Conserva la codificación de cada fichero.
    static int RenombrarResult(string dir)
    {
        var n = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            var cod = Corrector.Codificacion(f);
            var texto = File.ReadAllText(f, cod);
            var nuevo = System.Text.RegularExpressions.Regex.Replace(texto, @"(?<=\[\s*TestCase\s*\([^\r\n]*?)\bResult(?=\s*=[^=])", "ExpectedResult");
            if (nuevo == texto) continue;
            File.WriteAllText(f, nuevo, cod);
            n++;
        }
        return n;
    }

    // NU1605 (bajada de versión de un paquete): la referencia directa con la versión baja pasa a la alta que pide otra dependencia.
    public static List<string> ArreglarBajadas(IEnumerable<string> mensajes, IEnumerable<string> proyectos)
    {
        var cambios = new List<string>();
        foreach (var m in mensajes)
        {
            var b = System.Text.RegularExpressions.Regex.Match(m, @"downgrade: (?<id>[\w.\-]+) from (?<alta>[\w.\-]+) to (?<baja>[\w.\-]+)");
            if (!b.Success) continue;
            var (id, alta, baja) = (b.Groups["id"].Value, b.Groups["alta"].Value.TrimEnd('.'), b.Groups["baja"].Value.TrimEnd('.'));
            foreach (var p in proyectos)
            {
                var doc = XDocument.Load(p, LoadOptions.PreserveWhitespace);
                var refs = doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"
                    && string.Equals(e.Attribute("Include")?.Value, id, StringComparison.OrdinalIgnoreCase)
                    && e.Attribute("Version")?.Value == baja).ToList();
                if (refs.Count == 0) continue;
                foreach (var r in refs) r.SetAttributeValue("Version", alta);
                doc.Save(p);
                cambios.Add($"{Path.GetFileName(p)}: {id} {baja} → {alta} (NU1605)");
            }
        }
        return cambios.Distinct().ToList();
    }

    static XElement SinEspacio(XElement e) =>
        new(e.Name.LocalName, e.Attributes(), e.Nodes().Select(n => n is XElement c ? SinEspacio(c) : n));
}

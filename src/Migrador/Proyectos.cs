using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Migrador;

public sealed record FueraDeAlcance(string Proyecto, string Motivo);

/// <summary>
/// Qué proyectos se migran: los que se pasan (un .sln aporta todos los suyos) y los que estos referencian.
/// Cuáles son de tests y cuáles quedan fuera de esta versión (web, WCF de servidor, WinForms, WPF y bases de datos).
/// </summary>
public static partial class Proyectos
{
    /// <summary>Los .csproj de un .sln, con ruta completa.</summary>
    public static List<string> DeSolucion(string sln)
    {
        var carpeta = Path.GetDirectoryName(Path.GetFullPath(sln))!;
        return LineaProyecto().Matches(File.ReadAllText(sln))
            .Select(m => m.Groups["p"].Value.Replace('\\', Path.DirectorySeparatorChar))
            .Where(p => new[] { ".csproj", ".vbproj", ".fsproj" }.Any(x => p.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
            .Select(p => Path.GetFullPath(Path.Combine(carpeta, p)))
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [GeneratedRegex(@"^Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*"",\s*""(?<p>[^""]+)""", RegexOptions.Multiline)]
    private static partial Regex LineaProyecto();

    /// <summary>Los ProjectReference de un .csproj, con ruta completa (solo los que existen).</summary>
    public static List<string> Referencias(string csproj)
    {
        var carpeta = Path.GetDirectoryName(csproj)!;
        return XDocument.Load(csproj).Descendants().Where(e => e.Name.LocalName == "ProjectReference")
            .Select(e => e.Attribute("Include")?.Value).OfType<string>()
            .Select(p => Path.GetFullPath(Path.Combine(carpeta, p.Replace('\\', Path.DirectorySeparatorChar))))
            .Where(File.Exists).ToList();
    }

    /// <summary>Los proyectos y todos los que referencian, directa o indirectamente.</summary>
    public static List<string> ConReferencias(IEnumerable<string> proyectos)
    {
        var vistos = new List<string>();
        var pendientes = new Queue<string>(proyectos.Select(Path.GetFullPath));
        while (pendientes.TryDequeue(out var p))
        {
            if (vistos.Contains(p, StringComparer.OrdinalIgnoreCase)) continue;
            vistos.Add(p);
            foreach (var r in Referencias(p)) pendientes.Enqueue(r);
        }
        return vistos;
    }

    /// <summary>Un proyecto es de tests si usa NUnit, xUnit o MSTest.</summary>
    public static bool EsDeTests(string csproj)
    {
        var texto = File.ReadAllText(csproj);
        var pc = Path.Combine(Path.GetDirectoryName(csproj)!, "packages.config");
        if (File.Exists(pc)) texto += File.ReadAllText(pc);
        return MarcoDeTests().IsMatch(texto);
    }

    [GeneratedRegex(@"nunit\.framework|""NUnit""|""xunit""|xunit\.core|""xunit,|""xunit\.dll|QualityTools\.UnitTestFramework|MSTest\.TestFramework", RegexOptions.IgnoreCase)]
    private static partial Regex MarcoDeTests();

    // Tipos de proyecto de Visual Studio (ProjectTypeGuids) que delatan una aplicación web o WPF.
    static readonly Dictionary<string, string> TiposFuera = new(StringComparer.OrdinalIgnoreCase)
    {
        ["349C5851-65DF-11DA-9384-00065B846F21"] = "aplicación web de ASP.NET (System.Web)",
        ["E3E379DF-F4C6-4180-9B81-6769533ABE47"] = "aplicación ASP.NET MVC 4 (System.Web)",
        ["E53F8FEA-EAE0-44A6-8774-FFD645390401"] = "aplicación ASP.NET MVC 3 (System.Web)",
        ["F85E285D-A4E0-4152-9332-AB1D724D3325"] = "aplicación ASP.NET MVC 2 (System.Web)",
        ["603C0E0B-DB56-11DC-BE95-000D561079B0"] = "aplicación ASP.NET MVC 1 (System.Web)",
        ["E24C65DC-7377-472B-9ABA-BC803B73C61A"] = "sitio web de ASP.NET (System.Web)",
        ["3D9AD99F-2412-4246-B90B-4EAA41C64699"] = "servicio WCF",
        ["60DC8134-EBA5-43B8-BCC9-BB4BC16C2548"] = "aplicación WPF",
    };

    /// <summary>
    /// Por qué un proyecto queda fuera de esta versión, o null si se puede migrar. Mira señales fuertes (tipo de proyecto,
    /// páginas, servicios, ventanas), no una referencia suelta: bibliotecas que solo usan HttpUtility de System.Web o un
    /// tipo de System.Windows.Forms se migran bien.
    /// </summary>
    public static string? MotivoFuera(string csproj)
    {
        if (!csproj.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return $"proyecto {Path.GetExtension(csproj)}: la herramienta solo migra C#";
        var doc = XDocument.Load(csproj);
        var elementos = doc.Descendants().ToList();
        string Valor(string nombre) => string.Join(";", elementos.Where(e => e.Name.LocalName == nombre).Select(e => e.Value));

        if (doc.Root?.Attribute("Sdk")?.Value is string sdk && sdk.Contains("Web", StringComparison.OrdinalIgnoreCase))
            return "proyecto web (" + sdk + ")";
        foreach (var guid in Valor("ProjectTypeGuids").Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (TiposFuera.TryGetValue(guid.Trim().Trim('{', '}'), out var motivo)) return motivo;

        var incluidos = elementos.Where(e => e.Attribute("Include") is not null)
            .Select(e => (Tipo: e.Name.LocalName, Ruta: e.Attribute("Include")!.Value)).ToList();
        string? Fichero(params string[] extensiones) =>
            incluidos.Select(i => i.Ruta).FirstOrDefault(r => extensiones.Any(x => r.EndsWith(x, StringComparison.OrdinalIgnoreCase)));

        if (Fichero(".aspx", ".ascx", ".asmx", ".ashx", ".master", ".cshtml", ".vbhtml", "Global.asax") is string web)
            return $"proyecto web: tiene páginas de ASP.NET ({web})";
        if (Fichero(".svc") is string svc) return $"servicio WCF: tiene {svc}";
        var referencias = incluidos.Where(i => i.Tipo == "Reference").Select(i => i.Ruta.Split(',')[0].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (new[] { "System.Web.Mvc", "System.Web.WebPages", "System.Web.Razor" }.FirstOrDefault(referencias.Contains) is string asp)
            return $"ASP.NET MVC ({asp}), que solo existe en .NET Framework";
        if (referencias.Contains("System.ServiceModel.Activation")) return "servicio WCF alojado en IIS (System.ServiceModel.Activation)";
        if (incluidos.Any(i => i.Tipo is "Page" or "ApplicationDefinition" && i.Ruta.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)))
            return "aplicación WPF: tiene ventanas en XAML";
        var salida = Valor("OutputType").Trim();
        if (salida.Equals("WinExe", StringComparison.OrdinalIgnoreCase) && referencias.Contains("System.Windows.Forms"))
            return "aplicación de ventanas de WinForms";
        if (Fichero(".edmx") is string edmx) return $"modelo de Entity Framework con diseñador ({edmx})";
        if (referencias.Contains("System.Data.Linq")) return "LINQ to SQL (System.Data.Linq), que no existe en .NET moderno";
        return null;
    }
}

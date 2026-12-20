using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Migrador;

/// <summary>
/// El punto de partida: qué tests pasan en .NET Framework antes de tocar nada. Se calcula sobre una copia del repositorio
/// en una carpeta temporal, con el MSBuild y el vstest.console de Visual Studio: restaura los paquetes, compila los proyectos
/// de tests para .NET Framework 4.8 y los ejecuta. Si algo falla, devuelve la explicación para que el usuario dé la lista a mano.
/// </summary>
public static partial class PuntoDePartida
{
    public sealed record Resultado(HashSet<string>? Pasan, string Explicacion);

    public static Resultado Calcular(Git git, string commit, IReadOnlyList<string> proyectos, IReadOnlyList<string> tests, string carpeta, Action<string> log)
    {
        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return Fallo("no encuentro Visual Studio ni sus Build Tools (hace falta su MSBuild para compilar en .NET Framework)");
        string? Buscar(params string[] args) => Compilador.Ejecutar(vswhere, ["-latest", "-products", "*", .. args], carpeta).Salida
            .Split('\n').Select(l => l.Trim()).FirstOrDefault(File.Exists);
        var msbuild = Buscar("-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\**\Bin\MSBuild.exe");
        var vstest = Buscar("-find", @"**\TestWindow\vstest.console.exe");
        if (msbuild is null) return Fallo("Visual Studio no tiene MSBuild instalado");
        if (vstest is null) return Fallo("Visual Studio no tiene vstest.console.exe (la parte de pruebas)");

        // Copia del commit de partida: la compilación de .NET Framework deja bin, obj y packages, y no deben tocar el repositorio.
        var copia = Path.Combine(carpeta, "partida");
        var (code, salida) = Compilador.Ejecutar("git", ["clone", "-q", "--no-hardlinks", git.Raiz, copia], carpeta);
        if (code != 0) return Fallo("no he podido copiar el repositorio: " + salida.Trim());
        Compilador.Ejecutar("git", ["checkout", "-q", commit], copia);
        string EnCopia(string p) => Path.Combine(copia, Path.GetRelativePath(git.Raiz, p));

        var props = new List<string> { "-p:Configuration=Debug", "-p:TargetFrameworkVersion=v4.8", "-p:TargetFrameworkProfile=",
            "-p:TreatWarningsAsErrors=false", "-p:RestorePackages=false", "-p:BuildPackage=false", "-p:RunCodeAnalysis=false" };
        var solucion = CarpetaDeSolucion(proyectos.Select(EnCopia).ToList(), copia);
        props.Add($"-p:SolutionDir={solucion.TrimEnd('\\')}\\");

        // 1. Paquetes de packages.config, y los que el proyecto espera en packages\ sin tenerlos apuntados.
        foreach (var p in proyectos.Select(EnCopia))
        {
            if (!CompletarPackagesConfig(p, log)) continue;
            log($"  restaurando paquetes de {Path.GetFileName(p)}");
            var (c, s) = Compilador.Ejecutar(msbuild, [p, "-nologo", "-v:q", "-t:restore", "-p:RestorePackagesConfig=true", .. props], copia);
            if (c != 0) return Fallo($"no he podido restaurar los paquetes de {Path.GetFileName(p)}:\n{Final(s)}");
        }

        var pasan = new HashSet<string>();
        var adaptadores = Path.Combine(carpeta, "adaptadores");
        foreach (var t in tests.Select(EnCopia))
        {
            // 2. Compilar para .NET Framework 4.8.
            log($"  compilando {Path.GetFileName(t)} en .NET Framework 4.8");
            var (c, s) = Compilador.Ejecutar(msbuild, [t, "-nologo", "-v:m", .. props], copia, minutos: 20);
            if (c != 0) return Fallo($"{Path.GetFileName(t)} no compila en .NET Framework 4.8:\n{Final(s)}");
            var dll = Compilador.Ejecutar(msbuild, [t, "-nologo", "-getProperty:TargetPath", .. props], copia).Salida.Trim();
            if (!File.Exists(dll)) return Fallo($"no encuentro lo que ha compilado {Path.GetFileName(t)} ({dll})");

            // 3. Ejecutar los tests con el adaptador de su marco.
            var adaptador = Adaptador(Path.GetDirectoryName(dll)!);
            string? rutaAdaptador = null;
            if (adaptador is { } ad && ad.Id != "")
            {
                rutaAdaptador = DescargarAdaptador(ad.Id, ad.Version, ad.Sub, adaptadores, log);
                if (rutaAdaptador is null) return Fallo($"no he podido descargar el adaptador de tests {ad.Id} {ad.Version}");
            }
            else if (adaptador is null) return Fallo($"no reconozco el marco de tests de {Path.GetFileName(t)} (NUnit, xUnit o MSTest)");
            var resultados = Path.Combine(carpeta, "partida-trx", Path.GetFileNameWithoutExtension(t));
            log($"  ejecutando los tests de {Path.GetFileName(dll)}");
            List<string> args = [dll, "/logger:trx", $"/ResultsDirectory:{resultados}"];
            if (rutaAdaptador is not null) args.Add($"/TestAdapterPath:{rutaAdaptador}");
            var (cv, sv) = Compilador.Ejecutar(vstest, args, Path.GetDirectoryName(dll)!, minutos: 30);
            if (sv.Contains("(tiempo agotado)")) return Fallo($"los tests de {Path.GetFileName(dll)} no han terminado en 30 minutos");
            var trx = Directory.Exists(resultados) ? Directory.GetFiles(resultados, "*.trx", SearchOption.AllDirectories).FirstOrDefault() : null;
            if (trx is null) return Fallo($"vstest no ha dejado resultados de {Path.GetFileName(dll)}:\n{Final(sv)}");
            var rs = Compilador.LeerTrx(trx);
            var estos = rs.Where(r => r.Resultado == "Passed").Select(r => r.Nombre).ToHashSet();
            estos.ExceptWith(rs.Where(r => r.Resultado == "Failed").Select(r => r.Nombre));
            log($"  {estos.Count} tests pasan de {rs.Count} en {Path.GetFileName(dll)}");
            if (rs.Count == 0) return Fallo($"vstest no ha encontrado ningún test en {Path.GetFileName(dll)}");
            pasan.UnionWith(estos);
        }
        return new(pasan, $"{pasan.Count} tests pasan en .NET Framework 4.8");
    }

    static Resultado Fallo(string motivo) => new(null, motivo);
    static string Final(string s) => string.Join("\n", s.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(15)) is { Length: > 0 } e
        ? e : string.Join("\n", s.Split('\n').TakeLast(15));

    /// <summary>
    /// La carpeta que los proyectos toman como SolutionDir: la que contiene la carpeta packages a la que apuntan sus HintPath;
    /// si no apuntan a ninguna, la del .sln más cercano; si no hay, la raíz de la copia.
    /// </summary>
    static string CarpetaDeSolucion(List<string> proyectos, string raiz)
    {
        foreach (var p in proyectos)
            foreach (var h in HintPaths(p))
            {
                var m = CarpetaPackages().Match(h);
                if (m.Success) return Path.GetDirectoryName(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(p)!, m.Groups["d"].Value)))!;
            }
        foreach (var p in proyectos)
            for (var d = Path.GetDirectoryName(p); d is not null && d.StartsWith(raiz, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
                if (Directory.EnumerateFiles(d, "*.sln").Any()) return d;
        return raiz;
    }

    static IEnumerable<string> HintPaths(string csproj) =>
        XDocument.Load(csproj).Descendants().Where(e => e.Name.LocalName == "HintPath").Select(e => e.Value.Trim().Replace('/', '\\'));

    [GeneratedRegex(@"^(?<d>(?:.*\\)?packages)\\(?<pkg>[^\\]+)\\", RegexOptions.IgnoreCase)]
    private static partial Regex CarpetaPackages();

    [GeneratedRegex(@"^(?<id>[A-Za-z][\w.-]*?)\.(?<v>\d+(?:\.\d+){1,3}(?:-[\w.-]+)?)$")]
    private static partial Regex IdYVersion();

    /// <summary>
    /// Añade al packages.config los paquetes que el proyecto busca en packages\Id.Versión\ y no tiene apuntados (hay repositorios
    /// que guardaban esas carpetas a mano). Devuelve true si hay algo que restaurar. Solo se toca la copia temporal.
    /// </summary>
    static bool CompletarPackagesConfig(string csproj, Action<string> log)
    {
        var pc = Path.Combine(Path.GetDirectoryName(csproj)!, "packages.config");
        var doc = File.Exists(pc) ? XDocument.Load(pc) : new XDocument(new XElement("packages"));
        var apuntados = doc.Root!.Elements("package").Select(e => e.Attribute("id")?.Value + "." + e.Attribute("version")?.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var añadidos = new List<string>();
        foreach (var h in HintPaths(csproj))
        {
            var m = CarpetaPackages().Match(h);
            if (!m.Success) continue;
            var carpeta = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(csproj)!, m.Groups["d"].Value, m.Groups["pkg"].Value));
            if (Directory.Exists(carpeta) || apuntados.Contains(m.Groups["pkg"].Value)) continue;
            var iv = IdYVersion().Match(m.Groups["pkg"].Value);
            if (!iv.Success) continue;
            doc.Root.Add(new XElement("package", new XAttribute("id", iv.Groups["id"].Value), new XAttribute("version", iv.Groups["v"].Value), new XAttribute("targetFramework", "net48")));
            apuntados.Add(m.Groups["pkg"].Value);
            añadidos.Add(m.Groups["pkg"].Value);
        }
        if (añadidos.Count > 0)
        {
            log($"  {Path.GetFileName(csproj)} usa paquetes que no están en su packages.config: {string.Join(", ", añadidos)}");
            doc.Save(pc);
        }
        return doc.Root.Elements("package").Any();
    }

    /// <summary>
    /// El adaptador de vstest para el marco de tests que hay junto a la dll: (id, versión, subcarpeta), ("", "", "") si
    /// vstest ya lo trae (MSTest antiguo), o null si no se reconoce.
    /// </summary>
    static (string Id, string Version, string Sub)? Adaptador(string salida)
    {
        int? Mayor(string dll) { var f = Path.Combine(salida, dll); return File.Exists(f) ? AssemblyName.GetAssemblyName(f).Version?.Major : null; }
        if (Mayor("nunit.framework.dll") is int n) return n >= 3 ? ("NUnit3TestAdapter", "4.5.0", @"build\net462") : ("NUnitTestAdapter", "2.3.0", "build");
        if (Mayor("xunit.core.dll") is not null || Mayor("xunit.dll") is not null) return ("xunit.runner.visualstudio", "2.4.5", @"build\net462");
        if (Mayor("Microsoft.VisualStudio.TestPlatform.TestFramework.dll") is not null) return ("MSTest.TestAdapter", "2.2.10", @"build\_common");
        if (Mayor("Microsoft.VisualStudio.QualityTools.UnitTestFramework.dll") is not null) return ("", "", "");
        return null;
    }

    /// <summary>Descarga el adaptador de nuget.org con dotnet restore de un proyecto temporal y devuelve su carpeta.</summary>
    static string? DescargarAdaptador(string id, string version, string sub, string carpeta, Action<string> log)
    {
        var paquetes = Path.Combine(carpeta, "paquetes");
        var destino = Path.Combine(paquetes, id.ToLowerInvariant(), version, sub);
        if (Directory.Exists(destino)) return destino;
        var proyecto = Path.Combine(carpeta, id);
        Directory.CreateDirectory(proyecto);
        File.WriteAllText(Path.Combine(proyecto, "adaptador.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="{id}" Version="{version}" /></ItemGroup>
            </Project>
            """);
        log($"  descargando el adaptador de tests {id} {version} de nuget.org");
        var (code, _) = Compilador.Ejecutar("dotnet", ["restore", proyecto, "--packages", paquetes], proyecto);
        return code == 0 && Directory.Exists(destino) ? destino : null;
    }
}

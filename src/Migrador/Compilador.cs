using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Migrador;

public sealed record ErrorDeCompilacion(string? Fichero, int Linea, string Codigo, string Mensaje)
{
    public override string ToString() => Fichero is null ? $"error {Codigo}: {Mensaje}" : $"{Fichero}({Linea}): error {Codigo}: {Mensaje}";
}

public sealed record ResultadoTest(string Nombre, string Resultado, string? Mensaje, string? Pila);

/// <summary>Ejecuta dotnet build y dotnet test y devuelve hechos: errores con fichero y línea, y el resultado de cada test.</summary>
public static partial class Compilador
{
    [GeneratedRegex(@"^\s*(?<file>[^\r\n(]+?)\((?<line>\d+),\d+\): error(?: (?<code>[A-Z]+\d+))? ?: (?<msg>.+?)(?: \[[^\]]+\])?$", RegexOptions.Multiline)]
    private static partial Regex ConFichero();
    [GeneratedRegex(@"^\s*(?:(?<src>[^\r\n]+?) : )?error(?: (?<code>[A-Z]+\d+))? ?: (?<msg>.+?)(?: \[[^\]]+\])?$", RegexOptions.Multiline)]
    private static partial Regex SinFichero();

    public static (bool Ok, List<ErrorDeCompilacion> Errores, string Salida) Compilar(string proyecto)
    {
        var (code, salida) = Ejecutar("dotnet", ["build", proyecto, "-nologo", "-v", "q", "-clp:NoSummary", "-p:RunAnalyzers=false"], Path.GetDirectoryName(proyecto)!);
        var errores = new List<ErrorDeCompilacion>();
        var vistos = new HashSet<string>();
        foreach (Match m in ConFichero().Matches(salida))
        {
            var e = new ErrorDeCompilacion(Path.GetFullPath(m.Groups["file"].Value.Trim()), int.Parse(m.Groups["line"].Value), m.Groups["code"].Value, m.Groups["msg"].Value.Trim());
            if (vistos.Add(e.ToString())) errores.Add(e);
        }
        foreach (Match m in SinFichero().Matches(salida))
        {
            if (m.Value.Contains("): error ")) continue;
            var e = new ErrorDeCompilacion(null, 0, m.Groups["code"].Value, m.Groups["msg"].Value.Trim());
            if (vistos.Add(e.ToString())) errores.Add(e);
        }
        // Si la compilación falla y no reconozco ningún error, no la doy por buena: paso el final de la salida al modelo.
        if (code != 0 && errores.Count == 0)
            errores.Add(new ErrorDeCompilacion(null, 0, "BUILD", string.Join("\n", salida.Split('\n').TakeLast(30))));
        return (code == 0 && errores.Count == 0, errores, salida);
    }

    public static (bool Ok, List<ResultadoTest> Resultados, string Salida) Probar(string proyectoTests, string carpetaResultados)
    {
        if (Directory.Exists(carpetaResultados)) Directory.Delete(carpetaResultados, true);
        var (code, salida) = Ejecutar("dotnet", ["test", proyectoTests, "--no-build", "-nologo", "-v", "q",
            "--logger", "trx;LogFileName=r.trx", "--results-directory", carpetaResultados], Path.GetDirectoryName(proyectoTests)!, minutos: 20);
        var trx = Directory.Exists(carpetaResultados) ? Directory.GetFiles(carpetaResultados, "*.trx", SearchOption.AllDirectories).FirstOrDefault() : null;
        return (code == 0, trx is null ? [] : LeerTrx(trx), salida);
    }

    public static List<ResultadoTest> LeerTrx(string trx)
    {
        var doc = XDocument.Load(trx);
        XNamespace ns = doc.Root!.Name.Namespace;
        // Nombre completo: clase + método, para comparar con el punto de partida.
        var clases = doc.Descendants(ns + "UnitTest").ToDictionary(
            u => u.Attribute("id")!.Value,
            u => u.Element(ns + "TestMethod")?.Attribute("className")?.Value ?? "");
        return doc.Descendants(ns + "UnitTestResult").Select(r =>
        {
            var clase = clases.GetValueOrDefault(r.Attribute("testId")!.Value, "");
            var nombre = r.Attribute("testName")!.Value;
            if (clase != "" && !nombre.StartsWith(clase)) nombre = clase.Split(',')[0] + "." + nombre;
            var err = r.Descendants(ns + "ErrorInfo").FirstOrDefault();
            return new ResultadoTest(NombreCanonico(nombre), r.Attribute("outcome")!.Value, err?.Element(ns + "Message")?.Value, err?.Element(ns + "StackTrace")?.Value);
        }).ToList();
    }

    // Cada versión de xUnit escribe distinto los argumentos que son listas: "System.String[]" (xUnit 1) o ["a", "b"] (xUnit 2).
    // Para comparar con el punto de partida, cualquier lista se escribe igual.
    public static string NombreCanonico(string nombre) =>
        Regex.Replace(Regex.Replace(nombre, @"System\.[\w.`]+\[\]", "[…]"), @"\[[^\[\]]*\]", "[…]");

    public static (int Code, string Salida) Ejecutar(string exe, IEnumerable<string> args, string cwd, int minutos = 10)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromMinutes(minutos))) { p.Kill(true); return (-1, so.Result + se.Result + "\n(tiempo agotado)"); }
        return (p.ExitCode, so.Result + se.Result);
    }
}

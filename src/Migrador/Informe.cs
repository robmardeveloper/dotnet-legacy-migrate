using System.Text;

namespace Migrador;

/// <summary>Los datos de una migración terminada, para escribir MIGRATION-REPORT.md.</summary>
public sealed record DatosInforme(
    string Commit, string? Rama, string Destino, string Modelo, string Estado, string OrigenPartida,
    IReadOnlySet<string> BaseTests, Medicion Final, ResultadoGuardia Guardia,
    List<(string Estado, string Fichero)> Ficheros, Dictionary<string, List<string>> Motivos,
    List<string> Commits, List<string> Notas, List<string> Excluidos,
    int Vueltas, int Llamadas, long TokensEntrada, long TokensSalida, decimal Coste, TimeSpan Tiempo);

public static class Informe
{
    public static string Markdown(DatosInforme d)
    {
        var s = new StringBuilder();
        s.AppendLine("# Informe de la migración").AppendLine();
        s.AppendLine($"- **Origen:** commit `{d.Commit[..Math.Min(10, d.Commit.Length)]}`{(d.Rama is null ? "" : $" de la rama `{d.Rama}`")}, en .NET Framework");
        s.AppendLine($"- **Destino:** `{d.Destino}`");
        s.AppendLine($"- **Modelo:** {d.Modelo}");
        s.AppendLine($"- **Resultado:** {d.Estado}");
        s.AppendLine($"- **Guardia de tests:** {d.Guardia.Veredicto}");
        s.AppendLine();

        s.AppendLine("## Tests").AppendLine();
        var pasan = Motor.Pasan(d.Final.Resultados);
        s.AppendLine("| | Antes (.NET Framework 4.8) | Después |");
        s.AppendLine("|---|---|---|");
        s.AppendLine($"| Tests del punto de partida que pasan | {d.BaseTests.Count} | {d.Guardia.BasePasanDespues} |");
        s.AppendLine($"| Tests que pasan en total | {d.BaseTests.Count} | {(d.Final.Errores.Count > 0 ? "no compila" : pasan.Count.ToString())} |");
        s.AppendLine().AppendLine($"Punto de partida: {d.OrigenPartida}.").AppendLine();
        if (d.Final.Errores.Count > 0)
        {
            s.AppendLine($"No compila: quedan {d.Final.Errores.Count} errores. Los primeros:").AppendLine().AppendLine("```");
            foreach (var e in d.Final.Errores.Take(20)) s.AppendLine(e.ToString());
            s.AppendLine("```").AppendLine();
        }
        else if (d.Guardia.Faltan.Count > 0)
        {
            s.AppendLine("Tests que pasaban en .NET Framework y ahora no pasan, con su error:").AppendLine();
            var porNombre = d.Final.Resultados.GroupBy(r => r.Nombre).ToDictionary(g => g.Key, g => g.FirstOrDefault(r => r.Resultado != "Passed"));
            foreach (var n in d.Guardia.Faltan)
            {
                var r = porNombre.GetValueOrDefault(n);
                var mensaje = r?.Mensaje?.Split('\n').FirstOrDefault()?.Trim() ?? "no se ha ejecutado";
                s.AppendLine($"- `{n}`: {(r is null ? "no se ha ejecutado" : r.Resultado)}. {mensaje}");
            }
            s.AppendLine();
        }
        if (d.Notas.Count > 0)
        {
            s.AppendLine("Lo que el modelo dejó anotado (líneas NOTA de sus respuestas):").AppendLine();
            foreach (var n in d.Notas.Distinct().TakeLast(15)) s.AppendLine("- " + n.Replace("NOTA:", "").Trim());
            s.AppendLine();
        }

        s.AppendLine("## Qué hay que revisar a mano").AppendLine();
        if (d.Guardia.Problemas.Count == 0 && d.Guardia.LineasARevisar.Count == 0 && d.Guardia.FicherosTestNuevos.Count == 0)
            s.AppendLine("Nada en los tests: ningún fichero de test ha cambiado más allá de los renombrados conocidos de NUnit 2 a 3.").AppendLine();
        foreach (var p in d.Guardia.Problemas) s.AppendLine($"- **Problema:** {p}");
        if (d.Guardia.Problemas.Count > 0) s.AppendLine();
        if (d.Guardia.FicherosTestNuevos.Count > 0)
            s.AppendLine("Ficheros nuevos en las carpetas de tests: " + string.Join(", ", d.Guardia.FicherosTestNuevos.Select(f => $"`{f}`")) + ".").AppendLine();
        if (d.Guardia.LineasARevisar.Count > 0)
        {
            s.AppendLine("Líneas de los tests que cambian (quitadas con -, añadidas con +):").AppendLine().AppendLine("```diff");
            foreach (var l in d.Guardia.LineasARevisar)
            {
                var i = l.IndexOf(": ", StringComparison.Ordinal);
                s.AppendLine(i < 0 ? l : $"{l[(i + 2)..]}    // {l[..i]}");
            }
            s.AppendLine("```").AppendLine();
        }
        if (d.Excluidos.Count > 0)
        {
            s.AppendLine("Proyectos que se han dejado fuera (esta versión no migra web, WCF de servidor, WinForms, WPF ni bases de datos):").AppendLine();
            foreach (var e in d.Excluidos) s.AppendLine("- " + e);
            s.AppendLine();
        }

        s.AppendLine("## Ficheros cambiados").AppendLine();
        s.AppendLine("| Fichero | Cambio | Por qué |").AppendLine("|---|---|---|");
        foreach (var (estado, f) in d.Ficheros)
        {
            var cambio = estado switch { "A" => "nuevo", "D" => "borrado", _ => "modificado" };
            var motivo = d.Motivos.TryGetValue(f, out var m) ? string.Join("; ", m.Distinct()) : "conversión sin modelo";
            s.AppendLine($"| `{f}` | {cambio} | {motivo.Replace("|", "\\|")} |");
        }
        s.AppendLine();

        s.AppendLine("## Coste").AppendLine();
        s.AppendLine($"- Vueltas: {d.Vueltas}");
        s.AppendLine($"- Llamadas al modelo: {d.Llamadas}");
        s.AppendLine($"- Tokens: {d.TokensEntrada:N0} de entrada y {d.TokensSalida:N0} de salida");
        s.AppendLine($"- Coste: {d.Coste:0.000} $");
        s.AppendLine($"- Tiempo: {d.Tiempo.TotalMinutes:0.0} minutos").AppendLine();

        s.AppendLine("## Commits de la rama").AppendLine();
        foreach (var c in d.Commits) s.AppendLine("- " + c);
        return s.ToString();
    }
}

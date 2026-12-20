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
        s.AppendLine("# Migration report").AppendLine();
        s.AppendLine($"- **Source:** commit `{d.Commit[..Math.Min(10, d.Commit.Length)]}`{(d.Rama is null ? "" : $" on branch `{d.Rama}`")}, on .NET Framework");
        s.AppendLine($"- **Target:** `{d.Destino}`");
        s.AppendLine($"- **Model:** {d.Modelo}");
        s.AppendLine($"- **Result:** {d.Estado}");
        s.AppendLine($"- **Test guard:** {d.Guardia.Veredicto}");
        s.AppendLine();

        s.AppendLine("## Tests").AppendLine();
        var pasan = Motor.Pasan(d.Final.Resultados);
        s.AppendLine("| | Before (.NET Framework 4.8) | After |");
        s.AppendLine("|---|---|---|");
        s.AppendLine($"| Baseline tests passing | {d.BaseTests.Count} | {d.Guardia.BasePasanDespues} |");
        s.AppendLine($"| Tests passing in total | {d.BaseTests.Count} | {(d.Final.Errores.Count > 0 ? "does not build" : pasan.Count.ToString())} |");
        s.AppendLine().AppendLine($"Baseline: {d.OrigenPartida}.").AppendLine();
        if (d.Final.Errores.Count > 0)
        {
            s.AppendLine($"Does not build: {d.Final.Errores.Count} errors left. The first ones:").AppendLine().AppendLine("```");
            foreach (var e in d.Final.Errores.Take(20)) s.AppendLine(e.ToString());
            s.AppendLine("```").AppendLine();
        }
        else if (d.Guardia.Faltan.Count > 0)
        {
            s.AppendLine("Tests that passed on .NET Framework and now fail, with their error:").AppendLine();
            var porNombre = d.Final.Resultados.GroupBy(r => r.Nombre).ToDictionary(g => g.Key, g => g.FirstOrDefault(r => r.Resultado != "Passed"));
            foreach (var n in d.Guardia.Faltan)
            {
                var r = porNombre.GetValueOrDefault(n);
                var mensaje = r?.Mensaje?.Split('\n').FirstOrDefault()?.Trim() ?? "did not run";
                s.AppendLine($"- `{n}`: {(r is null ? "did not run" : r.Resultado)}. {mensaje}");
            }
            s.AppendLine();
        }
        if (d.Notas.Count > 0)
        {
            s.AppendLine("What the model noted (NOTA lines in its answers):").AppendLine();
            foreach (var n in d.Notas.Distinct().TakeLast(15)) s.AppendLine("- " + n.Replace("NOTA:", "").Trim());
            s.AppendLine();
        }

        s.AppendLine("## What to review by hand").AppendLine();
        if (d.Guardia.Problemas.Count == 0 && d.Guardia.LineasARevisar.Count == 0 && d.Guardia.FicherosTestNuevos.Count == 0)
            s.AppendLine("Nothing in the tests: no test file changed beyond the known NUnit 2 to 3 renames.").AppendLine();
        foreach (var p in d.Guardia.Problemas) s.AppendLine($"- **Problem:** {p}");
        if (d.Guardia.Problemas.Count > 0) s.AppendLine();
        if (d.Guardia.FicherosTestNuevos.Count > 0)
            s.AppendLine("New files in the test folders: " + string.Join(", ", d.Guardia.FicherosTestNuevos.Select(f => $"`{f}`")) + ".").AppendLine();
        if (d.Guardia.LineasARevisar.Count > 0)
        {
            s.AppendLine("Test lines that change (removed with -, added with +):").AppendLine().AppendLine("```diff");
            foreach (var l in d.Guardia.LineasARevisar)
            {
                var i = l.IndexOf(": ", StringComparison.Ordinal);
                s.AppendLine(i < 0 ? l : $"{l[(i + 2)..]}    // {l[..i]}");
            }
            s.AppendLine("```").AppendLine();
        }
        if (d.Excluidos.Count > 0)
        {
            s.AppendLine("Projects left out (this version does not migrate web, server-side WCF, WinForms, WPF or database designers):").AppendLine();
            foreach (var e in d.Excluidos) s.AppendLine("- " + e);
            s.AppendLine();
        }

        s.AppendLine("## Changed files").AppendLine();
        s.AppendLine("| File | Change | Why |").AppendLine("|---|---|---|");
        foreach (var (estado, f) in d.Ficheros)
        {
            var cambio = estado switch { "A" => "added", "D" => "deleted", _ => "modified" };
            var motivo = d.Motivos.TryGetValue(f, out var m) ? string.Join("; ", m.Distinct()) : "conversion without the model";
            s.AppendLine($"| `{f}` | {cambio} | {motivo.Replace("|", "\\|")} |");
        }
        s.AppendLine();

        s.AppendLine("## Cost").AppendLine();
        s.AppendLine($"- Turns: {d.Vueltas}");
        s.AppendLine($"- Model calls: {d.Llamadas}");
        s.AppendLine($"- Tokens: {d.TokensEntrada:N0} input and {d.TokensSalida:N0} output");
        s.AppendLine($"- Cost: {d.Coste:0.000} $");
        s.AppendLine($"- Time: {d.Tiempo.TotalMinutes:0.0} minutes").AppendLine();

        s.AppendLine("## Commits on the branch").AppendLine();
        foreach (var c in d.Commits) s.AppendLine("- " + c);
        return s.ToString();
    }
}

using System.Text.RegularExpressions;

namespace Migrador;

public sealed record ResultadoGuardia(
    int TestsBase, int BasePasanDespues, List<string> Faltan,
    List<string> FicherosTestModificados, List<string> FicherosTestNuevos,
    List<string> Problemas, List<string> LineasARevisar, string Veredicto);

/// <summary>
/// Guardia de tests: compara los ficheros de test del commit de partida con los de ahora, sin modelo.
///  1. ningún test del punto de partida desaparece y todos pasan después (por nombre),
///  2. no hay [Ignore], Skip, [Explicit] ni Assert.Inconclusive nuevos,
///  3. el número de asserts de cada fichero de test no baja,
///  4. lista los ficheros de test modificados y nuevos,
///  5. con las líneas que cambian más allá de los renombrados conocidos de NUnit 2 a 3,
///  6. y no bajan los asserts que se ejecutan en .NET moderno: los que quedan dentro de un #if solo para .NET Framework no cuentan.
/// Veredicto: «no limpio» si falta algún test o hay problemas, «revisar a mano» si cambian líneas de los tests, si no «limpio».
/// </summary>
public static partial class Guardia
{
    [GeneratedRegex(@"\[\s*Ignore|Skip\s*=|\[\s*Explicit|Assert\.Inconclusive|Assert\.Ignore|\[\s*Ignore\s*\(")]
    private static partial Regex Desactivar();

    [GeneratedRegex(@"\b(Assert|Should|Expect|CollectionAssert|StringAssert)\b")]
    private static partial Regex Asserts();

    // Rama de un #if que solo se compila en .NET Framework: "#if NETFRAMEWORK", "#if NET45", "#if !NETCOREAPP"...
    [GeneratedRegex(@"^[ \t]*#if[ \t]+(?:NETFRAMEWORK|NET[234]\d*|!\s*NET(?:COREAPP|STANDARD|5_0_OR_GREATER)?)\b[^\n]*\n(?<si>.*?)^[ \t]*#(?:else|elif|endif)\b", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex SoloMarco();

    // Renombrados documentados de NUnit 2 a NUnit 3, que no cambian lo que comprueba el test.
    static readonly (Regex Patron, string Nuevo)[] Renombrados =
    [
        (new Regex(@"\bTestFixtureSetUp\b"), "OneTimeSetUp"),
        (new Regex(@"\bTestFixtureTearDown\b"), "OneTimeTearDown"),
        (new Regex(@"(\[\s*TestCase\s*\(.*?)\bResult\s*="), "${1}ExpectedResult ="),
    ];

    static int Activos(string texto) => Asserts().Matches(SoloMarco().Replace(texto, "")).Count;

    static string Renombrar(string texto)
    {
        foreach (var (patron, nuevo) in Renombrados) texto = patron.Replace(texto, nuevo);
        return texto;
    }

    /// <summary>Solo las comprobaciones de los ficheros (2, 3 y 6), para revisar cada vuelta sin ejecutar los tests.</summary>
    public static List<string> Problemas(Git git, string commitBase, IReadOnlyList<string> carpetas) =>
        Comparar(git, commitBase, carpetas).Problemas;

    public static ResultadoGuardia Revisar(Git git, string commitBase, IReadOnlyList<string> carpetas, IReadOnlySet<string> baseTests, IReadOnlySet<string> pasan)
    {
        var (modificados, nuevos, problemas, revisar) = Comparar(git, commitBase, carpetas);
        var faltan = baseTests.Where(n => !pasan.Contains(n)).Order(StringComparer.Ordinal).ToList();
        var veredicto = faltan.Count > 0 || problemas.Count > 0 ? "no limpio" : revisar.Count > 0 ? "revisar a mano" : "limpio";
        return new(baseTests.Count, baseTests.Count(pasan.Contains), faltan.Take(50).ToList(), modificados, nuevos, problemas, revisar.Take(80).ToList(), veredicto);
    }

    static (List<string> Modificados, List<string> Nuevos, List<string> Problemas, List<string> Revisar) Comparar(Git git, string commitBase, IReadOnlyList<string> carpetas)
    {
        string[] Lista(params string[] args) => git.Ejecutar([.. args, "--", .. carpetas]).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(f => f.EndsWith(".cs")).ToArray();
        // Cambiados desde el commit de partida (con o sin commit después), menos los que no existían; nuevos: los añadidos y los que no tienen seguimiento.
        var modificados = Lista("diff", "--name-only", "--diff-filter=a", commitBase).ToList();
        var nuevos = Lista("diff", "--name-only", "--diff-filter=A", commitBase).Concat(Lista("ls-files", "--others", "--exclude-standard")).Distinct().ToList();
        var problemas = new List<string>();
        var revisar = new List<string>();
        foreach (var f in modificados)
        {
            var antes = git.Mostrar(commitBase, f) ?? "";
            var ruta = Path.Combine(git.Raiz, f);
            if (!File.Exists(ruta)) { problemas.Add($"{f}: fichero de test borrado"); continue; }
            var despues = Texto.Leer(ruta);
            int dAntes = Desactivar().Matches(antes).Count, dDespues = Desactivar().Matches(despues).Count;
            if (dDespues > dAntes) problemas.Add($"{f}: desactivaciones {dAntes} -> {dDespues}");
            foreach (var linea in LineasDistintas(Renombrar(antes).Split('\n'), despues.Split('\n')))
                revisar.Add($"{f}: {linea}");
            int aAntes = Asserts().Matches(antes).Count, aDespues = Asserts().Matches(despues).Count;
            if (aDespues < aAntes) problemas.Add($"{f}: asserts {aAntes} -> {aDespues}");
            else
            {
                int vAntes = Activos(antes), vDespues = Activos(despues);
                if (vDespues < vAntes)
                    problemas.Add($"{f}: asserts que se ejecutan en .NET moderno {vAntes} -> {vDespues} (hay asserts metidos en un #if solo para .NET Framework)");
            }
        }
        return (modificados, nuevos, problemas, revisar);
    }

    /// <summary>Las líneas quitadas (-) y añadidas (+) entre dos versiones, con la subsecuencia común más larga.</summary>
    public static List<string> LineasDistintas(string[] a, string[] b)
    {
        int ini = 0;
        while (ini < a.Length && ini < b.Length && a[ini] == b[ini]) ini++;
        int finA = a.Length, finB = b.Length;
        while (finA > ini && finB > ini && a[finA - 1] == b[finB - 1]) { finA--; finB--; }
        int n = finA - ini, m = finB - ini;
        var salida = new List<string>();
        if (n == 0 && m == 0) return salida;
        // Si el trozo distinto es enorme, no se alinea: se dan todas sus líneas.
        if ((long)n * m > 25_000_000)
        {
            salida.AddRange(a[ini..finA].Select(l => "-" + l));
            salida.AddRange(b[ini..finB].Select(l => "+" + l));
            return salida;
        }
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[ini + i] == b[ini + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[ini + x] == b[ini + y]) { x++; y++; }
            else if (y >= m || (x < n && lcs[x + 1, y] >= lcs[x, y + 1])) salida.Add("-" + a[ini + x++]);
            else salida.Add("+" + b[ini + y++]);
        }
        return salida;
    }
}

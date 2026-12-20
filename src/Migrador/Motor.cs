using System.Text.RegularExpressions;

namespace Migrador;

public sealed record Medicion(List<ErrorDeCompilacion> Errores, List<ResultadoTest> Resultados, List<string> FallanBase)
{
    /// <summary>
    /// Fallos para comparar vueltas: compilar sin errores siempre es mejor que cualquier número de errores de compilación,
    /// así que en fase de compilación se cuenta 1.000.000 + errores y en fase de tests, los tests del punto de partida que no pasan.
    /// </summary>
    public long Fallos => Errores.Count > 0 ? 1_000_000L + Errores.Count : FallanBase.Count;
    public string Describir() => Errores.Count > 0 ? $"{Errores.Count} errores de compilación" : $"compila, {FallanBase.Count} tests del punto de partida no pasan";
}

public sealed record Ronda(int Vuelta, string Fase, List<string> Ficheros)
{
    public bool Deshecha { get; set; }
}

/// <summary>
/// El bucle compilar → corregir → compilar y después tests → corregir. Es el de las mediciones de la fase 1, sin cambios en
/// cómo corrige el modelo. Lo nuevo son los enganches: AlMejorar (un commit cada vez que bajan los fallos) y la guardia
/// de tests en cada vuelta (si una vuelta desactiva tests o quita asserts, se deshace).
/// </summary>
public sealed class Motor(Corrector corrector, string raiz, IReadOnlyList<string> proyectos, IReadOnlyList<string> tests,
    IReadOnlySet<string> baseTests, string carpetaSalida, Action<string> log)
{
    public const int MaxSinAvance = 5;
    public Action<string>? AlMejorar { get; init; }
    public Func<List<string>>? ProblemasDeGuardia { get; init; }
    public Func<bool>? PresupuestoAgotado { get; init; }
    public Func<decimal>? Coste { get; init; }

    public string Estado { get; private set; } = "sin terminar";
    public List<object> Historial { get; } = [];
    public List<Ronda> Rondas { get; } = [];
    public long MejorFallos { get; private set; } = long.MaxValue;
    public Medicion? Ultima { get; private set; }
    public int Vueltas { get; private set; }

    public bool Exito => Estado is "compila y pasan los tests" or "compila";

    // Un nombre pasa si alguno de sus casos pasa y ninguno falla (con NombreCanonico, varios casos de una Theory pueden compartir nombre).
    public static HashSet<string> Pasan(List<ResultadoTest> rs)
    {
        var pasan = rs.Where(r => r.Resultado == "Passed").Select(r => r.Nombre).ToHashSet();
        pasan.ExceptWith(rs.Where(r => r.Resultado == "Failed").Select(r => r.Nombre));
        return pasan;
    }

    public List<ErrorDeCompilacion> Compilar()
    {
        var errores = new List<ErrorDeCompilacion>();
        foreach (var p in proyectos.Where(p => !tests.Contains(p)).Concat(tests))
        {
            var (_, e, salida) = Compilador.Compilar(p);
            errores.AddRange(e.Where(x => !errores.Contains(x)));
            if (e.Count == 0 && salida.Contains("error")) log($"  aviso: salida con 'error' sin errores reconocidos en {Path.GetFileName(p)}");
        }
        return errores;
    }

    public Medicion Probar(List<ErrorDeCompilacion> errores)
    {
        var resultados = new List<ResultadoTest>();
        foreach (var t in tests)
            resultados.AddRange(Compilador.Probar(t, Path.Combine(carpetaSalida, "trx", Path.GetFileNameWithoutExtension(t))).Resultados);
        var pasan = Pasan(resultados);
        var fallanBase = baseTests.Count > 0 ? baseTests.Where(n => !pasan.Contains(n)).ToList() : resultados.Where(r => r.Resultado == "Failed").Select(r => r.Nombre).ToList();
        return Ultima = new(errores, resultados, fallanBase);
    }

    /// <summary>Compila y, si compila y hay tests, los ejecuta. Para medir el estado final.</summary>
    public Medicion Medir()
    {
        var errores = Compilar();
        return errores.Count > 0 || tests.Count == 0 ? Ultima = new(errores, [], []) : Probar(errores);
    }

    int sinAvance;
    bool SinAvance(Medicion m, int vuelta)
    {
        if (m.Fallos < MejorFallos)
        {
            var antes = MejorFallos;
            MejorFallos = m.Fallos;
            sinAvance = 0;
            if (antes != long.MaxValue) AlMejorar?.Invoke($"Vuelta {vuelta}: {m.Describir()}");
            return false;
        }
        sinAvance++;
        log($"  sin avance: {sinAvance} de {MaxSinAvance} (fallos {m.Fallos}, mejor {MejorFallos})");
        return sinAvance >= MaxSinAvance;
    }

    /// <summary>¿Es esta medición mejor que la mejor vista? Para decidir qué hacer con la última vuelta, que no se ha medido.</summary>
    public bool Mejora(Medicion m) => m.Fallos < MejorFallos;

    public async Task Ejecutar(int maxIteraciones)
    {
        int? fallanAntes = null; // tests del punto de partida que fallaban en la última ronda de tests aceptada
        for (var it = 1; it <= maxIteraciones; it++)
        {
            if (PresupuestoAgotado?.Invoke() == true) { Estado = "presupuesto agotado"; break; }
            Vueltas = it;
            var errores = Compilar();
            log($"[{it}] compilación: {errores.Count} errores distintos, coste {Coste?.Invoke() ?? 0:0.000} $");
            int aplicadas;
            if (errores.Count > 0)
            {
                Ultima = new(errores, [], []);
                // Bajadas de versión de un paquete (NU1605): se arreglan sin modelo y se vuelve a compilar.
                var bajadas = Convertidor.ArreglarBajadas(errores.Where(e => e.Codigo == "NU1605").Select(e => e.Mensaje), proyectos);
                if (bajadas.Count > 0)
                {
                    foreach (var b in bajadas) log("  " + b);
                    Historial.Add(new { iteracion = it, fase = "regla", cambios = bajadas });
                    if (it == maxIteraciones) Estado = "iteraciones agotadas";
                    continue;
                }
                if (SinAvance(Ultima, it)) { Estado = $"sin avance en {MaxSinAvance} iteraciones"; break; }
                var ficheros = errores.Where(e => e.Fichero is not null).GroupBy(e => e.Fichero!).OrderByDescending(g => g.Count()).Select(g => g.Key)
                    .Concat(proyectos).ToList();
                var antesGuardia = ProblemasDeGuardia?.Invoke() ?? [];
                aplicadas = await corrector.CorregirAsync("Errores de compilación", errores.Select(e => Rel(e.ToString())).ToList(), ficheros);
                Historial.Add(new { iteracion = it, fase = "compilar", errores = errores.Count, aplicadas });
                Registrar(it, "errores de compilación", antesGuardia);
            }
            else
            {
                if (tests.Count == 0) { Ultima = new(errores, [], []); Estado = "compila"; break; }
                var m = Probar(errores);
                log($"[{it}] tests: {Pasan(m.Resultados).Count} pasan, {m.FallanBase.Count} de la base no pasan");
                if (m.Resultados.Count > 0 && m.FallanBase.Count == 0) { Estado = "compila y pasan los tests"; break; }
                if (SinAvance(m, it)) { Estado = $"sin avance en {MaxSinAvance} iteraciones"; break; }
                // Si la ronda anterior de tests empeoró el resultado, se deshace y se vuelve a probar desde el estado anterior.
                if (fallanAntes is int antes && m.FallanBase.Count > antes)
                {
                    corrector.Deshacer($"con ellas fallaban {m.FallanBase.Count} tests de la base en vez de {antes}");
                    if (Rondas.Count > 0) Rondas[^1].Deshecha = true;
                    Historial.Add(new { iteracion = it, fase = "deshacer", fallos = m.FallanBase.Count, antes });
                    // fallanAntes se queda igual: el código vuelve a estar como cuando fallaban "antes" tests.
                    if (it == maxIteraciones) Estado = "iteraciones agotadas";
                    continue;
                }
                fallanAntes = m.FallanBase.Count;
                var fallos = m.Resultados.Where(r => r.Resultado != "Passed" && (baseTests.Count == 0 || baseTests.Contains(r.Nombre))).ToList();
                if (fallos.Count == 0) { Estado = "faltan tests de la base sin ejecutar"; log("  tests de la base que no aparecen: " + string.Join(", ", m.FallanBase.Take(10))); break; }
                // Los ficheros que salen en las pilas, primero los de la biblioteca.
                var ficheros = fallos.SelectMany(f => Regex.Matches((f.Mensaje ?? "") + "\n" + (f.Pila ?? ""), @" in (?<f>[A-Za-z]:\\[^\r\n]+?\.cs):line").Select(x => x.Groups["f"].Value))
                    .Where(f => f.StartsWith(raiz, StringComparison.OrdinalIgnoreCase)).GroupBy(f => f).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
                // Si un test falla sin pasar por código del repo (p. ej. compara el valor devuelto), la pila no cita ningún fichero:
                // enseñamos el fichero del test, que se llama como su clase.
                foreach (var f in fallos.Where(f => !Regex.IsMatch((f.Mensaje ?? "") + (f.Pila ?? ""), @" in [A-Za-z]:\\[^\r\n]+?\.cs:line")))
                {
                    var partes = f.Nombre.Split('(')[0].Split('.');
                    if (partes.Length < 2) continue;
                    var clase = partes[^2];
                    var encontrado = tests.SelectMany(t => Directory.EnumerateFiles(Path.GetDirectoryName(t)!, clase + ".cs", SearchOption.AllDirectories)).FirstOrDefault();
                    if (encontrado is not null && !ficheros.Contains(encontrado, StringComparer.OrdinalIgnoreCase)) ficheros.Add(encontrado);
                }
                var problemas = fallos.Take(30).Select(f => $"TEST {f.Nombre}: {f.Resultado}\n{Recortar(f.Mensaje, 1500)}\n{Recortar(f.Pila, 1500)}").ToList();
                var antesGuardia = ProblemasDeGuardia?.Invoke() ?? [];
                aplicadas = await corrector.CorregirAsync("Tests que pasaban en .NET Framework y ahora fallan", problemas, ficheros);
                Historial.Add(new { iteracion = it, fase = "tests", fallos = fallos.Count, aplicadas });
                Registrar(it, "tests que fallaban", antesGuardia);
            }
            if (it == maxIteraciones) Estado = "iteraciones agotadas";
        }
    }

    /// <summary>Apunta qué ficheros tocó la vuelta y, si la guardia de tests salta por algo nuevo, la deshace.</summary>
    void Registrar(int vuelta, string fase, List<string> antesGuardia)
    {
        var ronda = new Ronda(vuelta, fase, corrector.EditadosEnLaRonda.Select(Rel).ToList());
        Rondas.Add(ronda);
        if (ProblemasDeGuardia is null || ronda.Ficheros.Count == 0) return;
        var nuevos = ProblemasDeGuardia().Except(antesGuardia).ToList();
        if (nuevos.Count == 0) return;
        corrector.Deshacer("la guardia de tests ha saltado (" + string.Join("; ", nuevos) + "): no se pueden desactivar tests ni quitar asserts");
        ronda.Deshecha = true;
        Historial.Add(new { iteracion = vuelta, fase = "guardia", problemas = nuevos });
    }

    string Rel(string s) => s.Replace(raiz + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
    static string Recortar(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n] + "…";
}

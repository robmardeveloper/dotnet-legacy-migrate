using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.AI;
using OpenAI;
using Migrador;

const string Uso = """
    Usage: dotnet legacy-migrate <.sln or .csproj> [more .sln or .csproj] [options]

      --target net10.0     target framework
      --model claude       claude (Claude Sonnet 5.5, needs ANTHROPIC_API_KEY) or local (qwen3-coder 30B on Ollama)
      --max-cost 3         spending cap in dollars
      --max-turns 20       cap on turns of the build → fix → test loop
      --baseline f.txt     tests that pass on .NET Framework, one per line (otherwise they are computed with Visual Studio)
      --dry-run            only checks git, the projects, what is left out and the baseline. Changes nothing.

    Works on a new branch (migrate/<target>) with one commit per turn that improves,
    and leaves the report in MIGRATION-REPORT.md.
    """;

Console.OutputEncoding = System.Text.Encoding.UTF8;
// Números con punto decimal en la consola y el informe, sea cual sea el idioma del equipo.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var reloj = Stopwatch.StartNew();
var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

// Modo interno para comparar la guardia en C# con la de Python sobre ejecuciones guardadas:
// legacy-migrate guard <repo> <carpetas;de;tests> <tests-base.txt> <informe.json>
if (args.Length == 5 && args[0] == "guard")
{
    var g = new Git(Path.GetFullPath(args[1]));
    var baseG = File.ReadAllLines(args[3]).Where(l => l.Trim() != "").Select(l => Compilador.NombreCanonico(l.Trim())).ToHashSet();
    var pasanG = JsonDocument.Parse(File.ReadAllText(args[4])).RootElement.GetProperty("pasanNombres").EnumerateArray().Select(e => e.GetString()!).ToHashSet();
    Console.WriteLine(JsonSerializer.Serialize(Guardia.Revisar(g, "HEAD", args[2].Split(';'), baseG, pasanG), json));
    return 0;
}

var rutas = args.Where(a => !a.StartsWith("--")).ToList();
var opciones = new Dictionary<string, string>();
for (var i = 0; i < args.Length; i++)
    if (args[i].StartsWith("--"))
    {
        if (args[i] is "--dry-run" or "--help") { opciones[args[i][2..]] = "sí"; continue; }
        if (i + 1 >= args.Length) return Parar($"missing value for {args[i]}");
        opciones[args[i][2..]] = args[++i];
        rutas.Remove(args[i]);
    }
if (rutas.Count == 0 || opciones.ContainsKey("help")) { Console.WriteLine(Uso); return rutas.Count == 0 ? 2 : 0; }
var conocidas = new[] { "target", "model", "max-cost", "max-turns", "baseline", "dry-run" };
if (opciones.Keys.FirstOrDefault(k => !conocidas.Contains(k)) is string rara) return Parar($"unknown option --{rara}\n\n{Uso}");

var destino = opciones.GetValueOrDefault("target", "net10.0");
var modelo = opciones.GetValueOrDefault("model", "claude") switch
{
    "claude" => "claude:claude-sonnet-5-5",
    "local" => "ollama:qwen3-coder:30b",
    var m when m.StartsWith("claude:") || m.StartsWith("ollama:") => m,
    var m => null,
};
if (modelo is null) return Parar("--model must be claude or local");
if (!int.TryParse(opciones.GetValueOrDefault("max-turns", "20"), out var maxVueltas) || maxVueltas < 1) return Parar("--max-turns must be a number greater than 0");
if (!decimal.TryParse(opciones.GetValueOrDefault("max-cost", "3"), NumberStyles.Number, CultureInfo.InvariantCulture, out var presupuesto)) return Parar("--max-cost must be a number, with a dot for decimals");
var soloComprobar = opciones.ContainsKey("dry-run");

// Precios por millón de tokens (entrada, salida), de la documentación de Anthropic. El modelo local cuesta 0.
(decimal Entrada, decimal Salida)? precio = modelo switch
{
    "claude:claude-sonnet-5-5" => (2m, 10m),
    "claude:claude-opus-5-5" => (4m, 20m),
    _ when modelo.StartsWith("claude:") => null,
    _ => (0m, 0m),
};
if (precio is null) return Parar($"I don't know the price of {modelo}, so I couldn't respect --max-cost");
var clave = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
if (modelo.StartsWith("claude:") && string.IsNullOrWhiteSpace(clave) && !soloComprobar)
    return Parar("the ANTHROPIC_API_KEY environment variable with your Anthropic API key is missing (or use --model local)");

// 1. Git: el repositorio tiene que estar en git y sin cambios pendientes. Nunca se trabaja sobre código sin copia.
foreach (var r in rutas)
    if (!File.Exists(r) || !(r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || r.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        return Parar($"{r} is not an existing .sln or .csproj");
var raiz = Git.BuscarRaiz(Path.GetDirectoryName(Path.GetFullPath(rutas[0]))!);
if (raiz is null) return Parar("the folder is not in a git repository. Commit first: the tool only works on code that can be recovered.");
var git = new Git(raiz);
if (git.Intentar("rev-parse", "--verify", "-q", "HEAD").Code != 0) return Parar("the repository has no commits yet");
var pendientes = git.CambiosPendientes();
if (pendientes.Count > 0)
    return Parar("there are uncommitted changes. Commit or discard them before migrating:\n  " + string.Join("\n  ", pendientes.Take(10)));
var rama = $"migrate/{destino}";
if (git.ExisteRama(rama)) return Parar($"branch {rama} already exists. Delete or rename it to start over.");
var commitBase = git.Head();
var ramaOrigen = git.Rama();

// La carpeta de trabajo se crea cuando ya se sabe que se puede seguir; hasta entonces el registro se guarda en memoria.
var carpeta = Path.Combine(Path.GetTempPath(), "legacy-migrate", $"{Path.GetFileName(raiz)}-{DateTime.Now:yyyyMMdd-HHmmss}");
StreamWriter? logWriter = null;
var pendientesLog = new List<string>();
void Log(string s) { Console.WriteLine(s); if (logWriter is null) pendientesLog.Add(s); else logWriter.WriteLine(s); }
Log($"Repository: {raiz} (commit {commitBase[..10]}{(ramaOrigen is null ? "" : ", branch " + ramaOrigen)})");

// 2. Proyectos: los que se pasan (un .sln aporta todos los suyos) y los que referencian. Lo que queda fuera de esta versión se para o se excluye.
var pedidos = rutas.SelectMany(r => r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ? Proyectos.DeSolucion(r) : [Path.GetFullPath(r)]).ToList();
var fuera = pedidos.Select(p => (p, motivo: Proyectos.MotivoFuera(p))).Where(x => x.motivo is not null).ToDictionary(x => x.p, x => x.motivo!, StringComparer.OrdinalIgnoreCase);
var excluidos = new List<string>();
// De un .sln se dejan fuera las aplicaciones que no puede migrar y lo que depende de ellas.
// Si se ha pedido un proyecto concreto que está fuera, se para.
var pedidosDirectos = rutas.Where(r => !r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
if (fuera.Keys.FirstOrDefault(pedidosDirectos.Contains) is string directo)
    return Parar($"{Rel(directo)} is out of scope for this version: {fuera[directo]}. It only migrates class libraries, console apps and tests.");
foreach (var (p, motivo) in fuera) excluidos.Add($"{Rel(p)}: {motivo}");
pedidos = pedidos.Where(p => !fuera.ContainsKey(p)).ToList();
foreach (var p in pedidos.ToList())
    if (!pedidosDirectos.Contains(p) && Proyectos.ConReferencias([p]).FirstOrDefault(r => Proyectos.MotivoFuera(r) is not null) is string dep)
    {
        excluidos.Add($"{Rel(p)}: depends on {Rel(dep)}, which is left out");
        pedidos.Remove(p);
    }
var proyectos = Proyectos.ConReferencias(pedidos);
foreach (var p in proyectos)
    if (Proyectos.MotivoFuera(p) is string motivo)
        return Parar($"{Rel(p)} is out of scope for this version ({motivo}) and a project being migrated needs it. This version migrates class libraries, console apps and tests.");
if (proyectos.Count == 0) return Parar("there are no projects to migrate");
var tests = proyectos.Where(Proyectos.EsDeTests).ToList();
Log($"Projects ({proyectos.Count}): {string.Join(", ", proyectos.Select(Rel))}");
Log($"Test projects ({tests.Count}): {(tests.Count == 0 ? "none: it will only check that it builds" : string.Join(", ", tests.Select(Rel)))}");
foreach (var e in excluidos) Log("Left out: " + e);

Directory.CreateDirectory(carpeta);
logWriter = new StreamWriter(Path.Combine(carpeta, "migration.log"), append: false) { AutoFlush = true };
foreach (var l in pendientesLog) logWriter.WriteLine(l);
Log($"Work folder (log, technical report and model requests): {carpeta}");

// 3. Punto de partida: los tests que pasan en .NET Framework, de --baseline o calculados con Visual Studio.
HashSet<string> baseTests = [];
string origenPartida;
if (opciones.TryGetValue("baseline", out var ficheroBase))
{
    if (!File.Exists(ficheroBase)) return Parar($"{ficheroBase} does not exist");
    baseTests = File.ReadAllLines(ficheroBase).Where(l => l.Trim() != "").Select(l => Compilador.NombreCanonico(l.Trim())).ToHashSet();
    origenPartida = $"list given with --baseline ({baseTests.Count} tests)";
}
else if (tests.Count > 0)
{
    Log("Computing the baseline on .NET Framework 4.8 (in a separate copy, the repository is not touched)...");
    var r = PuntoDePartida.Calcular(git, commitBase, proyectos, tests, carpeta, Log);
    if (r.Pasan is null)
        return Parar($"I couldn't work out which tests pass on .NET Framework: {r.Explicacion}\n\n" +
            "Run the tests on .NET Framework your own way and give me the ones that pass, one per line, with --baseline tests.txt " +
            "(full name: Namespace.Class.Method, as Visual Studio shows it).");
    baseTests = r.Pasan.Select(Compilador.NombreCanonico).ToHashSet();
    origenPartida = $"computed with Visual Studio, {baseTests.Count} tests pass on .NET Framework 4.8";
    File.WriteAllLines(Path.Combine(carpeta, "tests-base.txt"), baseTests.Order(StringComparer.Ordinal));
}
else origenPartida = "no test projects";
Log($"Baseline: {origenPartida}");
if (tests.Count > 0 && baseTests.Count == 0) return Parar("no test passes on .NET Framework: without a baseline the migration cannot be checked");
if (soloComprobar) { Log("Check finished (--dry-run): nothing was changed."); return 0; }

// 4. Rama nueva y conversión sin modelo, en un commit.
git.Ejecutar("checkout", "-q", "-b", rama);
Log($"Branch {rama} created from {commitBase[..10]}");
var sinSeguimiento = git.SinSeguimiento();
var conversion = new List<string>();
var motivos = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
void Motivo(string fichero, string m) { if (!motivos.TryGetValue(fichero, out var l)) motivos[fichero] = l = []; l.Add(m); }
foreach (var p in proyectos)
    if (Convertidor.EsAntiguo(p) || !File.ReadAllText(p).Contains($"<TargetFramework>{destino}</TargetFramework>"))
    {
        var cambios = Convertidor.Convertir(p, destino, Log, guardarOriginales: false);
        conversion.AddRange(cambios.Select(c => c.StartsWith(Path.GetFileName(p) + ": ") ? c : $"{Path.GetFileName(p)}: {c}"));
        Motivo(Rel(p).Replace('\\', '/'), string.Join(", ", cambios.Select(c => c.Replace(Path.GetFileName(p) + ": ", ""))));
        Motivo(Rel(Path.Combine(Path.GetDirectoryName(p)!, "packages.config")).Replace('\\', '/'), "packages move into the .csproj as PackageReference");
    }
git.Commit($"Conversion to {destino} without the model: SDK format, packages and test framework\n\n" + string.Join("\n", conversion.Select(c => "- " + c)), sinSeguimiento);

// 5. El bucle con el modelo.
var (chat, temperatura) = CrearCliente(modelo, clave);
// El modelo local trabaja con 32k de contexto: prompts más cortos y salida limitada para que no se trunque.
var corrector = modelo.StartsWith("ollama:")
    ? new Corrector(chat, raiz, Log, temperatura, maxProblemas: 20, maxCaracteres: 24_000, maxSalida: 4096)
    : new Corrector(chat, raiz, Log, temperatura);
corrector.CarpetaRespuestas = Path.Combine(carpeta, "respuestas");
decimal Coste() => (corrector.TokensEntrada * precio.Value.Entrada + corrector.TokensSalida * precio.Value.Salida) / 1_000_000m;
var carpetasTests = tests.Select(t => Rel(Path.GetDirectoryName(t)!).Replace('\\', '/')).Select(c => c == "" ? "." : c).Distinct().ToList();
var motor = new Motor(corrector, raiz, proyectos, tests, baseTests, carpeta, Log)
{
    Coste = Coste,
    PresupuestoAgotado = () => precio.Value.Entrada > 0 && Coste() >= presupuesto,
    ProblemasDeGuardia = carpetasTests.Count == 0 ? null : () => Guardia.Problemas(git, commitBase, carpetasTests),
    AlMejorar = m => { if (git.Commit(m, sinSeguimiento)) Log($"  commit: {m}"); },
};
Log($"Migrating to {destino} with {modelo}, up to {maxVueltas} turns and {presupuesto} $");
await motor.Ejecutar(maxVueltas);

// 6. Estado final: lo que se guarda en la rama tiene que estar medido.
Medicion final;
if (motor.Exito)
{
    final = motor.Ultima!;
    git.Commit($"Final turn: {(tests.Count == 0 ? "builds" : "builds and every baseline test passes")}", sinSeguimiento);
}
else
{
    // La última vuelta no se ha medido o no mejoró: se mide y se guarda solo si mejora. Si no, se vuelve al último commit
    // y lo descartado queda como parche en la carpeta de trabajo.
    final = motor.Medir();
    if (motor.Mejora(final)) git.Commit($"Last turn: {final.Describir()}", sinSeguimiento);
    else if (git.CambiosPendientes().Count > 0)
    {
        File.WriteAllText(Path.Combine(carpeta, "discarded.patch"), git.Ejecutar("diff"));
        git.VolverAlUltimoCommit(sinSeguimiento);
        Log("  the last turn did not improve: back to the last commit (the discarded change is in discarded.patch)");
        final = motor.Medir();
    }
}

// 7. Guardia de tests e informe.
var pasan = Motor.Pasan(final.Resultados);
var guardia = Guardia.Revisar(git, commitBase, carpetasTests.Count == 0 ? ["."] : carpetasTests, baseTests, pasan);
foreach (var ronda in motor.Rondas.Where(r => !r.Deshecha))
    foreach (var f in ronda.Ficheros) Motivo(f.Replace('\\', '/'), $"turn {ronda.Vuelta} ({ronda.Fase})");
var ficheros = git.Ejecutar("diff", "--name-status", "--no-renames", commitBase, "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToList();
var commits = git.Ejecutar("log", "--format=%h %s", "--reverse", $"{commitBase}..HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
var estado = motor.Estado;
var datos = new DatosInforme(commitBase, ramaOrigen, destino, Nombre(modelo), estado, origenPartida, baseTests, final, guardia, ficheros, motivos,
    commits, corrector.Notas, excluidos, motor.Vueltas, corrector.Llamadas, corrector.TokensEntrada, corrector.TokensSalida, Coste(), reloj.Elapsed);
File.WriteAllText(Path.Combine(raiz, "MIGRATION-REPORT.md"), Informe.Markdown(datos));
git.Commit("Migration report (MIGRATION-REPORT.md)", sinSeguimiento);

var tecnico = new
{
    raiz, modelo, destino, estado, commitBase, rama,
    minutos = Math.Round(reloj.Elapsed.TotalMinutes, 1),
    llamadas = corrector.Llamadas, tokensEntrada = corrector.TokensEntrada, tokensSalida = corrector.TokensSalida,
    costeDolares = Math.Round(Coste(), 3),
    conversion, historial = motor.Historial,
    tests = new { total = final.Resultados.Count, pasan = final.Resultados.Count(r => r.Resultado == "Passed"), baseTotal = baseTests.Count },
    pasanNombres = pasan.Order(StringComparer.Ordinal).ToList(),
    guardia,
};
File.WriteAllText(Path.Combine(carpeta, "report.json"), JsonSerializer.Serialize(tecnico, json));
Log($"Result: {estado}. Test guard: {guardia.Veredicto} ({guardia.BasePasanDespues} of {guardia.TestsBase} tests). " +
    $"{corrector.Llamadas} calls, {Coste():0.000} $, {reloj.Elapsed.TotalMinutes:0.0} min.");
Log($"Branch {rama} with the report in MIGRATION-REPORT.md. To go back: git checkout {ramaOrigen ?? commitBase[..10]}");
return motor.Exito && guardia.Veredicto != "not clean" ? 0 : 1;

string Rel(string s) { var r = Path.GetRelativePath(raiz, s); return r == "." ? "" : r; }

static int Parar(string motivo)
{
    Console.Error.WriteLine("Cannot continue: " + motivo);
    return 2;
}

static string Nombre(string modelo) => modelo switch
{
    "claude:claude-sonnet-5-5" => "Claude Sonnet 5.5",
    "ollama:qwen3-coder:30b" => "qwen3-coder 30B, local (Ollama)",
    _ => modelo,
};

static (IChatClient, float?) CrearCliente(string modelo, string? clave)
{
    if (modelo.StartsWith("claude:"))
    {
        var cliente = new AnthropicClient { ApiKey = clave!.Trim() };
        return (cliente.AsIChatClient(modelo["claude:".Length..], 32_000), null);
    }
    var opciones = new OpenAIClientOptions { Endpoint = new Uri("http://127.0.0.1:11434/v1"), NetworkTimeout = TimeSpan.FromMinutes(30) };
    var chat = new OpenAI.Chat.ChatClient(modelo["ollama:".Length..], new ApiKeyCredential("ollama"), opciones);
    return (chat.AsIChatClient(), 0f);
}

using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.AI;
using OpenAI;
using Migrador;

const string Uso = """
    Uso: dotnet legacy-migrate <.sln o .csproj> [más .sln o .csproj] [opciones]

      --target net10.0     marco de destino
      --model claude       claude (Claude Sonnet 5.5, necesita ANTHROPIC_API_KEY) o local (qwen3-coder 30B en Ollama)
      --max-cost 3         tope de gasto en dólares
      --max-turns 20       tope de vueltas del bucle compilar → corregir → probar
      --baseline f.txt     tests que pasan en .NET Framework, uno por línea (si no, se calculan con Visual Studio)
      --dry-run            solo comprueba: git, proyectos, lo que queda fuera y el punto de partida. No cambia nada.

    Trabaja en una rama nueva (migrate/<destino>) con un commit por cada vuelta que mejora,
    y deja el informe en MIGRATION-REPORT.md.
    """;

Console.OutputEncoding = System.Text.Encoding.UTF8;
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
        if (i + 1 >= args.Length) return Parar($"falta el valor de {args[i]}");
        opciones[args[i][2..]] = args[++i];
        rutas.Remove(args[i]);
    }
if (rutas.Count == 0 || opciones.ContainsKey("help")) { Console.WriteLine(Uso); return rutas.Count == 0 ? 2 : 0; }
var conocidas = new[] { "target", "model", "max-cost", "max-turns", "baseline", "dry-run" };
if (opciones.Keys.FirstOrDefault(k => !conocidas.Contains(k)) is string rara) return Parar($"no conozco la opción --{rara}\n\n{Uso}");

var destino = opciones.GetValueOrDefault("target", "net10.0");
var modelo = opciones.GetValueOrDefault("model", "claude") switch
{
    "claude" => "claude:claude-sonnet-5-5",
    "local" => "ollama:qwen3-coder:30b",
    var m when m.StartsWith("claude:") || m.StartsWith("ollama:") => m,
    var m => null,
};
if (modelo is null) return Parar("--model tiene que ser claude o local");
if (!int.TryParse(opciones.GetValueOrDefault("max-turns", "20"), out var maxVueltas) || maxVueltas < 1) return Parar("--max-turns tiene que ser un número mayor que 0");
if (!decimal.TryParse(opciones.GetValueOrDefault("max-cost", "3"), NumberStyles.Number, CultureInfo.InvariantCulture, out var presupuesto)) return Parar("--max-cost tiene que ser un número, con punto para los decimales");
var soloComprobar = opciones.ContainsKey("dry-run");

// Precios por millón de tokens (entrada, salida), de la documentación de Anthropic. El modelo local cuesta 0.
(decimal Entrada, decimal Salida)? precio = modelo switch
{
    "claude:claude-sonnet-5-5" => (2m, 10m),
    "claude:claude-opus-5-5" => (4m, 20m),
    _ when modelo.StartsWith("claude:") => null,
    _ => (0m, 0m),
};
if (precio is null) return Parar($"no tengo el precio de {modelo}, así que no podría respetar --max-cost");
var clave = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
if (modelo.StartsWith("claude:") && string.IsNullOrWhiteSpace(clave) && !soloComprobar)
    return Parar("falta la variable de entorno ANTHROPIC_API_KEY con tu clave de la API de Anthropic (o usa --model local)");

// 1. Git: el repositorio tiene que estar en git y sin cambios pendientes. Nunca se trabaja sobre código sin copia.
foreach (var r in rutas)
    if (!File.Exists(r) || !(r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || r.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        return Parar($"{r} no es un .sln ni un .csproj que exista");
var raiz = Git.BuscarRaiz(Path.GetDirectoryName(Path.GetFullPath(rutas[0]))!);
if (raiz is null) return Parar("la carpeta no está en un repositorio de git. Haz un commit primero: la herramienta solo trabaja sobre código que se puede recuperar.");
var git = new Git(raiz);
if (git.Intentar("rev-parse", "--verify", "-q", "HEAD").Code != 0) return Parar("el repositorio no tiene ningún commit todavía");
var pendientes = git.CambiosPendientes();
if (pendientes.Count > 0)
    return Parar("hay cambios sin guardar en un commit. Guárdalos o descártalos antes de migrar:\n  " + string.Join("\n  ", pendientes.Take(10)));
var rama = $"migrate/{destino}";
if (git.ExisteRama(rama)) return Parar($"ya existe la rama {rama}. Bórrala o cámbiale el nombre si quieres empezar de nuevo.");
var commitBase = git.Head();
var ramaOrigen = git.Rama();

// La carpeta de trabajo se crea cuando ya se sabe que se puede seguir; hasta entonces el registro se guarda en memoria.
var carpeta = Path.Combine(Path.GetTempPath(), "legacy-migrate", $"{Path.GetFileName(raiz)}-{DateTime.Now:yyyyMMdd-HHmmss}");
StreamWriter? logWriter = null;
var pendientesLog = new List<string>();
void Log(string s) { Console.WriteLine(s); if (logWriter is null) pendientesLog.Add(s); else logWriter.WriteLine(s); }
Log($"Repositorio: {raiz} (commit {commitBase[..10]}{(ramaOrigen is null ? "" : ", rama " + ramaOrigen)})");

// 2. Proyectos: los que se pasan (un .sln aporta todos los suyos) y los que referencian. Lo que queda fuera de esta versión se para o se excluye.
var pedidos = rutas.SelectMany(r => r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ? Proyectos.DeSolucion(r) : [Path.GetFullPath(r)]).ToList();
var fuera = pedidos.Select(p => (p, motivo: Proyectos.MotivoFuera(p))).Where(x => x.motivo is not null).ToDictionary(x => x.p, x => x.motivo!, StringComparer.OrdinalIgnoreCase);
var excluidos = new List<string>();
// De un .sln se dejan fuera las aplicaciones que no puede migrar y lo que depende de ellas.
// Si se ha pedido un proyecto concreto que está fuera, se para.
var pedidosDirectos = rutas.Where(r => !r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
if (fuera.Keys.FirstOrDefault(pedidosDirectos.Contains) is string directo)
    return Parar($"{Rel(directo)} queda fuera de esta versión: {fuera[directo]}. Migra solo bibliotecas de clases, consola y tests.");
foreach (var (p, motivo) in fuera) excluidos.Add($"{Rel(p)}: {motivo}");
pedidos = pedidos.Where(p => !fuera.ContainsKey(p)).ToList();
foreach (var p in pedidos.ToList())
    if (!pedidosDirectos.Contains(p) && Proyectos.ConReferencias([p]).FirstOrDefault(r => Proyectos.MotivoFuera(r) is not null) is string dep)
    {
        excluidos.Add($"{Rel(p)}: depende de {Rel(dep)}, que queda fuera");
        pedidos.Remove(p);
    }
var proyectos = Proyectos.ConReferencias(pedidos);
foreach (var p in proyectos)
    if (Proyectos.MotivoFuera(p) is string motivo)
        return Parar($"{Rel(p)} queda fuera de esta versión ({motivo}) y lo necesita otro proyecto que se migra. Esta versión migra bibliotecas de clases, consola y tests.");
if (proyectos.Count == 0) return Parar("no hay ningún proyecto que migrar");
var tests = proyectos.Where(Proyectos.EsDeTests).ToList();
Log($"Proyectos ({proyectos.Count}): {string.Join(", ", proyectos.Select(Rel))}");
Log($"De tests ({tests.Count}): {(tests.Count == 0 ? "ninguno: solo se comprobará que compila" : string.Join(", ", tests.Select(Rel)))}");
foreach (var e in excluidos) Log("Fuera: " + e);

Directory.CreateDirectory(carpeta);
logWriter = new StreamWriter(Path.Combine(carpeta, "migracion.log"), append: false) { AutoFlush = true };
foreach (var l in pendientesLog) logWriter.WriteLine(l);
Log($"Carpeta de trabajo (registro, informe técnico y peticiones al modelo): {carpeta}");

// 3. Punto de partida: los tests que pasan en .NET Framework, de --baseline o calculados con Visual Studio.
HashSet<string> baseTests = [];
string origenPartida;
if (opciones.TryGetValue("baseline", out var ficheroBase))
{
    if (!File.Exists(ficheroBase)) return Parar($"no existe {ficheroBase}");
    baseTests = File.ReadAllLines(ficheroBase).Where(l => l.Trim() != "").Select(l => Compilador.NombreCanonico(l.Trim())).ToHashSet();
    origenPartida = $"lista dada con --baseline ({baseTests.Count} tests)";
}
else if (tests.Count > 0)
{
    Log("Calculando el punto de partida en .NET Framework 4.8 (copia aparte, el repositorio no se toca)...");
    var r = PuntoDePartida.Calcular(git, commitBase, proyectos, tests, carpeta, Log);
    if (r.Pasan is null)
        return Parar($"no he podido calcular qué tests pasan en .NET Framework: {r.Explicacion}\n\n" +
            "Ejecuta los tests en .NET Framework a tu manera y pásame los que pasan, uno por línea, con --baseline tests.txt " +
            "(el nombre completo: Espacio.Clase.Metodo, como sale en Visual Studio).");
    baseTests = r.Pasan.Select(Compilador.NombreCanonico).ToHashSet();
    origenPartida = $"calculado con Visual Studio, {baseTests.Count} tests pasan en .NET Framework 4.8";
    File.WriteAllLines(Path.Combine(carpeta, "tests-base.txt"), baseTests.Order(StringComparer.Ordinal));
}
else origenPartida = "sin proyectos de tests";
Log($"Punto de partida: {origenPartida}");
if (tests.Count > 0 && baseTests.Count == 0) return Parar("ningún test pasa en .NET Framework: sin punto de partida no se puede comprobar la migración");
if (soloComprobar) { Log("Comprobación terminada (--dry-run): no se ha cambiado nada."); return 0; }

// 4. Rama nueva y conversión sin modelo, en un commit.
git.Ejecutar("checkout", "-q", "-b", rama);
Log($"Rama {rama} creada desde {commitBase[..10]}");
var sinSeguimiento = git.SinSeguimiento();
var conversion = new List<string>();
var motivos = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
void Motivo(string fichero, string m) { if (!motivos.TryGetValue(fichero, out var l)) motivos[fichero] = l = []; l.Add(m); }
foreach (var p in proyectos)
    if (Convertidor.EsAntiguo(p) || !File.ReadAllText(p).Contains($"<TargetFramework>{destino}</TargetFramework>"))
    {
        var cambios = Convertidor.Convertir(p, destino, Log, guardarOriginales: false);
        conversion.AddRange(cambios.Select(c => $"{Path.GetFileName(p)}: {c}"));
        Motivo(Rel(p).Replace('\\', '/'), string.Join(", ", cambios.Select(c => c.Replace(Path.GetFileName(p) + ": ", ""))));
        Motivo(Rel(Path.Combine(Path.GetDirectoryName(p)!, "packages.config")).Replace('\\', '/'), "los paquetes pasan al .csproj como PackageReference");
    }
git.Commit($"Conversión sin modelo a {destino}: formato SDK, paquetes y marco de tests\n\n" + string.Join("\n", conversion.Select(c => "- " + c)), sinSeguimiento);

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
Log($"Migrando a {destino} con {modelo}, hasta {maxVueltas} vueltas y {presupuesto} $");
await motor.Ejecutar(maxVueltas);

// 6. Estado final: lo que se guarda en la rama tiene que estar medido.
Medicion final;
if (motor.Exito)
{
    final = motor.Ultima!;
    git.Commit($"Vuelta final: {(tests.Count == 0 ? "compila" : "compila y pasan todos los tests del punto de partida")}", sinSeguimiento);
}
else
{
    // La última vuelta no se ha medido o no mejoró: se mide y se guarda solo si mejora. Si no, se vuelve al último commit
    // y lo descartado queda como parche en la carpeta de trabajo.
    final = motor.Medir();
    if (motor.Mejora(final)) git.Commit($"Última vuelta: {final.Describir()}", sinSeguimiento);
    else if (git.CambiosPendientes().Count > 0)
    {
        File.WriteAllText(Path.Combine(carpeta, "descartado.patch"), git.Ejecutar("diff"));
        git.VolverAlUltimoCommit(sinSeguimiento);
        Log("  la última vuelta no mejoraba: se vuelve al último commit (el cambio descartado está en descartado.patch)");
        final = motor.Medir();
    }
}

// 7. Guardia de tests e informe.
var pasan = Motor.Pasan(final.Resultados);
var guardia = Guardia.Revisar(git, commitBase, carpetasTests.Count == 0 ? ["."] : carpetasTests, baseTests, pasan);
foreach (var ronda in motor.Rondas.Where(r => !r.Deshecha))
    foreach (var f in ronda.Ficheros) Motivo(f.Replace('\\', '/'), $"vuelta {ronda.Vuelta} ({ronda.Fase})");
var ficheros = git.Ejecutar("diff", "--name-status", "--no-renames", commitBase, "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToList();
var commits = git.Ejecutar("log", "--format=%h %s", "--reverse", $"{commitBase}..HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
var estado = motor.Estado;
var datos = new DatosInforme(commitBase, ramaOrigen, destino, Nombre(modelo), estado, origenPartida, baseTests, final, guardia, ficheros, motivos,
    commits, corrector.Notas, excluidos, motor.Vueltas, corrector.Llamadas, corrector.TokensEntrada, corrector.TokensSalida, Coste(), reloj.Elapsed);
File.WriteAllText(Path.Combine(raiz, "MIGRATION-REPORT.md"), Informe.Markdown(datos));
git.Commit("Informe de la migración (MIGRATION-REPORT.md)", sinSeguimiento);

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
File.WriteAllText(Path.Combine(carpeta, "informe.json"), JsonSerializer.Serialize(tecnico, json));
Log($"Resultado: {estado}. Guardia: {guardia.Veredicto} ({guardia.BasePasanDespues} de {guardia.TestsBase} tests). " +
    $"{corrector.Llamadas} llamadas, {Coste():0.000} $, {reloj.Elapsed.TotalMinutes:0.0} min.");
Log($"Rama {rama} con el informe en MIGRATION-REPORT.md. Para volver: git checkout {ramaOrigen ?? commitBase[..10]}");
return motor.Exito && guardia.Veredicto != "no limpio" ? 0 : 1;

string Rel(string s) { var r = Path.GetRelativePath(raiz, s); return r == "." ? "" : r; }

static int Parar(string motivo)
{
    Console.Error.WriteLine("No puedo seguir: " + motivo);
    return 2;
}

static string Nombre(string modelo) => modelo switch
{
    "claude:claude-sonnet-5-5" => "Claude Sonnet 5.5",
    "ollama:qwen3-coder:30b" => "qwen3-coder 30B en local (Ollama)",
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

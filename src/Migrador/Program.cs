using System.ClientModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Microsoft.Extensions.AI;
using OpenAI;
using Migrador;

// Uso: migrador <carpeta del repo> --modelo claude:claude-sonnet-5-5|ollama:qwen2.5-coder:14b
//        [--proyectos a.csproj;b.csproj] [--tests t.csproj] [--base tests-base.txt]
//        [--iteraciones 20] [--presupuesto 3] [--destino net10.0] [--clave fichero] [--informe informe.json]
var opciones = LeerOpciones(args);
var raiz = Path.GetFullPath(args[0]);
var modelo = opciones.GetValueOrDefault("modelo", "ollama:qwen2.5-coder:14b");
var destino = opciones.GetValueOrDefault("destino", "net10.0");
var maxIteraciones = int.Parse(opciones.GetValueOrDefault("iteraciones", "20"));
var presupuesto = decimal.Parse(opciones.GetValueOrDefault("presupuesto", "3"), System.Globalization.CultureInfo.InvariantCulture);
var informePath = Path.GetFullPath(opciones.GetValueOrDefault("informe", Path.Combine(raiz, "migracion-informe.json")));
var logPath = Path.ChangeExtension(informePath, ".log");
var logWriter = new StreamWriter(logPath, append: false) { AutoFlush = true };
void Log(string s) { Console.WriteLine(s); logWriter.WriteLine(s); }

string[] Rutas(string clave) => opciones.TryGetValue(clave, out var v)
    ? v.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => Path.GetFullPath(Path.Combine(raiz, p))).ToArray() : [];
var proyectos = Rutas("proyectos");
if (proyectos.Length == 0)
    proyectos = Directory.GetFiles(raiz, "*.csproj", SearchOption.AllDirectories).Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")).ToArray();
var tests = Rutas("tests");
var baseTests = opciones.TryGetValue("base", out var bt) ? File.ReadAllLines(bt).Where(l => l.Trim() != "").Select(l => Compilador.NombreCanonico(l.Trim())).ToHashSet() : [];

// Precios por millón de tokens (entrada, salida), de la documentación de Anthropic. El modelo local cuesta 0.
(decimal Entrada, decimal Salida) precio = modelo switch
{
    "claude:claude-sonnet-5-5" => (2m, 10m),
    "claude:claude-opus-5-5" => (4m, 20m),
    _ when modelo.StartsWith("claude:") => throw new ArgumentException($"Sin precio conocido para {modelo}"),
    _ => (0m, 0m),
};

var (chat, temperatura) = CrearCliente(modelo, opciones.GetValueOrDefault("clave", @"C:\kit-secrets\api-key.txt"));
// El modelo local trabaja con 32k de contexto: prompts más cortos y salida limitada para que no se trunque.
var corrector = modelo.StartsWith("ollama:")
    ? new Corrector(chat, raiz, Log, temperatura, maxProblemas: 20, maxCaracteres: 24_000, maxSalida: 4096)
    : new Corrector(chat, raiz, Log, temperatura);
// Cada petición y respuesta queda guardada junto al informe, para poder auditar qué hizo el modelo.
corrector.CarpetaRespuestas = Path.Combine(Path.GetDirectoryName(informePath)!, Path.GetFileNameWithoutExtension(informePath) + "-respuestas");
decimal Coste() => (corrector.TokensEntrada * precio.Entrada + corrector.TokensSalida * precio.Salida) / 1_000_000m;

var reloj = Stopwatch.StartNew();
Log($"Migrando {raiz} a {destino} con {modelo}, {maxIteraciones} iteraciones, tope {presupuesto} $");

// 1. Conversión sin modelo: formato SDK, paquetes y marco de destino.
var conversion = new List<string>();
foreach (var p in proyectos)
    if (Convertidor.EsAntiguo(p) || !File.ReadAllText(p).Contains($"<TargetFramework>{destino}</TargetFramework>"))
        conversion.AddRange(Convertidor.Convertir(p, destino, Log).Select(c => $"{Path.GetFileName(p)}: {c}"));

// 2. Bucle compilar → corregir → compilar, y después tests → corregir.
var historial = new List<object>();
var estado = "sin terminar";
var sinAvance = 0;
// Un nombre pasa si alguno de sus casos pasa y ninguno falla (con NombreCanonico, varios casos de una Theory pueden compartir nombre).
static HashSet<string> Pasan(List<ResultadoTest> rs)
{
    var pasan = rs.Where(r => r.Resultado == "Passed").Select(r => r.Nombre).ToHashSet();
    pasan.ExceptWith(rs.Where(r => r.Resultado == "Failed").Select(r => r.Nombre));
    return pasan;
}
// Avance = bajan los fallos. Compilar sin errores siempre es mejor que cualquier número de errores de compilación,
// así que en fase de compilación se cuenta 1.000.000 + errores y en fase de tests, los tests de la base que no pasan.
long mejorFallos = long.MaxValue;
const int MaxSinAvance = 5;
bool SinAvance(long fallos)
{
    if (fallos < mejorFallos) { mejorFallos = fallos; sinAvance = 0; return false; }
    sinAvance++;
    Log($"  sin avance: {sinAvance} de {MaxSinAvance} (fallos {fallos}, mejor {mejorFallos})");
    return sinAvance >= MaxSinAvance;
}
int? fallanAntes = null; // tests de la base que fallaban en la última ronda de tests aceptada
List<ResultadoTest> ultimosTests = [];
for (var it = 1; it <= maxIteraciones; it++)
{
    if (precio.Entrada > 0 && Coste() >= presupuesto) { estado = "presupuesto agotado"; break; }
    var errores = new List<ErrorDeCompilacion>();
    foreach (var p in proyectos.Where(p => !tests.Contains(p)).Concat(tests))
    {
        var (_, e, salida) = Compilador.Compilar(p);
        errores.AddRange(e.Where(x => !errores.Contains(x)));
        if (e.Count == 0 && salida.Contains("error")) Log($"  aviso: salida con 'error' sin errores reconocidos en {Path.GetFileName(p)}");
    }
    Log($"[{it}] compilación: {errores.Count} errores distintos, coste {Coste():0.000} $");
    int aplicadas;
    if (errores.Count > 0)
    {
        // Bajadas de versión de un paquete (NU1605): se arreglan sin modelo y se vuelve a compilar.
        var bajadas = Convertidor.ArreglarBajadas(errores.Where(e => e.Codigo == "NU1605").Select(e => e.Mensaje), proyectos);
        if (bajadas.Count > 0)
        {
            foreach (var b in bajadas) Log("  " + b);
            historial.Add(new { iteracion = it, fase = "regla", cambios = bajadas });
            if (it == maxIteraciones) estado = "iteraciones agotadas";
            continue;
        }
        if (SinAvance(1_000_000L + errores.Count)) { estado = $"sin avance en {MaxSinAvance} iteraciones"; break; }
        var ficheros = errores.Where(e => e.Fichero is not null).GroupBy(e => e.Fichero!).OrderByDescending(g => g.Count()).Select(g => g.Key)
            .Concat(proyectos).ToList();
        aplicadas = await corrector.CorregirAsync("Errores de compilación", errores.Select(e => Rel(e.ToString())).ToList(), ficheros);
        historial.Add(new { iteracion = it, fase = "compilar", errores = errores.Count, aplicadas });
    }
    else
    {
        if (tests.Length == 0) { estado = "compila"; break; }
        var resultados = new List<ResultadoTest>();
        foreach (var t in tests)
            resultados.AddRange(Compilador.Probar(t, Path.Combine(Path.GetDirectoryName(informePath)!, "trx", Path.GetFileNameWithoutExtension(t))).Resultados);
        ultimosTests = resultados;
        var pasan = Pasan(resultados);
        var fallanBase = baseTests.Count > 0 ? baseTests.Where(n => !pasan.Contains(n)).ToList() : resultados.Where(r => r.Resultado == "Failed").Select(r => r.Nombre).ToList();
        Log($"[{it}] tests: {pasan.Count} pasan, {fallanBase.Count} de la base no pasan");
        if (resultados.Count > 0 && fallanBase.Count == 0) { estado = "compila y pasan los tests"; break; }
        if (SinAvance(fallanBase.Count)) { estado = $"sin avance en {MaxSinAvance} iteraciones"; break; }
        // Si la ronda anterior de tests empeoró el resultado, se deshace y se vuelve a probar desde el estado anterior.
        if (fallanAntes is int antes && fallanBase.Count > antes)
        {
            corrector.Deshacer($"con ellas fallaban {fallanBase.Count} tests de la base en vez de {antes}");
            historial.Add(new { iteracion = it, fase = "deshacer", fallos = fallanBase.Count, antes });
            // fallanAntes se queda igual: el código vuelve a estar como cuando fallaban "antes" tests.
            if (it == maxIteraciones) estado = "iteraciones agotadas";
            continue;
        }
        fallanAntes = fallanBase.Count;
        var fallos = resultados.Where(r => r.Resultado != "Passed" && (baseTests.Count == 0 || baseTests.Contains(r.Nombre))).ToList();
        if (fallos.Count == 0) { estado = "faltan tests de la base sin ejecutar"; Log("  tests de la base que no aparecen: " + string.Join(", ", fallanBase.Take(10))); break; }
        // Los ficheros que salen en las pilas, primero los de la biblioteca.
        var ficheros = fallos.SelectMany(f => Regex.Matches((f.Mensaje ?? "") + "\n" + (f.Pila ?? ""), @" in (?<f>[A-Za-z]:\\[^\r\n]+?\.cs):line").Select(m => m.Groups["f"].Value))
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
        aplicadas = await corrector.CorregirAsync("Tests que pasaban en .NET Framework y ahora fallan", problemas, ficheros);
        historial.Add(new { iteracion = it, fase = "tests", fallos = fallos.Count, aplicadas });
    }
    if (it == maxIteraciones) estado = "iteraciones agotadas";
}

var informe = new
{
    raiz, modelo, destino, estado,
    minutos = Math.Round(reloj.Elapsed.TotalMinutes, 1),
    llamadas = corrector.Llamadas, tokensEntrada = corrector.TokensEntrada, tokensSalida = corrector.TokensSalida,
    costeDolares = Math.Round(Coste(), 3),
    conversion, historial,
    tests = new { total = ultimosTests.Count, pasan = ultimosTests.Count(r => r.Resultado == "Passed"), baseTotal = baseTests.Count },
    pasanNombres = Pasan(ultimosTests).Order().ToList(),
};
File.WriteAllText(informePath, JsonSerializer.Serialize(informe, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
Log($"Resultado: {estado}. {corrector.Llamadas} llamadas, {Coste():0.000} $, {reloj.Elapsed.TotalMinutes:0.0} min. Informe: {informePath}");
return estado == "compila y pasan los tests" || estado == "compila" ? 0 : 1;

string Rel(string s) => s.Replace(raiz + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
static string Recortar(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n] + "…";

static Dictionary<string, string> LeerOpciones(string[] a)
{
    var d = new Dictionary<string, string>();
    for (var i = 1; i < a.Length - 1; i++)
        if (a[i].StartsWith("--")) d[a[i][2..]] = a[++i];
    return d;
}

static (IChatClient, float?) CrearCliente(string modelo, string ficheroClave)
{
    if (modelo.StartsWith("claude:"))
    {
        var cliente = new AnthropicClient { ApiKey = File.ReadAllText(ficheroClave).Trim() };
        return (cliente.AsIChatClient(modelo["claude:".Length..], 32_000), null);
    }
    if (modelo.StartsWith("ollama:"))
    {
        var opciones = new OpenAIClientOptions { Endpoint = new Uri("http://127.0.0.1:11434/v1"), NetworkTimeout = TimeSpan.FromMinutes(30) };
        var cliente = new OpenAI.Chat.ChatClient(modelo["ollama:".Length..], new ApiKeyCredential("ollama"), opciones);
        return (cliente.AsIChatClient(), 0f);
    }
    throw new ArgumentException($"Modelo desconocido: {modelo}");
}

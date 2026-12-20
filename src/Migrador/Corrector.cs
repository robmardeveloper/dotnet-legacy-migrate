using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Migrador;

public sealed record Edicion(string Fichero, string Buscar, string Reemplazar);

/// <summary>Pide al modelo ediciones de buscar y reemplazar a partir de los errores, y las aplica dentro de la carpeta raíz.</summary>
public sealed partial class Corrector(IChatClient chat, string raiz, Action<string> log, float? temperatura, int maxProblemas = 60, int maxCaracteres = 60_000, int? maxSalida = null)
{
    public long TokensEntrada { get; private set; }
    public long TokensSalida { get; private set; }
    public int Llamadas { get; private set; }
    readonly List<string> anteriores = [];
    // Ficheros que el modelo intentó editar sin haberlos visto: se los enseñamos en la ronda siguiente.
    readonly Dictionary<string, string> pedidos = new(StringComparer.OrdinalIgnoreCase); // ruta → texto que intentó buscar
    public string? CarpetaRespuestas { get; set; }
    // Copia de cada fichero antes de la primera edición de la última ronda (null si el fichero no existía), para poder deshacerla.
    readonly Dictionary<string, byte[]?> copia = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Los ficheros que ha editado la última ronda.</summary>
    public IReadOnlyCollection<string> EditadosEnLaRonda => copia.Keys;
    /// <summary>Las líneas NOTA: de todas las respuestas, para el informe.</summary>
    public List<string> Notas { get; } = [];

    void Guardar(string ruta)
    {
        if (!copia.ContainsKey(ruta)) copia[ruta] = File.Exists(ruta) ? File.ReadAllBytes(ruta) : null;
    }

    /// <summary>Deshace las ediciones de la última ronda y se lo cuenta al modelo en la siguiente.</summary>
    public void Deshacer(string motivo)
    {
        foreach (var (ruta, bytes) in copia)
            if (bytes is null) File.Delete(ruta); else File.WriteAllBytes(ruta, bytes);
        var ficheros = string.Join(", ", copia.Keys.Select(Rel));
        log($"  deshecha la ronda anterior ({ficheros}): {motivo}");
        anteriores.Clear();
        anteriores.Add($"He deshecho tus ediciones de la ronda anterior en {ficheros} porque {motivo}. Busca otra causa.");
        copia.Clear();
    }

    const string Sistema = """
        Eres un ingeniero .NET que migra bibliotecas de .NET Framework a .NET 8.
        Recibes errores de compilación o de tests y el código afectado. Devuelves SOLO ediciones, en este formato exacto, una o varias:

        FICHERO: ruta/relativa/al/repo.cs
        <<<<<<< SEARCH
        líneas exactas que hay ahora en el fichero
        =======
        líneas nuevas
        >>>>>>> REPLACE

        Reglas:
        - El bloque SEARCH tiene que copiar el texto actual tal cual, con unas pocas líneas para que sea único.
        - Para crear un fichero nuevo, deja SEARCH vacío.
        - Arregla la causa: cambia la API de .NET Framework por la equivalente de .NET 8, añade un PackageReference al csproj o envuelve con #if NETFRAMEWORK solo si no hay equivalente.
        - No borres tests, no añadas [Ignore] ni Skip, no cambies lo que comprueban los asserts. Si un test falla, arregla el código de la biblioteca.
        - El marco de tests ya se ha actualizado en el csproj (NUnit 2 a NUnit 3, xUnit 1 a xUnit 2, MSTest antiguo a MSTest moderno). [ExpectedException] de NUnit 2 ya funciona con un atributo de compatibilidad añadido al proyecto: no lo toques. Si un test usa otra sintaxis que ya no existe, pásala a la equivalente sin cambiar lo que comprueba.
        - Un paquete que añadas tiene que existir en nuget.org en esa versión. No inventes paquetes ni funciones nativas.
        - No cambies el comportamiento público de la biblioteca.
        - Nada de explicaciones fuera de las ediciones, salvo una línea final que empiece por NOTA: si algo no tiene arreglo.
        - Si necesitas ver un fichero que no tienes delante, no inventes su contenido: nómbralo con su ruta en una línea NOTA: y te lo enseño en la ronda siguiente.
        """;

    public async Task<int> CorregirAsync(string titulo, IReadOnlyList<string> problemas, IEnumerable<string> ficheros, CancellationToken ct = default)
    {
        copia.Clear();
        var prompt = new StringBuilder();
        prompt.AppendLine($"## {titulo}").AppendLine();
        foreach (var p in problemas.Take(maxProblemas)) prompt.AppendLine(p);
        if (problemas.Count > maxProblemas) prompt.AppendLine($"(y {problemas.Count - maxProblemas} más)");
        if (anteriores.Count > 0)
        {
            prompt.AppendLine().AppendLine("## Lo que pasó en la ronda anterior (no repitas lo que no funcionó)");
            foreach (var x in anteriores) prompt.AppendLine(x);
        }
        prompt.AppendLine().AppendLine("## Código").AppendLine();
        var total = 0;
        var enseñados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in pedidos.Keys.Concat(ficheros).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(f)) continue;
            // Solo ficheros del repositorio: un error puede citar un .targets del SDK, y enseñárselo al modelo
            // solo le invita a editar algo que no puede tocar.
            if (!f.StartsWith(Path.GetFullPath(raiz).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var texto = LeerTexto(f);
            if (total + texto.Length > maxCaracteres)
            {
                // Fichero grande: solo los trozos alrededor de las líneas que citan los errores y las pilas
                // y, si el modelo lo pidió, de las líneas que intentó buscar.
                var citas = string.Join("\n", problemas);
                if (pedidos.TryGetValue(f, out var pista)) citas += "\n" + CitasDePista(f, texto, pista);
                var trozos = Ventanas(f, texto, citas);
                if (trozos is null || total + trozos.Length > maxCaracteres) { prompt.AppendLine($"(fichero omitido por tamaño: {Rel(f)})"); continue; }
                total += trozos.Length;
                enseñados.Add(f);
                prompt.AppendLine($"FICHERO: {Rel(f)} (solo los trozos que importan; el bloque SEARCH tiene que salir de estos trozos)").Append(trozos).AppendLine();
                continue;
            }
            enseñados.Add(f);
            total += texto.Length;
            prompt.AppendLine($"FICHERO: {Rel(f)}").AppendLine("```").AppendLine(texto).AppendLine("```").AppendLine();
        }

        // En streaming para que las respuestas largas no agoten el tiempo de la petición.
        var respuesta = await chat.GetStreamingResponseAsync([new(ChatRole.System, Sistema), new(ChatRole.User, prompt.ToString())], new ChatOptions { Temperature = temperatura, MaxOutputTokens = maxSalida }, ct).ToChatResponseAsync(ct);
        Llamadas++;
        if (CarpetaRespuestas is not null)
        {
            Directory.CreateDirectory(CarpetaRespuestas);
            File.WriteAllText(Path.Combine(CarpetaRespuestas, $"{Llamadas:00}-peticion.txt"), prompt.ToString());
            File.WriteAllText(Path.Combine(CarpetaRespuestas, $"{Llamadas:00}-respuesta.txt"), respuesta.Text);
        }
        TokensEntrada += respuesta.Usage?.InputTokenCount ?? 0;
        TokensSalida += respuesta.Usage?.OutputTokenCount ?? 0;
        var ediciones = Leer(respuesta.Text);
        anteriores.Clear();
        pedidos.Clear();
        if (ediciones.Count == 0)
        {
            anteriores.Add("Tu respuesta no tenía ninguna edición en el formato pedido.");
            var inicio = respuesta.Text.Trim().ReplaceLineEndings(" ");
            log("  sin ediciones. Inicio de la respuesta: " + inicio[..Math.Min(300, inicio.Length)]);
        }
        var aplicadas = 0;
        foreach (var e in ediciones)
        {
            var r = Aplicar(e);
            log($"  {(r is null ? "aplicada" : "fallida")}: {e.Fichero}{(r is null ? "" : " — " + r)}");
            if (r is null) { aplicadas++; anteriores.Add($"Aplicaste una edición en {e.Fichero}. Los errores de arriba son los que quedan después."); }
            else
            {
                var ruta = Path.GetFullPath(Path.Combine(raiz, e.Fichero));
                var noLoVio = File.Exists(ruta) && !enseñados.Contains(ruta);
                if (File.Exists(ruta) && (noLoVio || r.StartsWith("no encuentro"))) pedidos[ruta] = e.Buscar;
                anteriores.Add($"Tu edición en {e.Fichero} no se aplicó: {r}." + (noLoVio ? " No te había enseñado ese fichero: ahora lo tienes abajo." : ""));
            }
        }
        foreach (var nota in respuesta.Text.Split('\n').Where(l => l.TrimStart().StartsWith("NOTA:")))
        {
            log("  " + nota.Trim());
            Notas.Add(nota.Trim());
            anteriores.Add("Tu nota: " + nota.Trim());
            // Ficheros que nombra en la nota y no tenía delante: se le enseñan en la ronda siguiente.
            foreach (Match m in Regex.Matches(nota, @"[\w./\\-]+\.(?:cs|csproj|config)\b"))
            {
                var ruta = BuscarFichero(m.Value);
                if (ruta is null)
                {
                    // Antes se ignoraba en silencio y el modelo pedía el mismo nombre ronda tras ronda.
                    var candidatos = Candidatos(m.Value);
                    anteriores.Add($"Nombraste {m.Value}, pero no hay un único fichero con ese nombre en el repositorio."
                        + (candidatos.Count > 0 ? " Ficheros parecidos: " + string.Join(", ", candidatos) + ". Nombra el que quieras con su ruta exacta." : ""));
                    log($"  no encuentro {m.Value}" + (candidatos.Count > 0 ? "; parecidos: " + string.Join(", ", candidatos) : ""));
                    continue;
                }
                if (enseñados.Contains(ruta) || pedidos.ContainsKey(ruta)) continue;
                pedidos[ruta] = "";
                anteriores.Add($"Nombraste {Rel(ruta)}: ahora lo tienes abajo.");
                log($"  pedido: {Rel(ruta)}");
            }
        }
        return aplicadas;
    }

    // Una ruta relativa al repositorio, o un nombre de fichero que solo aparece una vez en él (sin contar bin ni obj).
    string? BuscarFichero(string nombre)
    {
        var base_ = Path.GetFullPath(raiz).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var directa = Path.GetFullPath(Path.Combine(raiz, nombre));
        if (directa.StartsWith(base_, StringComparison.OrdinalIgnoreCase) && File.Exists(directa)) return directa;
        var sep = Path.DirectorySeparatorChar;
        var hallados = Directory.EnumerateFiles(raiz, Path.GetFileName(nombre), SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{sep}bin{sep}") && !p.Contains($"{sep}obj{sep}")).Take(2).ToList();
        return hallados.Count == 1 ? Path.GetFullPath(hallados[0]) : null;
    }

    // Ficheros del repositorio con el mismo nombre (si hay varios) o, si no hay ninguno, los que más se le parecen:
    // los de la carpeta que nombró y los que comparten el principio del nombre.
    List<string> Candidatos(string nombre)
    {
        var sep = Path.DirectorySeparatorChar;
        var todos = Directory.EnumerateFiles(raiz, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{sep}bin{sep}") && !p.Contains($"{sep}obj{sep}") && !p.Contains($"{sep}.git{sep}"))
            .Where(p => Path.GetExtension(p) is ".cs" or ".csproj" or ".config").ToList();
        var buscado = Path.GetFileName(nombre);
        var iguales = todos.Where(p => Path.GetFileName(p).Equals(buscado, StringComparison.OrdinalIgnoreCase)).ToList();
        if (iguales.Count > 1) return iguales.Take(10).Select(Rel).ToList();
        int Prefijo(string a, string b) { var k = 0; while (k < a.Length && k < b.Length && char.ToLowerInvariant(a[k]) == char.ToLowerInvariant(b[k])) k++; return k; }
        var carpeta = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(raiz, nombre)));
        return todos
            .Select(p => (p, puntos: Prefijo(Path.GetFileNameWithoutExtension(p), Path.GetFileNameWithoutExtension(buscado))
                + (string.Equals(Path.GetDirectoryName(p), carpeta, StringComparison.OrdinalIgnoreCase) ? 3 : 0)))
            .Where(x => x.puntos >= 5).OrderByDescending(x => x.puntos).Take(8).Select(x => Rel(x.p)).ToList();
    }

    [GeneratedRegex(@"(?:FICHERO|FILE|ARCHIVO):\s*(?<f>[^\r\n]+)\r?\n(?:```[^\n]*\n)?<<<<<<< (?:SEARCH|BUSCAR)\r?\n(?<b>.*?)=======\r?\n(?<r>.*?)>>>>>>> (?:REPLACE|FIN)", RegexOptions.Singleline)]
    private static partial Regex Bloque();

    public static List<Edicion> Leer(string texto) =>
        Bloque().Matches(texto).Select(m => new Edicion(m.Groups["f"].Value.Trim().Trim('`'), m.Groups["b"].Value, m.Groups["r"].Value)).ToList();

    /// <summary>Devuelve null si se aplicó, o el motivo si no.</summary>
    public string? Aplicar(Edicion e)
    {
        var ruta = Path.GetFullPath(Path.Combine(raiz, e.Fichero));
        if (!ruta.StartsWith(Path.GetFullPath(raiz), StringComparison.OrdinalIgnoreCase)) return "fuera de la carpeta";
        if (e.Buscar.Trim().Length == 0)
        {
            if (File.Exists(ruta)) return "el fichero ya existe";
            if (Validar(ruta, e.Reemplazar, "") is { } malo) return malo;
            Directory.CreateDirectory(Path.GetDirectoryName(ruta)!);
            Guardar(ruta);
            File.WriteAllText(ruta, e.Reemplazar);
            return null;
        }
        if (!File.Exists(ruta)) return "no existe";
        var actual = LeerTexto(ruta);
        var nl = actual.Contains("\r\n") ? "\r\n" : "\n";
        string Norm(string s) => s.Replace("\r\n", "\n").Replace("\n", nl);
        var buscar = Norm(e.Buscar);
        var poner = string.Join(nl, Restaurar(buscar.Split(nl), Norm(e.Reemplazar).Split(nl)));
        var i = actual.IndexOf(buscar, StringComparison.Ordinal);
        if (i >= 0)
        {
            if (actual.IndexOf(buscar, i + 1, StringComparison.Ordinal) >= 0) return VariasVeces(actual, buscar);
            if (buscar == poner) return SinCambios;
            var resultado1 = actual[..i] + poner + actual[(i + buscar.Length)..];
            if (Validar(ruta, resultado1, actual) is { } malo) return malo;
            Escribir(ruta, resultado1);
            return null;
        }
        // Segundo intento: comparar línea a línea sin espacios al principio ni al final.
        var lineas = actual.Split(nl);
        var objetivo = e.Buscar.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Select(l => l.Trim()).ToArray();
        var encontrados = new List<int>();
        for (var k = 0; k + objetivo.Length <= lineas.Length; k++)
            if (objetivo.Select((l, j) => lineas[k + j].Trim() == l).All(x => x)) encontrados.Add(k);
        if (encontrados.Count != 1) return encontrados.Count == 0 ? NoEncuentro(lineas, objetivo) : $"el texto a buscar aparece {encontrados.Count} veces (líneas {string.Join(", ", encontrados.Take(5).Select(k => k + 1))}): añade líneas de alrededor para que sea único";
        var nuevas = Restaurar(lineas[encontrados[0]..(encontrados[0] + objetivo.Length)], e.Reemplazar.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'));
        var resultado = lineas.Take(encontrados[0]).Concat(e.Reemplazar.Length == 0 ? [] : nuevas).Concat(lineas.Skip(encontrados[0] + objetivo.Length));
        var nuevo = string.Join(nl, resultado);
        if (nuevo == actual) return SinCambios;
        if (Validar(ruta, nuevo, actual) is { } invalido) return invalido;
        Escribir(ruta, nuevo);
        return null;
    }

    const string SinCambios = "sin cambios: el REPLACE deja el fichero igual que estaba. Si ese cambio ya está hecho, el problema está en otra parte";

    static string VariasVeces(string actual, string buscar)
    {
        var lineas = new List<int>();
        for (var i = actual.IndexOf(buscar, StringComparison.Ordinal); i >= 0 && lineas.Count < 5; i = actual.IndexOf(buscar, i + 1, StringComparison.Ordinal))
            lineas.Add(actual[..i].Count(c => c == '\n') + 1);
        return $"el texto a buscar aparece más de una vez (empieza en las líneas {string.Join(", ", lineas)}): añade líneas de alrededor para que sea único";
    }

    // Qué líneas del SEARCH no están en el fichero, para que el modelo vea dónde se equivocó al copiar.
    static string NoEncuentro(string[] lineas, string[] objetivo)
    {
        var hay = lineas.Select(l => l.Trim()).ToHashSet();
        var faltan = objetivo.Where(l => l.Length > 0 && !hay.Contains(l)).ToList();
        if (faltan.Count == 0) return "no encuentro el texto: todas sus líneas están en el fichero, pero no seguidas en ese orden. Copia el trozo tal cual está ahora";
        return $"no encuentro el texto: {faltan.Count} de sus líneas no están en el fichero, por ejemplo «{Recortar(faltan[0])}»"
            + (faltan.Count > 1 ? $" y «{Recortar(faltan[1])}»" : "") + ". Copia el trozo tal cual está ahora en el fichero";
        static string Recortar(string s) => s.Length <= 120 ? s : s[..120] + "…";
    }

    // Un csproj que no es XML válido o con elementos fuera de su sitio no compila y gasta rondas: se rechaza antes de escribirlo.
    // En el código, que no bajen los asserts que se ejecutan en .NET moderno: los que quedan en una rama de #if solo
    // para .NET Framework no cuentan (un test con el cuerpo en "#if NETFRAMEWORK" y un "#else" vacío pasa sin comprobar nada).
    static string? Validar(string ruta, string texto, string antes)
    {
        if (Path.GetExtension(ruta).Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            if (AssertsActivos(texto) >= AssertsActivos(antes)) return null;
            return Asserts().Count(texto) >= Asserts().Count(antes)
                ? "metería asserts de los tests en un #if solo para .NET Framework: en .NET moderno el test pasaría sin comprobar nada. Haz que el código funcione en .NET moderno o deja el error como está y explícalo en una NOTA"
                : "quitaría asserts de los tests: no se puede hacer que un test pase dejando de comprobar cosas. Arregla el código o deja el error como está y explícalo en una NOTA";
        }
        if (Path.GetExtension(ruta).ToLowerInvariant() is not (".csproj" or ".props" or ".targets")) return null;
        System.Xml.Linq.XDocument doc;
        try { doc = System.Xml.Linq.XDocument.Parse(texto); }
        catch (System.Xml.XmlException ex) { return $"el csproj quedaría con XML no válido ({ex.Message})"; }
        string[] items = ["PackageReference", "ProjectReference", "Reference", "Compile", "EmbeddedResource", "None", "Content"];
        var mal = doc.Descendants().FirstOrDefault(x => items.Contains(x.Name.LocalName) && x.Parent?.Name.LocalName != "ItemGroup");
        if (mal is not null) return $"<{mal.Name.LocalName}> quedaría dentro de <{mal.Parent?.Name.LocalName}>: tiene que ir dentro de un <ItemGroup>";
        if (doc.Descendants().Any(x => x.Name.LocalName == "DefineConstants" && Regex.IsMatch(x.Value, @"(^|;)\s*NETFRAMEWORK\s*(;|$)")))
            return "no definas NETFRAMEWORK a mano: el SDK lo define solo al compilar para .NET Framework, y así se compilaría el código antiguo";
        return null;
    }

    // Las mismas expresiones que la guardia de tests (tools/guardia-tests.py).
    [GeneratedRegex(@"\b(Assert|Should|Expect|CollectionAssert|StringAssert)\b")]
    private static partial Regex Asserts();

    [GeneratedRegex(@"^[ \t]*#if[ \t]+(?:NETFRAMEWORK|NET[234]\d*|!\s*NET(?:COREAPP|STANDARD|5_0_OR_GREATER)?)\b[^\n]*\n.*?^[ \t]*#(?:else|elif|endif)\b", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex SoloMarco();

    static int AssertsActivos(string texto) => Asserts().Count(SoloMarco().Replace(texto.Replace("\r\n", "\n"), ""));

    // Las líneas que el modelo "copia" sin cambiarlas (mismo texto salvo espacios al principio o al final) se dejan exactamente
    // como estaban en el fichero. Así un espacio de más no cambia, por ejemplo, el texto de una cadena de un test.
    static string[] Restaurar(string[] originales, string[] nuevas)
    {
        var resultado = new string[nuevas.Length];
        var desde = 0;
        for (var i = 0; i < nuevas.Length; i++)
        {
            var t = nuevas[i].Trim();
            var k = t.Length == 0 ? -1 : Array.FindIndex(originales, desde, o => o.Trim() == t);
            if (k >= 0) { resultado[i] = originales[k]; desde = k + 1; }
            else resultado[i] = nuevas[i];
        }
        return resultado;
    }

    // Conserva la marca BOM si el fichero la tenía, para que el diff solo muestre los cambios reales.
    // Respeta la codificación original: UTF-8 con o sin BOM o, si el fichero no es UTF-8 válido (código antiguo en Windows-1252),
    // Latin1, que lee y escribe cada byte tal cual y así no estropea los caracteres que el modelo no toca.
    internal static Encoding Codificacion(string ruta)
    {
        var bytes = File.ReadAllBytes(ruta);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return new UTF8Encoding(true);
        try { new UTF8Encoding(false, true).GetString(bytes); return new UTF8Encoding(false); }
        catch (DecoderFallbackException) { return Encoding.Latin1; }
    }

    static string LeerTexto(string ruta) => File.ReadAllText(ruta, Codificacion(ruta));

    void Escribir(string ruta, string texto)
    {
        var codificacion = Codificacion(ruta);
        Guardar(ruta);
        File.WriteAllText(ruta, texto, codificacion);
    }

    // Trozos de ±40 líneas alrededor de las líneas del fichero que citan los problemas
    // ("fichero(línea)", "fichero(línea,columna)" o "fichero:line N"), con la ruta absoluta o relativa y cualquier separador.
    string? Ventanas(string ruta, string texto, string problemas)
    {
        string Patron(string p) => string.Join(@"[\\/]", p.Split('\\', '/').Select(Regex.Escape));
        var nombre = $"(?:{Patron(ruta)}|{Patron(Path.GetRelativePath(raiz, ruta))})";
        var citas = Regex.Matches(problemas, nombre + @"(?:\((?<n>\d+)[,)]|:line (?<n>\d+))", RegexOptions.IgnoreCase)
            .Select(m => int.Parse(m.Groups["n"].Value)).Distinct().Order().ToList();
        if (citas.Count == 0) return null;
        var lineas = texto.Replace("\r\n", "\n").Split('\n');
        var rangos = new List<(int Desde, int Hasta)>();
        foreach (var n in citas)
        {
            var (d, h) = (Math.Max(1, n - 40), Math.Min(lineas.Length, n + 40));
            if (rangos.Count > 0 && d <= rangos[^1].Hasta + 1) rangos[^1] = (rangos[^1].Desde, Math.Max(rangos[^1].Hasta, h));
            else rangos.Add((d, h));
        }
        var sb = new StringBuilder();
        foreach (var (d, h) in rangos)
            sb.AppendLine($"(líneas {d} a {h} de {lineas.Length})").AppendLine("```").AppendLine(string.Join("\n", lineas[(d - 1)..h])).AppendLine("```");
        return sb.ToString();
    }

    // Citas "ruta(N)" de las líneas del fichero que coinciden (sin espacios) con alguna línea significativa del texto que buscó el modelo.
    static string CitasDePista(string ruta, string texto, string pista)
    {
        var buscadas = pista.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length >= 12).ToHashSet();
        var lineas = texto.Replace("\r\n", "\n").Split('\n');
        return string.Join("\n", lineas.Select((l, i) => (l.Trim(), i + 1)).Where(x => buscadas.Contains(x.Item1)).Take(5).Select(x => $"{ruta}({x.Item2})"));
    }

    string Rel(string f) => Path.GetRelativePath(raiz, f).Replace('\\', '/');
}

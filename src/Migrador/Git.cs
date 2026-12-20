using System.Diagnostics;
using System.Text;

namespace Migrador;

/// <summary>Las operaciones de git que necesita la herramienta. Nunca reescribe historia ni toca otras ramas.</summary>
public sealed class Git(string raiz)
{
    public string Raiz { get; } = raiz;

    /// <summary>La raíz del repositorio que contiene la carpeta, o null si no está en git.</summary>
    public static string? BuscarRaiz(string carpeta)
    {
        var (code, salida) = EjecutarEn(carpeta, "rev-parse", "--show-toplevel");
        return code == 0 ? Path.GetFullPath(salida.Trim()) : null;
    }

    public string Ejecutar(params string[] args)
    {
        var (code, salida) = EjecutarEn(Raiz, args);
        if (code != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} ha fallado: {salida.Trim()}");
        return salida;
    }

    public (int Code, string Salida) Intentar(params string[] args) => EjecutarEn(Raiz, args);

    public string Head() => Ejecutar("rev-parse", "HEAD").Trim();
    public string? Rama() { var (c, s) = Intentar("symbolic-ref", "--short", "-q", "HEAD"); return c == 0 ? s.Trim() : null; }
    public bool ExisteRama(string rama) => Intentar("rev-parse", "--verify", "-q", "refs/heads/" + rama).Code == 0;

    /// <summary>Ficheros con seguimiento que tienen cambios sin guardar en un commit (los ficheros nuevos sin seguimiento no cuentan).</summary>
    public List<string> CambiosPendientes() =>
        Ejecutar("status", "--porcelain", "--untracked-files=no").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();

    public HashSet<string> SinSeguimiento() =>
        Ejecutar("ls-files", "--others", "--exclude-standard", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Guarda en un commit los cambios de los ficheros con seguimiento y los ficheros nuevos que ha creado la herramienta
    /// (los que no estaban al empezar), sin bin, obj ni resultados de tests. Devuelve false si no había nada que guardar.
    /// </summary>
    public bool Commit(string mensaje, IReadOnlySet<string> sinSeguimientoAlEmpezar)
    {
        Ejecutar("add", "-u", "--", ".");
        var nuevos = SinSeguimiento().Where(f => !sinSeguimientoAlEmpezar.Contains(f) && !EsSalidaDeCompilacion(f)).ToList();
        foreach (var grupo in nuevos.Chunk(50)) Ejecutar(["add", "--", .. grupo]);
        if (Intentar("diff", "--cached", "--quiet").Code == 0) return false;
        Ejecutar("commit", "-q", "--no-verify", "-m", mensaje);
        return true;
    }

    static bool EsSalidaDeCompilacion(string ruta)
    {
        var partes = ruta.Split('/', '\\');
        return partes.Any(p => p.Equals("bin", StringComparison.OrdinalIgnoreCase) || p.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || p.Equals("TestResults", StringComparison.OrdinalIgnoreCase) || p.Equals(".vs", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Vuelve al último commit: deshace los cambios de los ficheros con seguimiento y borra los ficheros nuevos que creó la herramienta.</summary>
    public void VolverAlUltimoCommit(IReadOnlySet<string> sinSeguimientoAlEmpezar)
    {
        Ejecutar("checkout", "-q", "--", ".");
        foreach (var f in SinSeguimiento().Where(f => !sinSeguimientoAlEmpezar.Contains(f) && !EsSalidaDeCompilacion(f)))
            File.Delete(Path.Combine(Raiz, f));
    }

    /// <summary>El contenido de un fichero en un commit, o null si no existía.</summary>
    public string? Mostrar(string commit, string rutaRelativa)
    {
        var psi = Crear(Raiz, ["show", $"{commit}:{rutaRelativa.Replace('\\', '/')}"]);
        using var p = Process.Start(psi)!;
        using var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? Texto.Decodificar(ms.ToArray()) : null;
    }

    static (int Code, string Salida) EjecutarEn(string cwd, params string[] args)
    {
        var psi = Crear(cwd, args);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, so.Result + se.Result);
    }

    static ProcessStartInfo Crear(string cwd, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Rutas con acentos tal cual, sin comillas ni códigos octales.
        psi.ArgumentList.Insert(0, "core.quotepath=false");
        psi.ArgumentList.Insert(0, "-c");
        return psi;
    }
}

public static class Texto
{
    /// <summary>Texto de un fichero como lo leen la guardia y el informe: UTF-8 (con o sin BOM) y finales de línea \n.</summary>
    public static string Decodificar(byte[] bytes)
    {
        var s = new UTF8Encoding(false, false).GetString(bytes);
        return s.TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static string Leer(string ruta) => Decodificar(File.ReadAllBytes(ruta));
}

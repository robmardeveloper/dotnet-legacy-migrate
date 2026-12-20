using System.Diagnostics;
using System.Text;

namespace LegacyMigrate;

/// <summary>The git operations the tool needs. It never rewrites history or touches other branches.</summary>
public sealed class Git(string root)
{
    public string Root { get; } = root;

    /// <summary>The root of the repository that contains the folder, or null if it is not in git.</summary>
    public static string? FindRoot(string folder)
    {
        var (code, output) = RunIn(folder, "rev-parse", "--show-toplevel");
        return code == 0 ? Path.GetFullPath(output.Trim()) : null;
    }

    public string Run(params string[] args)
    {
        var (code, output) = RunIn(Root, args);
        if (code != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {output.Trim()}");
        return output;
    }

    public (int Code, string Output) Try(params string[] args) => RunIn(Root, args);

    public string Head() => Run("rev-parse", "HEAD").Trim();
    public string? Branch() { var (c, s) = Try("symbolic-ref", "--short", "-q", "HEAD"); return c == 0 ? s.Trim() : null; }
    public bool BranchExists(string branch) => Try("rev-parse", "--verify", "-q", "refs/heads/" + branch).Code == 0;

    /// <summary>Tracked files with uncommitted changes (new untracked files do not count).</summary>
    public List<string> UncommittedChanges() =>
        Run("status", "--porcelain", "--untracked-files=no").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();

    public HashSet<string> Untracked() =>
        Run("ls-files", "--others", "--exclude-standard", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Commits the changes to tracked files and the new files the tool created (the ones that were not there at the start),
    /// without bin, obj or test results. Returns false if there was nothing to commit.
    /// </summary>
    public bool Commit(string message, IReadOnlySet<string> untrackedAtStart)
    {
        Run("add", "-u", "--", ".");
        var added = Untracked().Where(f => !untrackedAtStart.Contains(f) && !IsBuildOutput(f)).ToList();
        foreach (var group in added.Chunk(50)) Run(["add", "--", .. group]);
        if (Try("diff", "--cached", "--quiet").Code == 0) return false;
        Run("commit", "-q", "--no-verify", "-m", message);
        return true;
    }

    static bool IsBuildOutput(string path)
    {
        var parts = path.Split('/', '\\');
        return parts.Any(p => p.Equals("bin", StringComparison.OrdinalIgnoreCase) || p.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || p.Equals("TestResults", StringComparison.OrdinalIgnoreCase) || p.Equals(".vs", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Goes back to the last commit: undoes the changes to tracked files and deletes the new files the tool created.</summary>
    public void ResetToLastCommit(IReadOnlySet<string> untrackedAtStart)
    {
        Run("checkout", "-q", "--", ".");
        foreach (var f in Untracked().Where(f => !untrackedAtStart.Contains(f) && !IsBuildOutput(f)))
            File.Delete(Path.Combine(Root, f));
    }

    /// <summary>The content of a file at a commit, or null if it did not exist.</summary>
    public string? Show(string commit, string relativePath)
    {
        var psi = Create(Root, ["show", $"{commit}:{relativePath.Replace('\\', '/')}"]);
        using var p = Process.Start(psi)!;
        using var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? Text.Decode(ms.ToArray()) : null;
    }

    static (int Code, string Output) RunIn(string cwd, params string[] args)
    {
        var psi = Create(cwd, args);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, so.Result + se.Result);
    }

    static ProcessStartInfo Create(string cwd, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Paths with accents as they are, without quotes or octal escapes.
        psi.ArgumentList.Insert(0, "core.quotepath=false");
        psi.ArgumentList.Insert(0, "-c");
        return psi;
    }
}

public static class Text
{
    /// <summary>The text of a file as the test guard and the report read it: UTF-8 (with or without BOM) and \n line endings.</summary>
    public static string Decode(byte[] bytes)
    {
        var s = new UTF8Encoding(false, false).GetString(bytes);
        return s.TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static string Read(string path) => Decode(File.ReadAllBytes(path));
}

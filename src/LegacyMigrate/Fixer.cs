using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace LegacyMigrate;

public sealed record Edit(string File, string Search, string Replace);

/// <summary>Asks the model for search-and-replace edits from the errors, and applies them inside the root folder.</summary>
public sealed partial class Fixer(IChatClient chat, string root, Action<string> log, float? temperature, int maxProblems = 60, int maxChars = 60_000, int? maxOutput = null)
{
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public int Calls { get; private set; }
    readonly List<string> previous = [];
    // Files the model tried to edit without having seen them: they are shown in the next round.
    readonly Dictionary<string, string> requested = new(StringComparer.OrdinalIgnoreCase); // path → text it tried to search for
    public string? AnswersFolder { get; set; }
    // A copy of each file before the first edit of the last round (null if the file did not exist), to be able to undo it.
    readonly Dictionary<string, byte[]?> backup = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The files the last round edited.</summary>
    public IReadOnlyCollection<string> EditedInRound => backup.Keys;
    /// <summary>The NOTE: lines of every answer, for the report.</summary>
    public List<string> Notes { get; } = [];
    /// <summary>The turn of the loop, to date the notes in the report.</summary>
    public int Turn { get; set; }

    void Backup(string path)
    {
        if (!backup.ContainsKey(path)) backup[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Undoes the edits of the last round and tells the model in the next one.</summary>
    public void Undo(string reason)
    {
        foreach (var (path, bytes) in backup)
            if (bytes is null) File.Delete(path); else File.WriteAllBytes(path, bytes);
        var files = string.Join(", ", backup.Keys.Select(Rel));
        log($"  undid the previous round ({files}): {reason}");
        previous.Clear();
        previous.Add($"I undid your edits from the previous round in {files} because {reason}. Look for another cause.");
        backup.Clear();
    }

    /// <summary>The target framework moniker, for the instructions to the model.</summary>
    public string Target { get; init; } = "net10.0";

    /// <summary>"net10.0" → ".NET 10 (net10.0)", so the model works with the real target.</summary>
    public static string TargetName(string tfm) =>
        System.Text.RegularExpressions.Regex.Match(tfm, @"^net(\d+)\.(\d+)") is { Success: true } m
            ? $".NET {m.Groups[1].Value}{(m.Groups[2].Value == "0" ? "" : "." + m.Groups[2].Value)} ({tfm})" : tfm;

    string SystemPrompt => SystemPromptTemplate.Replace("{target}", TargetName(Target));

    const string SystemPromptTemplate = """
        You are a .NET engineer migrating libraries from .NET Framework to {target}.
        You receive build or test errors and the affected code. You return ONLY edits, in this exact format, one or more:

        FILE: path/relative/to/repo.cs
        <<<<<<< SEARCH
        exact lines currently in the file
        =======
        new lines
        >>>>>>> REPLACE

        Rules:
        - The SEARCH block must copy the current text as is, with a few lines so it is unique.
        - To create a new file, leave SEARCH empty.
        - Fix the cause: replace the .NET Framework API with the {target} equivalent, add a PackageReference to the csproj, or wrap with #if NETFRAMEWORK only if there is no equivalent.
        - Do not delete tests, do not add [Ignore] or Skip, do not change what the asserts check. If a test fails, fix the library code.
        - The test framework has already been updated in the csproj (NUnit 2 to NUnit 3, xUnit 1 to xUnit 2, old MSTest to modern MSTest). NUnit 2's [ExpectedException] already works through a compatibility attribute added to the project: do not touch it. If a test uses other syntax that no longer exists, change it to the equivalent without changing what it checks.
        - Any package you add must exist on nuget.org in that version. Do not invent packages or native functions.
        - Do not change the public behaviour of the library.
        - No explanations outside the edits, except a final line starting with NOTE: if something cannot be fixed.
        - If you need to see a file you do not have in front of you, do not invent its content: name it with its path in a NOTE: line and I will show it to you in the next round.
        """;

    public async Task<int> FixAsync(string title, IReadOnlyList<string> problems, IEnumerable<string> files, CancellationToken ct = default)
    {
        backup.Clear();
        var prompt = new StringBuilder();
        prompt.AppendLine($"## {title}").AppendLine();
        foreach (var p in problems.Take(maxProblems)) prompt.AppendLine(p);
        if (problems.Count > maxProblems) prompt.AppendLine($"(and {problems.Count - maxProblems} more)");
        if (previous.Count > 0)
        {
            prompt.AppendLine().AppendLine("## What happened in the previous round (do not repeat what did not work)");
            foreach (var x in previous) prompt.AppendLine(x);
        }
        prompt.AppendLine().AppendLine("## Code").AppendLine();
        var total = 0;
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in requested.Keys.Concat(files).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(f)) continue;
            // Only files in the repository: an error can cite an SDK .targets file, and showing it to the model
            // only invites it to edit something it cannot touch.
            if (!f.StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var text = ReadText(f);
            if (total + text.Length > maxChars)
            {
                // Large file: only the chunks around the lines cited by the errors and stack traces
                // and, if the model asked for it, around the lines it tried to search for.
                var cited = string.Join("\n", problems);
                if (requested.TryGetValue(f, out var hint)) cited += "\n" + CitationsFromHint(f, text, hint);
                var chunks = Windows(f, text, cited);
                if (chunks is null || total + chunks.Length > maxChars) { prompt.AppendLine($"(file left out because of its size: {Rel(f)})"); continue; }
                total += chunks.Length;
                shown.Add(f);
                prompt.AppendLine($"FILE: {Rel(f)} (only the chunks that matter. The SEARCH block must come from these chunks)").Append(chunks).AppendLine();
                continue;
            }
            shown.Add(f);
            total += text.Length;
            prompt.AppendLine($"FILE: {Rel(f)}").AppendLine("```").AppendLine(text).AppendLine("```").AppendLine();
        }

        // Streaming, so long answers do not run out the request time.
        var answer = await chat.GetStreamingResponseAsync([new(ChatRole.System, SystemPrompt), new(ChatRole.User, prompt.ToString())], new ChatOptions { Temperature = temperature, MaxOutputTokens = maxOutput }, ct).ToChatResponseAsync(ct);
        Calls++;
        if (AnswersFolder is not null)
        {
            Directory.CreateDirectory(AnswersFolder);
            File.WriteAllText(Path.Combine(AnswersFolder, $"{Calls:00}-request.txt"), prompt.ToString());
            File.WriteAllText(Path.Combine(AnswersFolder, $"{Calls:00}-answer.txt"), answer.Text);
        }
        InputTokens += answer.Usage?.InputTokenCount ?? 0;
        OutputTokens += answer.Usage?.OutputTokenCount ?? 0;
        var edits = Parse(answer.Text);
        previous.Clear();
        requested.Clear();
        if (edits.Count == 0)
        {
            previous.Add("Your answer had no edits in the requested format.");
            var start = answer.Text.Trim().ReplaceLineEndings(" ");
            log("  no edits. Start of the answer: " + start[..Math.Min(300, start.Length)]);
        }
        var applied = 0;
        var appliedFiles = new List<string>();
        foreach (var e in edits)
        {
            var r = Apply(e);
            if (r is not null) log($"  failed: {e.File} — {r}");
            if (r is null) { applied++; appliedFiles.Add(e.File); previous.Add($"You applied an edit to {e.File}. The errors above are the ones left after it."); }
            else
            {
                var path = Path.GetFullPath(Path.Combine(root, e.File));
                var notSeen = File.Exists(path) && !shown.Contains(path);
                if (File.Exists(path) && (notSeen || r.StartsWith(NotFoundPrefix))) requested[path] = e.Search;
                previous.Add($"Your edit to {e.File} was not applied: {r}." + (notSeen ? " I had not shown you that file: you have it below now." : ""));
            }
        }
        foreach (var g in appliedFiles.GroupBy(f => f))
            log(g.Count() == 1 ? $"  applied: {g.Key}" : $"  applied {g.Count()} edits: {g.Key}");
        foreach (var note in answer.Text.Split('\n').Where(l => l.TrimStart().StartsWith("NOTE:")))
        {
            log("  " + note.Trim());
            Notes.Add($"Turn {Turn}: {note.Trim()}");
            previous.Add("Your note: " + note.Trim());
        }
        // Files it names in its note and did not have in front of it: they are shown in the next round.
        // The note often goes on over several lines with a list of files, so everything from the first NOTE: to the end counts (edits left out).
        var outsideEdits = Block().Replace(answer.Text, "");
        var noteStart = Regex.Match(outsideEdits, @"^[ \t]*NOTE:", RegexOptions.Multiline);
        if (noteStart.Success)
        {
            foreach (var name in Regex.Matches(outsideEdits[noteStart.Index..], @"[\w./\\-]+\.(?:cs|csproj|config)\b").Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = FindFile(name);
                if (path is null)
                {
                    // This used to be ignored silently, and the model asked for the same name round after round.
                    var candidates = Candidates(name);
                    previous.Add($"You named {name}, but there is no single file with that name in the repository."
                        + (candidates.Count > 0 ? " Similar files: " + string.Join(", ", candidates) + ". Name the one you want with its exact path." : ""));
                    log($"  cannot find {name}" + (candidates.Count > 0 ? ", similar: " + string.Join(", ", candidates) : ""));
                    continue;
                }
                if (shown.Contains(path) || requested.ContainsKey(path)) continue;
                requested[path] = "";
                previous.Add($"You named {Rel(path)}: you have it below now.");
                log($"  requested: {Rel(path)}");
            }
        }
        return applied;
    }

    // A path relative to the repository, or a file name that appears only once in it (not counting bin or obj).
    string? FindFile(string name)
    {
        var rootPrefix = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var direct = Path.GetFullPath(Path.Combine(root, name));
        if (direct.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(direct)) return direct;
        var sep = Path.DirectorySeparatorChar;
        var found = Directory.EnumerateFiles(root, Path.GetFileName(name), SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{sep}bin{sep}") && !p.Contains($"{sep}obj{sep}")).Take(2).ToList();
        return found.Count == 1 ? Path.GetFullPath(found[0]) : null;
    }

    // Repository files with the same name (if there are several) or, if there are none, the most similar ones:
    // those in the folder it named and those that share the start of the name.
    List<string> Candidates(string name)
    {
        var sep = Path.DirectorySeparatorChar;
        var all = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{sep}bin{sep}") && !p.Contains($"{sep}obj{sep}") && !p.Contains($"{sep}.git{sep}"))
            .Where(p => Path.GetExtension(p) is ".cs" or ".csproj" or ".config").ToList();
        var wanted = Path.GetFileName(name);
        var same = all.Where(p => Path.GetFileName(p).Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (same.Count > 1) return same.Take(10).Select(Rel).ToList();
        int Prefix(string a, string b) { var k = 0; while (k < a.Length && k < b.Length && char.ToLowerInvariant(a[k]) == char.ToLowerInvariant(b[k])) k++; return k; }
        var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, name)));
        return all
            .Select(p => (p, score: Prefix(Path.GetFileNameWithoutExtension(p), Path.GetFileNameWithoutExtension(wanted))
                + (string.Equals(Path.GetDirectoryName(p), folder, StringComparison.OrdinalIgnoreCase) ? 3 : 0)))
            .Where(x => x.score >= 5).OrderByDescending(x => x.score).Take(8).Select(x => Rel(x.p)).ToList();
    }

    [GeneratedRegex(@"(?:FILE|FICHERO|ARCHIVO):\s*(?<f>[^\r\n]+)\r?\n(?:```[^\n]*\n)?<<<<<<< (?:SEARCH|BUSCAR)\r?\n(?<b>.*?)=======\r?\n(?<r>.*?)>>>>>>> (?:REPLACE|FIN)", RegexOptions.Singleline)]
    private static partial Regex Block();

    public static List<Edit> Parse(string text) =>
        Block().Matches(text).Select(m => new Edit(m.Groups["f"].Value.Trim().Trim('`'), m.Groups["b"].Value, m.Groups["r"].Value)).ToList();

    /// <summary>Returns null if it was applied, or the reason if not.</summary>
    public string? Apply(Edit e)
    {
        var path = Path.GetFullPath(Path.Combine(root, e.File));
        if (!path.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) return "outside the folder";
        if (e.Search.Trim().Length == 0)
        {
            if (File.Exists(path)) return "the file already exists";
            if (Validate(path, e.Replace, "") is { } bad) return bad;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Backup(path);
            File.WriteAllText(path, e.Replace);
            return null;
        }
        if (!File.Exists(path)) return "does not exist";
        var current = ReadText(path);
        var nl = current.Contains("\r\n") ? "\r\n" : "\n";
        string Norm(string s) => s.Replace("\r\n", "\n").Replace("\n", nl);
        var search = Norm(e.Search);
        var replacement = string.Join(nl, Restore(search.Split(nl), Norm(e.Replace).Split(nl)));
        var i = current.IndexOf(search, StringComparison.Ordinal);
        if (i >= 0)
        {
            if (current.IndexOf(search, i + 1, StringComparison.Ordinal) >= 0) return SeveralTimes(current, search);
            if (search == replacement) return NoChange;
            var result1 = current[..i] + replacement + current[(i + search.Length)..];
            if (Validate(path, result1, current) is { } bad) return bad;
            Write(path, result1);
            return null;
        }
        // Second attempt: compare line by line, ignoring spaces at the start and end.
        var lines = current.Split(nl);
        var target = e.Search.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Select(l => l.Trim()).ToArray();
        var matches = new List<int>();
        for (var k = 0; k + target.Length <= lines.Length; k++)
            if (target.Select((l, j) => lines[k + j].Trim() == l).All(x => x)) matches.Add(k);
        if (matches.Count != 1) return matches.Count == 0 ? NotFound(lines, target) : $"the text to search for appears {matches.Count} times (lines {string.Join(", ", matches.Take(5).Select(k => k + 1))}): add surrounding lines so it is unique";
        var newLines = Restore(lines[matches[0]..(matches[0] + target.Length)], e.Replace.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'));
        var result = lines.Take(matches[0]).Concat(e.Replace.Length == 0 ? [] : newLines).Concat(lines.Skip(matches[0] + target.Length));
        var updated = string.Join(nl, result);
        if (updated == current) return NoChange;
        if (Validate(path, updated, current) is { } invalid) return invalid;
        Write(path, updated);
        return null;
    }

    const string NoChange = "no change: the REPLACE leaves the file as it was. If that change is already made, the problem is somewhere else";

    static string SeveralTimes(string current, string search)
    {
        var lines = new List<int>();
        for (var i = current.IndexOf(search, StringComparison.Ordinal); i >= 0 && lines.Count < 5; i = current.IndexOf(search, i + 1, StringComparison.Ordinal))
            lines.Add(current[..i].Count(c => c == '\n') + 1);
        return $"the text to search for appears more than once (it starts at lines {string.Join(", ", lines)}): add surrounding lines so it is unique";
    }

    const string NotFoundPrefix = "cannot find the text";

    // Which SEARCH lines are not in the file, so the model sees where it went wrong when copying.
    static string NotFound(string[] lines, string[] target)
    {
        var present = lines.Select(l => l.Trim()).ToHashSet();
        var missing = target.Where(l => l.Length > 0 && !present.Contains(l)).ToList();
        if (missing.Count == 0) return $"{NotFoundPrefix}: all its lines are in the file, but not together in that order. Copy the chunk exactly as it is now";
        return $"{NotFoundPrefix}: {missing.Count} of its lines are not in the file, for example \"{Shorten(missing[0])}\""
            + (missing.Count > 1 ? $" and \"{Shorten(missing[1])}\"" : "") + ". Copy the chunk exactly as it is now in the file";
        static string Shorten(string s) => s.Length <= 120 ? s : s[..120] + "…";
    }

    // A csproj that is not valid XML, or has elements out of place, does not build and wastes rounds: it is rejected before writing it.
    // In code, the asserts that run on modern .NET must not go down: those left in an #if branch only for .NET Framework
    // do not count (a test whose body is in "#if NETFRAMEWORK" with an empty "#else" passes without checking anything).
    static string? Validate(string path, string text, string before)
    {
        if (Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            if (ActiveAsserts(text) >= ActiveAsserts(before)) return null;
            return Asserts().Count(text) >= Asserts().Count(before)
                ? "it would put test asserts inside an #if only for .NET Framework: on modern .NET the test would pass without checking anything. Make the code work on modern .NET or leave the error as it is and explain it in a NOTE"
                : "it would remove test asserts: a test cannot be made to pass by no longer checking things. Fix the code or leave the error as it is and explain it in a NOTE";
        }
        if (Path.GetExtension(path).ToLowerInvariant() is not (".csproj" or ".props" or ".targets")) return null;
        System.Xml.Linq.XDocument doc;
        try { doc = System.Xml.Linq.XDocument.Parse(text); }
        catch (System.Xml.XmlException ex) { return $"the csproj would not be valid XML ({ex.Message})"; }
        string[] items = ["PackageReference", "ProjectReference", "Reference", "Compile", "EmbeddedResource", "None", "Content"];
        var misplaced = doc.Descendants().FirstOrDefault(x => items.Contains(x.Name.LocalName) && x.Parent?.Name.LocalName != "ItemGroup");
        if (misplaced is not null) return $"<{misplaced.Name.LocalName}> would end up inside <{misplaced.Parent?.Name.LocalName}>: it has to go inside an <ItemGroup>";
        if (doc.Descendants().Any(x => x.Name.LocalName == "DefineConstants" && Regex.IsMatch(x.Value, @"(^|;)\s*NETFRAMEWORK\s*(;|$)")))
            return "do not define NETFRAMEWORK by hand: the SDK defines it only when building for .NET Framework, and this way the old code would be compiled";
        return null;
    }

    // The same expressions as the test guard (TestGuard.cs).
    [GeneratedRegex(@"\b(Assert|Should|Expect|CollectionAssert|StringAssert)\b")]
    private static partial Regex Asserts();

    [GeneratedRegex(@"^[ \t]*#if[ \t]+(?:NETFRAMEWORK|NET[234]\d*|!\s*NET(?:COREAPP|STANDARD|5_0_OR_GREATER)?)\b[^\n]*\n.*?^[ \t]*#(?:else|elif|endif)\b", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex FrameworkOnly();

    static int ActiveAsserts(string text) => Asserts().Count(FrameworkOnly().Replace(text.Replace("\r\n", "\n"), ""));

    // Lines the model "copies" without changing them (same text apart from spaces at the start or end) are left exactly
    // as they were in the file. That way an extra space does not change, for example, the text of a string in a test.
    static string[] Restore(string[] originals, string[] updated)
    {
        var result = new string[updated.Length];
        var from = 0;
        for (var i = 0; i < updated.Length; i++)
        {
            var t = updated[i].Trim();
            var k = t.Length == 0 ? -1 : Array.FindIndex(originals, from, o => o.Trim() == t);
            if (k >= 0) { result[i] = originals[k]; from = k + 1; }
            else result[i] = updated[i];
        }
        return result;
    }

    // Keeps the BOM if the file had one, so the diff only shows the real changes.
    // Respects the original encoding: UTF-8 with or without BOM or, if the file is not valid UTF-8 (old Windows-1252 code),
    // Latin1, which reads and writes each byte as is and so does not damage the characters the model does not touch.
    internal static Encoding FileEncoding(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return new UTF8Encoding(true);
        try { new UTF8Encoding(false, true).GetString(bytes); return new UTF8Encoding(false); }
        catch (DecoderFallbackException) { return Encoding.Latin1; }
    }

    static string ReadText(string path) => File.ReadAllText(path, FileEncoding(path));

    void Write(string path, string text)
    {
        var encoding = FileEncoding(path);
        Backup(path);
        File.WriteAllText(path, text, encoding);
    }

    // Chunks of ±40 lines around the lines of the file that the problems cite
    // ("file(line)", "file(line,column)" or "file:line N"), with the absolute or relative path and either separator.
    string? Windows(string path, string text, string problems)
    {
        string Pattern(string p) => string.Join(@"[\\/]", p.Split('\\', '/').Select(Regex.Escape));
        var name = $"(?:{Pattern(path)}|{Pattern(Path.GetRelativePath(root, path))})";
        var cited = Regex.Matches(problems, name + @"(?:\((?<n>\d+)[,)]|:line (?<n>\d+))", RegexOptions.IgnoreCase)
            .Select(m => int.Parse(m.Groups["n"].Value)).Distinct().Order().ToList();
        if (cited.Count == 0) return null;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var ranges = new List<(int From, int To)>();
        foreach (var n in cited)
        {
            var (from, to) = (Math.Max(1, n - 40), Math.Min(lines.Length, n + 40));
            if (ranges.Count > 0 && from <= ranges[^1].To + 1) ranges[^1] = (ranges[^1].From, Math.Max(ranges[^1].To, to));
            else ranges.Add((from, to));
        }
        var sb = new StringBuilder();
        foreach (var (from, to) in ranges)
            sb.AppendLine($"(lines {from} to {to} of {lines.Length})").AppendLine("```").AppendLine(string.Join("\n", lines[(from - 1)..to])).AppendLine("```");
        return sb.ToString();
    }

    // "path(N)" citations for the file lines that match (ignoring spaces) a meaningful line of the text the model searched for.
    static string CitationsFromHint(string path, string text, string hint)
    {
        var wanted = hint.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length >= 12).ToHashSet();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        return string.Join("\n", lines.Select((l, i) => (l.Trim(), i + 1)).Where(x => wanted.Contains(x.Item1)).Take(5).Select(x => $"{path}({x.Item2})"));
    }

    string Rel(string f) => Path.GetRelativePath(root, f).Replace('\\', '/');
}

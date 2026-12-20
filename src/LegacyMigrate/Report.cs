using System.Text;

namespace LegacyMigrate;

/// <summary>The data of a finished migration, to write MIGRATION-REPORT.md.</summary>
public sealed record ReportData(
    string Commit, string? Branch, string Target, string Model, string Status, string BaselineSource,
    IReadOnlySet<string> BaselineTests, Measurement Final, GuardResult Guard,
    List<(string Status, string File)> Files, Dictionary<string, List<string>> Reasons,
    List<string> Commits, List<string> Notes, List<string> LeftOut,
    int Turns, int Calls, long InputTokens, long OutputTokens, decimal Cost, TimeSpan Time);

public static class Report
{
    public static string Markdown(ReportData d)
    {
        var s = new StringBuilder();
        s.AppendLine("# Migration report").AppendLine();
        s.AppendLine($"- **Source:** commit `{d.Commit[..Math.Min(10, d.Commit.Length)]}`{(d.Branch is null ? "" : $" on branch `{d.Branch}`")}, on .NET Framework");
        s.AppendLine($"- **Target:** `{d.Target}`");
        s.AppendLine($"- **Model:** {d.Model}");
        s.AppendLine($"- **Result:** {d.Status}{d.Guard.Verdict switch { "clean" => "", "review by hand" => ", but test lines changed: review them below before trusting the result", _ => ", but the test guard found problems: see below" }}");
        s.AppendLine($"- **Test guard:** {d.Guard.Verdict}");
        s.AppendLine();

        s.AppendLine("## Tests").AppendLine();
        var passing = Engine.Passing(d.Final.Results);
        s.AppendLine("| | Before (.NET Framework 4.8) | After |");
        s.AppendLine("|---|---|---|");
        s.AppendLine($"| Baseline tests passing | {d.BaselineTests.Count} | {d.Guard.BaselinePassingAfter} |");
        s.AppendLine($"| Tests passing in total | {d.BaselineTests.Count} | {(d.Final.Errors.Count > 0 ? "does not build" : passing.Count.ToString())} |");
        s.AppendLine().AppendLine($"Baseline: {d.BaselineSource}.").AppendLine();
        if (d.Final.Errors.Count > 0)
        {
            s.AppendLine($"Does not build: {d.Final.Errors.Count} errors left. The first ones:").AppendLine().AppendLine("```");
            foreach (var e in d.Final.Errors.Take(20)) s.AppendLine(e.ToString());
            s.AppendLine("```").AppendLine();
        }
        else if (d.Guard.Missing.Count > 0)
        {
            s.AppendLine("Tests that passed on .NET Framework and now fail, with their error:").AppendLine();
            var byName = d.Final.Results.GroupBy(r => r.Name).ToDictionary(g => g.Key, g => g.FirstOrDefault(r => r.Outcome != "Passed"));
            foreach (var n in d.Guard.Missing)
            {
                var r = byName.GetValueOrDefault(n);
                var message = r?.Message?.Split('\n').FirstOrDefault()?.Trim() ?? "did not run";
                s.AppendLine($"- `{n}`: {(r is null ? "did not run" : r.Outcome)}. {message}");
            }
            s.AppendLine();
        }
        if (d.Notes.Count > 0)
        {
            s.AppendLine("What the model noted (NOTE lines in its answers):").AppendLine();
            foreach (var n in DistinctNotes(d.Notes).TakeLast(15)) s.AppendLine("- " + n);
            s.AppendLine();
        }

        s.AppendLine("## What to review by hand").AppendLine();
        if (d.Guard.Problems.Count == 0 && d.Guard.LinesToReview.Count == 0 && d.Guard.NewTestFiles.Count == 0)
            s.AppendLine("Nothing in the tests: no test file changed beyond the known NUnit 2 to 3 renames.").AppendLine();
        foreach (var p in d.Guard.Problems) s.AppendLine($"- **Problem:** {p}");
        if (d.Guard.Problems.Count > 0) s.AppendLine();
        if (d.Guard.NewTestFiles.Count > 0)
            s.AppendLine("New files in the test folders: " + string.Join(", ", d.Guard.NewTestFiles.Select(f => $"`{f}`")) + ".").AppendLine();
        if (d.Guard.LinesToReview.Count > 0)
        {
            s.AppendLine("Test lines that change (removed with -, added with +, with two unchanged lines around them):").AppendLine().AppendLine("```diff");
            s.Length -= "```diff".Length + Environment.NewLine.Length;
            foreach (var g in (d.Guard.ReviewDiff ?? d.Guard.LinesToReview).Select(Split).GroupBy(x => x.File))
            {
                s.AppendLine($"`{g.Key}`:").AppendLine().AppendLine("```diff");
                foreach (var x in g) s.AppendLine(x.Line);
                s.AppendLine("```").AppendLine();
            }
        }
        if (d.LeftOut.Count > 0)
        {
            s.AppendLine("Projects left out (this version does not migrate web, server-side WCF, WinForms, WPF or database designers):").AppendLine();
            foreach (var e in d.LeftOut) s.AppendLine("- " + e);
            s.AppendLine();
        }

        s.AppendLine("## Changed files").AppendLine();
        s.AppendLine("| File | Change | Why |").AppendLine("|---|---|---|");
        foreach (var (status, f) in d.Files)
        {
            var change = status switch { "A" => "added", "D" => "deleted", _ => "modified" };
            var reason = d.Reasons.TryGetValue(f, out var m) ? string.Join("; ", m.Distinct()) : "conversion without the model";
            s.AppendLine($"| `{f}` | {change} | {reason.Replace("|", "\\|")} |");
        }
        s.AppendLine();

        s.AppendLine("## Cost").AppendLine();
        s.AppendLine($"- Turns: {d.Turns}");
        s.AppendLine($"- Model calls: {d.Calls}");
        s.AppendLine($"- Tokens: {d.InputTokens:N0} input and {d.OutputTokens:N0} output");
        s.AppendLine($"- Cost: ${d.Cost:0.000}");
        s.AppendLine($"- Time: {d.Time.TotalMinutes:0.0} minutes").AppendLine();

        s.AppendLine("## Commits on the branch").AppendLine();
        foreach (var c in d.Commits) s.AppendLine("- " + c);
        return s.ToString();
    }

    static (string File, string Line) Split(string l)
    {
        var i = l.IndexOf(": ", StringComparison.Ordinal);
        return i < 0 ? ("", l) : (l[..i], l[(i + 2)..]);
    }

    /// <summary>
    /// The model often repeats the same note in several turns with other words. Keeps the latest of notes that share
    /// most of their words (more than half), in the order they were written.
    /// </summary>
    public static List<string> DistinctNotes(IEnumerable<string> notes)
    {
        static HashSet<string> Words(string n) => System.Text.RegularExpressions.Regex.Matches(System.Text.RegularExpressions.Regex.Replace(n, @"^Turn \d+: ", "").ToLowerInvariant(), @"[a-z0-9_.]{3,}").Select(m => m.Value).ToHashSet();
        var list = notes.Select(n => n.Replace("NOTE: ", "").Replace("NOTE:", "").Trim()).Where(n => n.Length > 0).ToList();
        var words = list.Select(Words).ToList();
        bool Similar(int a, int b) => words[a].Count > 0 && words[b].Count > 0 &&
            words[a].Intersect(words[b]).Count() * 2 > Math.Min(words[a].Count, words[b].Count);
        return list.Where((_, i) => !Enumerable.Range(i + 1, list.Count - i - 1).Any(j => Similar(i, j))).ToList();
    }
}

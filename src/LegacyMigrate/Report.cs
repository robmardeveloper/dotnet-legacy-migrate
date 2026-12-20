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
        s.AppendLine($"- **Result:** {d.Status}");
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
            foreach (var n in d.Notes.Distinct().TakeLast(15)) s.AppendLine("- " + n.Replace("NOTE:", "").Trim());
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
            s.AppendLine("Test lines that change (removed with -, added with +):").AppendLine().AppendLine("```diff");
            foreach (var l in d.Guard.LinesToReview)
            {
                var i = l.IndexOf(": ", StringComparison.Ordinal);
                s.AppendLine(i < 0 ? l : $"{l[(i + 2)..]}    // {l[..i]}");
            }
            s.AppendLine("```").AppendLine();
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
        s.AppendLine($"- Cost: {d.Cost:0.000} $");
        s.AppendLine($"- Time: {d.Time.TotalMinutes:0.0} minutes").AppendLine();

        s.AppendLine("## Commits on the branch").AppendLine();
        foreach (var c in d.Commits) s.AppendLine("- " + c);
        return s.ToString();
    }
}

using System.Text.RegularExpressions;

namespace LegacyMigrate;

public sealed record GuardResult(
    int BaselineTests, int BaselinePassingAfter, List<string> Missing,
    List<string> ModifiedTestFiles, List<string> NewTestFiles,
    List<string> Problems, List<string> LinesToReview, string Verdict, List<string>? ReviewDiff = null);

/// <summary>
/// Test guard: compares the test files of the starting commit with the current ones, without the model.
///  1. no baseline test disappears and all of them pass afterwards (by name),
///  2. there are no new [Ignore], Skip, [Explicit] or Assert.Inconclusive,
///  3. the number of asserts in each test file does not go down,
///  4. lists the modified and new test files,
///  5. with the lines that change beyond the known NUnit 2 to 3 renames,
///  6. and the asserts that run on modern .NET do not go down: those inside an #if only for .NET Framework do not count.
/// Verdict: "not clean" if a test is missing or there are problems, "review by hand" if test lines change, otherwise "clean".
/// </summary>
public static partial class TestGuard
{
    [GeneratedRegex(@"\[\s*Ignore|Skip\s*=|\[\s*Explicit|Assert\.Inconclusive|Assert\.Ignore|\[\s*Ignore\s*\(")]
    private static partial Regex Disabling();

    [GeneratedRegex(@"\b(Assert|Should|Expect|CollectionAssert|StringAssert)\b")]
    private static partial Regex Asserts();

    // An #if branch that is only compiled on .NET Framework: "#if NETFRAMEWORK", "#if NET45", "#if !NETCOREAPP"...
    [GeneratedRegex(@"^[ \t]*#if[ \t]+(?:NETFRAMEWORK|NET[234]\d*|!\s*NET(?:COREAPP|STANDARD|5_0_OR_GREATER)?)\b[^\n]*\n(?<si>.*?)^[ \t]*#(?:else|elif|endif)\b", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex FrameworkOnly();

    // Documented NUnit 2 to NUnit 3 renames, which do not change what the test checks.
    static readonly (Regex Pattern, string Replacement)[] Renames =
    [
        (new Regex(@"\bTestFixtureSetUp\b"), "OneTimeSetUp"),
        (new Regex(@"\bTestFixtureTearDown\b"), "OneTimeTearDown"),
        (new Regex(@"(\[\s*TestCase\s*\(.*?)\bResult\s*="), "${1}ExpectedResult ="),
    ];

    static int Active(string text) => Asserts().Matches(FrameworkOnly().Replace(text, "")).Count;

    static string Rename(string text)
    {
        foreach (var (pattern, replacement) in Renames) text = pattern.Replace(text, replacement);
        return text;
    }

    /// <summary>Only the file checks (2, 3 and 6), to check each turn without running the tests.</summary>
    public static List<string> Problems(Git git, string baseCommit, IReadOnlyList<string> folders) =>
        Compare(git, baseCommit, folders).Problems;

    public static GuardResult Check(Git git, string baseCommit, IReadOnlyList<string> folders, IReadOnlySet<string> baselineTests, IReadOnlySet<string> passing)
    {
        var (modified, added, problems, review, diff) = Compare(git, baseCommit, folders);
        var missing = baselineTests.Where(n => !passing.Contains(n)).Order(StringComparer.Ordinal).ToList();
        var verdict = missing.Count > 0 || problems.Count > 0 ? "not clean" : review.Count > 0 ? "review by hand" : "clean";
        return new(baselineTests.Count, baselineTests.Count(passing.Contains), missing.Take(50).ToList(), modified, added, problems, review.Take(80).ToList(), verdict, diff.Take(160).ToList());
    }

    static (List<string> Modified, List<string> Added, List<string> Problems, List<string> Review, List<string> Diff) Compare(Git git, string baseCommit, IReadOnlyList<string> folders)
    {
        string[] List(params string[] args) => git.Run([.. args, "--", .. folders]).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(f => f.EndsWith(".cs")).ToArray();
        // Changed since the starting commit (committed or not), minus the ones that did not exist. New: added and untracked.
        var modified = List("diff", "--name-only", "--diff-filter=a", baseCommit).ToList();
        var added = List("diff", "--name-only", "--diff-filter=A", baseCommit).Concat(List("ls-files", "--others", "--exclude-standard")).Distinct().ToList();
        var problems = new List<string>();
        var review = new List<string>();
        var diff = new List<string>();
        foreach (var f in modified)
        {
            var before = git.Show(baseCommit, f) ?? "";
            var path = Path.Combine(git.Root, f);
            if (!File.Exists(path)) { problems.Add($"{f}: test file deleted"); continue; }
            var after = Text.Read(path);
            int dBefore = Disabling().Matches(before).Count, dAfter = Disabling().Matches(after).Count;
            if (dAfter > dBefore) problems.Add($"{f}: disabled tests {dBefore} -> {dAfter}");
            var (renamed, current) = (Rename(before).Split('\n'), after.Split('\n'));
            foreach (var line in ChangedLines(renamed, current))
                review.Add($"{f}: {line}");
            foreach (var line in ChangedLines(renamed, current, context: 2))
                diff.Add($"{f}: {line}");
            int aBefore = Asserts().Matches(before).Count, aAfter = Asserts().Matches(after).Count;
            if (aAfter < aBefore) problems.Add($"{f}: asserts {aBefore} -> {aAfter}");
            else
            {
                int vBefore = Active(before), vAfter = Active(after);
                if (vAfter < vBefore)
                    problems.Add($"{f}: asserts that run on modern .NET {vBefore} -> {vAfter} (some asserts were moved into an #if only for .NET Framework)");
            }
        }
        return (modified, added, problems, review, diff);
    }

    /// <summary>
    /// The removed (-) and added (+) lines between two versions, using the longest common subsequence.
    /// With context, it also gives that many unchanged lines (starting with a space) around each change, and "..." between distant changes.
    /// </summary>
    public static List<string> ChangedLines(string[] a, string[] b, int context = 0)
    {
        int start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        int endA = a.Length, endB = b.Length;
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) { endA--; endB--; }
        int n = endA - start, m = endB - start;
        var output = new List<string>();
        if (n == 0 && m == 0) return output;
        // If the differing chunk is huge it is not aligned: all its lines are given.
        if ((long)n * m > 25_000_000)
        {
            output.AddRange(a[start..endA].Select(l => "-" + l));
            output.AddRange(b[start..endB].Select(l => "+" + l));
            return output;
        }
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[start + i] == b[start + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var ops = new List<string>();
        int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[start + x] == b[start + y]) { ops.Add(" " + a[start + x]); x++; y++; }
            else if (y >= m || (x < n && lcs[x + 1, y] >= lcs[x, y + 1])) ops.Add("-" + a[start + x++]);
            else ops.Add("+" + b[start + y++]);
        }
        if (context == 0) return ops.Where(o => o[0] != ' ').ToList();
        // The unchanged lines before and after the differing chunk, then keep only what is near a change.
        var all = a[Math.Max(0, start - context)..start].Select(l => " " + l).Concat(ops).Concat(a[endA..Math.Min(a.Length, endA + context)].Select(l => " " + l)).ToList();
        var near = new bool[all.Count];
        for (var i = 0; i < all.Count; i++)
            if (all[i][0] != ' ')
                for (var k = Math.Max(0, i - context); k <= Math.Min(all.Count - 1, i + context); k++) near[k] = true;
        for (var i = 0; i < all.Count; i++)
        {
            if (!near[i]) continue;
            if (i > 0 && !near[i - 1] && output.Count > 0) output.Add("...");
            output.Add(all[i]);
        }
        return output;
    }
}

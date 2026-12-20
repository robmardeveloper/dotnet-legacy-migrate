using System.Text.RegularExpressions;

namespace LegacyMigrate;

public sealed record Measurement(List<BuildError> Errors, List<TestResult> Results, List<string> FailingBaseline)
{
    /// <summary>
    /// Failures to compare turns: building with no errors is always better than any number of build errors,
    /// so in the build phase it counts 1,000,000 + errors and in the test phase, the baseline tests that do not pass.
    /// </summary>
    public long Failures => Errors.Count > 0 ? 1_000_000L + Errors.Count : FailingBaseline.Count;
    public string Describe() => Errors.Count > 0 ? Plural(Errors.Count, "build error", "build errors") : $"builds, {Plural(FailingBaseline.Count, "baseline test fails", "baseline tests fail")}";
    public static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
}

public sealed record Round(int Turn, string Phase, List<string> Files)
{
    public bool Undone { get; set; }
}

/// <summary>
/// The build → fix → build loop, then tests → fix. Hooks: OnImprovement (a commit every time the failures go down)
/// and the test guard on every turn (if a turn disables tests or removes asserts, it is undone).
/// </summary>
public sealed class Engine(Fixer fixer, string root, IReadOnlyList<string> projects, IReadOnlyList<string> tests,
    IReadOnlySet<string> baselineTests, string outputFolder, Action<string> log)
{
    public const int MaxWithoutProgress = 5;
    public const string OutOfMemory = "the machine ran out of memory while building (not a code error): free memory and run it again";
    public Action<string>? OnImprovement { get; init; }
    public Func<List<string>>? GuardProblems { get; init; }
    public Func<bool>? BudgetExhausted { get; init; }
    public Func<decimal>? Cost { get; init; }

    public string Status { get; private set; } = "unfinished";
    public List<object> History { get; } = [];
    public List<Round> Rounds { get; } = [];
    public long BestFailures { get; private set; } = long.MaxValue;
    public Measurement? Last { get; private set; }
    public int Turns { get; private set; }

    public bool Success => Status is "builds and tests pass" or "builds";

    // A name passes if one of its cases passes and none fails (with CanonicalName, several cases of a Theory can share a name).
    public static HashSet<string> Passing(List<TestResult> rs)
    {
        var passing = rs.Where(r => r.Outcome == "Passed").Select(r => r.Name).ToHashSet();
        passing.ExceptWith(rs.Where(r => r.Outcome == "Failed").Select(r => r.Name));
        return passing;
    }

    public List<BuildError> Build()
    {
        var errors = new List<BuildError>();
        foreach (var p in projects.Where(p => !tests.Contains(p)).Concat(tests))
        {
            var (_, e, output) = Builder.Build(p);
            errors.AddRange(e.Where(x => !errors.Contains(x)));
            if (e.Count == 0 && output.Contains("error")) log($"  warning: output contains 'error' but no recognised errors in {Path.GetFileName(p)}");
        }
        return errors;
    }

    public Measurement Test(List<BuildError> errors)
    {
        var results = new List<TestResult>();
        foreach (var t in tests)
            results.AddRange(Builder.Test(t, Path.Combine(outputFolder, "trx", Path.GetFileNameWithoutExtension(t))).Results);
        var passing = Passing(results);
        var failingBaseline = baselineTests.Count > 0 ? baselineTests.Where(n => !passing.Contains(n)).ToList() : results.Where(r => r.Outcome == "Failed").Select(r => r.Name).ToList();
        return Last = new(errors, results, failingBaseline);
    }

    /// <summary>Builds and, if it builds and there are tests, runs them. To measure the final state.</summary>
    public Measurement Measure()
    {
        var errors = Build();
        return errors.Count > 0 || tests.Count == 0 ? Last = new(errors, [], []) : Test(errors);
    }

    int withoutProgress;
    bool NoProgress(Measurement m, int turn)
    {
        if (m.Failures < BestFailures)
        {
            var before = BestFailures;
            BestFailures = m.Failures;
            withoutProgress = 0;
            if (before != long.MaxValue) OnImprovement?.Invoke($"Turn {turn}: {m.Describe()}");
            return false;
        }
        withoutProgress++;
        log($"  no progress: {withoutProgress} of {MaxWithoutProgress} (failures {m.Failures}, best {BestFailures})");
        return withoutProgress >= MaxWithoutProgress;
    }

    /// <summary>Is this measurement better than the best one seen? To decide what to do with the last turn, which has not been measured.</summary>
    public bool Improves(Measurement m) => m.Failures < BestFailures;

    public async Task Run(int maxTurns)
    {
        int? failingBefore = null; // baseline tests that failed in the last accepted test round
        for (var it = 1; it <= maxTurns; it++)
        {
            if (BudgetExhausted?.Invoke() == true) { Status = "budget exhausted"; break; }
            Turns = it;
            fixer.Turn = it;
            var errors = Build();
            log($"[{it}] build: {Measurement.Plural(errors.Count, "distinct error", "distinct errors")}, cost ${Cost?.Invoke() ?? 0:0.000}");
            if (Builder.MachineOutOfMemory(errors))
            {
                Last = new(errors, [], []);
                Status = OutOfMemory;
                History.Add(new { turn = it, phase = "out of memory" });
                break;
            }
            int applied;
            if (errors.Count > 0)
            {
                Last = new(errors, [], []);
                // Package downgrades (NU1605): fixed without the model, then it builds again.
                var downgrades = Converter.FixDowngrades(errors.Where(e => e.Code == "NU1605").Select(e => e.Message), projects);
                if (downgrades.Count > 0)
                {
                    foreach (var d in downgrades) log("  " + d);
                    History.Add(new { turn = it, phase = "rule", changes = downgrades });
                    if (it == maxTurns) Status = "turns exhausted";
                    continue;
                }
                if (NoProgress(Last, it)) { Status = $"no progress in {MaxWithoutProgress} turns"; break; }
                var files = errors.Where(e => e.File is not null).GroupBy(e => e.File!).OrderByDescending(g => g.Count()).Select(g => g.Key)
                    .Concat(projects).ToList();
                var guardBefore = GuardProblems?.Invoke() ?? [];
                applied = await fixer.FixAsync("Build errors", errors.Select(e => Rel(e.ToString())).ToList(), files);
                History.Add(new { turn = it, phase = "build", errors = errors.Count, applied });
                Record(it, "build errors", guardBefore);
            }
            else
            {
                if (tests.Count == 0) { Last = new(errors, [], []); Status = "builds"; break; }
                var m = Test(errors);
                log($"[{it}] tests: {Passing(m.Results).Count} pass, {Measurement.Plural(m.FailingBaseline.Count, "baseline test fails", "baseline tests fail")}");
                if (m.Results.Count > 0 && m.FailingBaseline.Count == 0) { Status = "builds and tests pass"; break; }
                if (NoProgress(m, it)) { Status = $"no progress in {MaxWithoutProgress} turns"; break; }
                // If the previous test round made the result worse, it is undone and the tests run again from the previous state.
                if (failingBefore is int before && m.FailingBaseline.Count > before)
                {
                    fixer.Undo($"with them {m.FailingBaseline.Count} baseline tests failed instead of {before}");
                    if (Rounds.Count > 0) Rounds[^1].Undone = true;
                    History.Add(new { turn = it, phase = "undo", failures = m.FailingBaseline.Count, before });
                    // failingBefore stays the same: the code is back to when "before" tests failed.
                    if (it == maxTurns) Status = "turns exhausted";
                    continue;
                }
                failingBefore = m.FailingBaseline.Count;
                var failures = m.Results.Where(r => r.Outcome != "Passed" && (baselineTests.Count == 0 || baselineTests.Contains(r.Name))).ToList();
                if (failures.Count == 0) { Status = "some baseline tests did not run"; log("  baseline tests missing from the results: " + string.Join(", ", m.FailingBaseline.Take(10))); break; }
                // The files that appear in the stack traces, library files first.
                var files = failures.SelectMany(f => Regex.Matches((f.Message ?? "") + "\n" + (f.StackTrace ?? ""), @" in (?<f>[A-Za-z]:\\[^\r\n]+?\.cs):line").Select(x => x.Groups["f"].Value))
                    .Where(f => f.StartsWith(root, StringComparison.OrdinalIgnoreCase)).GroupBy(f => f).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
                // If a test fails without going through repository code (for example it compares the returned value), the stack
                // trace cites no file: the test file is shown, which is named like its class.
                foreach (var f in failures.Where(f => !Regex.IsMatch((f.Message ?? "") + (f.StackTrace ?? ""), @" in [A-Za-z]:\\[^\r\n]+?\.cs:line")))
                {
                    var parts = f.Name.Split('(')[0].Split('.');
                    if (parts.Length < 2) continue;
                    var cls = parts[^2];
                    var found = tests.SelectMany(t => Directory.EnumerateFiles(Path.GetDirectoryName(t)!, cls + ".cs", SearchOption.AllDirectories)).FirstOrDefault();
                    if (found is not null && !files.Contains(found, StringComparer.OrdinalIgnoreCase)) files.Add(found);
                }
                var problems = failures.Take(30).Select(f => $"TEST {f.Name}: {f.Outcome}\n{Shorten(f.Message, 1500)}\n{Shorten(f.StackTrace, 1500)}").ToList();
                var guardBefore = GuardProblems?.Invoke() ?? [];
                applied = await fixer.FixAsync("Tests that passed on .NET Framework and now fail", problems, files);
                History.Add(new { turn = it, phase = "tests", failures = failures.Count, applied });
                Record(it, "failing tests", guardBefore);
            }
            if (it == maxTurns) Status = "turns exhausted";
        }
    }

    /// <summary>Records which files the turn touched and, if the test guard fires for something new, undoes it.</summary>
    void Record(int turn, string phase, List<string> guardBefore)
    {
        var round = new Round(turn, phase, fixer.EditedInRound.Select(Rel).ToList());
        Rounds.Add(round);
        if (GuardProblems is null || round.Files.Count == 0) return;
        var added = GuardProblems().Except(guardBefore).ToList();
        if (added.Count == 0) return;
        fixer.Undo("the test guard fired (" + string.Join("; ", added) + "): tests cannot be disabled and asserts cannot be removed");
        round.Undone = true;
        History.Add(new { turn, phase = "guard", problems = added });
    }

    string Rel(string s) => s.Replace(root + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
    static string Shorten(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n] + "…";
}

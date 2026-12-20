using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.AI;
using OpenAI;
using LegacyMigrate;

const string Usage = """
    Usage: dotnet legacy-migrate <.sln or .csproj> [more .sln or .csproj] [options]

      --target net10.0     target framework
      --model claude       claude (Claude Sonnet 5.5, needs ANTHROPIC_API_KEY) or local (qwen3-coder 30B on Ollama)
      --max-cost 3         spending cap in dollars
      --max-turns 20       cap on turns of the build → fix → test loop
      --baseline f.txt     tests that pass on .NET Framework, one per line (otherwise they are computed with Visual Studio)
      --dry-run            only checks git, the projects, what is left out and the baseline. Changes nothing.

    Works on a new branch (migrate/<target>) with one commit per turn that improves,
    and leaves the report in MIGRATION-REPORT.md.
    """;

Console.OutputEncoding = System.Text.Encoding.UTF8;
// Numbers with a decimal point in the console and the report, whatever the machine's language.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var clock = Stopwatch.StartNew();
var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

// Internal mode to compare the test guard with an earlier implementation on saved runs:
// legacy-migrate guard <repo> <test;folders> <baseline-tests.txt> <report.json>
if (args.Length == 5 && args[0] == "guard")
{
    var g = new Git(Path.GetFullPath(args[1]));
    var baselineG = File.ReadAllLines(args[3]).Where(l => l.Trim() != "").Select(l => Builder.CanonicalName(l.Trim())).ToHashSet();
    var reportG = JsonDocument.Parse(File.ReadAllText(args[4])).RootElement;
    var namesG = reportG.TryGetProperty("passingNames", out var pn) ? pn : reportG.GetProperty("pasanNombres");
    var passingG = namesG.EnumerateArray().Select(e => e.GetString()!).ToHashSet();
    Console.WriteLine(JsonSerializer.Serialize(TestGuard.Check(g, "HEAD", args[2].Split(';'), baselineG, passingG), json));
    return 0;
}

var paths = args.Where(a => !a.StartsWith("--")).ToList();
var options = new Dictionary<string, string>();
for (var i = 0; i < args.Length; i++)
    if (args[i].StartsWith("--"))
    {
        if (args[i] is "--dry-run" or "--help") { options[args[i][2..]] = "yes"; continue; }
        if (i + 1 >= args.Length) return Stop($"missing value for {args[i]}");
        options[args[i][2..]] = args[++i];
        paths.Remove(args[i]);
    }
if (paths.Count == 0 || options.ContainsKey("help")) { Console.WriteLine(Usage); return paths.Count == 0 ? 2 : 0; }
var known = new[] { "target", "model", "max-cost", "max-turns", "baseline", "dry-run" };
if (options.Keys.FirstOrDefault(k => !known.Contains(k)) is string unknown) return Stop($"unknown option --{unknown}\n\n{Usage}");

var target = options.GetValueOrDefault("target", "net10.0");
var model = options.GetValueOrDefault("model", "claude") switch
{
    "claude" => "claude:claude-sonnet-5-5",
    "local" => "ollama:qwen3-coder:30b",
    var m when m.StartsWith("claude:") || m.StartsWith("ollama:") => m,
    var m => null,
};
if (model is null) return Stop("--model must be claude or local");
if (!int.TryParse(options.GetValueOrDefault("max-turns", "20"), out var maxTurns) || maxTurns < 1) return Stop("--max-turns must be a number greater than 0");
if (!decimal.TryParse(options.GetValueOrDefault("max-cost", "3"), NumberStyles.Number, CultureInfo.InvariantCulture, out var budget)) return Stop("--max-cost must be a number, with a dot for decimals");
var dryRun = options.ContainsKey("dry-run");

// Prices per million tokens (input, output), from the Anthropic documentation. The local model costs 0.
(decimal Input, decimal Output)? price = model switch
{
    "claude:claude-sonnet-5-5" => (2m, 10m),
    "claude:claude-opus-5-5" => (4m, 20m),
    _ when model.StartsWith("claude:") => null,
    _ => (0m, 0m),
};
if (price is null) return Stop($"I don't know the price of {model}, so I couldn't respect --max-cost");
var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
if (model.StartsWith("claude:") && string.IsNullOrWhiteSpace(apiKey) && !dryRun)
    return Stop("the ANTHROPIC_API_KEY environment variable with your Anthropic API key is missing (or use --model local)");

// 1. Git: the repository must be in git with no uncommitted changes. It never works on code without a copy.
foreach (var r in paths)
    if (!File.Exists(r) || !(r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || r.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        return Stop($"{r} is not an existing .sln or .csproj");
var root = Git.FindRoot(Path.GetDirectoryName(Path.GetFullPath(paths[0]))!);
if (root is null) return Stop("the folder is not in a git repository. Commit first: the tool only works on code that can be recovered.");
var git = new Git(root);
if (git.Try("rev-parse", "--verify", "-q", "HEAD").Code != 0) return Stop("the repository has no commits yet");
var uncommitted = git.UncommittedChanges();
if (uncommitted.Count > 0)
    return Stop("there are uncommitted changes. Commit or discard them before migrating:\n  " + string.Join("\n  ", uncommitted.Take(10)));
var branch = $"migrate/{target}";
if (git.BranchExists(branch)) return Stop($"branch {branch} already exists. Delete or rename it to start over.");
var baseCommit = git.Head();
var sourceBranch = git.Branch();

// The work folder is created once it is known the run can go on. Until then the log is kept in memory.
var workFolder = Path.Combine(Path.GetTempPath(), "legacy-migrate", $"{Path.GetFileName(root)}-{DateTime.Now:yyyyMMdd-HHmmss}");
StreamWriter? logWriter = null;
var pendingLog = new List<string>();
void Log(string s) { Console.WriteLine(s); if (logWriter is null) pendingLog.Add(s); else logWriter.WriteLine(s); }
Log($"Repository: {root} (commit {baseCommit[..10]}{(sourceBranch is null ? "" : ", branch " + sourceBranch)})");

// 2. Projects: the ones given (a .sln brings all of its own) and the ones they reference. What is out of scope stops the run or is left out.
var requested = paths.SelectMany(r => r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ? Projects.FromSolution(r) : [Path.GetFullPath(r)]).ToList();
var outOfScope = requested.Select(p => (p, reason: Projects.OutOfScopeReason(p))).Where(x => x.reason is not null).ToDictionary(x => x.p, x => x.reason!, StringComparer.OrdinalIgnoreCase);
var leftOut = new List<string>();
// From a .sln, the applications it cannot migrate are left out, along with whatever depends on them.
// If a specific project that is out of scope was asked for, it stops.
var requestedDirectly = paths.Where(r => !r.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
if (outOfScope.Keys.FirstOrDefault(requestedDirectly.Contains) is string direct)
    return Stop($"{Rel(direct)} is out of scope for this version: {outOfScope[direct]}. It only migrates class libraries, console apps and tests.");
foreach (var (p, reason) in outOfScope) leftOut.Add($"{Rel(p)}: {reason}");
requested = requested.Where(p => !outOfScope.ContainsKey(p)).ToList();
foreach (var p in requested.ToList())
    if (!requestedDirectly.Contains(p) && Projects.WithReferences([p]).FirstOrDefault(r => Projects.OutOfScopeReason(r) is not null) is string dep)
    {
        leftOut.Add($"{Rel(p)}: depends on {Rel(dep)}, which is left out");
        requested.Remove(p);
    }
var projects = Projects.WithReferences(requested);
foreach (var p in projects)
    if (Projects.OutOfScopeReason(p) is string reason)
        return Stop($"{Rel(p)} is out of scope for this version ({reason}) and a project being migrated needs it. This version migrates class libraries, console apps and tests.");
if (projects.Count == 0) return Stop("there are no projects to migrate");
var tests = projects.Where(Projects.IsTestProject).ToList();
Log($"Projects ({projects.Count}): {string.Join(", ", projects.Select(Rel))}");
Log($"Test projects ({tests.Count}): {(tests.Count == 0 ? "none: it will only check that it builds" : string.Join(", ", tests.Select(Rel)))}");
foreach (var e in leftOut) Log("Left out: " + e);

Directory.CreateDirectory(workFolder);
logWriter = new StreamWriter(Path.Combine(workFolder, "migration.log"), append: false) { AutoFlush = true };
foreach (var l in pendingLog) logWriter.WriteLine(l);
Log($"Work folder (log, technical report and model requests): {workFolder}");

// 3. Baseline: the tests that pass on .NET Framework, from --baseline or computed with Visual Studio.
HashSet<string> baselineTests = [];
string baselineSource;
if (options.TryGetValue("baseline", out var baselineFile))
{
    if (!File.Exists(baselineFile)) return Stop($"{baselineFile} does not exist");
    baselineTests = File.ReadAllLines(baselineFile).Where(l => l.Trim() != "").Select(l => Builder.CanonicalName(l.Trim())).ToHashSet();
    baselineSource = $"list given with --baseline ({baselineTests.Count} tests)";
}
else if (tests.Count > 0)
{
    Log("Computing the baseline on .NET Framework 4.8 (in a separate copy, the repository is not touched)...");
    var r = Baseline.Compute(git, baseCommit, projects, tests, workFolder, Log);
    if (r.Passing is null)
        return Stop($"I couldn't work out which tests pass on .NET Framework: {r.Explanation}\n\n" +
            "Run the tests on .NET Framework your own way and give me the ones that pass, one per line, with --baseline tests.txt " +
            "(full name: Namespace.Class.Method, as Visual Studio shows it).");
    baselineTests = r.Passing.Select(Builder.CanonicalName).ToHashSet();
    baselineSource = $"computed with Visual Studio, {baselineTests.Count} tests pass on .NET Framework 4.8";
    File.WriteAllLines(Path.Combine(workFolder, "baseline-tests.txt"), baselineTests.Order(StringComparer.Ordinal));
}
else baselineSource = "no test projects";
Log($"Baseline: {baselineSource}");
if (tests.Count > 0 && baselineTests.Count == 0) return Stop("no test passes on .NET Framework: without a baseline the migration cannot be checked");
if (dryRun) { Log("Check finished (--dry-run): nothing was changed."); return 0; }

// 4. New branch and conversion without the model, in one commit.
git.Run("checkout", "-q", "-b", branch);
Log($"Branch {branch} created from {baseCommit[..10]}");
var untrackedAtStart = git.Untracked();
var conversion = new List<string>();
var reasons = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
void AddReason(string file, string m) { if (!reasons.TryGetValue(file, out var l)) reasons[file] = l = []; l.Add(m); }
foreach (var p in projects)
    if (Converter.IsOldFormat(p) || !File.ReadAllText(p).Contains($"<TargetFramework>{target}</TargetFramework>"))
    {
        var changes = Converter.Convert(p, target, Log, keepOriginals: false);
        conversion.AddRange(changes.Select(c => c.StartsWith(Path.GetFileName(p) + ": ") ? c : $"{Path.GetFileName(p)}: {c}"));
        AddReason(Rel(p).Replace('\\', '/'), string.Join(", ", changes.Select(c => c.Replace(Path.GetFileName(p) + ": ", ""))));
        AddReason(Rel(Path.Combine(Path.GetDirectoryName(p)!, "packages.config")).Replace('\\', '/'), "packages move into the .csproj as PackageReference");
    }
git.Commit($"Conversion to {target} without the model: SDK format, packages and test framework\n\n" + string.Join("\n", conversion.Select(c => "- " + c)), untrackedAtStart);

// 5. The loop with the model.
var (chat, temperature) = CreateClient(model, apiKey);
// The local model works with a 32k context: shorter prompts and capped output so it is not truncated.
var fixer = model.StartsWith("ollama:")
    ? new Fixer(chat, root, Log, temperature, maxProblems: 20, maxChars: 24_000, maxOutput: 4096) { Target = target }
    : new Fixer(chat, root, Log, temperature) { Target = target };
fixer.AnswersFolder = Path.Combine(workFolder, "answers");
decimal Cost() => (fixer.InputTokens * price.Value.Input + fixer.OutputTokens * price.Value.Output) / 1_000_000m;
var testFolders = tests.Select(t => Rel(Path.GetDirectoryName(t)!).Replace('\\', '/')).Select(c => c == "" ? "." : c).Distinct().ToList();
var engine = new Engine(fixer, root, projects, tests, baselineTests, workFolder, Log)
{
    Cost = Cost,
    BudgetExhausted = () => price.Value.Input > 0 && Cost() >= budget,
    GuardProblems = testFolders.Count == 0 ? null : () => TestGuard.Problems(git, baseCommit, testFolders),
    OnImprovement = m => { if (git.Commit(m, untrackedAtStart)) Log($"  commit: {m}"); },
};
Log($"Migrating to {target} with {model}, up to {maxTurns} turns and ${budget}");
await engine.Run(maxTurns);

// 6. Final state: what is saved on the branch must have been measured.
Measurement final;
if (engine.Status == Engine.OutOfMemory)
    final = engine.Last!; // building again would run out of memory again: the branch keeps the last commit as it is.
else if (engine.Success)
{
    final = engine.Last!;
    git.Commit($"Final turn: {(tests.Count == 0 ? "builds" : "builds and every baseline test passes")}", untrackedAtStart);
}
else
{
    // The last turn has not been measured or did not improve: it is measured and saved only if it improves. Otherwise it goes back
    // to the last commit and the discarded change is left as a patch in the work folder.
    final = engine.Measure();
    if (engine.Improves(final)) git.Commit($"Last turn: {final.Describe()}", untrackedAtStart);
    else if (git.UncommittedChanges().Count > 0)
    {
        File.WriteAllText(Path.Combine(workFolder, "discarded.patch"), git.Run("diff"));
        git.ResetToLastCommit(untrackedAtStart);
        Log("  the last turn did not improve: back to the last commit (the discarded change is in discarded.patch)");
        final = engine.Measure();
    }
}

// 7. Test guard and report.
var passing = Engine.Passing(final.Results);
var guard = TestGuard.Check(git, baseCommit, testFolders.Count == 0 ? ["."] : testFolders, baselineTests, passing);
foreach (var round in engine.Rounds.Where(r => !r.Undone))
    foreach (var f in round.Files) AddReason(f.Replace('\\', '/'), $"turn {round.Turn} ({round.Phase})");
var files = git.Run("diff", "--name-status", "--no-renames", baseCommit, "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToList();
var commits = git.Run("log", "--format=%h %s", "--reverse", $"{baseCommit}..HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
var status = engine.Status;
var data = new ReportData(baseCommit, sourceBranch, target, DisplayName(model), status, baselineSource, baselineTests, final, guard, files, reasons,
    commits, fixer.Notes, leftOut, engine.Turns, fixer.Calls, fixer.InputTokens, fixer.OutputTokens, Cost(), clock.Elapsed);
File.WriteAllText(Path.Combine(root, "MIGRATION-REPORT.md"), Report.Markdown(data));
git.Commit("Migration report (MIGRATION-REPORT.md)", untrackedAtStart);

var technical = new
{
    root, model, target, status, baseCommit, branch,
    minutes = Math.Round(clock.Elapsed.TotalMinutes, 1),
    calls = fixer.Calls, inputTokens = fixer.InputTokens, outputTokens = fixer.OutputTokens,
    costDollars = Math.Round(Cost(), 3),
    conversion, history = engine.History,
    tests = new { total = final.Results.Count, passed = final.Results.Count(r => r.Outcome == "Passed"), baselineTotal = baselineTests.Count },
    passingNames = passing.Order(StringComparer.Ordinal).ToList(),
    guard,
};
File.WriteAllText(Path.Combine(workFolder, "report.json"), JsonSerializer.Serialize(technical, json));
Log($"Result: {status}. Test guard: {guard.Verdict} ({guard.BaselinePassingAfter} of {guard.BaselineTests} tests). " +
    $"{Measurement.Plural(fixer.Calls, "call", "calls")}, ${Cost():0.000}, {clock.Elapsed.TotalMinutes:0.0} min.");
Log($"Branch {branch} with the report in MIGRATION-REPORT.md. To go back: git checkout {sourceBranch ?? baseCommit[..10]}");
if (status == Engine.OutOfMemory) return 2;
return engine.Success && guard.Verdict != "not clean" ? 0 : 1;

string Rel(string s) { var r = Path.GetRelativePath(root, s); return r == "." ? "" : r; }

static int Stop(string reason)
{
    Console.Error.WriteLine("Cannot continue: " + reason);
    return 2;
}

static string DisplayName(string model) => model switch
{
    "claude:claude-sonnet-5-5" => "Claude Sonnet 5.5",
    "ollama:qwen3-coder:30b" => "qwen3-coder 30B, local (Ollama)",
    _ => model,
};

static (IChatClient, float?) CreateClient(string model, string? apiKey)
{
    if (model.StartsWith("claude:"))
    {
        var client = new AnthropicClient { ApiKey = apiKey!.Trim() };
        return (client.AsIChatClient(model["claude:".Length..], 32_000), null);
    }
    var options = new OpenAIClientOptions { Endpoint = new Uri("http://127.0.0.1:11434/v1"), NetworkTimeout = TimeSpan.FromMinutes(30) };
    var chat = new OpenAI.Chat.ChatClient(model["ollama:".Length..], new ApiKeyCredential("ollama"), options);
    return (chat.AsIChatClient(), 0f);
}

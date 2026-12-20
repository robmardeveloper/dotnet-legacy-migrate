# dotnet legacy-migrate

[![CI](https://github.com/robmardeveloper/dotnet-legacy-migrate/actions/workflows/ci.yml/badge.svg)](https://github.com/robmardeveloper/dotnet-legacy-migrate/actions/workflows/ci.yml)

A command-line tool that migrates .NET Framework class libraries to modern .NET (net10.0 by default) and proves the result with the library's own tests. It runs on Windows, because it builds the original code on .NET Framework first.

It converts the projects without a model, then lets a model fix what no longer builds or passes, one turn at a time. It works on a new git branch and never changes a test without telling you. At the end it leaves a `MIGRATION-REPORT.md` on the branch with what changed, why, and what you should review by hand.

## Results

Ten open-source libraries that only exist for .NET Framework, chosen before running any model: permissive license, NUnit, xUnit or MSTest tests that pass on .NET Framework 4.8, no official port to modern .NET, between 3,000 and 42,000 lines of C#. Each one was migrated from a fresh clone, with default settings, in a single run. The tool was developed and tuned against these ten, so ShortBus below is the fairer test.

A library counts as migrated when it builds on net10.0 and **every test that passed on .NET Framework 4.8 passes on net10.0**.

| Library | Size | Test framework | Claude Sonnet 5.5 | Test guard | Cost | qwen3-coder 30B (local) |
|---|---|---|---|---|---|---|
| [JsonFx](https://github.com/jsonfx/jsonfx) | ~42k lines | xUnit 1 | **685 / 685** | reviewed by hand, OK | $0.73 | 0 / 685 |
| [Nini](https://github.com/bmatzelle/nini) | ~10k | NUnit 2.6 | **164 / 164** | clean | $0.04 | 0 / 164 |
| [IntXLib](https://github.com/devoyster/IntXLib) | ~7k | NUnit 2.6 | **169 / 169** | clean | $0.02 | **169 / 169** |
| [Nustache](https://github.com/jdiamond/Nustache) | ~8k | NUnit 2.6 | **187 / 187** | reviewed by hand, OK | $0.07 | 186 / 187 |
| [Metrics.NET](https://github.com/etishor/Metrics.NET) | ~17k | xUnit | **168 / 168** | reviewed by hand, OK | $0.63 | 155 / 168 |
| [NReadability](https://github.com/marek-stoj/NReadability) | ~16k | NUnit 2.5 | **150 / 150** | reviewed by hand, OK | $0.06 | **150 / 150** |
| [VBF](https://github.com/Ninputer/VBF) | ~18k | NUnit 2.6 | **39 / 39** | clean | $0.03 | 0 / 39 |
| [ExtraLINQ](https://github.com/mariusschulz/ExtraLINQ) | ~3k | xUnit 1.9 | **163 / 163** | clean | $0 (no model call) | **163 / 163** |
| [LoreSoft.MathExpressions](https://github.com/loresoft/Calculator) | ~3k | NUnit 2.6 | **34 / 34** | reviewed by hand, OK | $0.02 | **34 / 34** |
| [CLAP](https://github.com/adrianaisemberg/CLAP) | ~12k | NUnit 2.5 | **186 / 186** | reviewed by hand, OK | $0.24 | 147 / 186 |
| **Total** | | | **10 of 10** | | **$1.84** | **4 of 10, $0** |

The numbers are the tests that pass on .NET Framework 4.8 on the same machine (the baseline). Tests that already failed there are left out on both sides. JsonFx has 685 tests in its baseline: one more test compares the order of a dynamic object's properties, which is flaky on .NET Framework too.

"Reviewed by hand, OK" means the test guard listed changed test lines and a person read them. In every case they were equivalent rewrites for NUnit 3, xUnit 2 or modern .NET, with the same asserts: `Assert.IsNotNullOrEmpty` becoming `Is.Not.Null.And.Not.Empty`, `JavaScriptSerializer` replaced by Newtonsoft.Json in a test helper, xUnit 1 `Timeout` attributes removed, a reason added to an `[Ignore]` that was already there, a type alias where a name clashed.

**Metrics.NET** was the hardest one. Its web adapter used Nancy 1, which cannot run on modern .NET, so the model moved the adapter and its tests to Nancy 2: new route syntax, an async test browser wrapped to keep the tests synchronous, and FluentAssertions' event monitor replaced by a plain event handler. It also turned off parallel test runs, because the library keeps static state and xUnit 1 ran tests one at a time. Every assert is still there.

**A library the tool was never tuned on:** [ShortBus](https://github.com/mhinze/ShortBus) (9 projects, NUnit 2.5) migrates with 22 / 22 tests and a clean guard with both models, for about $0.04 with Claude.

**The local model** is free and keeps the code on your machine, but it needs about 19 GB of free memory and it is weaker on .NET internals. It migrated 4 of 10 (5 of 11 with ShortBus). Its results vary more from run to run: Nini and Nustache passed with it in an earlier run of the tool and stopped this time, Nini on a missing configuration package and Nustache one test short. Treat it as a first pass that needs review. In Metrics.NET it also turned an `Assert.DoesNotThrow` into an `Assert.ThrowsAny`, so the test checks the opposite. The guard listed that line, and the run was not clean anyway because 13 tests still failed. Claude varies too: a library that passes in one run can stop on a different fix in the next.

### Three libraries used while building the first prototype (measured with this version)

| Library | Claude Sonnet 5.5 | Test guard | Cost |
|---|---|---|---|
| [DotLiquid](https://github.com/dotliquid/dotliquid) | 366 / 366 | clean | $0.09 |
| [DynamicExpresso](https://github.com/dynamicexpresso/DynamicExpresso) | 221 / 221 | clean | $0.16 |
| Fasterflect | 263 / 264 + 1 rewritten test flagged for manual review | review by hand | $0.16 |

Fasterflect has one test that cannot pass on modern .NET without changing what it checks: it counts the types whose name contains "Engine" in the assembly of `int`, and that assembly is `mscorlib` on .NET Framework and `System.Private.CoreLib` on modern .NET. The model made two fixes in the library for other tests: the public key tokens of the modern .NET runtime assemblies, so they count as system assemblies, and the cloning of arrays and dictionaries, whose private fields changed. It did not change the library to make this test pass, and said so in its notes. It rewrote the test to search for two marker types it added to the test assembly. The test passes, but it no longer checks the same thing. The guard flagged it as "review by hand" with the exact lines, and that is where a person has to decide. The full report of that run is in [docs/example-MIGRATION-REPORT.md](docs/example-MIGRATION-REPORT.md).

## Why a test guard

"The tests pass" is not enough when a model can edit the tests. A model can make a test pass by moving its body inside `#if NETFRAMEWORK` with an empty `#else`: the test still runs, and checks nothing on modern .NET. The local model did exactly that once with Nustache, and the guard returns "not clean" on that run. So the tool compares every test file with the starting commit, without the model:

1. no baseline test disappears, and all of them pass afterwards (by name)
2. no new `[Ignore]`, `Skip`, `[Explicit]` or `Assert.Inconclusive`
3. the number of asserts in each test file does not go down
4. the asserts that run on modern .NET do not go down (those inside an `#if` only for .NET Framework do not count)
5. it lists every changed test line, apart from the known NUnit 2 to 3 renames

The verdict is **not clean** if a test is missing or a rule is broken, **review by hand** if test lines change, and **clean** otherwise. The guard also runs on every turn: a turn that disables tests or removes asserts is undone, even if it lowers the number of failures.

## Example run

ShortBus, the library the tool was never tuned on, with Claude and default settings:

```
C:\src\ShortBus> dotnet legacy-migrate ShortBus.Tests\ShortBus.Tests.csproj
Repository: C:\src\ShortBus (commit f0bb38e960, branch master)
Projects (9): ShortBus.Tests\ShortBus.Tests.csproj, ShortBus.Autofac\ShortBus.Autofac.csproj, ...
Test projects (1): ShortBus.Tests\ShortBus.Tests.csproj
Work folder (log, technical report and model requests): %TEMP%\legacy-migrate\ShortBus-20261220-214821
Computing the baseline on .NET Framework 4.8 (in a separate copy, the repository is not touched)...
  ShortBus.Tests.csproj uses packages missing from its packages.config: Castle.Windsor.3.2.1
  restoring packages for ShortBus.Tests.csproj
  restoring packages for ShortBus.Autofac.csproj
  restoring packages for ShortBus.Ninject.csproj
  restoring packages for ShortBus.SimpleInjector.csproj
  restoring packages for ShortBus.StructureMap.csproj
  restoring packages for ShortBus.Unity.csproj
  restoring packages for ShortBus.Windsor.csproj
  building ShortBus.Tests.csproj on .NET Framework 4.8
  downloading the test adapter NUnitTestAdapter 2.3.0 from nuget.org
  running the tests in ShortBus.Tests.dll
  22 of 22 tests pass in ShortBus.Tests.dll
Baseline: computed with Visual Studio, 22 tests pass on .NET Framework 4.8
Branch migrate/net10.0 created from f0bb38e960
ShortBus.Tests.csproj: SDK format, target net10.0, 10 packages
NUnit 2.5.9.10348 → 3.14.0 (NUnit 2 does not work with dotnet test)
ShortBus.Autofac.csproj: SDK format, target net10.0, 1 package
ShortBus.Markers.csproj: SDK format, target net10.0, 0 packages
ShortBus.Ninject.csproj: SDK format, target net10.0, 1 package
ShortBus.SimpleInjector.csproj: SDK format, target net10.0, 1 package
ShortBus.StructureMap.csproj: SDK format, target net10.0, 1 package
ShortBus.Unity.csproj: SDK format, target net10.0, 1 package
ShortBus.Windsor.csproj: SDK format, target net10.0, 2 packages
ShortBus.csproj: SDK format, target net10.0, 0 packages
Migrating to net10.0 with claude:claude-sonnet-5-5, up to 20 turns and $3
[1] build: 4 distinct errors, cost $0.000
  applied 2 edits: ShortBus.Tests/Example/AutofacBasicExample.cs
[2] build: 0 distinct errors, cost $0.020
[2] tests: 21 pass, 1 baseline test fails
  commit: Turn 2: builds, 1 baseline test fails
  no edits. Start of the answer: I can't safely edit the project file without seeing it. Castle.Windsor needs the `System.Security.Permissions` assembly at runtime, which...
  NOTE: Please show me `ShortBus.Tests/ShortBus.Tests.csproj` so I can add `<PackageReference Include="System.Security.Permissions" Version="9.0.0" />...
  requested: ShortBus.Tests/ShortBus.Tests.csproj
[3] build: 0 distinct errors, cost $0.029
[3] tests: 21 pass, 1 baseline test fails
  no progress: 1 of 5 (failures 1, best 1)
  applied: ShortBus.Tests/ShortBus.Tests.csproj
  NOTE: If the error persists, show me `ShortBus.Windsor/ShortBus.Windsor.csproj` to check the Castle.Windsor and Castle.Core versions it uses.
  requested: ShortBus.Windsor/ShortBus.Windsor.csproj
[4] build: 0 distinct errors, cost $0.042
[4] tests: 22 pass, 0 baseline tests fail
Result: builds and tests pass. Test guard: clean (22 of 22 tests). 3 calls, $0.042, 1.5 min.
Branch migrate/net10.0 with the report in MIGRATION-REPORT.md. To go back: git checkout master
```

The full report of a harder run, Fasterflect with one rewritten test for review, is in [docs/example-MIGRATION-REPORT.md](docs/example-MIGRATION-REPORT.md).

## How it works

```
dotnet legacy-migrate <.sln or .csproj> [more .sln or .csproj] [options]
```

1. **Checks** that the repository is in git with no pending changes, and stops otherwise. It never works on code without a copy.
2. **Leaves out** what it cannot migrate yet and says why: WinForms and WPF applications, ASP.NET MVC and System.Web, WCF services, F# and Visual Basic projects, and anything that depends on them.
3. **Baseline:** builds the tests on .NET Framework 4.8 in a temporary folder, with Visual Studio's MSBuild and vstest, and keeps the list of tests that pass. You can give your own list with `--baseline`.
4. **Converts without a model** on a new branch `migrate/net10.0`: old `.csproj` to SDK format, `packages.config` to `PackageReference`, the new target, and the test framework (NUnit 2 to 3, xUnit 1 to 2, old MSTest to MSTest 3). One commit.
5. **Build → fix → test loop.** The model gets the build errors or the failing tests, can ask for the files it needs, and answers with search-and-replace edits. A commit every time the number of failures goes down. A turn that makes things worse is undone. It stops after 5 turns without progress, at `--max-turns`, or at `--max-cost`.
6. **Report:** writes `MIGRATION-REPORT.md` on the branch: tests before and after, every changed file and why, the lines to review by hand, the tests that still fail with their error and the model's explanation, turns, tokens, cost and time.

Options:

| Option | Default | |
|---|---|---|
| `--target` | `net10.0` | target framework |
| `--model` | `claude` | `claude` (Claude Sonnet 5.5, needs `ANTHROPIC_API_KEY`) or `local` (qwen3-coder 30B on Ollama) |
| `--max-cost` | `3` | spending cap in dollars |
| `--max-turns` | `20` | cap on turns of the loop |
| `--baseline` | | file with the tests that pass on .NET Framework, one per line |
| `--dry-run` | | only checks git, the projects, what is left out and the baseline |

## Install

Requirements: Windows, the .NET 10 SDK, and Visual Studio 2022 or its Build Tools with the testing component (for the baseline, unless you give `--baseline`). For `--model claude`, an Anthropic API key in `ANTHROPIC_API_KEY`. For `--model local`, [Ollama](https://ollama.com) with `qwen3-coder:30b`.

The tool is not on NuGet yet. From a clone of this repository:

```
dotnet pack src/LegacyMigrate -c Release
dotnet tool install --global --add-source nupkg dotnet-legacy-migrate
dotnet legacy-migrate path/to/MyLibrary.sln --dry-run
```

## Known limitations

- Class libraries only. Desktop, web and WCF projects are detected and left out.
- The converter merges the compilation constants of every build configuration. In JsonFx this brought in `SILVERLIGHT`, and the model had to remove that branch.
- A `.snk` key file with only the public key needs `PublicSign`. Claude adds it, the local model does not (that is why VBF fails with it).
- The guard counts asserts but does not notice an assert that changes meaning, such as `DoesNotThrow` becoming `Throws` (it happened with the local model in Metrics.NET, see above). It lists the line for review, but the verdict depends on other rules.
- Results vary between runs of the same model, more with the local one.

## License

MIT

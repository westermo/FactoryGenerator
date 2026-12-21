---
name: run-benchmarks
description: Run the FactoryGenerator BenchmarkDotNet suites (runtime resolve/construction and source-generator cold/incremental runs) and compare results against a baseline. Use when a change could affect generated-container runtime performance or generator/IDE performance, or when asked about performance regressions.
---

# Running the benchmarks

`Benchmarking/Benchmarks` is a BenchmarkDotNet console app (`BenchmarkSwitcher`) with two classes:

| Class | Measures | Config |
|---|---|---|
| `ResolveBenchmarks` | Runtime cost of the generated `Inheritor.Generated.DependencyInjectionContainer` (from `Tests/TestData`): resolve transient/scoped/singleton/collections, container and scope creation | `AccurateMicroBenchmarkConfig` |
| `GeneratorBenchmarks` | Generator cost: `Cold_*` full compilation + generator runs, `Incremental_*` reruns after edits (IDE typing scenario) | `AccurateColdStartConfig` |

The configs live in `BenchmarkConfigs.cs`; don't swap them for `ShortRunJob` or other quick presets (the file explains why).

## Commands

Run from `Benchmarking/Benchmarks` (as CI does) so artifacts land in `Benchmarking/Benchmarks/BenchmarkDotNet.Artifacts/`. Always use Release.

```powershell
cd Benchmarking/Benchmarks
dotnet run -c Release -- --list flat                                   # list benchmark names
dotnet run -c Release -- --filter '*ResolveBenchmarks.ResolveChain'     # one benchmark (about a minute)
dotnet run -c Release -- --filter '*ResolveBenchmarks*'                 # runtime suite
dotnet run -c Release -- --filter '*GeneratorBenchmarks.Incremental_*'  # generator incremental scenarios
dotnet run -c Release --exporters json --filter '*'                     # full run, same as CI (slow)
```

Reports (`*-report-github.md`, `.csv`, `.html`, `-full-compressed.json`) are written to `BenchmarkDotNet.Artifacts/results/`. Delete
`BenchmarkDotNet.Artifacts/` afterwards; it must not be committed.

## Comparing against a baseline

Results are only comparable on the same machine, so run the same `--filter` on the base revision (for example in a separate `git worktree`) and on the change,
then compare the `Mean` and `Allocated` columns of the `*-report-github.md` files. Treat differences within the reported `Error` as noise. Re-run before
attributing a small change to the code.

On every push to `main`, `.github/workflows/benchmark.yml` runs the full suite and publishes both report JSONs to the `gh-pages` benchmark history, with an
alert threshold of 200% that does not fail the build.

## When changing benchmarks

- `ResolveBenchmarks` constructs the container directly (`new DependencyInjectionContainer(default, default, new NonInjectedClass())`). Changing the
  constructor of the `Inheritor` test container, for example by adding a `[Boolean]` key or an externally provided value in `Tests/TestData`, requires updating it here too.
- CI reads `Benchmarks.ResolveBenchmarks-report-full-compressed.json` and `Benchmarks.GeneratorBenchmarks-report-full-compressed.json`, so keep the class names
  and the `[JsonExporterAttribute.FullCompressed]` exporter, or update `benchmark.yml` to match.

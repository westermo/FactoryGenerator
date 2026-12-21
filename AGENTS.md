# FactoryGenerator – agent guide

FactoryGenerator is a compile-time IoC container: Roslyn incremental source generators turn `[Inject]`-attributed types into
generated container (or containerless construction) code. User-facing documentation lives in `README.md`; read the relevant
section before changing behavior.

## Projects

| Path | What it is |
|---|---|
| `FactoryGenerator/` | Source generator (NuGet `FactoryGenerator`) that emits `<Assembly>.Generated.DependencyInjectionContainer`, lifetime scopes, `IMap<,>` maps and the `ContainerEntryPoint` plugin registration. |
| `FactoryGenerator.Containerless/` | Source generator (NuGet `FactoryGenerator.Containerless`) that turns `[assembly: EntryPoint<T>]` into a static `T.Resolve(...)` building a closed world as straight-line code. |
| `FactoryGenerator.Core/` | **Not a project.** Shared scanning/analysis code (`GeneratorCore`, `InjectionData`, `Func`/`Lazy` request binding, shared diagnostics in `GeneratorCore.Diagnostics.cs`) compiled into *both* generators via `<Compile Include="..\FactoryGenerator.Core\**\*.cs" LinkBase="Core"/>`. A change here affects both generators. |
| `FactoryGenerator.Attributes/` | Runtime package (`netstandard2.0`): attributes, `IContainer`, `IMap<,>`, `ContainerRegistry`, disposal helpers. |
| `FactoryGenerator.Extensions.AspNetCore/` | ASP.NET Core integration (service provider adapter, per-request scope middleware). |
| `Tests/` | TUnit test projects, plus `TestData/Inherited` + `TestData/Inheritor` (real projects compiled with the generator) and `TestWebApp`. |
| `Samples/Plugins/` | Native AOT and managed plugin samples; smoke-tested in CI (see `Samples/Plugins/README.md`). |
| `Benchmarking/Benchmarks/` | BenchmarkDotNet runtime-resolve and generator benchmarks; run on every push to `main`. |

## Build and test

Requires the .NET 10 SDK. Tests run on Microsoft.Testing.Platform (configured in `global.json`), so use the `dotnet test` MTP syntax:

```powershell
dotnet build FactoryGenerator.sln -c Release
dotnet test --solution FactoryGenerator.sln -c Release
# One project / a subset (TUnit tree filter: /<assembly>/<namespace>/<class>/<test>)
dotnet test --project Tests/FactoryGenerator.Tests --treenode-filter "/*/*/GeneratorBehaviorTests/*"
```

Changes under `FactoryGenerator.Core/` must be tested with both `Tests/FactoryGenerator.Tests` and `Tests/FactoryGenerator.Containerless.Tests`.

## Conventions

- Follow `.editorconfig`: 4-space indent, CRLF in the working tree, max line length 200, `var` preferred.
  Field naming is enforced as warnings: private and non-private instance fields `m_camelCase`, private static fields `s_camelCase`,
  constants and non-private `static readonly` fields `PascalCase`.
- Package versions are managed centrally in `Directory.Packages.props`; `PackageReference` items carry no `Version`.
  The generator projects deliberately use `VersionOverride="4.8.0"` for Roslyn — do not bump it (see `.github/instructions/generators.instructions.md`).
- Generated code must keep compiling without warnings and stay reflection-free so trimming and Native AOT keep working.
- Keep docs in sync with user-visible changes: `README.md` (full docs), `README_NUGET.md` (package page features list),
  `Samples/Plugins/README.md` (plugin samples), and the `AnalyzerReleases.Unshipped.md` files for diagnostics.

## Skills

Task-specific procedures live in `.github/skills/`:

- `add-diagnostic` – adding or changing an `FGxxx` diagnostic.
- `generator-tests` – writing tests for generator behavior (in-memory compilation, TestData projects, containerless harness).
- `verify-changes` – reproducing the full CI gate locally (build, tests, plugin AOT/managed smoke tests).
- `run-benchmarks` – running the BenchmarkDotNet suites to check for performance regressions.

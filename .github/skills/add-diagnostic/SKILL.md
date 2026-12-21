---
name: add-diagnostic
description: Add or change an FGxxx compiler diagnostic reported by the FactoryGenerator or FactoryGenerator.Containerless source generators, including descriptor placement, analyzer release tracking, documentation and tests. Use when a generator should report invalid user input as a compile-time error or warning.
---

# Adding an FGxxx diagnostic

Diagnostics are `DiagnosticDescriptor`s in category `FactoryGenerator`, raised by throwing `GeneratorDiagnosticException` from generation code.
IDs are shared across both generators and never reused.

## 1. Pick the ID

Take the next number after the highest ID in `FactoryGenerator.Core/GeneratorCore.Diagnostics.cs`, `FactoryGenerator.Containerless/ContainerlessDiagnostics.cs`
and both `AnalyzerReleases.*.md` files.

## 2. Declare the descriptor in the right place

| Raised by | Declare in | Track in |
|---|---|---|
| Shared code in `FactoryGenerator.Core/` or the container generator (`FactoryGenerator/`) | `FactoryGenerator.Core/GeneratorCore.Diagnostics.cs` | **both** `FactoryGenerator/AnalyzerReleases.Unshipped.md` and `FactoryGenerator.Containerless/AnalyzerReleases.Unshipped.md` |
| Only the containerless generator | `FactoryGenerator.Containerless/ContainerlessDiagnostics.cs` | `FactoryGenerator.Containerless/AnalyzerReleases.Unshipped.md` |

Core is source-linked into both generator assemblies, so a Core descriptor exists in both and the release-tracking analyzer requires it in both files.
Follow the existing shape:

```csharp
internal static readonly DiagnosticDescriptor MyProblem = new(
    id: "FG0NN",
    title: "Short title in sentence case",
    messageFormat: "{0}",
    category: DiagnosticCategory,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true);
```

Add a row to the `### New Rules` table of each `AnalyzerReleases.Unshipped.md` file, with the title as the notes:

```
FG0NN | FactoryGenerator | Error | Short title in sentence case
```

When a release ships, rows move to `AnalyzerReleases.Shipped.md` under a `## Release x.y.z` heading. Changing the severity or category of a shipped rule goes under `### Changed Rules`.

If a containerless-only diagnostic becomes shared, move its descriptor to `GeneratorCore.Diagnostics.cs` keeping the same ID, and add its row to
`FactoryGenerator/AnalyzerReleases.Unshipped.md` (FG010 went this way when the container generator gained `Func<TArg..., T>`).

## 3. Raise it

Throw from the point where the invalid input is detected; the generator's `SourceProductionContext` boundary catches it and reports it:

```csharp
throw new GeneratorDiagnosticException(MyProblem, $"Actionable message naming {injection.TypeFullName} and what to change.");
```

Name the offending types or members by full name so the user can find them. Don't let other exception types escape for user errors.

## 4. Document it

Mention the ID in each `README.md` section describing the affected feature (e.g. `FG010` appears in both Deferred Resolution and Containerless Worlds).

## 5. Test it

- Container generator: in `Tests/FactoryGenerator.Tests/GeneratorBehaviorTests.cs`, run the generator on an in-memory compilation and assert
  `runResult.Results[0].Exception.ShouldBeNull()`, then `Diagnostics.ShouldHaveSingleItem()` with the expected `Id`, `Severity` and message fragment.
- Containerless generator: add an `[Arguments("ScenarioName")]` case to `InvalidWorldsAreReportedAtCompileTime` in
  `Tests/FactoryGenerator.Containerless.Tests/ContainerlessGeneratorTests.cs`, returning the source and expected ID.

See the `generator-tests` skill for the harnesses, and finish with the `verify-changes` skill. The build must report no `RS1xxx`/`RS2xxx` analyzer warnings.

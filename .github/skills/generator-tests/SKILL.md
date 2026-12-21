---
name: generator-tests
description: Write and run tests for FactoryGenerator and FactoryGenerator.Containerless generator behavior using the repo's three harnesses (in-memory compilation, TestData projects, containerless Harness). Use when adding a regression test, testing a new attribute or feature, or asserting a diagnostic.
---

# Testing the generators

All tests use TUnit + Shouldly on Microsoft.Testing.Platform. Pick the harness that matches what you are testing.

| Harness | Location | Use for |
|---|---|---|
| In-memory compilation | `Tests/FactoryGenerator.Tests/GeneratorBehaviorTests.cs` | Container generator behavior, diagnostics, multi-assembly scenarios, incremental caching |
| TestData projects | `Tests/TestData/Inherited` + `Tests/TestData/Inheritor`, tested by `Tests/FactoryGenerator.Tests/InjectionDetectionTests.cs` | Behavior of a real build with the generator as an analyzer (cross-project overrides, `[Boolean]`, scopes, `IEnumerable`) |
| Containerless `Harness` | `Tests/FactoryGenerator.Containerless.Tests/Harness.cs` | Everything in the containerless generator |
| ASP.NET Core integration | `Tests/FactoryGenerator.Extensions.AspNetCore.Tests` + `Tests/TestWebApp` | Middleware/service-provider behavior |

## In-memory compilation (container generator)

`GeneratorBehaviorTests` has private helpers: `CreateCompilation(assemblyName, source, params MetadataReference[] extra)`, `RunGenerator(compilation)`,
`EmitAssembly(compilation)` and `EmitReference(compilation)` (for building a referenced assembly in multi-assembly tests). Pattern:

```csharp
[Test]
public void DescribeTheBehaviorAsASentence()
{
    var assemblyName = "Scenario" + Guid.NewGuid().ToString("N");
    var source = $$"""
using FactoryGenerator.Attributes;

namespace {{assemblyName}};
public interface IService;
[Inject] public sealed class Service : IService;
""";

    var (runResult, output) = RunGenerator(CreateCompilation(assemblyName, source));
    runResult.Results[0].Exception.ShouldBeNull();
    output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray().ShouldBeEmpty();

    var assembly = System.Reflection.Assembly.Load(EmitAssembly(output));
    using var container = (IContainer)Activator.CreateInstance(assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!)!;
    container.Resolve(assembly.GetType($"{assemblyName}.IService")!).ShouldNotBeNull();
}
```

- The generated container lives in `<AssemblyName>.Generated`. Its constructor takes runtime `[Boolean]` keys first, then externally provided values.
- Use a unique assembly name per emitted assembly; loaded assemblies stay in the test process.
- For diagnostics, assert `runResult.Results[0].Diagnostics.ShouldHaveSingleItem()` and its `Id`, `Severity` and `GetMessage()`.
- For incremental caching, follow the existing test that drives a `GeneratorDriver` with `trackIncrementalGeneratorSteps: true`, reruns it on an
  unrelated edit, and checks that the `TrackedSteps["Analysis"]` and `TrackedOutputSteps` outputs are `Cached`/`Unchanged`.
- If the new test's source needs an assembly from the test process, check the `excludedAssemblies` list in `CreateCompilation`. It keeps the test's own
  generated containers from leaking into the compilation.

## TestData projects

`Inherited` references `FactoryGenerator.Attributes`; `Inheritor` references `Inherited` and the generator as an analyzer
(`OutputItemType="Analyzer" ReferenceOutputAssembly="false"`), so `Inheritor.Generated.DependencyInjectionContainer` is a real generated container.
Add types to `Tests/TestData/*/Types.cs` and assertions to `InjectionDetectionTests`. Adding an externally provided value or `[Boolean]` key changes the
container's constructor, so update `new DependencyInjectionContainer(...)` call sites in tests **and** in `Benchmarking/Benchmarks`, which also uses `Inheritor`.

## Containerless `Harness`

```csharp
[Test]
public void DescribeTheBehaviorAsASentence()
{
    var assembly = Harness.Load("""
        using FactoryGenerator.Attributes;

        [assembly: EntryPoint<Sample.IApp>]

        namespace Sample;

        public interface IApp { string Run(); }
        [Inject] public sealed class App : IApp { public string Run() => "ok"; }

        public static class Probe
        {
            public static string Run()
            {
                using var root = IApp.Resolve();
                return root.Run();
            }
        }
        """);

    assembly.Probe().ShouldBe("ok");
}
```

- `Harness.Load(source)` runs the generator, fails on any generator diagnostic, any compilation error, or any warning in generated code, then loads the assembly.
- `assembly.Probe(args...)` invokes `Sample.Probe.Run(args...)`. Put the scenario in `Run` and return a string summarizing observable state.
- `Harness.DiagnosticIds(source)` returns the reported IDs; invalid worlds are table-driven in `InvalidWorldsAreReportedAtCompileTime` via `[Arguments("Scenario")]`.
- `Harness.GeneratedSource(source)` returns the generated code. Use it only when the shape of the output is the behavior under test.

## Running

```powershell
dotnet test --project Tests/FactoryGenerator.Tests
dotnet test --project Tests/FactoryGenerator.Containerless.Tests --treenode-filter "/*/*/ContainerlessGeneratorTests/InvalidWorldsAreReportedAtCompileTime"
dotnet test --solution FactoryGenerator.sln
```

The tree filter is `/<assembly>/<namespace>/<class>/<test>` and accepts `*` wildcards. Changes to `FactoryGenerator.Core/` need both generator test projects.

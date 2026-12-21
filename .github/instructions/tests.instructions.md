---
applyTo: "Tests/**/*.cs"
---

# Tests

- Framework: **TUnit** (`[Test]`, `[Arguments(...)]` for data-driven cases, `[Before(Test)]`/`[After(Test)]` hooks) with **Shouldly** assertions
  (`ShouldBe`, `ShouldBeOfType<T>`, `ShouldHaveSingleItem`, `Should.Throw<T>`). Don't introduce xUnit/NUnit/MSTest or FluentAssertions.
- Name tests as descriptive PascalCase sentences stating the behavior, e.g. `SingletonInjectionsResolveToTheSameInstanceEverytime`.
- Prefer behavioral assertions (compile the generated code, load it, resolve and check instances) over string-matching generated source.
  For invalid input, assert the diagnostic ID (and a distinctive part of the message), and that the generator itself did not throw (`runResult.Results[0].Exception.ShouldBeNull()`).
- Each in-memory compilation that is emitted and loaded needs a unique assembly name (e.g. `"Name" + Guid.NewGuid().ToString("N")`), since every loaded assembly stays in the test process.
- Embed test sources as raw string literals (`"""` / `$$"""` when interpolating).
- Add new cases to the existing test class for the area instead of creating parallel test files. The `generator-tests` skill describes the available harnesses.

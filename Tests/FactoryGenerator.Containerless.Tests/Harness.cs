using FactoryGenerator.Attributes;
using FactoryGenerator.Containerless;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace FactoryGenerator.Containerless.Tests;

internal static class Harness
{
    private static readonly string[] ExcludedAssemblies =
    [
        "FactoryGenerator.Attributes",
        "FactoryGenerator.Containerless",
        "FactoryGenerator.Containerless.Tests"
    ];

    public static (GeneratorDriverRunResult RunResult, Compilation Output) Run(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
                         .Split(Path.PathSeparator)
                         .Where(path => !ExcludedAssemblies.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal))
                         .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
                         .Append(MetadataReference.CreateFromFile(typeof(InjectAttribute).Assembly.Location));
        var compilation = CSharpCompilation.Create(
            "Containerless" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ContainerlessGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (driver.GetRunResult(), output);
    }

    /// <summary>Generates, asserts the generated code compiles without errors or warnings, and loads the result.</summary>
    public static System.Reflection.Assembly Load(string source)
    {
        var (runResult, output) = Run(source);
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Diagnostics.ShouldBeEmpty();
        runResult.GeneratedTrees.ShouldNotBeEmpty();

        var problems = output.GetDiagnostics()
                             .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
                                                  || (diagnostic.Severity == DiagnosticSeverity.Warning && diagnostic.Location.SourceTree is { } tree && runResult.GeneratedTrees.Contains(tree)))
                             .ToArray();
        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems.Select(problem => problem.ToString())) + Environment.NewLine + string.Join(Environment.NewLine, runResult.GeneratedTrees));

        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));
        return System.Reflection.Assembly.Load(stream.ToArray());
    }

    /// <summary>Invokes <c>Sample.Probe.Run(arguments)</c> in the loaded assembly.</summary>
    public static object? Probe(this System.Reflection.Assembly assembly, params object?[] arguments) =>
        assembly.GetType("Sample.Probe")!.GetMethod("Run")!.Invoke(null, arguments);

    public static string[] DiagnosticIds(string source)
    {
        var (runResult, _) = Run(source);
        runResult.Results[0].Exception.ShouldBeNull();
        return runResult.Diagnostics.Select(diagnostic => diagnostic.Id).ToArray();
    }

    public static string GeneratedSource(string source) =>
        string.Join(Environment.NewLine, Run(source).RunResult.GeneratedTrees.Select(tree => tree.ToString()));
}

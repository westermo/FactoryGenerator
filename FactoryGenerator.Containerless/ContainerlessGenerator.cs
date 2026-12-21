using System.Reflection;
using Microsoft.CodeAnalysis;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator.Containerless
{
    /// <summary>
    /// Generates a closed-world, containerless <c>Resolve</c> for every <c>[assembly: EntryPoint&lt;T&gt;]</c>:
    /// straight-line construction code for the whole graph behind <c>T</c>, built once.
    /// </summary>
    [Generator]
    public sealed class ContainerlessGenerator : IIncrementalGenerator
    {
        private const string ToolName = "FactoryGenerator.Containerless";
        private static readonly string Version = GetToolVersion();

        internal const string AnalysisStepName = "Analysis";
        internal const string EntryPointsStepName = "EntryPoints";

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var analysis = context.CompilationProvider
                .Select(static (compilation, token) => new InjectionAnalysis(ScanCompilation(compilation, token), token))
                .WithTrackingName(AnalysisStepName);
            var entryPoints = context.CompilationProvider
                .Select(static (compilation, token) => EntryPoints.Discover(compilation, token))
                .WithTrackingName(EntryPointsStepName);

            context.RegisterSourceOutput(entryPoints.Combine(analysis), static (spc, data) => Generate(spc, data.Left, data.Right));
        }

        private static void Generate(SourceProductionContext context, EquatableArray<EntryPointData> entryPoints, InjectionAnalysis analysis)
        {
            foreach (var entry in entryPoints)
            {
                try
                {
                    if (entry.Error is not null)
                        throw new GeneratorDiagnosticException(ContainerlessDiagnostics.InvalidEntryPoint, entry.Error);
                    if (!analysis.InterfaceInjectors.ContainsKey(entry.ServiceFullName))
                        throw new GeneratorDiagnosticException(ContainerlessDiagnostics.MissingEntryPointImplementation,
                            $"Entry point {entry.ServiceFullName} has no [Inject]ed implementation."
                            + (entry.IsInterface
                                ? string.Empty
                                : $" A class is only injected as itself when it declares no interfaces of its own or is marked [Self]; a derived class is injected as {entry.ServiceFullName} with [As<{entry.ServiceFullName}>]."));

                    var world = World.Build(analysis, entry.ServiceFullName, RootWriter.ReservedNames);
                    var hintPrefix = entry.Namespace is null ? string.Empty : entry.Namespace + ".";
                    context.AddSource($"{ToolName}/{hintPrefix}{entry.RootName}.g.cs", RootWriter.Write(entry, world, ToolName, Version));
                }
                catch (GeneratorDiagnosticException e)
                {
                    context.ReportDiagnostic(e.ToDiagnostic());
                }
            }
        }

        private static string GetToolVersion()
        {
            var assembly = typeof(ContainerlessGenerator).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational!.IndexOf('+');
                return plus >= 0 ? informational.Substring(0, plus) : informational;
            }

            return assembly.GetName().Version?.ToString() ?? "0.0.0";
        }
    }
}

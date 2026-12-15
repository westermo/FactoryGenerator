using System;
using System.Reflection;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace FactoryGenerator
{
    public sealed class LoggingOptions : IEquatable<LoggingOptions>
    {
        public LoggingOptions(LogLevel logLevel, string fileName)
        {
            LogLevel = logLevel;
            FileName = fileName;
        }

        public LogLevel LogLevel { get; }
        public string FileName { get; }

        public bool Equals(LoggingOptions? other) =>
            other is not null && LogLevel == other.LogLevel && string.Equals(FileName, other.FileName, StringComparison.Ordinal);

        public override bool Equals(object? obj) => Equals(obj as LoggingOptions);

        public override int GetHashCode() => ((int)LogLevel * 397) ^ StringComparer.Ordinal.GetHashCode(FileName);
    }

    [Generator]
    public partial class FactoryGenerator : IIncrementalGenerator
    {
        private const string ToolName = nameof(FactoryGenerator);
        private static readonly string Version = GetToolVersion();

        private const string ClassName = "DependencyInjectionContainer";
        private const string LifetimeName = "LifetimeScope";

        /// <summary>External parameters of exactly this type receive the resolving container itself.</summary>
        private const string ContainerInterfaceName = "FactoryGenerator.IContainer";

        internal const string ScanStepName = "Scan";
        internal const string AnalysisStepName = "Analysis";

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            // The compilation is only touched in the scan step, which reduces it to an equatable,
            // symbol-free snapshot. Every later step is keyed on that snapshot, so edits that don't
            // change the set of injections — the common case while typing — are served from cache.
            var scan = context.CompilationProvider
                .Select(static (compilation, token) => ScanCompilation(compilation, token))
                .WithTrackingName(ScanStepName);

            // Ordering and interface indexing are shared by both outputs below, so derive them once.
            var analysis = scan
                .Select(static (result, token) => new InjectionAnalysis(result, token))
                .WithTrackingName(AnalysisStepName);

            var logOptions = context.AnalyzerConfigOptionsProvider.Select(static (provider, _) => GetLoggingOptions(provider));
            context.RegisterSourceOutput(analysis.Combine(logOptions), static (spc, data) => GenerateContainer(spc, data.Left, data.Right));

            var staticExtensionsEnabled = context.ParseOptionsProvider.Select(IsAtLeastCSharp14)
                .Combine(context.AnalyzerConfigOptionsProvider.Select(GetEmitStaticExtensions))
                .Select(static (pair, _) => pair.Left && pair.Right);
            context.RegisterSourceOutput(analysis.Combine(staticExtensionsEnabled), static (spc, data) =>
            {
                if (data.Right)
                    ReportingDiagnostics(spc, () => GenerateStaticExtensions(data.Left, spc));
            });
        }

        private static string GetToolVersion()
        {
            var assembly = typeof(FactoryGenerator).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational!.IndexOf('+');
                return plus >= 0 ? informational.Substring(0, plus) : informational;
            }

            return assembly.GetName().Version?.ToString() ?? "0.0.0";
        }

        private static LoggingOptions? GetLoggingOptions(AnalyzerConfigOptionsProvider provider)
        {
            if (!provider.GlobalOptions.TryGetValue($"build_property.{nameof(FactoryGenerator)}_FileName", out var fileName)) return null;
            if (!provider.GlobalOptions.TryGetValue($"build_property.{nameof(FactoryGenerator)}_LogLevel", out var logLevel)) return null;
            if (!Enum.TryParse<LogLevel>(logLevel, out var level)) return null;
            return new LoggingOptions(level, fileName);
        }

        private static void GenerateContainer(SourceProductionContext context, InjectionAnalysis analysis, LoggingOptions? logOptions)
        {
            var log = logOptions is null ? NullLogger.Instance : new Logger(logOptions.FileName, logOptions.LogLevel);

            foreach (var injection in analysis.Ordered)
                log.Log(LogLevel.Debug, $"Traversing {injection.Name} from {injection.AssemblyName} with priority {injection.AssemblyPriority}");

            ReportingDiagnostics(context, () => GenerateCode(analysis, log, context));
        }

        /// <summary>Reports invalid user input raised during generation as a compiler diagnostic.</summary>
        private static void ReportingDiagnostics(SourceProductionContext context, Action generate)
        {
            try
            {
                generate();
            }
            catch (GeneratorDiagnosticException e)
            {
                context.ReportDiagnostic(e.ToDiagnostic());
            }
        }
    }
}

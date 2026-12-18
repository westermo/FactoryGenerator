using Microsoft.CodeAnalysis;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator.Containerless
{
    internal static class ContainerlessDiagnostics
    {
        public static readonly DiagnosticDescriptor InvalidEntryPoint = new(
            id: "FG006",
            title: "Invalid containerless entry point",
            messageFormat: "{0}",
            category: DiagnosticCategory,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor MissingEntryPointImplementation = new(
            id: "FG007",
            title: "Entry point has no implementation",
            messageFormat: "{0}",
            category: DiagnosticCategory,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InaccessibleImplementation = new(
            id: "FG008",
            title: "Implementation is not accessible",
            messageFormat: "{0}",
            category: DiagnosticCategory,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnsupportedDependency = new(
            id: "FG009",
            title: "Dependency is not supported without a container",
            messageFormat: "{0}",
            category: DiagnosticCategory,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InvalidFuncArguments = new(
            id: "FG010",
            title: "Func arguments cannot be passed to the implementation",
            messageFormat: "{0}",
            category: DiagnosticCategory,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);
    }
}

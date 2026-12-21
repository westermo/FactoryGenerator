using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace FactoryGenerator
{
    /// <summary>
    /// Deferred requests shared by both code generators: a service may be requested as <c>Func&lt;T&gt;</c>,
    /// <c>Lazy&lt;T&gt;</c>, or <c>Func&lt;TArg..., T&gt;</c>, whose arguments supply parameters of <c>T</c>'s
    /// implementation.
    /// </summary>
    internal static partial class GeneratorCore
    {
        internal const string FuncPrefix = "System.Func<";
        internal const string LazyPrefix = "System.Lazy<";

        /// <summary>The service requested by a closed Func/Lazy type, or null when <paramref name="type"/> is not deferred.</summary>
        internal static ITypeSymbol? DeferredServiceType(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named || named.TypeArguments.Length == 0
                || named.ContainingNamespace?.ToDisplayString() != "System")
                return null;

            return named.Name == "Func" || named.Name == "Lazy"
                ? NormalizeNullableReferenceAnnotations(named.TypeArguments[named.TypeArguments.Length - 1])
                : null;
        }

        /// <summary>
        /// Nullable-reference annotations do not change a service's identity, but nullable value types do.
        /// Normalize annotations recursively so deferred requests match the names used for registered services.
        /// </summary>
        private static ITypeSymbol NormalizeNullableReferenceAnnotations(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol named && named.TypeArguments.Length > 0)
            {
                var arguments = named.TypeArguments.Select(NormalizeNullableReferenceAnnotations).ToArray();
                var normalized = named.ConstructedFrom.Construct(arguments);
                return normalized.WithNullableAnnotation(
                    type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated
                        ? NullableAnnotation.NotAnnotated
                        : type.NullableAnnotation);
            }

            return type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated
                ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                : type;
        }

        /// <summary>The lookup name for a deferred wrapper, with nullable-reference result annotations removed.</summary>
        internal static string DeferredLookupTypeName(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named || DeferredServiceType(type) is not { } serviceType)
                return type.ToString()!;

            var arguments = named.TypeArguments.Select(argument => argument.ToString()!).ToArray();
            arguments[arguments.Length - 1] = serviceType.ToString()!;
            return $"{named.ContainingNamespace}.{named.Name}<{string.Join(", ", arguments)}>";
        }

        /// <summary>
        /// The services available for injection, plus every deferred request of them: <c>Func&lt;T&gt;</c> and
        /// <c>Lazy&lt;T&gt;</c> of each service and generated map, and every <c>Func&lt;TArg..., T&gt;</c> of a service
        /// that an injection requests (these cannot be listed up front).
        /// </summary>
        internal static HashSet<string> WithDeferredRequests(InjectionAnalysis analysis)
        {
            var available = new HashSet<string>(analysis.AvailableInterfaceFullNames, StringComparer.Ordinal);
            foreach (var service in analysis.InterfaceInjectors.Keys.Concat(analysis.GeneratedMaps.Select(map => map.ServiceTypeFullName)))
            {
                available.Add(FuncPrefix + service + ">");
                available.Add(LazyPrefix + service + ">");
            }

            foreach (var injection in analysis.Ordered)
            {
                var parameters = injection.Constructors.SelectMany(constructor => constructor.Parameters);
                if (injection.Lambda is { } lambda)
                    parameters = parameters.Concat(lambda.MethodParameters);
                foreach (var parameter in parameters)
                {
                    if (TryUnwrapParameterizedFunc(parameter.LookupTypeName) is { } func && analysis.InterfaceInjectors.ContainsKey(func.Service))
                        available.Add(parameter.LookupTypeName);
                }
            }

            return available;
        }

        /// <summary>The type argument of <c>prefix&lt;...&gt;</c>, e.g. <c>T</c> of <c>System.Func&lt;T&gt;</c>.</summary>
        internal static string? TryUnwrapGeneric(string typeName, string prefix) =>
            typeName.StartsWith(prefix, StringComparison.Ordinal) && typeName.EndsWith(">", StringComparison.Ordinal)
                ? typeName.Substring(prefix.Length, typeName.Length - prefix.Length - 1)
                : null;

        /// <summary>Splits <c>System.Func&lt;TArg..., T&gt;</c> with at least one argument into its argument types and <c>T</c>.</summary>
        internal static (IReadOnlyList<string> Arguments, string Service)? TryUnwrapParameterizedFunc(string typeName)
        {
            if (TryUnwrapGeneric(typeName, FuncPrefix) is not { } inner)
                return null;

            var parts = new List<string>();
            var depth = 0;
            var start = 0;
            for (var i = 0; i < inner.Length; i++)
            {
                switch (inner[i])
                {
                    case '<' or '(' or '[':
                        depth++;
                        break;
                    case '>' or ')' or ']':
                        depth--;
                        break;
                    case ',' when depth == 0:
                        parts.Add(inner.Substring(start, i - start).Trim());
                        start = i + 1;
                        break;
                }
            }

            if (parts.Count == 0)
                return null;
            parts.Add(inner.Substring(start).Trim());
            return (parts.Take(parts.Count - 1).ToList(), parts[parts.Count - 1]);
        }

        /// <summary>The arguments of a <c>Func&lt;TArg..., T&gt;</c>, as the parameters its factory declares.</summary>
        internal sealed class FuncArguments
        {
            private readonly List<(string Type, string Identifier)> m_arguments;

            public FuncArguments(string func, List<(string Type, string Identifier)> arguments)
            {
                Func = func;
                m_arguments = arguments;
            }

            /// <summary>The requested <c>Func</c>, for diagnostics.</summary>
            public string Func { get; }

            public IReadOnlyList<(string Type, string Identifier)> Arguments => m_arguments;
            public IEnumerable<string> Types => m_arguments.Select(argument => argument.Type);
            public IEnumerable<string> Identifiers => m_arguments.Select(argument => argument.Identifier);

            /// <summary>An implementation shared by its consumers cannot be given arguments per call.</summary>
            public void RejectShared(InjectionData implementation)
            {
                if (implementation.Singleton || implementation.Scoped)
                    throw new GeneratorDiagnosticException(InvalidFuncArguments,
                        $"{Func} cannot construct {implementation.TypeFullName}: it is shared, so it cannot be given arguments per call.");
            }

            /// <summary>
            /// Binds every argument to a parameter of its type: arguments of the same type fill the parameters of that
            /// type in declaration order. An implementation that leaves an argument unused is an error.
            /// </summary>
            public bool TryBind(ImmutableArray<ParameterData> parameters, out Dictionary<ParameterData, string> bound)
            {
                var remaining = m_arguments.GroupBy(argument => argument.Type, StringComparer.Ordinal)
                                           .ToDictionary(group => group.Key, group => new Queue<string>(group.Select(argument => argument.Identifier)), StringComparer.Ordinal);
                bound = new Dictionary<ParameterData, string>();
                foreach (var parameter in parameters)
                {
                    var argument = remaining.FirstOrDefault(pair => pair.Value.Count > 0
                                                                     && Matches(pair.Key, parameter));
                    if (argument.Value is not null)
                        bound[parameter] = argument.Value.Dequeue();
                }

                return remaining.All(pair => pair.Value.Count == 0);
            }

            public Dictionary<ParameterData, string> Bind(ImmutableArray<ParameterData> parameters, InjectionData implementation)
            {
                if (!TryBind(parameters, out var bound))
                {
                    var unused = m_arguments.Where(argument => !bound.Values.Contains(argument.Identifier))
                                             .Select(argument => argument.Type)
                                             .Distinct(StringComparer.Ordinal)
                                             .ToList();
                    if (unused.Count == 0)
                        unused.AddRange(m_arguments.Select(argument => argument.Type).Distinct(StringComparer.Ordinal));
                    throw new GeneratorDiagnosticException(InvalidFuncArguments,
                        $"{Func} cannot construct {implementation.TypeFullName}: it takes no compatible parameter for the argument(s) of type {string.Join(", ", unused)}.");
                }

                return bound;
            }

            private static bool Matches(string argumentType, ParameterData parameter)
            {
                if (argumentType == parameter.TypeFullName)
                    return true;
                return !argumentType.EndsWith("?", StringComparison.Ordinal)
                       && parameter.IsNullable
                       && !parameter.IsNullableValueType
                       && argumentType == parameter.LookupTypeName;
            }

        }
    }
}

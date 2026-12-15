using System.Collections.Generic;
using System.Collections.Immutable;

namespace FactoryGenerator
{
    /// <summary>Selects the constructor an injection is built with, given the services available for injection.</summary>
    internal static partial class GeneratorCore
    {
        /// <summary>
        /// How an injection's parameters are satisfied. <see cref="Missing"/> holds parameters the container
        /// cannot resolve itself (collections, which become localized, and plain external values);
        /// <see cref="NullableDefaults"/> holds unresolvable nullable parameters that receive <c>null</c>.
        /// Both are null when empty, the overwhelmingly common case.
        /// </summary>
        internal readonly struct ParameterAnalysis
        {
            public ParameterAnalysis(HashSet<ParameterData>? missing, HashSet<ParameterData>? nullableDefaults, bool isSatisfied)
            {
                Missing = missing;
                NullableDefaults = nullableDefaults;
                IsSatisfied = isSatisfied;
            }

            public HashSet<ParameterData>? Missing { get; }
            public HashSet<ParameterData>? NullableDefaults { get; }

            /// <summary>False when a required, non-collection parameter cannot be resolved.</summary>
            public bool IsSatisfied { get; }

            public int MissingCount => Missing?.Count ?? 0;
        }

        /// <summary>Picks the first fully satisfiable constructor, or else the one with the fewest missing parameters.</summary>
        internal static (ConstructorData? Constructor, ParameterAnalysis Analysis) GetBestConstructor(
            InjectionData injection, HashSet<string> availableInterfaceFullNames)
        {
            ConstructorData? best = null;
            var bestAnalysis = default(ParameterAnalysis);
            foreach (var constructor in injection.Constructors)
            {
                var analysis = AnalyzeParameters(constructor.Parameters, availableInterfaceFullNames);
                if (analysis.IsSatisfied)
                    return (constructor, analysis);

                if (best is null || analysis.MissingCount < bestAnalysis.MissingCount)
                {
                    best = constructor;
                    bestAnalysis = analysis;
                }
            }

            return (best, bestAnalysis);
        }

        internal static ParameterAnalysis AnalyzeParameters(ImmutableArray<ParameterData> parameters, HashSet<string> availableInterfaceFullNames)
        {
            HashSet<ParameterData>? missing = null;
            HashSet<ParameterData>? nullableDefaults = null;
            var satisfied = true;

            foreach (var parameter in parameters)
            {
                if (parameter.IsCollection)
                {
                    (missing ??= new HashSet<ParameterData>()).Add(parameter);
                    continue;
                }

                if (availableInterfaceFullNames.Contains(parameter.LookupTypeName) || parameter.HasExplicitDefault || parameter.IsParams)
                    continue;

                if (parameter.IsNullable)
                {
                    (nullableDefaults ??= new HashSet<ParameterData>()).Add(parameter);
                    continue;
                }

                satisfied = false;
                (missing ??= new HashSet<ParameterData>()).Add(parameter);
            }

            return new ParameterAnalysis(missing, nullableDefaults, satisfied);
        }

        /// <summary>Converts an <c>IEnumerable&lt;T&gt;</c> expression into the collection type a parameter requests.</summary>
        internal static string ConvertCollection(ParameterData parameter, string source) =>
            parameter.CollectionKind switch
            {
                CollectionKind.Array => $"{source}.ToArray()",
                CollectionKind.List => $"{source}.ToList()",
                CollectionKind.ImmutableArray => $"global::System.Collections.Immutable.ImmutableArray.CreateRange({source})",
                CollectionKind.ReadOnlySpan => $"new global::System.ReadOnlySpan<{parameter.CollectionElementFullName}>({source}.ToArray())",
                _ => source
            };
    }
}

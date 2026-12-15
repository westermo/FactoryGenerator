using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace FactoryGenerator
{
    /// <summary>
    /// Resolves how an injection is constructed: picks the best available constructor (or lambda
    /// member) given the services available for injection, and builds the resulting creation
    /// expression plus any parameters that must be supplied externally.
    /// </summary>
    public partial class FactoryGenerator
    {
        private static string Declaration(InjectionData injection, string creation)
        {
            var disposable = injection.Disposable || injection.AsyncDisposable;
            if (injection.Singleton || injection.Scoped)
                return SymbolUtility.SingletonFactory(injection.TypeFullName, injection.Name, injection.LazyFieldName, creation, disposable, forwardToOwner: injection.Singleton);

            if (disposable)
                return SymbolUtility.DisposableFactory(injection.TypeFullName, injection.Name, creation);

            return $"internal {injection.TypeFullName} {injection.Name} => {creation};";
        }

        /// <summary>
        /// How an injection's parameters are satisfied. <see cref="Missing"/> holds parameters the container
        /// cannot resolve itself (collections, which become localized, and plain external values);
        /// <see cref="NullableDefaults"/> holds unresolvable nullable parameters that receive <c>null</c>.
        /// Both are null when empty, the overwhelmingly common case.
        /// </summary>
        private readonly struct ParameterAnalysis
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

        /// <summary>
        /// The creation expression for an injection, the parameters it needs supplied externally, and the
        /// chosen constructor's parameters (null for lambda injections), reused by cycle and map validation.
        /// </summary>
        private readonly struct InjectionResolution
        {
            public InjectionResolution(string creation, IReadOnlyCollection<ParameterData>? missingParameters, ImmutableArray<ParameterData>? constructorParameters)
            {
                Creation = creation;
                MissingParameters = missingParameters ?? (IReadOnlyCollection<ParameterData>) ImmutableArray<ParameterData>.Empty;
                ConstructorParameters = constructorParameters;
            }

            public string Creation { get; }
            public IReadOnlyCollection<ParameterData> MissingParameters { get; }
            public ImmutableArray<ParameterData>? ConstructorParameters { get; }
        }

        private static Dictionary<InjectionData, InjectionResolution> ResolveInjections(
            IEnumerable<InjectionData> ordered, HashSet<string> availableInterfaceFullNames)
        {
            var resolutions = new Dictionary<InjectionData, InjectionResolution>();
            foreach (var injection in ordered)
                resolutions[injection] = ResolveInjection(injection, availableInterfaceFullNames);
            return resolutions;
        }

        private static InjectionResolution ResolveInjection(InjectionData injection, HashSet<string> availableInterfaceFullNames)
        {
            if (injection.Lambda is LambdaData lambda)
            {
                if (!availableInterfaceFullNames.Contains(lambda.ContainingTypeFullName))
                    throw new GeneratorDiagnosticException(MissingLambdaSource,
                        $"Could not find any [Inject]ed implementations of {lambda.ContainingTypeFullName} to use as the source for the injection of {lambda.ContainingTypeFullName}.{lambda.MemberName}. Please provide at least one injection of the type {lambda.ContainingTypeFullName}.");

                var source = lambda.ContainingTypeMemberName + "()";
                if (!lambda.IsMethod)
                    return new InjectionResolution($"{source}.{lambda.MemberName}", null, null);

                var lambdaAnalysis = AnalyzeParameters(lambda.MethodParameters, availableInterfaceFullNames);
                var lambdaCreation = $"{source}.{GetLambdaMethodName(lambda)}{MakeInvocationCall(lambda.MethodParameters, lambdaAnalysis)}";
                return new InjectionResolution(lambdaCreation, lambdaAnalysis.Missing, null);
            }

            var (constructor, analysis) = GetBestConstructor(injection, availableInterfaceFullNames);
            if (constructor is null)
                throw new GeneratorDiagnosticException(NoConstructionMethod, $"No Construction method for {injection.TypeFullName}. Lambda was null.");

            var creation = $"new {injection.TypeFullName}{MakeInvocationCall(constructor.Parameters, analysis)}";
            return new InjectionResolution(creation, analysis.Missing, constructor.Parameters);
        }

        /// <summary>Picks the first fully satisfiable constructor, or else the one with the fewest missing parameters.</summary>
        private static (ConstructorData? Constructor, ParameterAnalysis Analysis) GetBestConstructor(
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

        private static ParameterAnalysis AnalyzeParameters(ImmutableArray<ParameterData> parameters, HashSet<string> availableInterfaceFullNames)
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

        private static string MakeInvocationCall(ImmutableArray<ParameterData> parameters, ParameterAnalysis analysis)
        {
            var args = new List<string>();
            var useNamedArguments = false;
            foreach (var parameter in parameters)
            {
                string argument;
                if (analysis.NullableDefaults?.Contains(parameter) == true)
                {
                    argument = "null";
                }
                else if (analysis.Missing?.Contains(parameter) == true)
                {
                    argument = parameter.IsCollection
                        ? ConvertCollection(parameter, "coll_" + parameter.CollectionElementMemberName)
                        : parameter.Name;
                }
                else if (parameter.HasExplicitDefault || parameter.IsParams)
                {
                    // Skipped arguments shift every later argument's position, so name them from here on.
                    useNamedArguments = true;
                    continue;
                }
                else
                {
                    argument = parameter.TypeMemberName + "()";
                }

                args.Add(useNamedArguments ? $"{parameter.Name}: {argument}" : argument);
            }

            return $"({string.Join(", ", args)})";
        }

        /// <summary>Converts an <c>IEnumerable&lt;T&gt;</c> expression into the collection type a parameter requests.</summary>
        private static string ConvertCollection(ParameterData parameter, string source) =>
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

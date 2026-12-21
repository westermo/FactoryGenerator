using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using static FactoryGenerator.GeneratorCore;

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
                return SingletonFactory(injection.TypeFullName, injection.Name, injection.LazyFieldName, creation, disposable, forwardToOwner: injection.Singleton);

            if (disposable)
                return DisposableFactory(injection.TypeFullName, injection.Name, creation);

            return $"internal {injection.TypeFullName} {injection.Name} => {creation};";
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

        private static Dictionary<InjectionData, InjectionResolution> ResolveInjections(IEnumerable<InjectionData> ordered, Deferrals deferrals)
        {
            var resolutions = new Dictionary<InjectionData, InjectionResolution>();
            foreach (var injection in ordered)
                resolutions[injection] = ResolveInjection(injection, deferrals, null);
            return resolutions;
        }

        /// <param name="funcArguments">The arguments of a <c>Func&lt;TArg..., T&gt;</c> constructing the injection, bound to its parameters of their types.</param>
        private static InjectionResolution ResolveInjection(InjectionData injection, Deferrals deferrals, FuncArguments? funcArguments)
        {
            var available = deferrals.Available;
            if (injection.Lambda is LambdaData lambda)
            {
                if (!available.Contains(lambda.ContainingTypeFullName))
                    throw new GeneratorDiagnosticException(MissingLambdaSource,
                        $"Could not find any [Inject]ed implementations of {lambda.ContainingTypeFullName} to use as the source for the injection of {lambda.ContainingTypeFullName}.{lambda.MemberName}. Please provide at least one injection of the type {lambda.ContainingTypeFullName}.");

                var source = lambda.ContainingTypeMemberName + "()";
                if (!lambda.IsMethod)
                {
                    funcArguments?.Bind(ImmutableArray<ParameterData>.Empty, injection);
                    return new InjectionResolution($"{source}.{lambda.MemberName}", null, null);
                }

                var lambdaBound = funcArguments is null ? null : funcArguments.Bind(lambda.MethodParameters, injection);
                var lambdaUnbound = lambdaBound is null
                    ? lambda.MethodParameters
                    : ImmutableArray.CreateRange(lambda.MethodParameters.Where(parameter => !lambdaBound.ContainsKey(parameter)));
                var lambdaAnalysis = AnalyzeParameters(lambdaUnbound, available);
                var lambdaCreation = $"{source}.{GetLambdaMethodName(lambda)}{MakeInvocationCall(lambda.MethodParameters, lambdaAnalysis, deferrals, lambdaBound)}";
                return new InjectionResolution(lambdaCreation, lambdaAnalysis.Missing, null);
            }

            ConstructorData? constructor;
            ParameterAnalysis analysis;
            Dictionary<ParameterData, string>? bound;
            if (funcArguments is null)
            {
                var result = GetBestConstructor(injection, available);
                constructor = result.Constructor;
                analysis = result.Analysis;
                bound = null;
            }
            else
            {
                (constructor, analysis, bound) = GetBestFuncConstructor(injection, funcArguments, available);
            }
            if (constructor is null)
                throw new GeneratorDiagnosticException(NoConstructionMethod, $"No Construction method for {injection.TypeFullName}. Lambda was null.");

            var creation = $"new {injection.TypeFullName}{MakeInvocationCall(constructor.Parameters, analysis, deferrals, bound)}";
            return new InjectionResolution(creation, analysis.Missing, constructor.Parameters);
        }

        private static (ConstructorData? Constructor, ParameterAnalysis Analysis, Dictionary<ParameterData, string>? Bound) GetBestFuncConstructor(
            InjectionData injection, FuncArguments funcArguments, HashSet<string> available)
        {
            ConstructorData? best = null;
            var bestAnalysis = default(ParameterAnalysis);
            Dictionary<ParameterData, string>? bestBound = null;

            foreach (var constructor in injection.Constructors)
            {
                if (!funcArguments.TryBind(constructor.Parameters, out var bound))
                    continue;

                var unbound = ImmutableArray.CreateRange(constructor.Parameters.Where(parameter => !bound.ContainsKey(parameter)));
                var analysis = AnalyzeParameters(unbound, available);
                if (analysis.IsSatisfied)
                    return (constructor, analysis, bound);

                if (best is null || analysis.MissingCount < bestAnalysis.MissingCount)
                {
                    best = constructor;
                    bestAnalysis = analysis;
                    bestBound = bound;
                }
            }

            if (best is not null)
                return (best, bestAnalysis, bestBound);

            if (injection.Constructors.Length > 0)
                funcArguments.Bind(injection.Constructors[0].Parameters, injection);

            return (null, default, null);
        }

        private static string MakeInvocationCall(ImmutableArray<ParameterData> parameters, ParameterAnalysis analysis, Deferrals deferrals, Dictionary<ParameterData, string>? bound)
        {
            var args = new List<string>();
            var useNamedArguments = false;
            foreach (var parameter in parameters)
            {
                string argument;
                if (bound is not null && bound.TryGetValue(parameter, out var identifier))
                {
                    argument = identifier;
                }
                else if (analysis.NullableDefaults?.Contains(parameter) == true)
                {
                    argument = "null";
                }
                else if (analysis.Missing?.Contains(parameter) == true)
                {
                    argument = parameter.IsCollection
                        ? ConvertCollection(parameter, "coll_" + parameter.CollectionElementMemberName)
                        : $"this.{parameter.Name}";
                }
                else if (parameter.HasExplicitDefault || parameter.IsParams)
                {
                    // Skipped arguments shift every later argument's position, so name them from here on.
                    useNamedArguments = true;
                    continue;
                }
                else
                {
                    argument = deferrals.Argument(parameter) ?? parameter.TypeMemberName + "()";
                }

                args.Add(useNamedArguments ? $"{parameter.Name}: {argument}" : argument);
            }

            return $"({string.Join(", ", args)})";
        }
    }
}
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
    }
}

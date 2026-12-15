using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace FactoryGenerator
{
    /// <summary>
    /// Generates the C# 14+ static-extension resolve API (<c>T.Resolve(container)</c>), an
    /// alternative to the dictionary-based container that inlines the full construction chain
    /// directly at each call site, avoiding dictionary lookups and factory-delegate indirection.
    /// </summary>
    public partial class FactoryGenerator
    {
        private static bool IsAtLeastCSharp14(ParseOptions options, CancellationToken _)
        {
            // C# 14 = 1400 in Roslyn's LanguageVersion enum; Preview (int.MaxValue) also qualifies.
            const int CSharp14 = 1400;
            return options is CSharpParseOptions csOptions && (int) csOptions.LanguageVersion >= CSharp14;
        }

        private static bool GetEmitStaticExtensions(AnalyzerConfigOptionsProvider provider, CancellationToken _)
        {
            return !provider.GlobalOptions.TryGetValue($"build_property.{nameof(FactoryGenerator)}_EmitStaticExtensions", out var value)
                   || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// One generated <c>{Type}Extensions</c> class, and the runtime inputs its whole construction chain
        /// needs: the booleans and external values of itself and everything it (transitively) depends on.
        /// </summary>
        private sealed class StaticExtensionSpec
        {
            public StaticExtensionSpec(string typeFullName, string typeMemberName, List<InjectionData> possibilities, MapData? map = null)
            {
                TypeFullName = typeFullName;
                ExtensionClassName = typeMemberName + "Extensions";
                Possibilities = possibilities;
                Map = map;
            }

            public string TypeFullName { get; }
            public string ExtensionClassName { get; }
            public List<InjectionData> Possibilities { get; }

            /// <summary>Set for a generated <c>IMap</c>, whose requirements are those of the services it maps to.</summary>
            public MapData? Map { get; }
            public List<string> BooleanKeys { get; } = new();
            public List<ParameterData> ExternalParameters { get; } = new();

            /// <summary>The services this one resolves directly, whose requirements it inherits.</summary>
            public List<string> Dependencies { get; } = new();
        }

        /// <summary>Everything the static-extension emitters share once the specs and identifiers are known.</summary>
        private sealed class StaticEmitContext
        {
            private readonly HashSet<string> m_availableInterfaces;
            private readonly Dictionary<InjectionData, ConstructorData?> m_constructors;

            public StaticEmitContext(Dictionary<string, StaticExtensionSpec> specs,
                                     HashSet<string> availableInterfaces,
                                     Dictionary<InjectionData, ConstructorData?> constructors,
                                     Dictionary<string, string> booleanIdentifiers,
                                     Dictionary<string, string> externalIdentifiers)
            {
                Specs = specs;
                m_availableInterfaces = availableInterfaces;
                m_constructors = constructors;
                BooleanIdentifiers = booleanIdentifiers;
                ExternalIdentifiers = externalIdentifiers;
            }

            public Dictionary<string, StaticExtensionSpec> Specs { get; }
            public Dictionary<string, string> BooleanIdentifiers { get; }
            public Dictionary<string, string> ExternalIdentifiers { get; }

            public ConstructorData? Constructor(InjectionData injection) => GetCachedBestConstructor(injection, m_availableInterfaces, m_constructors);

            /// <summary>The <c>bool</c> and external-value parameters of every method generated for <paramref name="spec"/>.</summary>
            public IEnumerable<(string Type, string Name)> RuntimeArguments(StaticExtensionSpec spec) =>
                spec.BooleanKeys.Select(key => (Type: "bool", Name: BooleanIdentifiers[key]))
                    .Concat(spec.ExternalParameters.Select(parameter => (Type: parameter.TypeFullName, Name: ExternalIdentifiers[parameter.TypeFullName])));
        }

        private static void GenerateStaticExtensions(InjectionAnalysis analysis, SourceProductionContext context)
        {
            var interfaceMemberNames = analysis.InterfaceMemberNames;

            // Each injection's constructor is selected once and shared by spec building and code emission.
            var constructors = new Dictionary<InjectionData, ConstructorData?>();
            var specs = BuildStaticExtensionSpecs(analysis, constructors);

            var reservedNames = BuildStaticExtensionReservedNames(specs, interfaceMemberNames);
            var externalIdentifiers = BuildExternalParameterIdentifiers(specs.Values.SelectMany(spec => spec.ExternalParameters), reservedNames);
            var booleanIdentifiers = BuildBooleanParameterIdentifiers(
                specs.Values.SelectMany(spec => spec.BooleanKeys).Distinct(),
                reservedNames.Concat(externalIdentifiers.Values));
            var emit = new StaticEmitContext(specs, analysis.AvailableInterfaceFullNames, constructors, booleanIdentifiers, externalIdentifiers);

            var usings = $"""
                          using System;
                          using System.CodeDom.Compiler;
                          using System.Collections.Generic;
                          using System.Collections.Immutable;
                          using System.Linq;
                          namespace {analysis.AssemblyName}.Generated;
                          #nullable enable
                          """;
            var state = $$"""
                          {{usings}}
                          [GeneratedCode("{{ToolName}}", "{{Version}}")]
                          internal sealed class StaticResolveState
                          {
                              private readonly HashSet<string> m_activeCollections = new(StringComparer.Ordinal);

                              public bool EnterCollection(string key)
                              {
                                  return m_activeCollections.Add(key);
                              }

                              public void ExitCollection(string key)
                              {
                                  m_activeCollections.Remove(key);
                              }
                          }
                          """;
            context.AddSource("FactoryGenerator.StaticExtensions/StaticResolveState.g.cs", state);

            foreach (var ifaceFull in interfaceMemberNames.Keys)
            {
                var spec = specs[ifaceFull];
                context.AddSource($"FactoryGenerator.StaticExtensions/{spec.ExtensionClassName}.g.cs",
                                  $$"""
                                    {{usings}}
                                    [GeneratedCode("{{ToolName}}", "{{Version}}")]
                                    public static class {{spec.ExtensionClassName}}
                                    {
                                        {{BuildStaticExtensionClass(spec, emit)}}
                                        extension({{spec.TypeFullName}})
                                        {
                                            {{BuildStaticPublicResolveMethods(spec, emit)}}
                                        }
                                    }
                                    """);
            }

            foreach (var spec in specs.Values.Where(spec => spec.Map is not null))
            {
                context.AddSource($"FactoryGenerator.StaticExtensions/{spec.ExtensionClassName}.g.cs",
                                  $$"""
                                    {{usings}}
                                    [GeneratedCode("{{ToolName}}", "{{Version}}")]
                                    internal static class {{spec.ExtensionClassName}}
                                    {
                                    {{RenderStaticMap(spec, emit)}}
                                    }
                                    """);
            }
        }

        private static Dictionary<string, StaticExtensionSpec> BuildStaticExtensionSpecs(
            InjectionAnalysis analysis, Dictionary<InjectionData, ConstructorData?> constructors)
        {
            var interfaceInjectors = analysis.InterfaceInjectors;
            var specs = new Dictionary<string, StaticExtensionSpec>(StringComparer.Ordinal);
            foreach (var pair in interfaceInjectors)
            {
                var spec = new StaticExtensionSpec(pair.Key, analysis.InterfaceMemberNames[pair.Key], pair.Value);
                AddDirectRequirements(spec, analysis.AvailableInterfaceFullNames, interfaceInjectors, constructors);
                specs[pair.Key] = spec;
            }

            foreach (var map in analysis.GeneratedMaps)
            {
                var spec = new StaticExtensionSpec(map.ServiceTypeFullName, map.MemberName, new List<InjectionData>(), map);
                foreach (var entry in map.Entries.Where(entry => interfaceInjectors.ContainsKey(entry.ServiceTypeFullName)))
                    AddDistinct(spec.Dependencies, entry.ServiceTypeFullName);
                specs[map.ServiceTypeFullName] = spec;
            }

            PropagateStaticExtensionRequirements(specs);

            foreach (var spec in specs.Values)
            {
                spec.BooleanKeys.Sort(StringComparer.Ordinal);
                spec.ExternalParameters.Sort((left, right) => string.CompareOrdinal(left.TypeFullName, right.TypeFullName));
            }

            return specs;
        }

        private static void AddDirectRequirements(
            StaticExtensionSpec spec,
            HashSet<string> availableInterfaces,
            Dictionary<string, List<InjectionData>> interfaceInjectors,
            Dictionary<InjectionData, ConstructorData?> constructors)
        {
            foreach (var possibility in spec.Possibilities)
            {
                if (possibility.BooleanKey is { } booleanKey)
                    AddDistinct(spec.BooleanKeys, booleanKey);
            }

            foreach (var possibility in spec.Possibilities)
            {
                ImmutableArray<ParameterData> parameters;
                if (possibility.Lambda is { } lambda)
                {
                    if (interfaceInjectors.ContainsKey(lambda.ContainingTypeFullName))
                        AddDistinct(spec.Dependencies, lambda.ContainingTypeFullName);
                    parameters = lambda.MethodParameters;
                }
                else if (GetCachedBestConstructor(possibility, availableInterfaces, constructors) is { } constructor)
                {
                    parameters = constructor.Parameters;
                }
                else
                {
                    continue;
                }

                foreach (var parameter in parameters)
                    AddParameterRequirement(spec, parameter, availableInterfaces, interfaceInjectors);
            }
        }

        private static void AddParameterRequirement(
            StaticExtensionSpec spec,
            ParameterData parameter,
            HashSet<string> availableInterfaces,
            Dictionary<string, List<InjectionData>> interfaceInjectors)
        {
            if (parameter.IsCollection)
            {
                if (parameter.CollectionElementFullName is not null && interfaceInjectors.ContainsKey(parameter.CollectionElementFullName))
                    AddDistinct(spec.Dependencies, parameter.CollectionElementFullName);
                return;
            }

            if (availableInterfaces.Contains(parameter.LookupTypeName))
                AddDistinct(spec.Dependencies, parameter.LookupTypeName);
            else if (!parameter.HasExplicitDefault && !parameter.IsParams && !parameter.IsNullable)
                AddDistinctParameter(spec.ExternalParameters, parameter);
        }

        /// <summary>Copies every dependency's requirements into its dependents until nothing changes.</summary>
        private static void PropagateStaticExtensionRequirements(IReadOnlyDictionary<string, StaticExtensionSpec> specs)
        {
            bool changed;
            do
            {
                changed = false;
                foreach (var spec in specs.Values)
                {
                    foreach (var dependency in spec.Dependencies)
                    {
                        if (!specs.TryGetValue(dependency, out var dependencySpec))
                            continue;

                        foreach (var booleanKey in dependencySpec.BooleanKeys)
                            changed |= AddDistinct(spec.BooleanKeys, booleanKey);

                        foreach (var externalParameter in dependencySpec.ExternalParameters)
                            changed |= AddDistinctParameter(spec.ExternalParameters, externalParameter);
                    }
                }
            } while (changed);
        }

        private static bool AddDistinct(List<string> values, string value)
        {
            if (values.Contains(value))
                return false;

            values.Add(value);
            return true;
        }

        /// <summary>External values are resolved by type, so a spec holds at most one parameter per type.</summary>
        private static bool AddDistinctParameter(List<ParameterData> values, ParameterData value)
        {
            if (values.Any(parameter => parameter.TypeFullName == value.TypeFullName))
                return false;

            values.Add(value);
            return true;
        }

        private static IEnumerable<string> BuildStaticExtensionReservedNames(
            IReadOnlyDictionary<string, StaticExtensionSpec> specs,
            IReadOnlyDictionary<string, string> interfaceMemberNames)
        {
            return interfaceMemberNames.Values
                                       .Concat(specs.Values.Select(spec => spec.ExtensionClassName))
                                       .Concat(specs.Values.SelectMany(spec => spec.Possibilities.Select(GetStaticInjectionHelperName)))
                                       .Concat(new[]
                                       {
                                           "container",
                                           "state",
                                           "cached",
                                           "value",
                                           "source",
                                           "additional",
                                           "disposable",
                                           "key",
                                           "b",
                                           "Resolve",
                                           "ResolveCore",
                                           "ResolveAllCore",
                                           "StaticResolveState",
                                           "EnterCollection",
                                           "ExitCollection",
                                           "Map",
                                           "Get",
                                           "GetOrDefault",
                                           "keyType",
                                           "chain"
                                       });
        }

        private static string BuildStaticExtensionClass(StaticExtensionSpec spec, StaticEmitContext emit)
        {
            var parts = new List<string>
            {
                BuildStaticResolveCoreMethod(spec, emit),
                BuildStaticResolveAllCoreMethod(spec, emit)
            };

            foreach (var possibility in spec.Possibilities)
            {
                parts.Add(BuildStaticResolveInjectionMethod(spec, possibility, emit));
                parts.Add(BuildStaticCreateInjectionMethod(spec, possibility, emit));
            }

            return string.Join("\n\n", parts);
        }

        private static string BuildStaticPublicResolveMethods(StaticExtensionSpec spec, StaticEmitContext emit)
        {
            var runtimeArguments = emit.RuntimeArguments(spec).ToList();
            var declarations = string.Join(", ", runtimeArguments.Select(argument => $"{argument.Type} {argument.Name}"));
            var values = string.Concat(runtimeArguments.Select(argument => ", " + argument.Name));

            var method = $@"        public static {spec.TypeFullName} Resolve({ClassName}? container{(declarations.Length > 0 ? ", " + declarations : string.Empty)})
        {{
            return ResolveCore(container, new StaticResolveState(){values});
        }}";
            if (runtimeArguments.Count == 0)
                return method;

            return method + $@"

        public static {spec.TypeFullName} Resolve({declarations})
        {{
            return ResolveCore(null, new StaticResolveState(){values});
        }}";
        }

        private static string BuildStaticResolveCoreMethod(StaticExtensionSpec spec, StaticEmitContext emit)
        {
            var resolveExpression = BuildBooleanSelectionExpression(
                spec.TypeFullName,
                spec.Possibilities,
                emit.BooleanIdentifiers,
                possibility => StaticCall($"Resolve_{GetStaticInjectionHelperName(possibility)}", spec, emit));

            return $@"    internal static {spec.TypeFullName} ResolveCore({BuildStaticMethodParameterList(spec, emit)})
    {{
        return {resolveExpression};
    }}";
        }

        private static string BuildStaticResolveAllCoreMethod(StaticExtensionSpec spec, StaticEmitContext emit)
        {
            var resolveInvocations = spec.Possibilities
                                         .Where(possibility => possibility.BooleanKey is null)
                                         .Select(possibility => StaticCall($"Resolve_{GetStaticInjectionHelperName(possibility)}", spec, emit))
                                         .ToArray();
            var conditionalInvocations = spec.Possibilities
                                             .Where(possibility => possibility.BooleanKey is not null)
                                             .Select(possibility =>
                                                         $"            if ({emit.BooleanIdentifiers[possibility.BooleanKey!]}) source.Add({StaticCall($"Resolve_{GetStaticInjectionHelperName(possibility)}", spec, emit)});");

            return $@"    internal static IEnumerable<{spec.TypeFullName}> ResolveAllCore({BuildStaticMethodParameterList(spec, emit)})
    {{
        if (!state.EnterCollection(""{spec.TypeFullName}""))
            return Array.Empty<{spec.TypeFullName}>();

        try
        {{
            var source = new List<{spec.TypeFullName}>({resolveInvocations.Length}) {{
                {string.Join(",\n                ", resolveInvocations)}
            }};
{string.Join("\n", conditionalInvocations)}
            if (container is not null)
            {{
                var b = container.Base;
                while (b is not null)
                {{
                    if (b.TryResolve<IEnumerable<{spec.TypeFullName}>>(out var additional))
                        source.AddRange(additional!);
                    b = b.Base;
                }}

                b = container.Inheritor;
                while (b is not null)
                {{
                    if (b.TryResolve<IEnumerable<{spec.TypeFullName}>>(out var additional))
                        source.AddRange(additional!);
                    b = b.Inheritor;
                }}
            }}

            return source;
        }}
        finally
        {{
            state.ExitCollection(""{spec.TypeFullName}"");
        }}
    }}";
        }

        /// <summary>
        /// <c>Resolve_X</c> applies the injection's lifetime: singletons and scoped instances are cached on the
        /// container, and disposables are tracked by it. Without a container every call creates a new instance.
        /// </summary>
        private static string BuildStaticResolveInjectionMethod(StaticExtensionSpec spec, InjectionData injection, StaticEmitContext emit)
        {
            var helperName = GetStaticInjectionHelperName(injection);
            var create = StaticCall($"Create_{helperName}", spec, emit);
            var createWithoutContainer = StaticCall($"Create_{helperName}", spec, emit, containerExpression: "null");
            var tracksResolvedInstance = injection.Disposable || injection.AsyncDisposable;

            string body;
            if (injection.Singleton || injection.Scoped)
            {
                var field = $"container.{injection.LazyFieldName}";
                var store = tracksResolvedInstance
                    ? $@"var value = {create};
                container.TrackResolvedInstance(value);
                {field} = value;
                return value;"
                    : $"return {field} = {create};";
                // Singletons live on the root container, so every lifetime scope shares one instance.
                var useOwner = injection.Singleton
                    ? "\n            container = container.m_singletonOwner;"
                    : string.Empty;
                body = $@"        if (container is not null)
        {{{useOwner}
            var cached = {field};
            if (cached is not null)
                return cached;

            lock (container.m_lock)
            {{
                cached = {field};
                if (cached is not null)
                    return cached;

                {store}
            }}
        }}

        return {createWithoutContainer};";
            }
            else if (tracksResolvedInstance)
            {
                body = $@"        if (container is not null)
        {{
            var value = {create};
            container.TrackResolvedInstance(value);
            return value;
        }}

        return {createWithoutContainer};";
            }
            else
            {
                body = $"        return {create};";
            }

            return $@"    private static {injection.TypeFullName} Resolve_{helperName}({BuildStaticMethodParameterList(spec, emit)})
    {{
{body}
    }}";
        }

        private static string BuildStaticCreateInjectionMethod(StaticExtensionSpec spec, InjectionData injection, StaticEmitContext emit)
        {
            var createExpression = BuildStaticCreateExpression(injection, emit);
            var statement = createExpression.StartsWith("throw ", StringComparison.Ordinal)
                                ? createExpression + ";"
                                : "return " + createExpression + ";";

            return $@"    private static {injection.TypeFullName} Create_{GetStaticInjectionHelperName(injection)}({BuildStaticMethodParameterList(spec, emit)})
    {{
        {statement}
    }}";
        }

        /// <summary>
        /// Looks up (or computes and caches) the best constructor for an injection. Spec building and code
        /// emission both need the same choice, so it's selected only once per injection.
        /// </summary>
        private static ConstructorData? GetCachedBestConstructor(
            InjectionData injection,
            HashSet<string> availableInterfaces,
            Dictionary<InjectionData, ConstructorData?> constructors)
        {
            if (!constructors.TryGetValue(injection, out var constructor))
                constructors[injection] = constructor = GetBestConstructor(injection, availableInterfaces).Constructor;
            return constructor;
        }

        private static string BuildStaticCreateExpression(InjectionData injection, StaticEmitContext emit)
        {
            if (injection.Lambda is LambdaData lambda)
            {
                if (!emit.Specs.TryGetValue(lambda.ContainingTypeFullName, out var containingSpec))
                    return BuildMissingImplementationExpression(lambda.ContainingTypeFullName);

                var source = StaticCall(containingSpec.ExtensionClassName + ".ResolveCore", containingSpec, emit);
                if (!lambda.IsMethod)
                    return $"{source}.{lambda.MemberName}";

                return $"{source}.{GetLambdaMethodName(lambda)}({BuildStaticArgumentList(lambda.MethodParameters, emit)})";
            }

            var constructor = emit.Constructor(injection);
            if (constructor is null)
                return BuildMissingImplementationExpression(injection.TypeFullName);

            return $"new {injection.TypeFullName}({BuildStaticArgumentList(constructor.Parameters, emit)})";
        }

        private static string BuildStaticArgumentList(ImmutableArray<ParameterData> parameters, StaticEmitContext emit)
        {
            var arguments = new List<string>();
            var useNamedArguments = false;

            foreach (var parameter in parameters)
            {
                var argumentExpression = BuildStaticArgumentExpression(parameter, emit);
                if (argumentExpression is null)
                {
                    // Skipped arguments shift every later argument's position, so name them from here on.
                    useNamedArguments = true;
                    continue;
                }

                arguments.Add(useNamedArguments
                                  ? $"{parameter.Name}: {argumentExpression}"
                                  : argumentExpression);
            }

            return string.Join(", ", arguments);
        }

        /// <summary>The argument passed for <paramref name="parameter"/>, or null to leave it to its default value.</summary>
        private static string? BuildStaticArgumentExpression(ParameterData parameter, StaticEmitContext emit)
        {
            if (parameter.IsCollection && parameter.CollectionElementFullName is not null)
            {
                if (!emit.Specs.TryGetValue(parameter.CollectionElementFullName, out var collectionSpec) || collectionSpec.Map is not null)
                {
                    var resolvedCollectionName = "resolvedCollection_" + parameter.Name;
                    var fallbackCollection = $@"container != null && container.TryResolve<IEnumerable<{parameter.CollectionElementFullName}>>(out var {resolvedCollectionName})
                    ? {resolvedCollectionName}!
                    : global::System.Array.Empty<{parameter.CollectionElementFullName}>()";
                    return ConvertCollection(parameter, fallbackCollection);
                }

                return ConvertCollection(parameter, StaticCall(collectionSpec.ExtensionClassName + ".ResolveAllCore", collectionSpec, emit));
            }

            if (emit.Specs.TryGetValue(parameter.LookupTypeName, out var dependencySpec))
                return StaticCall(dependencySpec.ExtensionClassName + ".ResolveCore", dependencySpec, emit);

            if (parameter.HasExplicitDefault || parameter.IsParams)
                return null;

            if (parameter.IsNullable)
                return "null";

            if (emit.ExternalIdentifiers.TryGetValue(parameter.TypeFullName, out var identifier))
                return identifier;

            return BuildMissingImplementationExpression(parameter.TypeFullName);
        }

        /// <summary>A call to a generated static method, forwarding the container, state and <paramref name="spec"/>'s runtime arguments.</summary>
        private static string StaticCall(string method, StaticExtensionSpec spec, StaticEmitContext emit, string containerExpression = "container") =>
            $"{method}({BuildStaticInvocationArguments(spec, emit, containerExpression, "state")})";

        private static string BuildStaticInvocationArguments(StaticExtensionSpec spec, StaticEmitContext emit, string containerExpression, string stateExpression) =>
            string.Join(", ", new[] {containerExpression, stateExpression}.Concat(emit.RuntimeArguments(spec).Select(argument => argument.Name)));

        private static string BuildStaticMethodParameterList(StaticExtensionSpec spec, StaticEmitContext emit) =>
            string.Join(", ", new[] {$"{ClassName}? container", "StaticResolveState state"}
                                  .Concat(emit.RuntimeArguments(spec).Select(argument => $"{argument.Type} {argument.Name}")));

        private static string GetStaticInjectionHelperName(InjectionData injection)
        {
            return injection.Lambda is null
                ? injection.TypeMemberName
                : $"{injection.Lambda.ContainingTypeMemberName}_{injection.Lambda.MemberName}_{injection.TypeMemberName}";
        }
    }
}

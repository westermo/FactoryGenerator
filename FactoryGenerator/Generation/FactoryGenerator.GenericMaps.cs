using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace FactoryGenerator
{
    /// <summary>
    /// Generates <c>IMap&lt;TKey, TResult&gt;</c> implementations for maps requested by injected constructors or
    /// methods. A map dispatches on exact key types to the closed services of one generic service family
    /// (e.g. <c>IHandler&lt;Alpha&gt;</c> and <c>IHandler&lt;Beta&gt;</c>), inferred during the scan step using
    /// C# conversion rules. Generated maps are cached per container or lifetime scope, and fall back to the
    /// local maps of the other generated containers in the chain.
    /// </summary>
    public partial class FactoryGenerator
    {
        private const string MapDefinitionMetadataName = "FactoryGenerator.IMap`2";

        private static ImmutableArray<MapData> DiscoverMaps(List<DiscoveredInjection> discovered, Compilation compilation, CancellationToken token)
        {
            var mapDefinition = compilation.GetTypeByMetadataName(MapDefinitionMetadataName);
            if (mapDefinition is null || compilation is not CSharpCompilation csharpCompilation)
                return ImmutableArray<MapData>.Empty;

            var services = new HashSet<INamedTypeSymbol>(discovered.SelectMany(injection => injection.Services), SymbolEqualityComparer.Default);
            var requests = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var injection in discovered)
            {
                token.ThrowIfCancellationRequested();
                foreach (var parameter in GetInjectedParameters(injection.Symbol))
                {
                    // An explicitly registered map takes precedence over a generated one.
                    if (parameter.Type is INamedTypeSymbol type
                        && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, mapDefinition)
                        && !ContainsTypeParameter(type)
                        && !services.Contains(type))
                        requests.Add((INamedTypeSymbol) type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
                }
            }

            if (requests.Count == 0)
                return ImmutableArray<MapData>.Empty;

            var genericServices = services
                .Where(service => service.TypeKind == TypeKind.Interface && service.Arity == 1 && !ContainsTypeParameter(service))
                .ToArray();

            return requests
                .Select(request => CreateMap(request, genericServices, csharpCompilation))
                .OrderBy(map => map.ServiceTypeFullName, StringComparer.Ordinal)
                .ToImmutableArray();
        }

        private static MapData CreateMap(INamedTypeSymbol request, IReadOnlyList<INamedTypeSymbol> genericServices, CSharpCompilation compilation)
        {
            var keyType = request.TypeArguments[0];
            var resultType = request.TypeArguments[1];
            var families = genericServices
                .Where(service => IsKeyConversion(compilation.ClassifyConversion(service.TypeArguments[0], keyType))
                                  && IsResultConversion(compilation.ClassifyConversion(service, resultType)))
                .GroupBy<INamedTypeSymbol, INamedTypeSymbol>(service => service.OriginalDefinition, SymbolEqualityComparer.Default)
                .ToList();

            // A family deriving from another matching family (both registered through [InheritInterfaces])
            // supersedes it, so only the most derived families compete.
            var definitions = families.Select(family => family.Key).ToArray();
            families.RemoveAll(family => definitions.Any(definition => definition.AllInterfaces.Any(
                inherited => SymbolEqualityComparer.Default.Equals(inherited.OriginalDefinition, family.Key))));

            var ambiguousFamilies = families.Count > 1
                ? families.Select(family => family.Key.ToDisplayString()).OrderBy(name => name, StringComparer.Ordinal).ToImmutableArray()
                : ImmutableArray<string>.Empty;
            var entries = families.Count == 1
                ? families[0]
                    .Select(service => new MapEntry(
                        service.TypeArguments[0].ToString(),
                        SymbolUtility.MemberName(service.TypeArguments[0]).Replace("()", string.Empty),
                        service.ToString()))
                    .OrderBy(entry => entry.KeyTypeFullName, StringComparer.Ordinal)
                    .ToImmutableArray()
                : ImmutableArray<MapEntry>.Empty;

            return new MapData(
                request.ToString(),
                SymbolUtility.MemberName(request).Replace("()", string.Empty),
                keyType.ToString(),
                resultType.ToString(),
                entries,
                ambiguousFamilies);
        }

        private static bool IsKeyConversion(Conversion conversion) =>
            conversion.IsIdentity || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));

        private static bool IsResultConversion(Conversion conversion) =>
            conversion.IsIdentity || (conversion.IsImplicit && conversion.IsReference);

        /// <summary>
        /// Ambiguous maps are not generated. Report them only when a constructor or method the generator
        /// actually selected needs one, so an unused constructor cannot fail the build.
        /// </summary>
        private static void ValidateMapRequests(
            ImmutableArray<MapData> maps,
            IEnumerable<InjectionData> ordered,
            IReadOnlyDictionary<InjectionData, InjectionResolution> resolutions)
        {
            var ambiguous = maps.Where(map => map.IsAmbiguous).ToDictionary(map => map.ServiceTypeFullName, StringComparer.Ordinal);
            if (ambiguous.Count == 0)
                return;

            foreach (var injection in ordered)
            {
                var parameters = resolutions[injection].ConstructorParameters
                                 ?? injection.Lambda?.MethodParameters
                                 ?? ImmutableArray<ParameterData>.Empty;
                foreach (var parameter in parameters)
                {
                    if (!ambiguous.TryGetValue(parameter.TypeFullName.TrimEnd('?'), out var map))
                        continue;

                    throw new GeneratorDiagnosticException(AmbiguousMap,
                        $"Cannot infer which generic service family should provide {map.ServiceTypeFullName} for {injection.TypeFullName}. Matching families: {string.Join(", ", map.AmbiguousFamilies)}. Add an explicit [Inject] implementation of {map.ServiceTypeFullName} to resolve the ambiguity.");
                }
            }
        }

        private static string GetMapClassName(MapData map) => "Map_" + map.MemberName;

        private static string RenderContainerMaps(
            string usingStatements,
            InjectionAnalysis analysis,
            IReadOnlyDictionary<string, string> booleanIdentifiers)
        {
            var maps = analysis.GeneratedMaps.ToList();
            var localLookup = string.Concat(maps.Select(map => $@"
        if (type == typeof({map.ServiceTypeFullName}))
        {{
            resolved = m_local_{map.MemberName} ??= new {GetMapClassName(map)}(this, includeChain: false);
            return true;
        }}"));
            var members = string.Concat(maps.Select(map => $@"

    internal {map.ServiceTypeFullName} {map.MemberName}() => m_{map.MemberName} ??= new {GetMapClassName(map)}(this, includeChain: true);
    private {map.ServiceTypeFullName}? m_{map.MemberName};
    private {map.ServiceTypeFullName}? m_local_{map.MemberName};

    private sealed class {GetMapClassName(map)} : {map.ServiceTypeFullName}
    {{
        private readonly {ClassName} container;
        private readonly bool includeChain;

        public {GetMapClassName(map)}({ClassName} container, bool includeChain)
        {{
            this.container = container;
            this.includeChain = includeChain;
        }}

{RenderMapMembers(map, entry => ResolveContainerMapEntry(entry, analysis, booleanIdentifiers), "includeChain ? container : null")}
    }}"));

            return $@"{usingStatements}
public partial class {ClassName}
{{
    public bool TryResolveLocalMap(Type type, out object? resolved)
    {{{localLookup}
        resolved = null;
        return false;
    }}{members}
}}";
        }

        private static string? ResolveContainerMapEntry(
            MapEntry entry,
            InjectionAnalysis analysis,
            IReadOnlyDictionary<string, string> booleanIdentifiers)
        {
            if (!analysis.InterfaceInjectors.TryGetValue(entry.ServiceTypeFullName, out var possibilities))
                return null;

            return WhenAvailable(
                possibilities,
                key => "container." + booleanIdentifiers[key],
                $"container.{analysis.InterfaceMemberNames[entry.ServiceTypeFullName]}()");
        }

        private static string RenderStaticMap(
            StaticExtensionSpec spec,
            IReadOnlyDictionary<string, StaticExtensionSpec> specs,
            IReadOnlyDictionary<string, string> booleanIdentifiers,
            IReadOnlyDictionary<string, string> externalIdentifiers)
        {
            var map = spec.Map!;
            var runtimeArguments = spec.BooleanKeys.Select(key => (Type: "bool", Name: booleanIdentifiers[key]))
                                       .Concat(spec.ExternalParameters.Select(parameter => (Type: parameter.TypeFullName, Name: externalIdentifiers[parameter.TypeFullName])))
                                       .ToList();
            // Without runtime inputs, the container's own cached map resolves exactly the same graph.
            var creation = runtimeArguments.Count == 0
                ? $"container is not null ? container.{map.MemberName}() : new Map(null)"
                : $"new Map(container, {string.Join(", ", runtimeArguments.Select(argument => argument.Name))})";

            return $@"    internal static {map.ServiceTypeFullName} ResolveCore({BuildStaticMethodParameterList(spec, booleanIdentifiers, externalIdentifiers, includeContainer: true, includeState: true)})
        => {creation};

    private sealed class Map : {map.ServiceTypeFullName}
    {{
        private readonly {ClassName}? container;{string.Concat(runtimeArguments.Select(argument => $"\n        private readonly {argument.Type} {argument.Name};"))}

        public Map({ClassName}? container{string.Concat(runtimeArguments.Select(argument => $", {argument.Type} {argument.Name}"))})
        {{
            this.container = container;{string.Concat(runtimeArguments.Select(argument => $"\n            this.{argument.Name} = {argument.Name};"))}
        }}

{RenderMapMembers(map, entry => ResolveStaticMapEntry(entry, specs, booleanIdentifiers, externalIdentifiers), "container")}
    }}";
        }

        private static string? ResolveStaticMapEntry(
            MapEntry entry,
            IReadOnlyDictionary<string, StaticExtensionSpec> specs,
            IReadOnlyDictionary<string, string> booleanIdentifiers,
            IReadOnlyDictionary<string, string> externalIdentifiers)
        {
            if (!specs.TryGetValue(entry.ServiceTypeFullName, out var serviceSpec))
                return null;

            var arguments = BuildStaticInternalInvocationArguments(serviceSpec, booleanIdentifiers, externalIdentifiers, "container", "new StaticResolveState()");
            return WhenAvailable(
                serviceSpec.Possibilities,
                key => booleanIdentifiers[key],
                $"{serviceSpec.ExtensionClassName}.ResolveCore({arguments})");
        }

        /// <summary>
        /// Guards <paramref name="resolve"/> so that a service whose implementations are all <c>[Boolean]</c>-gated
        /// maps to null, instead of throwing, while none of its booleans are set.
        /// </summary>
        private static string WhenAvailable(IReadOnlyList<InjectionData> possibilities, Func<string, string> booleanExpression, string resolve)
        {
            if (possibilities.Any(possibility => possibility.BooleanInjection is null))
                return resolve;

            var condition = string.Join(" || ", possibilities.Select(possibility => possibility.BooleanInjection!.Key)
                                                            .Distinct()
                                                            .Select(booleanExpression));
            return $"({condition}) ? {resolve} : null";
        }

        /// <summary>
        /// The <c>IMap</c> members shared by the container and static-extension maps. <paramref name="resolveEntry"/>
        /// returns an expression for an entry's service, or null if that service cannot be resolved here.
        /// <paramref name="chainContainer"/> is an <c>IContainer?</c> expression whose chain is consulted on a miss.
        /// </summary>
        private static string RenderMapMembers(MapData map, Func<MapEntry, string?> resolveEntry, string chainContainer)
        {
            var resolvers = map.Entries
                               .Select(entry => (Entry: entry, Expression: resolveEntry(entry)))
                               .Where(resolver => resolver.Expression is not null)
                               .ToList();
            var valueLookup = resolvers.Count == 0
                ? string.Empty
                : "\n            var keyType = key.GetType();"
                  + string.Concat(resolvers.Select(resolver => $"\n            if (keyType == typeof({resolver.Entry.KeyTypeFullName})) return Resolve_{resolver.Entry.KeyMemberName}();"));
            var typeLookup = string.Concat(resolvers.Select(resolver =>
                $"\n            if (typeof(T) == typeof({resolver.Entry.KeyTypeFullName})) return Resolve_{resolver.Entry.KeyMemberName}();"));
            var resolveMethods = string.Concat(resolvers.Select(resolver =>
                $"\n\n        private {map.ResultTypeFullName}? Resolve_{resolver.Entry.KeyMemberName}() => {resolver.Expression};"));

            var mapType = map.ServiceTypeFullName;
            var keyTypeName = map.KeyTypeFullName;
            var resultTypeName = map.ResultTypeFullName;
            // The generic members are explicit implementations: they inherit `where T : TKey` from IMap, which cannot be
            // restated when TKey is object, a value type or a sealed type.
            return $@"        public {resultTypeName} Get({keyTypeName} key) => GetOrDefault(key) ?? throw global::FactoryGenerator.MapChain.MissingMapping(typeof({mapType}), key.GetType());

        public {resultTypeName}? GetOrDefault({keyTypeName} key)
        {{
            if ((object?)key is null)
                throw new global::System.ArgumentNullException(nameof(key));{valueLookup}
            return ({chainContainer}) is {{ }} chain ? global::FactoryGenerator.MapChain.GetOrDefault<{keyTypeName}, {resultTypeName}>(chain, key) : null;
        }}

        {resultTypeName} {mapType}.Get<T>() => (({mapType})this).GetOrDefault<T>() ?? throw global::FactoryGenerator.MapChain.MissingMapping(typeof({mapType}), typeof(T));

        {resultTypeName}? {mapType}.GetOrDefault<T>()
        {{{typeLookup}
            return ({chainContainer}) is {{ }} chain ? global::FactoryGenerator.MapChain.GetOrDefault<{keyTypeName}, {resultTypeName}, T>(chain) : null;
        }}{resolveMethods}";
        }
    }
}

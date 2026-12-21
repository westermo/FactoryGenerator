using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static FactoryGenerator.GeneratorCore;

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
        /// <summary>
        /// Ambiguous maps are not generated. Report them only when a constructor or method the generator
        /// actually selected needs one, so an unused constructor cannot fail the build.
        /// </summary>
        private static void ValidateMapRequests(
            ImmutableArray<MapData> maps,
            IEnumerable<InjectionData> ordered,
            IReadOnlyDictionary<InjectionData, InjectionResolution> resolutions,
            ISet<string> availableServices,
            Deferrals deferrals)
        {
            var ambiguous = maps.Where(map => map.IsAmbiguous).ToDictionary(map => map.ServiceTypeFullName, StringComparer.Ordinal);
            if (ambiguous.Count == 0)
                return;

            var requests = new List<(InjectionData Injection, ParameterData Parameter)>();
            foreach (var injection in ordered)
            {
                var resolution = resolutions[injection];
                if (!deferrals.RequiresArguments(injection, resolution))
                    requests.AddRange(resolution.MissingParameters.Select(parameter => (injection, parameter)));
            }

            foreach (var (injection, resolution) in deferrals.FuncResolutions)
                requests.AddRange(resolution.MissingParameters.Select(parameter => (injection, parameter)));

            foreach (var (injection, parameter) in requests)
            {
                // A registered wrapper is a service in its own right; it does not request map inference.
                if (availableServices.Contains(parameter.LookupTypeName))
                    continue;

                var serviceType = TryUnwrapParameterizedFunc(parameter.LookupTypeName)?.Service
                                  ?? TryUnwrapGeneric(parameter.LookupTypeName, FuncPrefix)
                                  ?? TryUnwrapGeneric(parameter.LookupTypeName, LazyPrefix)
                                  ?? parameter.LookupTypeName;
                if (!ambiguous.TryGetValue(serviceType, out var map))
                    continue;

                throw new GeneratorDiagnosticException(AmbiguousMap,
                    $"Cannot infer which generic service family should provide {map.ServiceTypeFullName} for {injection.TypeFullName}. Matching families: {string.Join(", ", map.AmbiguousFamilies)}. Add an explicit [Inject] implementation of {map.ServiceTypeFullName} to resolve the ambiguity.");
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
                key => (analysis.FeatureSwitches.Contains(key) ? ClassName + "." : "container.") + booleanIdentifiers[key],
                $"container.{analysis.InterfaceMemberNames[entry.ServiceTypeFullName]}()");
        }

        /// <summary>
        /// Guards <paramref name="resolve"/> so that a service whose implementations are all <c>[Boolean]</c>-gated
        /// maps to null, instead of throwing, while none of its booleans are set.
        /// </summary>
        private static string WhenAvailable(IReadOnlyList<InjectionData> possibilities, Func<string, string> booleanExpression, string resolve)
        {
            if (possibilities.Any(possibility => possibility.BooleanKey is null))
                return resolve;

            var condition = string.Join(" || ", possibilities.Select(possibility => possibility.BooleanKey!)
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

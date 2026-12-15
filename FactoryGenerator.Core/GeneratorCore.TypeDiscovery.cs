using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace FactoryGenerator
{
    /// <summary>
    /// The scan step: the only pipeline stage that touches the <see cref="Compilation"/>. It discovers
    /// injections and reduces them to plain, equatable data (see <see cref="InjectionScanResult"/>).
    /// </summary>
    internal static partial class GeneratorCore
    {
        /// <summary>
        /// The assembly that declares the marker attributes. Applying any of them requires the containing
        /// assembly to (transitively) reference it, which lets the scan skip every other assembly.
        /// </summary>
        internal const string AttributesAssemblyName = "FactoryGenerator.Attributes";

        internal const string AttributesNamespace = "FactoryGenerator.Attributes";

        internal const string FeatureSwitchAttributeName = "FeatureSwitchAttribute";

        /// <summary>
        /// The fully symbol-free result of scanning a <see cref="Compilation"/>: the discovered injections
        /// (in discovery order), the requested maps, the feature-switch keys, the compiling assembly's name, and
        /// each injection assembly's reference-graph distance from it. Because it is value-equatable, Roslyn can cache
        /// every downstream stage whenever an edit doesn't change it.
        /// </summary>
        internal sealed class InjectionScanResult : IEquatable<InjectionScanResult>
        {
            public InjectionScanResult(ImmutableArray<InjectionData> rawInjections,
                                       ImmutableArray<MapData> maps,
                                       ImmutableArray<string> featureSwitches,
                                       string assemblyName,
                                       ImmutableArray<KeyValuePair<string, int>> assemblyDistances)
            {
                RawInjections = rawInjections;
                Maps = maps;
                FeatureSwitches = featureSwitches;
                AssemblyName = assemblyName;
                AssemblyDistances = assemblyDistances;
            }

            public ImmutableArray<InjectionData> RawInjections { get; }
            public ImmutableArray<MapData> Maps { get; }

            /// <summary>The <c>[Boolean]</c> keys declared <c>[assembly: FeatureSwitch]</c>, sorted.</summary>
            public ImmutableArray<string> FeatureSwitches { get; }

            public string AssemblyName { get; }

            /// <summary>Assembly name → reference distance from the compiling assembly, sorted by name.</summary>
            public ImmutableArray<KeyValuePair<string, int>> AssemblyDistances { get; }

            public bool Equals(InjectionScanResult? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(this, other)) return true;
                return AssemblyName == other.AssemblyName
                    && RawInjections.SequenceEqual(other.RawInjections)
                    && Maps.SequenceEqual(other.Maps)
                    && FeatureSwitches.SequenceEqual(other.FeatureSwitches)
                    && AssemblyDistances.SequenceEqual(other.AssemblyDistances);
            }

            public override bool Equals(object? obj) => obj is InjectionScanResult other && Equals(other);

            public override int GetHashCode()
            {
                var hash = (AssemblyName.GetHashCode() * 397) ^ RawInjections.Length;
                foreach (var injection in RawInjections)
                    hash = (hash * 397) ^ injection.GetHashCode();
                return hash;
            }
        }

        internal static InjectionScanResult ScanCompilation(Compilation compilation, CancellationToken token)
        {
            var (relevantAssemblies, distances) = AnalyzeReferenceGraph(compilation, token);
            var candidates = relevantAssemblies.IsEmpty
                ? SymbolUtility.GetAllTypes(compilation.GlobalNamespace)
                : relevantAssemblies.SelectMany(assembly => SymbolUtility.GetAllTypes(assembly.GlobalNamespace));

            var discovered = ExpandGenericFactories(FindInjections(candidates, token).ToList(), compilation, token);
            var maps = DiscoverMaps(discovered, compilation, token);
            var rawInjections = discovered.Select(injection => injection.Data!).ToImmutableArray();
            var featureSwitches = (relevantAssemblies.IsEmpty ? ImmutableArray.Create(compilation.Assembly) : relevantAssemblies)
                .SelectMany(assembly => assembly.GetAttributes())
                .Where(attribute => attribute.AttributeClass is { Name: FeatureSwitchAttributeName } attributeClass
                                    && attributeClass.ContainingNamespace?.ToDisplayString() == AttributesNamespace)
                .Select(attribute => attribute.ConstructorArguments.FirstOrDefault().Value as string)
                .OfType<string>()
                .Distinct()
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToImmutableArray();
            token.ThrowIfCancellationRequested();

            var injectionAssemblies = new HashSet<string>(rawInjections.Select(injection => injection.AssemblyName), StringComparer.Ordinal);
            var injectionDistances = distances
                .Where(pair => injectionAssemblies.Contains(pair.Key))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToImmutableArray();
            return new InjectionScanResult(rawInjections, maps, featureSwitches, compilation.Assembly.Name, injectionDistances);
        }

        /// <summary>
        /// Walks the reference graph once, breadth-first from the compiling assembly. Returns, in visiting order,
        /// the assemblies that can (transitively) reach <see cref="AttributesAssemblyName"/> — the only ones able
        /// to declare an injection — and each assembly name's shortest reference distance. A real compilation
        /// references the whole BCL, so scanning only the relevant assemblies avoids tens of thousands of types.
        /// The relevant set is empty when the attributes assembly isn't referenced, signalling a full scan.
        /// </summary>
        internal static (ImmutableArray<IAssemblySymbol> RelevantAssemblies, Dictionary<string, int> Distances) AnalyzeReferenceGraph(
            Compilation compilation, CancellationToken token)
        {
            var references = new Dictionary<IAssemblySymbol, IAssemblySymbol[]>(SymbolEqualityComparer.Default);
            var distances = new Dictionary<string, int>(StringComparer.Ordinal);
            var visited = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default) { compilation.Assembly };
            var queue = new Queue<(IAssemblySymbol Assembly, int Distance)>();
            queue.Enqueue((compilation.Assembly, 0));
            while (queue.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var (assembly, distance) = queue.Dequeue();
                // Breadth-first, so the first visit of a name is its shortest distance.
                if (!distances.ContainsKey(assembly.Name))
                    distances[assembly.Name] = distance;

                var direct = assembly.Modules.SelectMany(module => module.ReferencedAssemblySymbols).ToArray();
                references[assembly] = direct;
                foreach (var referenced in direct)
                {
                    if (visited.Add(referenced))
                        queue.Enqueue((referenced, distance + 1));
                }
            }

            if (!distances.ContainsKey(AttributesAssemblyName))
                return (ImmutableArray<IAssemblySymbol>.Empty, distances);

            var canReachAttributes = new Dictionary<IAssemblySymbol, bool>(SymbolEqualityComparer.Default);

            bool CanReachAttributes(IAssemblySymbol assembly)
            {
                if (canReachAttributes.TryGetValue(assembly, out var known))
                    return known;

                canReachAttributes[assembly] = false; // Guards against re-entrancy on malformed (cyclic) graphs.
                return canReachAttributes[assembly] = assembly.Name == AttributesAssemblyName || references[assembly].Any(CanReachAttributes);
            }

            return (references.Keys.Where(CanReachAttributes).ToImmutableArray(), distances);
        }

        /// <summary>
        /// Yields every injection declared by <paramref name="types"/>: injected types first, then their injected
        /// methods, then properties. This order is observable — positional boolean constructor parameters follow it.
        /// </summary>
        internal static IEnumerable<DiscoveredInjection> FindInjections(IEnumerable<INamedTypeSymbol> types, CancellationToken token)
        {
            foreach (var type in types)
            {
                token.ThrowIfCancellationRequested();
                if (type.TypeKind != TypeKind.Class && type.TypeKind != TypeKind.Interface) continue;

                // Cheap check first: the vast majority of scanned types are not injected at all.
                if (HasInjectionAttribute(type))
                {
                    var attributes = type.GetAttributes().AddRange(type.AllInterfaces.SelectMany(i => i.GetAttributes()));
                    if (Discover(type, attributes, token) is { } injection) yield return injection;
                }

                var members = type.GetMembers();
                foreach (var method in members.OfType<IMethodSymbol>())
                {
                    if (!TryGetInjectionAttributes(method, out var attributes)) continue;

                    // Open generic factories are templates, specialized per closed type in ExpandGenericFactories.
                    if (Injection.IsOpenGenericMethod(method))
                        yield return new DiscoveredInjection(method, null, ImmutableArray<INamedTypeSymbol>.Empty);
                    else if (Discover(method, attributes, token) is { } injection)
                        yield return injection;
                }

                foreach (var property in members.OfType<IPropertySymbol>())
                {
                    if (TryGetInjectionAttributes(property, out var attributes) && Discover(property, attributes, token) is { } injection)
                        yield return injection;
                }
            }
        }

        internal static DiscoveredInjection? Discover(ISymbol symbol, ImmutableArray<AttributeData> attributes, CancellationToken token)
        {
            var data = Injection.Create(symbol, attributes, token, out var services);
            return data is null ? null : new DiscoveredInjection(symbol, data, services);
        }

        internal static bool TryGetInjectionAttributes(ISymbol member, out ImmutableArray<AttributeData> attributes)
        {
            attributes = member.DeclaredAccessibility == Accessibility.Public ? member.GetAttributes() : ImmutableArray<AttributeData>.Empty;
            return attributes.Any(IsInjection);
        }

        internal static bool HasInjectionAttribute(INamedTypeSymbol type) =>
            type.GetAttributes().Any(IsInjection) || type.AllInterfaces.Any(iface => iface.GetAttributes().Any(IsInjection));

        internal static bool IsInjection(AttributeData attribute)
        {
            var attributeClass = attribute.AttributeClass;
            return attributeClass is not null
                   && attributeClass.Name.Contains("Inject")
                   && attributeClass.ContainingNamespace?.ToDisplayString() == AttributesNamespace;
        }
    }
}

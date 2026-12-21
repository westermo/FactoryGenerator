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
    internal static partial class GeneratorCore
    {
        internal const string MapDefinitionMetadataName = "FactoryGenerator.IMap`2";

        internal static ImmutableArray<MapData> DiscoverMaps(List<DiscoveredInjection> discovered, Compilation compilation, CancellationToken token)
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
                    // An explicitly registered deferred service is resolved directly, without inferring its target map.
                    if (parameter.Type is INamedTypeSymbol registeredType
                        && services.Contains((INamedTypeSymbol)registeredType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)))
                        continue;

                    // An explicitly registered map takes precedence over a generated one.
                    if (DeferredServiceType(parameter.Type) is { } deferredType)
                    {
                        if (deferredType is INamedTypeSymbol deferredMap
                            && SymbolEqualityComparer.Default.Equals(deferredMap.OriginalDefinition, mapDefinition)
                            && !ContainsTypeParameter(deferredMap)
                            && !services.Contains(deferredMap))
                            requests.Add((INamedTypeSymbol)deferredMap.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
                        continue;
                    }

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

        internal static MapData CreateMap(INamedTypeSymbol request, IReadOnlyList<INamedTypeSymbol> genericServices, CSharpCompilation compilation)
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
                        SymbolUtility.MemberName(service.TypeArguments[0]),
                        service.ToString()))
                    .OrderBy(entry => entry.KeyTypeFullName, StringComparer.Ordinal)
                    .ToImmutableArray()
                : ImmutableArray<MapEntry>.Empty;

            return new MapData(
                request.ToString(),
                SymbolUtility.MemberName(request),
                keyType.ToString(),
                resultType.ToString(),
                entries,
                ambiguousFamilies);
        }

        internal static bool IsKeyConversion(Conversion conversion) =>
            conversion.IsIdentity || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));

        internal static bool IsResultConversion(Conversion conversion) =>
            conversion.IsIdentity || (conversion.IsImplicit && conversion.IsReference);
    }
}

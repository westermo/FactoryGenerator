using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace FactoryGenerator
{
    internal static partial class GeneratorCore
    {
        /// <summary>
        /// The analysis step shared by both code generators: injections ordered by assembly priority and
        /// distance, indexed by the interfaces they satisfy. Everything here is a pure function of the
        /// <see cref="InjectionScanResult"/>, so equality is defined by it alone.
        /// </summary>
        internal sealed class InjectionAnalysis : IEquatable<InjectionAnalysis>
        {
            private readonly InjectionScanResult m_source;

            public InjectionAnalysis(InjectionScanResult source, CancellationToken token)
            {
                m_source = source;

                var distances = source.AssemblyDistances.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                Ordered = source.RawInjections.Reverse()
                    .OrderBy(injection => injection.AssemblyPriority)
                    .ThenByDescending(injection => distances.TryGetValue(injection.AssemblyName, out var distance) ? distance : int.MaxValue)
                    .ThenBy(injection => injection.AssemblyName, StringComparer.Ordinal)
                    .ToImmutableArray();
                token.ThrowIfCancellationRequested();

                foreach (var injection in Ordered)
                {
                    for (var i = 0; i < injection.InterfaceFullNames.Length; i++)
                    {
                        var iface = injection.InterfaceFullNames[i];
                        if (!InterfaceInjectors.TryGetValue(iface, out var injectors))
                        {
                            InterfaceInjectors[iface] = injectors = new List<InjectionData>();
                            InterfaceMemberNames[iface] = injection.InterfaceMemberNames[i];
                        }

                        injectors.Add(injection);
                    }
                }

                FeatureSwitches = new HashSet<string>(source.FeatureSwitches, StringComparer.Ordinal);
                AvailableInterfaceFullNames = new HashSet<string>(InterfaceInjectors.Keys);
                foreach (var map in GeneratedMaps)
                    AvailableInterfaceFullNames.Add(map.ServiceTypeFullName);
            }

            /// <summary>The name of the assembly being compiled (used as the generated namespace root).</summary>
            public string AssemblyName => m_source.AssemblyName;

            /// <summary>
            /// Injections in discovery order. Positional boolean constructor parameters follow the first-seen
            /// order in this sequence, so <see cref="Ordered"/> must not be substituted for it.
            /// </summary>
            public ImmutableArray<InjectionData> RawInjections => m_source.RawInjections;

            /// <summary>Injections in final assembly-priority/distance order; later entries win.</summary>
            public ImmutableArray<InjectionData> Ordered { get; }

            /// <summary>Interface full name → the injections that can satisfy it, in priority order.</summary>
            public Dictionary<string, List<InjectionData>> InterfaceInjectors { get; } = new();

            /// <summary>Interface full name → its generated member name.</summary>
            public Dictionary<string, string> InterfaceMemberNames { get; } = new();

            /// <summary>Every service type the container can resolve: <see cref="InterfaceInjectors"/>'s keys plus every generated map.</summary>
            public HashSet<string> AvailableInterfaceFullNames { get; }

            /// <summary>The <c>[Boolean]</c> keys whose value is a build-time feature switch rather than a runtime input.</summary>
            public HashSet<string> FeatureSwitches { get; }

            /// <summary>Requested <c>IMap&lt;TKey, TResult&gt;</c> services, sorted by service type name.</summary>
            public ImmutableArray<MapData> Maps => m_source.Maps;

            /// <summary>The maps that are generated, i.e. every unambiguous entry of <see cref="Maps"/>.</summary>
            public IEnumerable<MapData> GeneratedMaps => Maps.Where(map => !map.IsAmbiguous);

            public bool Equals(InjectionAnalysis? other) => other is not null && (ReferenceEquals(this, other) || m_source.Equals(other.m_source));

            public override bool Equals(object? obj) => obj is InjectionAnalysis other && Equals(other);

            public override int GetHashCode() => m_source.GetHashCode();
        }
    }
}

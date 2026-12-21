using System.Collections.Generic;
using System.Linq;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator
{
    /// <summary>
    /// Deferred requests of services: <c>Func&lt;T&gt;</c> and <c>Lazy&lt;T&gt;</c> resolve <c>T</c> through its member
    /// when invoked, and <c>Func&lt;TArg..., T&gt;</c> calls a generated member that constructs <c>T</c>'s
    /// implementation with the arguments bound to its parameters of the same types.
    /// </summary>
    public partial class FactoryGenerator
    {
        private sealed class Deferrals
        {
            private readonly InjectionAnalysis m_analysis;
            private readonly Dictionary<string, ParameterizedFunc> m_funcs = new();
            private readonly HashSet<string> m_memberNames = new();

            public Deferrals(InjectionAnalysis analysis)
            {
                m_analysis = analysis;
                Available = WithDeferredRequests(analysis);
                foreach (var map in analysis.GeneratedMaps)
                {
                    Available.Add(FuncPrefix + map.ServiceTypeFullName + ">");
                    Available.Add(LazyPrefix + map.ServiceTypeFullName + ">");
                }
                foreach (var name in new[]
                         {
                             "Base", "Inheritor", "GetRoot", "AddChainCollection", "Dispose", "Resolve", "TryResolve",
                             "TryResolveLocalCollection", "TryResolveLocalMap", "IsRegistered", "GetBoolean", "GetBooleans",
                             "BeginLifetimeScope", "DisposeAsync", "TrackResolvedInstance", "InitializeLookup",
                             "m_resolvedInstances", "m_localCollectionLookup", "m_lock", "m_lookup", "m_booleans",
                             "m_singletonOwner", "singletonOwner", "baseContainer", "value"
                         })
                    m_memberNames.Add(name);
                foreach (var name in analysis.InterfaceMemberNames.Values)
                    m_memberNames.Add(name);
                foreach (var injection in analysis.Ordered)
                {
                    m_memberNames.Add(injection.Name.Replace("()", string.Empty));
                    m_memberNames.Add(injection.LazyFieldName);
                    foreach (var parameter in injection.Constructors.SelectMany(constructor => constructor.Parameters)
                                                                 .Concat(injection.Lambda?.MethodParameters ?? System.Collections.Immutable.ImmutableArray<ParameterData>.Empty))
                        m_memberNames.Add(parameter.Name);
                }
                foreach (var map in analysis.GeneratedMaps)
                {
                    m_memberNames.Add(map.MemberName);
                    m_memberNames.Add("m_" + map.MemberName);
                    m_memberNames.Add("m_local_" + map.MemberName);
                    m_memberNames.Add("Map_" + map.MemberName);
                }
            }

            /// <summary>The services available for injection, plus every deferred request of them.</summary>
            public HashSet<string> Available { get; }

            /// <summary>The dispatcher and helper members generated for parameterized requests.</summary>
            public IEnumerable<string> MemberNames =>
                m_funcs.Values.SelectMany(func => new[] { func.Member }.Concat(func.ImplementationMembers.Values));

            /// <summary>The parameter identifiers used by generated Func members.</summary>
            public IEnumerable<string> ParameterIdentifiers =>
                m_funcs.Values.SelectMany(func => func.Arguments.Identifiers);

            /// <summary>External values the implementations constructed by parameterized requests need.</summary>
            public IEnumerable<ParameterData> MissingParameters =>
                m_funcs.Values.SelectMany(func => func.Implementations.Values.SelectMany(resolution => resolution.MissingParameters));

            /// <summary>The resolutions emitted for parameterized Func implementations.</summary>
            public IEnumerable<(InjectionData Injection, InjectionResolution Resolution)> FuncResolutions =>
                m_funcs.Values.SelectMany(func => func.Implementations.Select(pair => (pair.Key, pair.Value)));

            /// <summary>The value of a deferred request, or null when the parameter is not one.</summary>
            public string? Argument(ParameterData parameter)
            {
                var type = parameter.LookupTypeName;
                var map = m_analysis.GeneratedMaps.FirstOrDefault(candidate => candidate.ServiceTypeFullName == type);
                if (map is not null)
                    return map.MemberName + "()";

                // A service registered as a Func or Lazy itself is resolved like any other.
                if (m_analysis.AvailableInterfaceFullNames.Contains(type))
                    return null;

                if (TryUnwrapParameterizedFunc(type) is { } parameterized && m_analysis.InterfaceInjectors.ContainsKey(parameterized.Service))
                {
                    var func = Request(type, parameterized.Arguments, parameterized.Service);
                    return $"new global::System.Func<{string.Join(", ", parameterized.Arguments.Concat(new[] { parameterized.Service }))}>({func.Member})";
                }

                if (TryUnwrapGeneric(type, FuncPrefix) is { } funcService && ServiceMember(funcService) is { } funcMember)
                    return $"new global::System.Func<{funcService}>(() => {funcMember})";
                if (TryUnwrapGeneric(type, LazyPrefix) is { } lazyService && ServiceMember(lazyService) is { } lazyMember)
                    return $"new global::System.Lazy<{lazyService}>(() => {lazyMember})";
                return null;
            }

            private string? ServiceMember(string serviceType)
            {
                if (m_analysis.InterfaceMemberNames.TryGetValue(serviceType, out var member))
                    return member + "()";
                return m_analysis.GeneratedMaps.FirstOrDefault(map => map.ServiceTypeFullName == serviceType) is { } map
                    ? map.MemberName + "()"
                    : null;
            }

            /// <summary>
            /// True when an injection can only be constructed with the arguments of a parameterized request: its own
            /// resolution lacks a value of an argument type, which would otherwise be supplied externally.
            /// </summary>
            public bool RequiresArguments(InjectionData injection, InjectionResolution resolution)
            {
                var argumentTypes = new HashSet<string>(m_funcs.Values.Where(func => func.Implementations.ContainsKey(injection))
                                                                      .SelectMany(func => func.Arguments.Types));
                return argumentTypes.Count > 0
                       && resolution.MissingParameters.Any(parameter => !parameter.IsCollection
                                                                        && parameter.LookupTypeName != ContainerInterfaceName
                                                                        && argumentTypes.Contains(parameter.LookupTypeName));
            }

            /// <summary>The <c>Func</c>s that can construct an injection, for diagnostics.</summary>
            public string FuncsConstructing(InjectionData injection) =>
                string.Join(", ", m_funcs.Values.Where(func => func.Implementations.ContainsKey(injection)).Select(func => func.Arguments.Func));

            /// <summary>
            /// The member of every parameterized request, selecting the implementation like the service's own member,
            /// and the member constructing each implementation with the arguments.
            /// </summary>
            public IEnumerable<string> Declarations(IReadOnlyDictionary<string, string> booleanIdentifiers)
            {
                foreach (var func in m_funcs.Values)
                {
                    var parameters = string.Join(", ", func.Arguments.Arguments.Select(argument => $"{argument.Type} {argument.Identifier}"));
                    var call = $"({string.Join(", ", func.Arguments.Identifiers)})";
                    var selection = BuildBooleanSelectionExpression(func.Service, m_analysis.InterfaceInjectors[func.Service], booleanIdentifiers,
                                                                    implementation => ImplementationMember(func, implementation) + call);
                    yield return $"internal {func.Service} {func.Member}({parameters}) => {selection};";

                    foreach (var pair in func.Implementations)
                    {
                        const string track = "\n        TrackResolvedInstance(value);";
                        yield return $@"
    internal {pair.Key.TypeFullName} {ImplementationMember(func, pair.Key)}({parameters})
    {{
        var value = {pair.Value.Creation};{track}
        return value;
    }}";
                    }
                }
            }

            private ParameterizedFunc Request(string type, IReadOnlyList<string> argumentTypes, string service)
            {
                if (m_funcs.TryGetValue(type, out var existing))
                    return existing;

                var name = string.Concat(string.Join("_", argumentTypes).Select(character => char.IsLetterOrDigit(character) ? character : '_'));
                var member = ReserveUniqueName(m_memberNames, $"Func_{name}_{m_analysis.InterfaceMemberNames[service]}");
                var arguments = new FuncArguments($"Func<{string.Join(", ", argumentTypes.Concat(new[] { service }))}>",
                                                  argumentTypes.Select((argumentType, i) => (argumentType, "__argument" + i)).ToList());
                var func = new ParameterizedFunc(member, service, arguments);
                // Registered before resolving, so an implementation requesting the same Func refers back to it.
                m_funcs[type] = func;

                var (fallback, gated) = SelectImplementations(m_analysis.InterfaceInjectors[service]);
                foreach (var implementation in gated.Select(selection => selection.Selected).Append(fallback).OfType<InjectionData>().Distinct())
                {
                    arguments.RejectShared(implementation);
                    func.Implementations[implementation] = ResolveInjection(implementation, this, arguments);
                    func.ImplementationMembers[implementation] = ReserveUniqueName(
                        m_memberNames, func.Member + "_" + implementation.Name.Replace("()", string.Empty));
                }

                return func;
            }

            private static string ImplementationMember(ParameterizedFunc func, InjectionData implementation) =>
                func.ImplementationMembers[implementation];

            private sealed class ParameterizedFunc
            {
                public ParameterizedFunc(string member, string service, FuncArguments arguments)
                {
                    Member = member;
                    Service = service;
                    Arguments = arguments;
                }

                public string Member { get; }
                public string Service { get; }
                public FuncArguments Arguments { get; }
                public Dictionary<InjectionData, InjectionResolution> Implementations { get; } = new();
                public Dictionary<InjectionData, string> ImplementationMembers { get; } = new();
            }
        }
    }
}

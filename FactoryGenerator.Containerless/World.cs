using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator.Containerless
{
    /// <summary>
    /// The closed world behind one entry point: every node in construction order (dependencies first), and
    /// the runtime inputs <c>Resolve</c> needs. A shared node is constructed once for all its consumers; every
    /// other node belongs to exactly one consumer.
    /// </summary>
    internal sealed partial class World
    {
        private const string KeyAtomPrefix = "key:";
        private const string OverrideAtomPrefix = "override:";

        private readonly InjectionAnalysis m_analysis;
        private readonly HashSet<string> m_available;
        private readonly Dictionary<InjectionData, WorldNode> m_shared = new();
        private readonly Dictionary<string, MapData> m_generatedMaps;
        private readonly Dictionary<string, MapData> m_ambiguousMaps;
        private readonly Dictionary<string, WorldNode> m_maps = new(StringComparer.Ordinal);
        private readonly List<(object Key, string Name)> m_path = new();
        private readonly HashSet<string> m_keys = new(StringComparer.Ordinal);
        private readonly List<ParameterData> m_externals = new();
        private readonly HashSet<(string, string)> m_seenExternals = new();
        private readonly HashSet<string> m_localNames;
        private readonly Dictionary<string, string> m_overrideLocals = new(StringComparer.Ordinal);
        private readonly HashSet<string> m_overrideNames = new(StringComparer.Ordinal) { "Overrides", "Equals", "GetHashCode", "GetType", "ToString" };
        private Dictionary<string, string> m_booleanIdentifiers = new();
        private Dictionary<string, string> m_externalIdentifiers = new();

        private World(InjectionAnalysis analysis, IEnumerable<string> reservedNames)
        {
            m_analysis = analysis;
            m_localNames = new HashSet<string>(reservedNames, StringComparer.Ordinal);
            m_available = WithDeferredRequests(analysis);
            m_generatedMaps = analysis.Maps.Where(map => !map.IsAmbiguous).ToDictionary(map => map.ServiceTypeFullName, StringComparer.Ordinal);
            m_ambiguousMaps = analysis.Maps.Where(map => map.IsAmbiguous).ToDictionary(map => map.ServiceTypeFullName, StringComparer.Ordinal);
        }

        public List<WorldNode> Nodes { get; } = new();

        /// <summary>The generated maps the world uses, with the class each is rendered as and the entries it can resolve.</summary>
        public List<(MapData Map, string ClassName, List<MapEntry> Entries)> Maps { get; } = new();

        /// <summary>The entry point's value, as an expression over <see cref="Nodes"/>.</summary>
        public Func<string> Value { get; private set; } = () => string.Empty;

        /// <summary>Runtime boolean keys, in discovery order, with their parameter identifiers.</summary>
        public List<(string Key, string Identifier)> Booleans { get; } = new();

        /// <summary>Boolean keys that are build-time feature switches, with their property identifiers.</summary>
        public List<(string Key, string Identifier)> FeatureSwitches { get; } = new();

        /// <summary>Externally supplied values, sorted by type, with their parameter identifiers.</summary>
        public List<(ParameterData Parameter, string Identifier)> Externals { get; } = new();

        /// <summary>Every service requested in the world, which <c>Resolve</c> lets the caller override, in request order.</summary>
        public List<(string Service, string Property, string Local)> Overrides { get; } = new();

        public static World Build(InjectionAnalysis analysis, string serviceFullName, IEnumerable<string> reservedNames)
        {
            var reserved = reservedNames.ToList();
            var world = new World(analysis, reserved);
            var rootDependencies = new List<(WorldNode Node, Condition When)>();
            // The entry service itself is not overridable: overriding it would leave nothing to resolve.
            world.Value = world.RequestService(serviceFullName, rootDependencies, overridable: false);
            world.AssignIdentifiers(reserved);
            world.AssignRegions(rootDependencies);
            world.PropagateNeeds(rootDependencies);
            return world;
        }

        private void AssignIdentifiers(List<string> reservedNames)
        {
            ValidateExternalParameterTypes(m_externals);
            var reserved = reservedNames.Concat(m_localNames).ToList();
            m_externalIdentifiers = BuildExternalParameterIdentifiers(m_externals, reserved);
            Externals.AddRange(m_externals.GroupBy(parameter => parameter.TypeFullName)
                                          .OrderBy(group => group.Key, StringComparer.Ordinal)
                                          .Select(group => (group.First(), m_externalIdentifiers[group.Key])));

            var keys = m_analysis.RawInjections.Select(injection => injection.BooleanKey)
                                 .OfType<string>()
                                 .Distinct()
                                 .Where(m_keys.Contains)
                                 .ToList();
            m_booleanIdentifiers = BuildBooleanParameterIdentifiers(keys, reserved.Concat(m_externalIdentifiers.Values));
            Booleans.AddRange(keys.Where(key => !m_analysis.FeatureSwitches.Contains(key)).Select(key => (key, m_booleanIdentifiers[key])));
            FeatureSwitches.AddRange(keys.Where(m_analysis.FeatureSwitches.Contains).Select(key => (key, m_booleanIdentifiers[key])));
        }

        /// <summary>
        /// Resolves a service to the caller's override if one is given, else to the implementation selected by
        /// the runtime keys: the first set key's implementation, else the last unconditional one.
        /// </summary>
        private Func<string> RequestService(string serviceFullName, List<(WorldNode Node, Condition When)> dependencies, bool overridable = true, FuncArguments? arguments = null)
        {
            string? overrideLocal = null;
            if (overridable && !m_overrideLocals.TryGetValue(serviceFullName, out overrideLocal))
            {
                var name = OverrideName(serviceFullName);
                m_overrideLocals[serviceFullName] = overrideLocal = ReserveLocal("_" + LowerFirst(name) + "Override");
                Overrides.Add((serviceFullName, name, overrideLocal));
            }

            var (fallback, gated) = SelectImplementations(m_analysis.InterfaceInjectors[serviceFullName]);
            var branches = new List<(string Key, WorldNode Node)>(gated.Count);
            var unselected = overridable ? Condition.Atom(OverrideAtomPrefix + serviceFullName, false) : Condition.True;
            foreach (var (key, selected) in gated)
            {
                m_keys.Add(key);
                var node = Instance(selected, arguments);
                dependencies.Add((node, unselected.And(KeyAtomPrefix + key, true)));
                branches.Add((key, node));
                unselected = unselected.And(KeyAtomPrefix + key, false);
            }

            var fallbackNode = fallback is null ? null : Instance(fallback, arguments);
            if (fallbackNode is not null)
                dependencies.Add((fallbackNode, unselected));

            return () =>
            {
                var expression = fallbackNode is null ? BuildMissingImplementationExpression(serviceFullName) : fallbackNode.Reference;
                for (var i = branches.Count - 1; i >= 0; i--)
                    expression = $"{KeyExpression(branches[i].Key)} ? ({serviceFullName}){branches[i].Node.Reference} : {expression}";

                if (overrideLocal is null)
                    return expression;
                return branches.Count == 0 ? $"{overrideLocal} ?? {expression}" : $"{overrideLocal} ?? ({expression})";
            };
        }

        private WorldNode Instance(InjectionData injection, FuncArguments? arguments = null)
        {
            var shared = injection.Singleton || injection.Scoped;
            arguments?.RejectShared(injection);
            if (shared && m_shared.TryGetValue(injection, out var existing))
                return existing;

            EnterPath(injection, injection.TypeFullName);
            if (!injection.IsPublic && injection.AssemblyName != m_analysis.AssemblyName)
                throw new GeneratorDiagnosticException(ContainerlessDiagnostics.InaccessibleImplementation,
                    $"{injection.TypeFullName} from {injection.AssemblyName} must be public to be constructed by the containerless world of {m_analysis.AssemblyName}.");

            var node = new WorldNode(NodeKind.Instance, ReserveLocal(LocalName(injection)), injection.TypeFullName, injection);
            var creation = injection.Lambda is { } lambda ? LambdaCreation(injection, lambda, node, arguments) : ConstructorCreation(injection, node, arguments);
            node.Creation = _ => creation();
            m_path.RemoveAt(m_path.Count - 1);

            Nodes.Add(node);
            if (shared)
                m_shared[injection] = node;
            return node;
        }

        /// <summary>Records that <paramref name="key"/> is being built, reporting a cycle if it already is.</summary>
        private void EnterPath(object key, string name)
        {
            var cycleStart = m_path.FindIndex(item => item.Key.Equals(key));
            if (cycleStart >= 0)
            {
                var cycle = m_path.Skip(cycleStart).Select(item => item.Name).Append(name);
                throw new GeneratorDiagnosticException(CyclicDependency, $"Cyclic dependency detected: {string.Join(" -> ", cycle)}.");
            }

            m_path.Add((key, name));
        }

        /// <summary>
        /// The world's one instance of a generated map. Every mapped service is resolved through a <c>Func</c> of its own,
        /// so each lookup resolves it anew, like a requested <c>Func&lt;T&gt;</c>. A service whose implementations are all
        /// key-gated is only mapped while one of its keys is set or it is overridden; otherwise its lookup returns null.
        /// </summary>
        private Func<string> RequestMap(MapData map, List<(WorldNode Node, Condition When)> dependencies)
        {
            if (!m_maps.TryGetValue(map.ServiceTypeFullName, out var node))
            {
                EnterPath(map.ServiceTypeFullName, map.ServiceTypeFullName);
                node = new WorldNode(NodeKind.Map, ReserveLocal("_" + LowerFirst(WithoutInterfacePrefix(ShortName(map.ResultTypeFullName))) + "Map"), map.ServiceTypeFullName);
                var className = "Map" + Maps.Count;
                var entries = new List<MapEntry>();
                var factories = new List<Func<string>>();
                Maps.Add((map, className, entries));
                foreach (var entry in map.Entries)
                {
                    if (!m_analysis.InterfaceInjectors.TryGetValue(entry.ServiceTypeFullName, out var possibilities))
                        continue;

                    var when = possibilities.Any(possibility => possibility.BooleanKey is null)
                        ? Condition.True
                        : possibilities.Select(possibility => possibility.BooleanKey!)
                                       .Distinct()
                                       .Aggregate(Condition.Atom(OverrideAtomPrefix + entry.ServiceTypeFullName, true),
                                                  (condition, key) => condition.Or(Condition.Atom(KeyAtomPrefix + key, true)));
                    var factory = DeferredArgument(NodeKind.Func, entry.ServiceTypeFullName, node, when: when);
                    entries.Add(entry);
                    factories.Add(factory);
                }

                node.Creation = _ => $"new {className}({string.Join(", ", factories.Select(factory => factory()))})";
                m_path.RemoveAt(m_path.Count - 1);

                Nodes.Add(node);
                m_maps[map.ServiceTypeFullName] = node;
            }

            dependencies.Add((node, Condition.True));
            return () => node.Reference;
        }

        /// <summary>Resolves a service, or the world's instance of a generated map.</summary>
        private Func<string> RequestValue(string serviceFullName, List<(WorldNode Node, Condition When)> dependencies, FuncArguments? arguments = null) =>
            arguments is null && m_generatedMaps.TryGetValue(serviceFullName, out var map)
                ? RequestMap(map, dependencies)
                : RequestService(serviceFullName, dependencies, arguments: arguments);

        private Func<string> ConstructorCreation(InjectionData injection, WorldNode node, FuncArguments? funcArguments)
        {
            ConstructorData? constructor;
            ParameterAnalysis analysis;
            if (funcArguments is null)
            {
                var result = GetBestConstructor(injection, m_available);
                constructor = result.Constructor;
                analysis = result.Analysis;
            }
            else
            {
                (constructor, analysis) = GetBestFuncConstructor(injection, funcArguments);
            }
            if (constructor is null)
                throw new GeneratorDiagnosticException(NoConstructionMethod, $"No Construction method for {injection.TypeFullName}. Lambda was null.");

            var arguments = Arguments(constructor.Parameters, analysis, node, injection, funcArguments);
            return () => $"new {injection.TypeFullName}({arguments()})";
        }

        private (ConstructorData? Constructor, ParameterAnalysis Analysis) GetBestFuncConstructor(InjectionData injection, FuncArguments funcArguments)
        {
            ConstructorData? best = null;
            var bestAnalysis = default(ParameterAnalysis);
            foreach (var constructor in injection.Constructors)
            {
                if (!funcArguments.TryBind(constructor.Parameters, out var bound))
                    continue;

                var unbound = ImmutableArray.CreateRange(constructor.Parameters.Where(parameter => !bound.ContainsKey(parameter)));
                var analysis = AnalyzeParameters(unbound, m_available);
                if (analysis.IsSatisfied)
                    return (constructor, analysis);
                if (best is null || analysis.MissingCount < bestAnalysis.MissingCount)
                {
                    best = constructor;
                    bestAnalysis = analysis;
                }
            }

            if (best is null && injection.Constructors.Length > 0)
                funcArguments.Bind(injection.Constructors[0].Parameters, injection);

            return (best, bestAnalysis);
        }

        private Func<string> LambdaCreation(InjectionData injection, LambdaData lambda, WorldNode node, FuncArguments? funcArguments)
        {
            if (!m_analysis.InterfaceInjectors.ContainsKey(lambda.ContainingTypeFullName))
                throw new GeneratorDiagnosticException(MissingLambdaSource,
                    $"Could not find any [Inject]ed implementations of {lambda.ContainingTypeFullName} to use as the source for the injection of {lambda.ContainingTypeFullName}.{lambda.MemberName}. Please provide at least one injection of the type {lambda.ContainingTypeFullName}.");

            var source = RequestService(lambda.ContainingTypeFullName, node.Dependencies);
            if (!lambda.IsMethod)
            {
                funcArguments?.Bind(ImmutableArray<ParameterData>.Empty, injection);
                return () => $"({source()}).{lambda.MemberName}";
            }

            var bound = funcArguments?.Bind(lambda.MethodParameters, injection);
            var unbound = bound is null
                ? lambda.MethodParameters
                : ImmutableArray.CreateRange(lambda.MethodParameters.Where(parameter => !bound.ContainsKey(parameter)));
            var arguments = Arguments(lambda.MethodParameters, AnalyzeParameters(unbound, m_available), node, injection, funcArguments);
            return () => $"({source()}).{GetLambdaMethodName(lambda)}({arguments()})";
        }

        private Func<string> Arguments(ImmutableArray<ParameterData> parameters, ParameterAnalysis analysis, WorldNode node, InjectionData requester, FuncArguments? funcArguments = null)
        {
            var bound = funcArguments?.Bind(parameters, requester);
            var arguments = new List<(string? Name, Func<string> Value)>(parameters.Length);
            var useNamedArguments = false;
            foreach (var parameter in parameters)
            {
                Func<string> value;
                if (bound is not null && bound.TryGetValue(parameter, out var identifier))
                {
                    value = () => identifier;
                }
                else if (analysis.NullableDefaults?.Contains(parameter) == true)
                {
                    value = () => "null";
                }
                else if (analysis.Missing?.Contains(parameter) == true)
                {
                    value = parameter.IsCollection && parameter.CollectionElementFullName is not null
                        ? CollectionArgument(parameter, node, requester)
                        : External(parameter, requester);
                }
                else if (parameter.HasExplicitDefault || parameter.IsParams)
                {
                    // Skipped arguments shift every later argument's position, so name them from here on.
                    useNamedArguments = true;
                    continue;
                }
                else
                {
                    value = Dependency(parameter, node);
                }

                arguments.Add((useNamedArguments ? parameter.Name : null, value));
            }

            return () => string.Join(", ", arguments.Select(argument => argument.Name is null ? argument.Value() : $"{argument.Name}: {argument.Value()}"));
        }

        private Func<string> Dependency(ParameterData parameter, WorldNode consumer)
        {
            var type = parameter.LookupTypeName;
            if (m_analysis.InterfaceInjectors.ContainsKey(type))
                return RequestValue(type, consumer.Dependencies);

            if (TryUnwrapParameterizedFunc(type) is { } parameterized)
                return DeferredArgument(NodeKind.Func, parameterized.Service, consumer, parameterized.Arguments);
            if (TryUnwrapGeneric(type, FuncPrefix) is { } funcService)
                return DeferredArgument(NodeKind.Func, funcService, consumer);
            if (TryUnwrapGeneric(type, LazyPrefix) is { } lazyService)
                return DeferredArgument(NodeKind.Lazy, lazyService, consumer);

            return RequestValue(type, consumer.Dependencies);
        }

        /// <summary>
        /// A <c>Func&lt;T&gt;</c> or <c>Lazy&lt;T&gt;</c> of its own for the consumer, whose factory resolves <c>T</c>. A
        /// <c>Func</c> with arguments passes them to the parameters of the same types of <c>T</c>'s implementation.
        /// <paramref name="when"/> is when the consumer uses it.
        /// </summary>
        private Func<string> DeferredArgument(NodeKind kind, string serviceFullName, WorldNode consumer, IReadOnlyList<string>? argumentTypes = null, Condition? when = null)
        {
            var typeArguments = argumentTypes is null ? serviceFullName : string.Join(", ", argumentTypes.Append(serviceFullName));
            var wrapper = kind == NodeKind.Func ? $"global::System.Func<{typeArguments}>" : $"global::System.Lazy<{serviceFullName}>";
            var suffix = kind == NodeKind.Func ? "Factory" : "Lazy";
            var node = new WorldNode(kind, ReserveLocal("_" + LowerFirst(WithoutInterfacePrefix(ShortName(serviceFullName))) + suffix), wrapper);
            var funcArguments = argumentTypes is null
                ? null
                : new FuncArguments($"Func<{typeArguments}>", argumentTypes.Select(type => (type, ReserveLocal("_" + LowerFirst(WithoutInterfacePrefix(ShortName(type))) + "Argument"))).ToList());
            var value = RequestValue(serviceFullName, node.DeferredDependencies, funcArguments);
            var parameters = funcArguments is null ? "()" : $"({string.Join(", ", funcArguments.Identifiers)})";
            node.Creation = indent =>
            {
                var body = RenderStatements(node.DeferredRegion!, indent + "    ");
                var result = when is not null && !when.IsTrue
                    ? $"{RenderCondition(when)} ? {value()} : null!"
                    : value();
                return body.Count == 0
                    ? $"new {wrapper}({parameters} => {result})"
                    : $"new {wrapper}({parameters} =>\r\n{indent}{{\r\n{string.Join("\r\n", body)}\r\n{indent}    return {result};\r\n{indent}}})";
            };

            Nodes.Add(node);
            consumer.Dependencies.Add((node, Condition.True));
            return () => node.Reference;
        }

        private Func<string> External(ParameterData parameter, InjectionData requester)
        {
            if (parameter.LookupTypeName == "FactoryGenerator.IContainer")
                throw new GeneratorDiagnosticException(ContainerlessDiagnostics.UnsupportedDependency,
                    $"{parameter.TypeFullName} {parameter.Name} requests the container itself, which does not exist in a containerless world.");

            var requested = TryUnwrapParameterizedFunc(parameter.LookupTypeName)?.Service
                            ?? TryUnwrapGeneric(parameter.LookupTypeName, FuncPrefix)
                            ?? TryUnwrapGeneric(parameter.LookupTypeName, LazyPrefix)
                            ?? parameter.LookupTypeName;
            if (m_ambiguousMaps.TryGetValue(requested, out var ambiguous))
                throw AmbiguousMapException(ambiguous, requester.TypeFullName);

            if (m_seenExternals.Add((parameter.TypeFullName, parameter.Name)))
                m_externals.Add(parameter);
            return () => m_externalIdentifiers[parameter.TypeFullName];
        }

        /// <summary>
        /// Every implementation of the element type, unconditional ones first, as a fixed array. A composite
        /// that consumes the collection of its own service is left out of it.
        /// </summary>
        private Func<string> CollectionArgument(ParameterData parameter, WorldNode consumer, InjectionData requester)
        {
            var elementType = parameter.CollectionElementFullName!;
            var injections = m_analysis.InterfaceInjectors.TryGetValue(elementType, out var found) ? found : new List<InjectionData>();
            var collection = new WorldNode(NodeKind.Collection, ReserveLocal("_" + LowerFirst(WithoutInterfacePrefix(ShortName(elementType))) + "Collection"), elementType + "[]");

            var elements = new List<(WorldNode Node, string? Key)>(injections.Count);
            foreach (var injection in injections.Where(injection => injection.BooleanKey is null).Concat(injections.Where(injection => injection.BooleanKey is not null)))
            {
                if (ReferenceEquals(injection, requester)) continue;

                var element = Instance(injection);
                if (injection.BooleanKey is { } key)
                    m_keys.Add(key);
                collection.Dependencies.Add((element, injection.BooleanKey is { } gate ? Condition.Atom(KeyAtomPrefix + gate, true) : Condition.True));
                elements.Add((element, injection.BooleanKey));
            }

            collection.Creation = _ =>
            {
                if (elements.Count == 0)
                    return $"global::System.Array.Empty<{elementType}>()";
                if (elements.All(element => element.Key is null))
                    return $"new {elementType}[] {{ {string.Join(", ", elements.Select(element => element.Node.Reference))} }}";

                UsesGather = true;
                var items = elements.Select(element => element.Key is null
                    ? element.Node.Reference
                    : $"{KeyExpression(element.Key)} ? {element.Node.Reference} : null");
                return $"Gather<{elementType}>([{string.Join(", ", items)}])";
            };

            Nodes.Add(collection);
            consumer.Dependencies.Add((collection, Condition.True));
            return () => parameter.CollectionKind switch
            {
                CollectionKind.List => $"new global::System.Collections.Generic.List<{elementType}>({collection.Reference})",
                CollectionKind.ImmutableArray => $"global::System.Collections.Immutable.ImmutableArray.Create({collection.Reference})",
                _ => collection.Reference
            };
        }

        /// <summary>The value of a boolean key: a <c>Resolve</c> parameter, or a property reading its feature switch.</summary>
        private string KeyExpression(string key) =>
            (m_analysis.FeatureSwitches.Contains(key) ? SwitchesClass + "." : string.Empty) + m_booleanIdentifiers[key];

        /// <summary>The root's nested class that declares the feature-switch properties.</summary>
        public const string SwitchesClass = "Switches";

        private string ReserveLocal(string candidate) => ReserveUniqueName(m_localNames, candidate);

        /// <summary>A readable property name for a service, e.g. <c>Store</c> for <c>Sample.IStore</c> or <c>Logger_Worker</c> for <c>ILogger&lt;Worker&gt;</c>.</summary>
        private string OverrideName(string serviceFullName)
        {
            var generic = serviceFullName.IndexOf('<');
            var name = WithoutInterfacePrefix(ShortName(serviceFullName));
            if (generic >= 0)
            {
                var arguments = Regex.Replace(serviceFullName.Substring(generic), @"\w+\.", string.Empty);
                name += "_" + GetSanitizedIdentifier(arguments, string.Empty).Trim('_');
            }

            return ReserveUniqueName(m_overrideNames, name);
        }

        private static string LocalName(InjectionData injection) =>
            "_" + LowerFirst(injection.Lambda is { } lambda ? lambda.MemberName : ShortName(injection.TypeFullName));

        private static string ShortName(string typeFullName)
        {
            var generic = typeFullName.IndexOf('<');
            var name = generic >= 0 ? typeFullName.Substring(0, generic) : typeFullName;
            name = name.TrimEnd('?', ']', '[');
            return name.Substring(name.LastIndexOf('.') + 1);
        }

        private static string WithoutInterfacePrefix(string name) =>
            name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) ? name.Substring(1) : name;

        private static string LowerFirst(string name) =>
            name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
}

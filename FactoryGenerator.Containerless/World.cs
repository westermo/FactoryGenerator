using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator.Containerless
{
    /// <summary>One value constructed while resolving the world: an implementation instance or a collection.</summary>
    internal sealed class WorldNode
    {
        public WorldNode(string local, string typeName, InjectionData? injection)
        {
            Local = local;
            TypeName = typeName;
            Injection = injection;
        }

        public string Local { get; }
        public string TypeName { get; }

        /// <summary>The implementation this node constructs; null for a collection.</summary>
        public InjectionData? Injection { get; }

        /// <summary>The nodes this node is built from, each with the condition under which it is used.</summary>
        public List<(WorldNode Node, Condition When)> Dependencies { get; } = new();

        /// <summary>Renders the construction expression. Deferred until every node's <see cref="Need"/> is known.</summary>
        public Func<string> Creation { get; set; } = () => string.Empty;

        /// <summary>When this node is constructed at all.</summary>
        public Condition Need { get; set; } = Condition.False;

        public bool IsDisposable => Injection is { Disposable: true } or { AsyncDisposable: true };

        /// <summary>A reference to the node's value where it is known to have been constructed.</summary>
        public string Reference => Need.IsTrue ? Local : Local + "!";
    }

    /// <summary>
    /// The closed world behind one entry point: every node in construction order (dependencies first), and
    /// the runtime inputs <c>Resolve</c> needs. A node is shared by all its consumers when its implementation
    /// is a singleton (or scoped, which means the same thing once the world is resolved exactly once);
    /// otherwise every consumer gets a node of its own.
    /// </summary>
    internal sealed class World
    {
        private const string KeyAtomPrefix = "key:";
        private const string OverrideAtomPrefix = "override:";

        /// <summary>
        /// A node needed under a condition with more terms than this is constructed unconditionally instead,
        /// trading a possibly unneeded construction for bounded generated code.
        /// </summary>
        private const int MaxNeedTerms = 8;

        private readonly InjectionAnalysis m_analysis;
        private readonly Dictionary<InjectionData, WorldNode> m_shared = new();
        private readonly List<InjectionData> m_path = new();
        private readonly HashSet<string> m_keys = new(StringComparer.Ordinal);
        private readonly List<ParameterData> m_externals = new();
        private readonly HashSet<(string, string)> m_seenExternals = new();
        private readonly HashSet<string> m_localNames;
        private readonly Dictionary<string, string> m_overrideLocals = new(StringComparer.Ordinal);

        private World(InjectionAnalysis analysis, IEnumerable<string> reservedNames)
        {
            m_analysis = analysis;
            m_localNames = new HashSet<string>(reservedNames, StringComparer.Ordinal);
        }

        public List<WorldNode> Nodes { get; } = new();

        /// <summary>The entry point's value, as an expression over <see cref="Nodes"/>.</summary>
        public Func<string> Value { get; private set; } = () => string.Empty;

        /// <summary>Runtime boolean keys, in discovery order, with their parameter identifiers.</summary>
        public List<(string Key, string Identifier)> Booleans { get; } = new();

        /// <summary>Externally supplied values, sorted by type, with their parameter identifiers.</summary>
        public List<(ParameterData Parameter, string Identifier)> Externals { get; } = new();

        /// <summary>Every service requested in the world, which <c>Resolve</c> lets the caller override, in request order.</summary>
        public List<(string Service, string Property, string Local)> Overrides { get; } = new();

        /// <summary>True when a collection mixes unconditional and key-gated elements, needing the <c>Gather</c> helper.</summary>
        public bool UsesGather { get; private set; }

        private Dictionary<string, string> m_booleanIdentifiers = new();
        private Dictionary<string, string> m_externalIdentifiers = new();

        public static World Build(InjectionAnalysis analysis, string serviceFullName, IEnumerable<string> reservedNames)
        {
            var world = new World(analysis, reservedNames);
            var rootDependencies = new List<(WorldNode Node, Condition When)>();
            // The entry service itself is not overridable: overriding it would leave nothing to resolve.
            world.Value = world.RequestService(serviceFullName, rootDependencies, overridable: false);
            world.AssignIdentifiers(reservedNames);
            world.PropagateNeeds(rootDependencies);
            return world;
        }

        public string RenderCondition(Condition condition) =>
            condition.Render((atom, value) => atom.StartsWith(KeyAtomPrefix, StringComparison.Ordinal)
                ? (value ? "" : "!") + m_booleanIdentifiers[atom.Substring(KeyAtomPrefix.Length)]
                : m_overrideLocals[atom.Substring(OverrideAtomPrefix.Length)] + (value ? " is not null" : " is null"));

        private void AssignIdentifiers(IEnumerable<string> reservedNames)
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
            Booleans.AddRange(keys.Select(key => (key, m_booleanIdentifiers[key])));
        }

        /// <summary>
        /// Consumers are always added after their dependencies, so walking <see cref="Nodes"/> backwards visits
        /// every consumer before the nodes it uses.
        /// </summary>
        private void PropagateNeeds(List<(WorldNode Node, Condition When)> rootDependencies)
        {
            foreach (var (node, when) in rootDependencies)
                node.Need = node.Need.Or(when);

            for (var i = Nodes.Count - 1; i >= 0; i--)
            {
                var consumer = Nodes[i];
                if (consumer.Need.TermCount > MaxNeedTerms)
                    consumer.Need = Condition.True;

                foreach (var (node, when) in consumer.Dependencies)
                    node.Need = node.Need.Or(consumer.Need.And(when));
            }
        }

        /// <summary>
        /// Resolves a service to the caller's override if one is given, else to the implementation selected by
        /// the runtime keys: the first set key's implementation, else the last unconditional one.
        /// </summary>
        private Func<string> RequestService(string serviceFullName, List<(WorldNode Node, Condition When)> dependencies, bool overridable = true)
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
                var node = Instance(selected);
                dependencies.Add((node, unselected.And(KeyAtomPrefix + key, true)));
                branches.Add((key, node));
                unselected = unselected.And(KeyAtomPrefix + key, false);
            }

            var fallbackNode = fallback is null ? null : Instance(fallback);
            if (fallbackNode is not null)
                dependencies.Add((fallbackNode, unselected));

            return () =>
            {
                var expression = fallbackNode is null ? BuildMissingImplementationExpression(serviceFullName) : fallbackNode.Reference;
                for (var i = branches.Count - 1; i >= 0; i--)
                    expression = $"{m_booleanIdentifiers[branches[i].Key]} ? ({serviceFullName}){branches[i].Node.Reference} : {expression}";
                if (overrideLocal is null)
                    return expression;
                return branches.Count == 0 ? $"{overrideLocal} ?? {expression}" : $"{overrideLocal} ?? ({expression})";
            };
        }

        private WorldNode Instance(InjectionData injection)
        {
            var shared = injection.Singleton || injection.Scoped;
            if (shared && m_shared.TryGetValue(injection, out var existing))
                return existing;

            var cycleStart = m_path.IndexOf(injection);
            if (cycleStart >= 0)
            {
                var cycle = m_path.Skip(cycleStart).Append(injection).Select(item => item.TypeFullName);
                throw new GeneratorDiagnosticException(CyclicDependency, $"Cyclic dependency detected: {string.Join(" -> ", cycle)}.");
            }

            if (!injection.IsPublic && injection.AssemblyName != m_analysis.AssemblyName)
                throw new GeneratorDiagnosticException(ContainerlessDiagnostics.InaccessibleImplementation,
                    $"{injection.TypeFullName} from {injection.AssemblyName} must be public to be constructed by the containerless world of {m_analysis.AssemblyName}.");

            m_path.Add(injection);
            var node = new WorldNode(ReserveLocal(LocalName(injection)), injection.TypeFullName, injection);
            node.Creation = injection.Lambda is { } lambda ? LambdaCreation(injection, lambda, node) : ConstructorCreation(injection, node);
            m_path.RemoveAt(m_path.Count - 1);

            Nodes.Add(node);
            if (shared)
                m_shared[injection] = node;
            return node;
        }

        private Func<string> ConstructorCreation(InjectionData injection, WorldNode node)
        {
            var (constructor, analysis) = GetBestConstructor(injection, m_analysis.AvailableInterfaceFullNames);
            if (constructor is null)
                throw new GeneratorDiagnosticException(NoConstructionMethod, $"No Construction method for {injection.TypeFullName}. Lambda was null.");

            var arguments = Arguments(constructor.Parameters, analysis, node, injection);
            return () => $"new {injection.TypeFullName}({arguments()})";
        }

        private Func<string> LambdaCreation(InjectionData injection, LambdaData lambda, WorldNode node)
        {
            if (!m_analysis.InterfaceInjectors.ContainsKey(lambda.ContainingTypeFullName))
                throw new GeneratorDiagnosticException(MissingLambdaSource,
                    $"Could not find any [Inject]ed implementations of {lambda.ContainingTypeFullName} to use as the source for the injection of {lambda.ContainingTypeFullName}.{lambda.MemberName}. Please provide at least one injection of the type {lambda.ContainingTypeFullName}.");

            var source = RequestService(lambda.ContainingTypeFullName, node.Dependencies);
            if (!lambda.IsMethod)
                return () => $"({source()}).{lambda.MemberName}";

            var arguments = Arguments(lambda.MethodParameters, AnalyzeParameters(lambda.MethodParameters, m_analysis.AvailableInterfaceFullNames), node, injection);
            return () => $"({source()}).{GetLambdaMethodName(lambda)}({arguments()})";
        }

        private Func<string> Arguments(ImmutableArray<ParameterData> parameters, ParameterAnalysis analysis, WorldNode node, InjectionData requester)
        {
            var arguments = new List<(string? Name, Func<string> Value)>(parameters.Length);
            var useNamedArguments = false;
            foreach (var parameter in parameters)
            {
                Func<string> value;
                if (analysis.NullableDefaults?.Contains(parameter) == true)
                {
                    value = () => "null";
                }
                else if (analysis.Missing?.Contains(parameter) == true)
                {
                    value = parameter.IsCollection && parameter.CollectionElementFullName is not null
                        ? CollectionArgument(parameter, node, requester)
                        : External(parameter);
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

        private Func<string> Dependency(ParameterData parameter, WorldNode node)
        {
            if (!m_analysis.InterfaceInjectors.ContainsKey(parameter.LookupTypeName))
                throw new GeneratorDiagnosticException(ContainerlessDiagnostics.UnsupportedDependency,
                    $"{parameter.TypeFullName} {parameter.Name} is a generic service map, which the containerless generator does not support yet.");

            return RequestService(parameter.LookupTypeName, node.Dependencies);
        }

        private Func<string> External(ParameterData parameter)
        {
            if (parameter.LookupTypeName == "FactoryGenerator.IContainer")
                throw new GeneratorDiagnosticException(ContainerlessDiagnostics.UnsupportedDependency,
                    $"{parameter.TypeFullName} {parameter.Name} requests the container itself, which does not exist in a containerless world.");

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
            var collection = new WorldNode(ReserveLocal("_" + LowerFirst(WithoutInterfacePrefix(ShortName(elementType))) + "Collection"), elementType + "[]", null);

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

            collection.Creation = () =>
            {
                if (elements.Count == 0)
                    return $"global::System.Array.Empty<{elementType}>()";
                if (elements.All(element => element.Key is null))
                    return $"new {elementType}[] {{ {string.Join(", ", elements.Select(element => element.Node.Reference))} }}";

                UsesGather = true;
                var items = elements.Select(element => element.Key is null
                    ? element.Node.Reference
                    : $"{m_booleanIdentifiers[element.Key]} ? {element.Node.Reference} : null");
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

        private string ReserveLocal(string candidate) => ReserveUniqueName(m_localNames, candidate);

        private static string LocalName(InjectionData injection) =>
            "_" + LowerFirst(injection.Lambda is { } lambda ? lambda.MemberName : ShortName(injection.TypeFullName));

        private static string ShortName(string typeFullName)
        {
            var generic = typeFullName.IndexOf('<');
            var name = generic >= 0 ? typeFullName.Substring(0, generic) : typeFullName;
            name = name.TrimEnd('?', ']', '[');
            return name.Substring(name.LastIndexOf('.') + 1);
        }

        /// <summary>A readable property name for a service, e.g. <c>Store</c> for <c>Sample.IStore</c> or <c>Logger_Worker</c> for <c>ILogger&lt;Worker&gt;</c>.</summary>
        private string OverrideName(string serviceFullName)
        {
            var generic = serviceFullName.IndexOf('<');
            var name = WithoutInterfacePrefix(ShortName(serviceFullName));
            if (generic >= 0)
            {
                var arguments = System.Text.RegularExpressions.Regex.Replace(serviceFullName.Substring(generic), @"[\w]+\.", string.Empty);
                name += "_" + GetSanitizedIdentifier(arguments, string.Empty).Trim('_');
            }

            return ReserveUniqueName(m_overrideNames, name);
        }

        private readonly HashSet<string> m_overrideNames = new(StringComparer.Ordinal) { "Overrides", "Equals", "GetHashCode", "GetType", "ToString" };

        private static string WithoutInterfacePrefix(string name) =>
            name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) ? name.Substring(1) : name;

        private static string LowerFirst(string name) =>
            name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
}

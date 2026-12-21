using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator
{
    /// <summary>
    /// Renders the generated <c>DependencyInjectionContainer</c>/<c>LifetimeScope</c> partial-class
    /// source: the dictionary-based lookup, constructors, member declarations, and collection
    /// (<c>IEnumerable&lt;T&gt;</c>) declarations.
    ///
    /// <c>LifetimeScope</c> is a thin subclass of <c>DependencyInjectionContainer</c>: every declaration
    /// emitted here is written once and inherited by both. The only place root-vs-scope behavior differs
    /// is singleton storage, which <see cref="SingletonFactory"/> resolves per instance via
    /// <c>m_singletonOwner</c>.
    /// </summary>
    public partial class FactoryGenerator
    {
        private static void GenerateCode(InjectionAnalysis analysis, ILogger log, SourceProductionContext context)
        {
            var assemblyName = analysis.AssemblyName;
            var ordered = analysis.Ordered;
            var interfaceInjectors = analysis.InterfaceInjectors;
            var interfaceMemberNames = analysis.InterfaceMemberNames;
            var availableInterfaceFullNames = analysis.AvailableInterfaceFullNames;

            var deferrals = new Deferrals(analysis);
            var resolutions = ResolveInjections(ordered, deferrals);

            CheckForCycles(interfaceInjectors, availableInterfaceFullNames, resolutions, deferrals);
            ValidateMapRequests(analysis.Maps, ordered, resolutions, analysis.AvailableInterfaceFullNames, deferrals);
            log.Log(LogLevel.Debug, "Starting Code Generation");
            var usingStatements = $@"
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using FactoryGenerator;
using System.CodeDom.Compiler;
namespace {assemblyName}.Generated;
#nullable enable";

            var lookup = $@"{usingStatements}
[GeneratedCode(""{ToolName}"", ""{Version}"")]
#nullable enable
#pragma warning disable CS0169, CS0414
// Not sealed: {LifetimeName} is a thin subclass that reuses every member declared here.
public partial class {ClassName} : IContainer, IContainerScopeFactory, IContainerRegistrationMetadata, IContainerCacheInvalidator, IAsyncDisposable, IContainerLocalCollectionResolver, IContainerLocalMapResolver
{{
    
#pragma warning restore CS0169, CS0414
    private IContainer GetRoot()
    {{
        IContainer root = this;
        while(root.Base != null)
        {{
            root = root.Base;
        }}
        return root;
    }}
    private void AttachToBase(IContainer baseContainer)
    {{
        var tail = baseContainer;
        while (tail.Inheritor is not null)
        {{
            tail = tail.Inheritor;
        }}

        tail.Inheritor = this;
        InvalidateCollectionCachesInChain();
    }}
    private void DetachFromBase()
    {{
        var previous = Base;
        while (previous is not null && previous.Inheritor != this)
        {{
            previous = previous.Inheritor;
        }}

        if (previous is null)
            return;

        previous.Inheritor = Inheritor;
        Inheritor = null;
        InvalidateCollectionCachesInChain();
    }}
    private void InvalidateCollectionCachesInChain()
    {{
        for (IContainer? current = GetRoot(); current is not null; current = current.Inheritor)
        {{
            if (current is IContainerCacheInvalidator invalidator)
                invalidator.InvalidateCollectionCaches();
        }}
    }}
    /// <summary>
    /// Adds the collection of <typeparamref name=""T""/> contributed by every container from
    /// <paramref name=""container""/> onwards, walking towards the base or the inheritor end of the chain.
    /// Only the first IServiceProvider-backed container is consulted, since they all share one provider.
    /// </summary>
    private static void AddChainCollection<T>(List<T> source, IContainer? container, bool towardsBase)
    {{
        var frameworkCollectionSourceSeen = false;
        for (; container is not null; container = towardsBase ? container.Base : container.Inheritor)
        {{
            if (frameworkCollectionSourceSeen && container is IServiceProviderBackedContainer)
                continue;

            if (container is IContainerLocalCollectionResolver localResolver)
            {{
                if (localResolver.TryResolveLocalCollection(typeof(IEnumerable<T>), out var localAdditional))
                    source.AddRange((IEnumerable<T>)localAdditional!);
            }}
            else if (container.TryResolve<IEnumerable<T>>(out var additional))
            {{
                source.AddRange(additional!);
            }}

            if (container is IServiceProviderBackedContainer)
                frameworkCollectionSourceSeen = true;
        }}
    }}
    public string AssemblyName => ""{assemblyName}"";
    public IContainer? Base {{ get; }}
    public IContainer? Inheritor {{ get; set; }}
    internal readonly object m_lock = new();
    private readonly {ClassName} m_singletonOwner;
    private Dictionary<Type,Func<object>> m_lookup;
    private Dictionary<Type,Func<object>> m_localCollectionLookup;
    private Dictionary<string,bool> m_booleans;
    private readonly ResolvedInstanceTracker m_resolvedInstances = new();

    internal void TrackResolvedInstance(object instance) => m_resolvedInstances.Track(instance);

    public bool TryResolveLocalCollection(Type type, out object? resolved)
    {{
        if (m_localCollectionLookup.TryGetValue(type, out var factory))
        {{
            resolved = factory();
            return true;
        }}

        resolved = default;
        return false;
    }}

    public T Resolve<T>()
    {{
        if (m_lookup.TryGetValue(typeof(T), out var factory))
            return (T)factory();
        if (Base is not null)
            return Base.Resolve<T>();
        throw new KeyNotFoundException($""The type {{typeof(T)}} has not been registered, and thus cannot be resolved"");
    }}

    public object Resolve(Type type)
    {{
        if (m_lookup.TryGetValue(type, out var factory))
            return factory();
        if (Base is not null)
            return Base.Resolve(type);
        throw new KeyNotFoundException($""The type {{type}} has not been registered, and thus cannot be resolved"");
    }}

    public void Dispose()
    {{
        DetachFromBase();
        m_resolvedInstances.Dispose();
    }}

    public ValueTask DisposeAsync()
    {{
        DetachFromBase();
        return m_resolvedInstances.DisposeAsync();
    }}

    public bool TryResolve(Type type, out object? resolved)
    {{
        if(m_lookup.TryGetValue(type, out var factory))
        {{
            resolved = factory();
            return true;
        }}
        if(Base is not null)
            return Base.TryResolve(type, out resolved);
        resolved = default;
        return false;
    }}

    public bool TryResolve<T>(out T? resolved)
    {{
        if(m_lookup.TryGetValue(typeof(T), out var factory))
        {{
            resolved = (T)factory();
            return true;
        }}
        if(Base is not null)
            return Base.TryResolve<T>(out resolved);
        resolved = default;
        return false;
    }}
    public bool IsRegistered(Type type)
    {{
        return m_lookup.ContainsKey(type) || Base?.IsRegistered(type) == true;
    }}
    public bool IsRegistered<T>() => IsRegistered(typeof(T));
    public bool GetBoolean(string key)
    {{
        return m_booleans.TryGetValue(key, out var value) && value; 
    }}
    public IEnumerable<(string Key, bool Value)> GetBooleans() => m_booleans.Select(pair => (pair.Key, pair.Value));
}}";
            context.AddSource($"FactoryGenerator.{ClassName}/Lookup.g.cs", lookup);

            var booleanKeys = analysis.RawInjections.Select(injection => injection.BooleanKey)
                                      .OfType<string>()
                                      .Distinct()
                                      .ToArray();

            var declarations = new Dictionary<string, string>();
            var missingParameters = new List<ParameterData>();
            var seenMissingParameters = new HashSet<(string, string)>();

            foreach (var injection in ordered)
            {
                var resolution = resolutions[injection];
                if (deferrals.RequiresArguments(injection, resolution))
                {
                    // Its own member has no values for the arguments, so only the Funcs supplying them can construct it.
                    declarations[injection.Name] = $"internal {injection.TypeFullName} {injection.Name} => throw new global::System.InvalidOperationException(\"{injection.TypeFullName} can only be constructed through {deferrals.FuncsConstructing(injection)}, which supplies its arguments\");";
                    continue;
                }

                declarations[injection.Name] = Declaration(injection, resolution.Creation);

                foreach (var parameter in resolution.MissingParameters)
                {
                    if (seenMissingParameters.Add((parameter.TypeFullName, parameter.Name)))
                        missingParameters.Add(parameter);
                }
            }

            foreach (var parameter in deferrals.MissingParameters)
            {
                if (seenMissingParameters.Add((parameter.TypeFullName, parameter.Name)))
                    missingParameters.Add(parameter);
            }

            // Collections are always "missing" (resolved as localized collections), and that
            // classification takes precedence over the IContainer self-reference check.
            var constructorParameters = new List<ParameterData>(missingParameters.Count);
            var localizedParameters = new List<ParameterData>();
            foreach (var parameter in missingParameters)
            {
                if (parameter.IsCollection && parameter.CollectionElementFullName is not null)
                {
                    localizedParameters.Add(parameter);
                    continue;
                }

                if (parameter.LookupTypeName == ContainerInterfaceName)
                {
                    log.Log(LogLevel.Debug, $"Registering {parameter.Name} as Self");
                    declarations[parameter.Name] = $"private IContainer {parameter.Name} => this;";
                    continue;
                }

                constructorParameters.Add(parameter);
            }

            ValidateExternalParameterTypes(constructorParameters);

            var booleanReservedNames = constructorParameters.Select(parameter => parameter.Name)
                                                            .Concat(localizedParameters.Select(parameter => "coll_" + parameter.CollectionElementMemberName!))
                                                            .Concat(interfaceMemberNames.Values.Select(name => "local_coll_" + name))
                                                            .Concat(localizedParameters.Select(parameter => "m_coll_" + parameter.CollectionElementMemberName!))
                                                            .Concat(interfaceMemberNames.Values)
                                                            .Concat(ordered.Select(injection => injection.Name.Replace("()", string.Empty)))
                                                            .Concat(ordered.Select(injection => injection.LazyFieldName))
                                                            .Concat(deferrals.MemberNames)
                                                            .Concat(deferrals.ParameterIdentifiers)
                                                            .Concat(analysis.GeneratedMaps.SelectMany(map => new[]
                                                            {
                                                                map.MemberName,
                                                                "m_" + map.MemberName,
                                                                "m_local_" + map.MemberName,
                                                                GetMapClassName(map)
                                                            }))
                                                            .Concat(new[]
                                                            {
                                                                "Base",
                                                                "Inheritor",
                                                                "GetRoot",
                                                                "AddChainCollection",
                                                                "Dispose",
                                                                "Resolve",
                                                                "TryResolve",
                                                                "TryResolveLocalCollection",
                                                                "TryResolveLocalMap",
                                                                "IsRegistered",
                                                                "GetBoolean",
                                                                "GetBooleans",
                                                                "BeginLifetimeScope",
                                                                "DisposeAsync",
                                                                "TrackResolvedInstance",
                                                                "InitializeLookup",
                                                                "m_resolvedInstances",
                                                                "m_localCollectionLookup",
                                                                "m_lock",
                                                                "m_lookup",
                                                                "m_booleans",
                                                                "m_singletonOwner",
                                                                "singletonOwner",
                                                                "baseContainer"
                                                            });
            var booleanIdentifiers = BuildBooleanParameterIdentifiers(booleanKeys, booleanReservedNames);
            // Feature switches are read from AppContext rather than passed in, so they are not constructor parameters.
            var booleanParameters = booleanKeys.Where(key => !analysis.FeatureSwitches.Contains(key)).Select(key => (Key: key, Identifier: booleanIdentifiers[key])).ToList();
            var featureSwitches = booleanKeys.Where(analysis.FeatureSwitches.Contains).Select(key => (Key: key, Identifier: booleanIdentifiers[key])).ToList();

            foreach (var pair in interfaceInjectors)
            {
                // Skips services that are their own implementation, which are already declared above.
                var ifaceMethodName = interfaceMemberNames[pair.Key] + "()";
                if (declarations.ContainsKey(ifaceMethodName)) continue;

                var selection = BuildBooleanSelectionExpression(pair.Key, pair.Value, booleanIdentifiers, possibility => possibility.Name);
                log.Log(LogLevel.Information, $"Selecting {selection} for {pair.Key}");
                declarations[ifaceMethodName] = $"internal {pair.Key} {ifaceMethodName} => {selection};";
            }

            var deferredDeclarations = deferrals.Declarations(booleanIdentifiers).ToList();
            for (var i = 0; i < deferredDeclarations.Count; i++)
                declarations["deferred:" + i] = deferredDeclarations[i];

            var collectionDeclarations = new Dictionary<string, string>();
            foreach (var iface in interfaceInjectors.Keys)
                AddCollection(collectionDeclarations, "coll_" + interfaceMemberNames[iface], iface, interfaceInjectors, booleanIdentifiers, log);

            foreach (var parameter in localizedParameters)
                AddCollection(collectionDeclarations, "coll_" + parameter.CollectionElementMemberName!, parameter.CollectionElementFullName!, interfaceInjectors, booleanIdentifiers, log);

            var externalParameters = constructorParameters.OrderBy(parameter => parameter.TypeFullName).ToList();
            var arguments = booleanParameters.Select(parameter => (Type: "bool", Name: parameter.Identifier))
                                             .Concat(externalParameters.Select(parameter => (Type: parameter.TypeFullName, parameter.Name)))
                                             .ToList();
            log.Log(LogLevel.Debug, $"Resulting Constructor: ({string.Join(", ", arguments.Select(argument => $"{argument.Type} {argument.Name}"))})");

            var interfacePairs = interfaceInjectors.Keys.Select(key => (TypeName: key, Expression: interfaceMemberNames[key])).ToList();
            interfacePairs.AddRange(analysis.GeneratedMaps.Select(map => (TypeName: map.ServiceTypeFullName, Expression: map.MemberName)));
            // ReadOnlySpan is a ref struct and cannot be placed in the lookup dictionary
            var localizedPairs = DistinctByTypeName(localizedParameters.Where(parameter => parameter.CollectionKind != CollectionKind.ReadOnlySpan)
                                                                       .Select(parameter => (TypeName: parameter.TypeFullName, Expression: ConvertCollection(parameter, "coll_" + parameter.CollectionElementMemberName!))),
                                                    pair => pair.TypeName);
            var localizedTypes = new HashSet<string>(localizedPairs.Select(pair => pair.TypeName));
            var enumerablePairs = interfaceInjectors.Keys
                                                    .Select(key => (TypeName: $"System.Collections.Generic.IEnumerable<{key}>", Expression: "coll_" + interfaceMemberNames[key]))
                                                    .Where(pair => !localizedTypes.Contains(pair.TypeName))
                                                    .ToList();
            var localCollectionPairs = interfaceInjectors.Keys
                                                         .Select(key => (TypeName: $"System.Collections.Generic.IEnumerable<{key}>", Expression: "local_coll_" + interfaceMemberNames[key]))
                                                         .ToList();
            var constructorPairs = externalParameters.Select(parameter => (TypeName: parameter.TypeFullName, Expression: parameter.Name)).ToList();

            context.AddSource($"FactoryGenerator.{ClassName}/Constructor.g.cs",
                              Constructor(usingStatements, arguments, externalParameters, booleanParameters, featureSwitches,
                                          interfacePairs, localizedPairs.Concat(enumerablePairs).Concat(constructorPairs).ToList(), localCollectionPairs));
            context.AddSource($"FactoryGenerator.{ClassName}/Declarations.g.cs", PartialClass(usingStatements, declarations.Values));
            context.AddSource($"FactoryGenerator.{ClassName}/Maps.g.cs", RenderContainerMaps(usingStatements, analysis, booleanIdentifiers));
            context.AddSource($"FactoryGenerator.{ClassName}/Collections.g.cs", PartialClass(usingStatements, collectionDeclarations.Values.Append($@"
    public void InvalidateCollectionCaches()
    {{
        {string.Join("\n        ", collectionDeclarations.Keys.Select(name => $"m_{name} = null;"))}
    }}")));

            var scopeConstructorParameters = string.Join(", ",
                                                         new[] {$"{ClassName} singletonOwner", "IContainer? baseContainer"}
                                                             .Concat(arguments.Select(argument => $"{argument.Type} {argument.Name}")));
            var scopeBaseArguments = string.Join(", ", new[] {"singletonOwner", "baseContainer"}.Concat(arguments.Select(argument => argument.Name)));
            context.AddSource($"FactoryGenerator.{LifetimeName}/{LifetimeName}.g.cs", $@"{usingStatements}
[GeneratedCode(""{ToolName}"", ""{Version}"")]
#nullable enable
internal sealed class {LifetimeName} : {ClassName}
{{
    internal {LifetimeName}({scopeConstructorParameters}) : base({scopeBaseArguments})
    {{
    }}
}}
");

            // The static factory + module initializer for plugin container registration.
            context.AddSource("FactoryGenerator.Helpers/Entrypoint.g.cs", $@"
using System;
using System.Runtime.CompilerServices;
using FactoryGenerator;

#if !NET5_0_OR_GREATER
namespace System.Runtime.CompilerServices
{{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    internal sealed class ModuleInitializerAttribute : Attribute {{ }}
}}
#endif

namespace {assemblyName}.Generated
{{
    /// <summary>
    /// Provides a static factory for the generated container and auto-registers it in the ContainerRegistry on assembly load.
    /// </summary>
    public static class ContainerEntryPoint
    {{
        /// <summary>
        /// Creates a new DependencyInjectionContainer that chains on top of the given base container.
        /// </summary>
        public static IContainer Create(IContainer baseContainer)
        {{
            return new {ClassName}(baseContainer);
        }}

        /// <summary>
        /// The assembly name this container was generated for.
        /// </summary>
        public static string AssemblyName => ""{assemblyName}"";

        [ModuleInitializer]
        internal static void Register()
        {{
            ContainerRegistry.Register(""{assemblyName}"", Create);
        }}
    }}
}}
");
        }

        private static string PartialClass(string usingStatements, IEnumerable<string> members) => $@"{usingStatements}
public partial class {ClassName}
{{
    {string.Join("\n    ", members)}
}}";

        /// <summary>
        /// Builds the <c>Constructor.g.cs</c> fragment: the constructor fields, the three constructor
        /// overloads (root, cross-assembly "merging", and the protected scope overload used only by
        /// <see cref="LifetimeName"/>), and <c>BeginLifetimeScope</c>. A single <c>InitializeLookup</c>
        /// builds the lookups for all three, since the factory closures resolve against whichever
        /// instance constructed them.
        /// </summary>
        private static string Constructor(string usingStatements,
                                          List<(string Type, string Name)> arguments,
                                          List<ParameterData> externalParameters,
                                          IReadOnlyList<(string Key, string Identifier)> booleans,
                                          IReadOnlyList<(string Key, string Identifier)> featureSwitches,
                                          List<(string TypeName, string Expression)> memberPairs,
                                          List<(string TypeName, string Expression)> factoryPairs,
                                          List<(string TypeName, string Expression)> localCollectionPairs)
        {
            var parameterList = string.Join(", ", arguments.Select(argument => $"{argument.Type} {argument.Name}"));
            var fields = string.Join("\n\t", arguments.Select(argument => $"internal {argument.Type} {argument.Name};"));
            var assignments = string.Join("\n\t\t", arguments.Select(argument => $"this.{argument.Name} = {argument.Name};"));
            var assignmentsFromBase = string.Join("\n\t\t", externalParameters.Select(parameter => $"this.{parameter.Name} = Base.Resolve<{parameter.TypeFullName}>();"));
            var booleanDictionaryEntries = string.Join("\n", booleans.Concat(featureSwitches).Select(boolean => $"\t\t{{ \"{boolean.Key}\", {boolean.Identifier} }},"));
            var featureSwitchesFromAppContext = string.Concat(featureSwitches.Select(featureSwitch => $"\n\t\tm_booleans[\"{featureSwitch.Key}\"] = {featureSwitch.Identifier};"));
            var featureSwitchProperties = string.Concat(featureSwitches.Select(featureSwitch => "\n" + RenderFeatureSwitch(featureSwitch.Key, featureSwitch.Identifier, "internal", "    ") + "\n"));
            var booleanFieldsFromBase = string.Join("\n", booleans.Select(boolean => $"\t this.{boolean.Identifier} = Base.GetBoolean(\"{boolean.Key}\");"));

            var scopeArgumentValues = new List<string> {"m_singletonOwner", "baseContainer"};
            scopeArgumentValues.AddRange(booleans.Select(boolean => boolean.Identifier));
            scopeArgumentValues.AddRange(externalParameters.Select(parameter => $"baseContainer != null ? baseContainer.Resolve<{parameter.TypeFullName}>() : {parameter.Name}"));

            return $@"{usingStatements}
#pragma warning disable CS8618 // m_lookup/m_localCollectionLookup are always assigned by InitializeLookup(), called from every constructor.
public partial class {ClassName}
{{
    {fields}

    public {ClassName}({parameterList})
    {{
        m_singletonOwner = this;
        {assignments}

        m_booleans = new({booleans.Count + featureSwitches.Count}) {{
{booleanDictionaryEntries}
        }};
        InitializeLookup();
    }}
{featureSwitchProperties}
    /// <summary>
    /// Cross-assembly composition constructor: chains this assembly's own container on top of
    /// another (possibly different assembly's) <see cref=""IContainer""/> via <see cref=""Base""/>,
    /// inheriting its booleans and resolving any of this assembly's external parameters from it.
    /// Unrelated to lifetime scoping.
    /// </summary>
    public {ClassName}(IContainer Base)
    {{
        m_singletonOwner = this;
        this.Base = Base;
        AttachToBase(Base);
        {assignmentsFromBase}

{booleanFieldsFromBase}

        m_booleans = new();
        foreach(var (key, value) in Base.GetBooleans())
        {{
            m_booleans[key] = value;
        }}{featureSwitchesFromAppContext}
        InitializeLookup();
    }}

    /// <summary>
    /// Used only by <see cref=""{LifetimeName}""/>. <paramref name=""singletonOwner""/> is always the
    /// original root container (see <see cref=""BeginLifetimeScope(IContainer?)""/>), so every scope —
    /// however many are created, and regardless of nesting — shares exactly one singleton owner.
    /// </summary>
    protected {ClassName}({ClassName} singletonOwner, IContainer? baseContainer{(arguments.Count > 0 ? ", " + parameterList : string.Empty)})
    {{
        m_singletonOwner = singletonOwner;
        this.Base = baseContainer;
        if (baseContainer is not null)
        {{
            AttachToBase(baseContainer);
            TrackResolvedInstance(baseContainer);
        }}
        {assignments}

        m_booleans = new({booleans.Count + featureSwitches.Count}) {{
{booleanDictionaryEntries}
        }};
        InitializeLookup();
    }}

    public ILifetimeScope BeginLifetimeScope()
    {{
        var baseContainer = Base?.BeginLifetimeScope() as IContainer;
        return BeginLifetimeScope(baseContainer);
    }}

    public ILifetimeScope BeginLifetimeScope(IContainer? baseContainer)
    {{
        var scope = new {LifetimeName}({string.Join(", ", scopeArgumentValues)});
        TrackResolvedInstance(scope);
        return scope;
    }}

    private void InitializeLookup()
    {{
        m_lookup = new({memberPairs.Count + factoryPairs.Count}) {{
{MakeDictionaryEntries(memberPairs, isFactory: false)}
{MakeDictionaryEntries(factoryPairs, isFactory: true)}
        }};
        m_localCollectionLookup = new({localCollectionPairs.Count}) {{
{MakeDictionaryEntries(localCollectionPairs, isFactory: true)}
        }};
    }}
}}
#pragma warning restore CS8618";
        }

        /// <summary>
        /// Declares the cached <c>IEnumerable&lt;T&gt;</c> of every implementation of <paramref name="elementTypeFullName"/>
        /// across the container chain (<c>name</c>), plus this container's own contribution (<c>local_name</c>).
        /// </summary>
        private static void AddCollection(Dictionary<string, string> declarations, string name,
                                          string elementTypeFullName, Dictionary<string, List<InjectionData>> interfaceInjectors,
                                          IReadOnlyDictionary<string, string> booleanIdentifiers, ILogger log)
        {
            if (declarations.ContainsKey(name))
                return;

            log.Log(LogLevel.Debug, $"Creating Collection: {name} of element type {elementTypeFullName}");
            var injections = interfaceInjectors.TryGetValue(elementTypeFullName, out var found) ? found : new List<InjectionData>();
            var localFactoryName = $"CreateLocal{name}()".Replace("_", "");
            var factoryName = $"Create{name}()".Replace("_", "");
            var unconditional = injections.Where(injection => injection.BooleanKey is null).ToList();
            var gated = injections.Where(injection => injection.BooleanKey is not null);
            declarations[name] = $@"
    internal IEnumerable<{elementTypeFullName}> {name}
    {{
        get
        {{
            var cached = m_{name};
            if (cached != null)
                return cached;

            lock (m_lock)
            {{
                cached = m_{name};
                if (cached != null)
                    return cached;
                return m_{name} = {factoryName};
            }}
        }}
    }}
    internal IEnumerable<{elementTypeFullName}> local_{name} => {localFactoryName};
    internal IEnumerable<{elementTypeFullName}>? m_{name};
    IEnumerable<{elementTypeFullName}> {localFactoryName}
    {{
        var source = new List<{elementTypeFullName}>({unconditional.Count}) {{
            {string.Join(",\n\t\t\t", unconditional.Select(injection => injection.Name))}
        }};
        {string.Join("\n\t\t", gated.Select(injection => $"if({booleanIdentifiers[injection.BooleanKey!]}) source.Add({injection.Name});"))}
        return source;
    }}
    private bool Reentrant_{name};
    IEnumerable<{elementTypeFullName}> {factoryName}
    {{
        if(Reentrant_{name}) return Array.Empty<{elementTypeFullName}>();
        Reentrant_{name} = true;
        var source = new List<{elementTypeFullName}>({localFactoryName});
        AddChainCollection(source, Base, towardsBase: true);
        AddChainCollection(source, Inheritor, towardsBase: false);
        Reentrant_{name} = false;
        return source;
    }}";
        }

        private static string MakeDictionaryEntries(IEnumerable<(string TypeName, string Expression)> pairs, bool isFactory)
        {
            var builder = new StringBuilder();
            foreach (var (typeName, expression) in pairs)
                builder.AppendLine(isFactory
                                       ? $"\t\t\t{{ typeof({typeName}), () => {expression} }},"
                                       : $"\t\t\t{{ typeof({typeName}),{expression} }},");
            return builder.ToString();
        }

        /// <summary>
        /// Generates a lazily-initialized, double-checked-lock singleton/scoped factory member.
        /// </summary>
        /// <param name="forwardToOwner">
        /// True only for genuine <c>[Singleton]</c> injections (never <c>[Scoped]</c>). When set, the
        /// member first checks <c>m_singletonOwner</c> — which is <c>this</c> for a root container and
        /// the original root for a <c>LifetimeScope</c> — and forwards to it if it isn't <c>this</c>.
        /// This makes a single generated member declaration (shared by <c>DependencyInjectionContainer</c>
        /// and its <c>LifetimeScope</c> subclass) resolve to one shared singleton instance across every scope.
        /// </param>
        private static string SingletonFactory(string typeName, string name, string lazyName, string creation, bool disposable, bool forwardToOwner)
        {
            var ownerForward = forwardToOwner
                ? $@"
        if (m_singletonOwner != this)
            return m_singletonOwner.{name};
"
                : string.Empty;
            var track = disposable ? "\n            TrackResolvedInstance(value);" : string.Empty;

            return $@"
    internal {typeName} {name}
    {{{ownerForward}
        var cached = {lazyName};
        if (cached != null)
            return cached;

        lock (m_lock)
        {{
            cached = {lazyName};
            if (cached != null)
                return cached;
            var value = {creation};{track}
            {lazyName} = value;
            return value;
        }}
    }}
    internal volatile {typeName}? {lazyName};";
        }

        private static string DisposableFactory(string typeName, string name, string creationCall)
        {
            return $@"
    internal {typeName} {name}
    {{
        var value = {creationCall};
        TrackResolvedInstance(value);
        return value;
    }}";
        }
    }
}

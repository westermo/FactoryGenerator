using System;
using System.Collections.Generic;

namespace FactoryGenerator.Containerless
{
    internal enum NodeKind
    {
        /// <summary>An implementation instance.</summary>
        Instance,

        /// <summary>A fixed array of every implementation of a service.</summary>
        Collection,

        /// <summary>A <c>Func&lt;T&gt;</c> that builds a new <c>T</c> on every call; the caller owns what it builds.</summary>
        Func,

        /// <summary>A <c>Lazy&lt;T&gt;</c> that builds <c>T</c> on first use; the world owns what it builds.</summary>
        Lazy,

        /// <summary>A generated <c>IMap&lt;TKey, TResult&gt;</c>, shared by the world, holding a <c>Func</c> per mapped service.</summary>
        Map
    }

    /// <summary>
    /// A block of construction code: the body of <c>Resolve</c> itself, the factory of a <c>Func</c>/<c>Lazy</c>
    /// request, or the factory of a lazily built singleton.
    /// </summary>
    internal sealed class Region
    {
        public Region(WorldNode? owner, bool owned)
        {
            Owner = owner;
            Owned = owned;
        }

        /// <summary>The deferred request or lazily built singleton whose factory this is; null for <c>Resolve</c>.</summary>
        public WorldNode? Owner { get; }

        /// <summary>Whether the world owns, and so disposes, what this region constructs.</summary>
        public bool Owned { get; }

        /// <summary>
        /// Owned deferred regions run after <c>Resolve</c> returns, so they record what they construct for
        /// disposal at runtime; the body of <c>Resolve</c> hands its instances to the root directly.
        /// </summary>
        public bool Registers => Owner is not null && Owned;
    }

    /// <summary>One value constructed while resolving the world.</summary>
    internal sealed class WorldNode
    {
        public WorldNode(NodeKind kind, string local, string typeName, InjectionData? injection = null)
        {
            Kind = kind;
            Local = local;
            TypeName = typeName;
            Injection = injection;
        }

        public NodeKind Kind { get; }
        public string Local { get; }

        /// <summary>The declared type of the node's local.</summary>
        public string TypeName { get; }

        /// <summary>The implementation an <see cref="NodeKind.Instance"/> node constructs.</summary>
        public InjectionData? Injection { get; }

        /// <summary>
        /// Shared by every consumer: a singleton, or scoped, which is the same once the world is resolved once,
        /// or a map.
        /// </summary>
        public bool IsShared => Kind == NodeKind.Map || Injection is { Singleton: true } or { Scoped: true };

        public bool IsDisposable => Injection is { Disposable: true } or { AsyncDisposable: true };

        /// <summary>The nodes this node is built from, each with the condition under which it is used.</summary>
        public List<(WorldNode Node, Condition When)> Dependencies { get; } = new();

        /// <summary>For <see cref="NodeKind.Func"/>/<see cref="NodeKind.Lazy"/>: what the deferred factory uses, and when.</summary>
        public List<(WorldNode Node, Condition When)> DeferredDependencies { get; } = new();

        /// <summary>For <see cref="NodeKind.Func"/>/<see cref="NodeKind.Lazy"/>: the region its factory builds.</summary>
        public Region? DeferredRegion { get; set; }

        /// <summary>The region this node is constructed in.</summary>
        public Region? Region { get; set; }

        /// <summary>A shared node (singleton or map) only reachable through deferred requests, built in a <c>Lazy</c> of its own.</summary>
        public bool IsLazySingleton => Kind is NodeKind.Instance or NodeKind.Map && Region?.Owner == this;

        /// <summary>Used from another region, so a shared node is initialized lazily and its needs are propagated across regions.</summary>
        public bool IsUsedAcrossRegions { get; set; }

        /// <summary>
        /// Renders the construction expression for a statement at the given indentation. Deferred until every
        /// node's <see cref="Need"/> is known.
        /// </summary>
        public Func<string, string> Creation { get; set; } = _ => string.Empty;

        /// <summary>When this node is constructed at all, relative to its region running.</summary>
        public Condition Need { get; set; } = Condition.False;

        /// <summary>A reference to the node's value where it is known to have been constructed.</summary>
        public string Reference => IsLazySingleton ? Local + ".Value" : Need.IsTrue ? Local : Local + "!";
    }
}

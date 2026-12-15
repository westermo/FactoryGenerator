using System;
using System.Collections.Generic;
using System.Linq;

namespace FactoryGenerator.Containerless
{
    internal sealed partial class World
    {
        /// <summary>
        /// A node needed under a condition with more terms than this is constructed unconditionally instead,
        /// trading a possibly unneeded construction for bounded generated code.
        /// </summary>
        private const int MaxNeedTerms = 8;

        /// <summary>The local that deferred regions record what they construct in, for the root to dispose.</summary>
        public const string OwnedLocal = "_owned";

        /// <summary>The body of <c>Resolve</c>.</summary>
        public Region Root { get; } = new(owner: null, owned: true);

        /// <summary>True when a collection mixes unconditional and key-gated elements, needing the <c>Gather</c> helper.</summary>
        public bool UsesGather { get; private set; }

        /// <summary>True when a deferred region records what it constructs in <see cref="OwnedLocal"/>.</summary>
        public bool UsesOwnership { get; private set; }

        /// <summary>The instances the body of <c>Resolve</c> constructs that the root must dispose, in construction order.</summary>
        public IEnumerable<WorldNode> RootOwned =>
            Nodes.Where(node => node.Region == Root && node.Kind == NodeKind.Instance && node.IsDisposable && !node.Need.IsFalse);

        public string RenderCondition(Condition condition) =>
            condition.Render((atom, value) => atom.StartsWith(KeyAtomPrefix, StringComparison.Ordinal)
                ? (value ? "" : "!") + m_booleanIdentifiers[atom.Substring(KeyAtomPrefix.Length)]
                : m_overrideLocals[atom.Substring(OverrideAtomPrefix.Length)] + (value ? " is not null" : " is null"));

        /// <summary>
        /// Places every node in the region it is constructed in. Everything reachable from the entry point without
        /// passing through a <c>Func</c>/<c>Lazy</c> is built eagerly by <c>Resolve</c>; that is settled first, so a
        /// singleton reached only through deferred requests becomes a lazily built singleton of its own. Every
        /// other node has a single consumer and joins its region.
        /// </summary>
        private void AssignRegions(List<(WorldNode Node, Condition When)> rootDependencies)
        {
            var deferred = new Queue<WorldNode>();

            void Visit(WorldNode node, Region region)
            {
                if (node.Region is not null)
                {
                    if (node.Region != region && !node.IsLazySingleton)
                        node.IsUsedAcrossRegions = true;
                    return;
                }

                node.Region = node.IsShared && region != Root ? new Region(node, owned: true) : region;
                foreach (var (dependency, _) in node.Dependencies)
                    Visit(dependency, node.Region);

                if (node.Kind is NodeKind.Func or NodeKind.Lazy)
                {
                    // What a Func builds belongs to its caller, and so does anything deferred within it.
                    node.DeferredRegion = new Region(node, owned: node.Kind == NodeKind.Lazy && node.Region.Owned);
                    deferred.Enqueue(node);
                }
            }

            foreach (var (node, _) in rootDependencies)
                Visit(node, Root);

            while (deferred.Count > 0)
            {
                var node = deferred.Dequeue();
                foreach (var (dependency, _) in node.DeferredDependencies)
                    Visit(dependency, node.DeferredRegion!);
            }
        }

        /// <summary>
        /// Works out when each node must be constructed, relative to its region running. Consumers are always added
        /// after their dependencies, so walking <see cref="Nodes"/> backwards visits every consumer before the nodes
        /// it uses.
        /// </summary>
        private void PropagateNeeds(List<(WorldNode Node, Condition When)> rootDependencies)
        {
            foreach (var node in Nodes.Where(node => node.IsUsedAcrossRegions || node.IsLazySingleton))
                node.Need = Condition.True;

            foreach (var (node, when) in rootDependencies)
                node.Need = node.Need.Or(when);

            foreach (var owner in Nodes.Where(node => node.DeferredRegion is not null))
            {
                foreach (var (node, when) in owner.DeferredDependencies.Where(dependency => dependency.Node.Region == owner.DeferredRegion))
                    node.Need = node.Need.Or(when);
            }

            for (var i = Nodes.Count - 1; i >= 0; i--)
            {
                var consumer = Nodes[i];
                if (consumer.Need.TermCount > MaxNeedTerms)
                    consumer.Need = Condition.True;

                foreach (var (node, when) in consumer.Dependencies.Where(dependency => dependency.Node.Region == consumer.Region))
                    node.Need = node.Need.Or(consumer.Need.And(when));
            }
        }

        /// <summary>
        /// The statements that construct a region's nodes in order. The body of <c>Resolve</c> also declares every
        /// lazily built singleton, at the point its dependencies are available.
        /// </summary>
        public List<string> RenderStatements(Region region, string indent)
        {
            var statements = new List<string>();
            foreach (var node in Nodes)
            {
                if (node.IsLazySingleton)
                {
                    if (region == Root)
                        statements.Add(indent + LazySingletonDeclaration(node, indent));
                }
                else if (node.Region == region)
                {
                    var creation = Owned(node, node.Creation(indent));
                    statements.Add(indent + (node.Need.IsTrue ? $"{node.TypeName} {node.Local} = {creation};"
                        : node.Need.IsFalse ? $"{node.TypeName}? {node.Local} = null;"
                        : $"{node.TypeName}? {node.Local} = {RenderCondition(node.Need)} ? {creation} : null;"));
                }
            }

            return statements;
        }

        private string LazySingletonDeclaration(WorldNode node, string indent)
        {
            var body = RenderStatements(node.Region!, indent + "    ");
            var creation = Owned(node, node.Creation(indent + "    "));
            return body.Count == 0
                ? $"global::System.Lazy<{node.TypeName}> {node.Local} = new(() => {creation});"
                : $"global::System.Lazy<{node.TypeName}> {node.Local} = new(() =>\r\n{indent}{{\r\n{string.Join("\r\n", body)}\r\n{indent}    return {creation};\r\n{indent}}});";
        }

        /// <summary>Records a disposable instance a world-owned deferred region constructs, for the root to dispose.</summary>
        private string Owned(WorldNode node, string creation)
        {
            if (node.Region is not { Registers: true } || node.Kind != NodeKind.Instance || !node.IsDisposable)
                return creation;

            UsesOwnership = true;
            return $"Own({OwnedLocal}, {creation})";
        }
    }
}

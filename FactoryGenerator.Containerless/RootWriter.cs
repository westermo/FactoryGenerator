using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FactoryGenerator.Containerless
{
    /// <summary>
    /// Renders the root of one entry point: a sealed class implementing the entry interface by forwarding
    /// to the resolved instance (or, for a class entry point, holding it), owning and disposing everything the world constructed (in reverse
    /// construction order), and the static <c>Resolve</c> extension on the entry type that builds it.
    /// </summary>
    internal static class RootWriter
    {
        private const string Indent = "            ";

        /// <summary>Names in the root's <c>Resolve</c> that the world's locals and parameters must not use.</summary>
        public static readonly string[] ReservedNames = { "Gather", "Own", "value", "overrides", World.OwnedLocal };

        public static string Write(EntryPointData entry, World world, string toolName, string version)
        {
            var forwardedMemberNames = ForwardedMemberNames(entry.Forwarders);
            var maps = world.Maps.Select(map => (
                Map: map.Map,
                SourceClassName: map.ClassName,
                ClassName: GetUniqueMapClassName(map.ClassName, forwardedMemberNames),
                Entries: map.Entries)).ToList();
            var mapConstructions = maps.ToDictionary(
                map => world.Nodes.First(node => node.Kind == NodeKind.Map && node.TypeName == map.Map.ServiceTypeFullName).Local,
                map => (map.SourceClassName, map.ClassName));
            var body = world.RenderStatements(world.Root, Indent)
                            .Select(statement =>
                            {
                                var syntax = SyntaxFactory.ParseStatement(statement);
                                var declaration = syntax is LocalDeclarationStatementSyntax local ? local.Declaration : null;
                                (string SourceClassName, string ClassName)? mapConstruction = declaration is not null && declaration.Variables.Count == 1
                                    && mapConstructions.TryGetValue(declaration.Variables[0].Identifier.ValueText, out var names)
                                        ? names
                                        : null;
                                var rewriter = new GeneratedStatementTypeNameRewriter(mapConstruction?.SourceClassName, mapConstruction?.ClassName);
                                return rewriter.Visit(syntax)!.ToFullString();
                            })
                            .ToList();

            var value = world.Value();
            var statements = world.Overrides.Select(service => $"{Indent}{FullyQualifyTypeName(service.Service)}? {service.Local} = overrides?.{service.Property};").ToList();
            if (world.UsesOwnership)
                statements.Add($"{Indent}var {World.OwnedLocal} = new global::System.Collections.Generic.List<object>();");
            statements.AddRange(body);

            var entryType = FullyQualifyTypeName(entry.QualifiedName);
            var constructorParameters = new List<string> { $"{entryType} value" };
            var constructorArguments = new List<string> { value };
            if (world.UsesOwnership)
            {
                constructorParameters.Add("global::System.Collections.Generic.List<object> owned");
                constructorArguments.Add(World.OwnedLocal);
            }

            var parameters = world.Booleans.Select(boolean => $"bool {boolean.Identifier}")
                                  .Concat(world.Externals.Select(external => $"{FullyQualifyTypeName(external.Parameter.TypeFullName)} {external.Identifier}"))
                                  .Append($"{entry.RootName}.Overrides? overrides = null")
                                  .ToList();
            var arguments = world.Booleans.Select(boolean => boolean.Identifier).Concat(world.Externals.Select(external => external.Identifier)).Append("overrides");
            var access = entry.IsPublic ? "public" : "internal";
            var anyAsync = world.UsesOwnership;
            var baseTypes = entry.IsInterface ? $"{entryType}, " : string.Empty;
            var summary = entry.IsInterface
                ? @"Forwards every member to <see cref=""Value""/>
    /// and disposes"
                : @"Holds the resolved instance as <see cref=""Value""/>,
    /// which it also converts to implicitly, and disposes";
            var conversion = entry.IsInterface
                ? string.Empty
                : $@"
        /// <summary>The resolved <see cref=""{entry.QualifiedName}""/>; the root stays responsible for disposing the world.</summary>
        public static implicit operator {entryType}({entry.RootName} root) => root.m_value;
";

            var builder = new StringBuilder();
            builder.Append($@"// <auto-generated/>
#nullable enable
{(entry.Namespace is null ? string.Empty : $"namespace {entry.Namespace}\r\n{{\r\n")}    /// <summary>
    /// The resolved world behind <see cref=""{entry.QualifiedName}""/>. {summary} everything the world constructed, in reverse construction order, when disposed.
    /// </summary>
    [global::System.CodeDom.Compiler.GeneratedCode(""{toolName}"", ""{version}"")]
    {access} sealed class {entry.RootName} : {baseTypes}global::System.IDisposable, global::System.IAsyncDisposable
    {{
        private readonly {entryType} m_value;
{(world.UsesOwnership ? "        private readonly global::System.Collections.Generic.List<object> m_owned;\r\n" : string.Empty)}        private int m_disposed;

        private {entry.RootName}({string.Join(", ", constructorParameters)})
        {{
            m_value = value;
{(world.UsesOwnership ? "            m_owned = owned;\r\n" : string.Empty)}        }}

        /// <summary>The resolved <see cref=""{entry.QualifiedName}""/>.</summary>
        public {entryType} Value => m_value;
{conversion}
        /// <summary>
        /// Replacements for services of the world. A supplied service is used by every consumer instead of the
        /// world's own implementation, which is then not constructed, and is not disposed by the root.
        /// </summary>
        public sealed class Overrides
        {{
{string.Concat(world.Overrides.Select(service => $"            public {FullyQualifyTypeName(service.Service)}? {service.Property} {{ get; init; }}\r\n"))}        }}

        internal static {entry.RootName} Resolve({string.Join(", ", parameters)})
        {{
{string.Concat(statements.Select(statement => statement + "\r\n"))}            return new {entry.RootName}({string.Join(", ", constructorArguments)});
        }}

{(entry.Forwarders.Length == 0 ? string.Empty : entry.Forwarders + "\r\n")}        public void Dispose()
        {{
            if (global::System.Threading.Interlocked.Exchange(ref m_disposed, 1) != 0)
                return;
{(world.UsesOwnership ? @"            var owned = TakeOwned();
            for (var i = owned.Length - 1; i >= 0; i--)
            {
                if (owned[i] is global::System.IDisposable disposable)
                    disposable.Dispose();
                else if (owned[i] is global::System.IAsyncDisposable asyncDisposable)
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
" : string.Empty)}        }}
");
            builder.Append(anyAsync
                ? $@"
        public async global::System.Threading.Tasks.ValueTask DisposeAsync()
        {{
            if (global::System.Threading.Interlocked.Exchange(ref m_disposed, 1) != 0)
                return;
{(world.UsesOwnership ? @"            var owned = TakeOwned();
            for (var i = owned.Length - 1; i >= 0; i--)
            {
                if (owned[i] is global::System.IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (owned[i] is global::System.IDisposable disposable)
                    disposable.Dispose();
            }
" : string.Empty)}        }}
"
                : @"
        public global::System.Threading.Tasks.ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
");

            if (world.UsesOwnership)
                builder.Append(@"
        /// <summary>Records an instance for disposal with the root.</summary>
        private static T Own<T>(global::System.Collections.Generic.List<object> owned, T value) where T : class
        {
            lock (owned)
                owned.Add(value);
            return value;
        }

        private object[] TakeOwned()
        {
            lock (m_owned)
            {
                var owned = m_owned.ToArray();
                m_owned.Clear();
                return owned;
            }
        }
");

            if (world.FeatureSwitches.Count > 0)
                builder.Append($@"
        /// <summary>The build-time feature switches this world's implementations depend on.</summary>
        private static class {World.SwitchesClass}
        {{
{string.Join("\r\n", world.FeatureSwitches.Select(featureSwitch => GeneratorCore.RenderFeatureSwitch(featureSwitch.Key, featureSwitch.Identifier, "public", "            ")))}
        }}
");

            if (world.UsesGather)
                builder.Append(@"
        private static T[] Gather<T>(global::System.ReadOnlySpan<T?> items) where T : class
        {
            var count = 0;
            foreach (var item in items)
            {
                if (item is not null)
                    count++;
            }

            var result = new T[count];
            count = 0;
            foreach (var item in items)
            {
                if (item is not null)
                    result[count++] = item;
            }

            return result;
        }
");

            builder.Append(string.Concat(maps.Select(map => RenderMap(map.Map, map.ClassName, map.Entries, toolName, version))));
            builder.Append($@"    }}

    [global::System.CodeDom.Compiler.GeneratedCode(""{toolName}"", ""{version}"")]
    {access} static class {entry.RootName}Resolution
    {{
        extension({entryType})
        {{
            /// <summary>
            /// Builds the world behind <see cref=""{entry.QualifiedName}""/>. Intended to be called once per process;
            /// dispose the returned root to dispose everything the world constructed.
            /// </summary>
            public static {entry.RootName} Resolve({string.Join(", ", parameters)}) => {entry.RootName}.Resolve({string.Join(", ", arguments)});
        }}
    }}
");

            builder.Append(entry.Namespace is null ? string.Empty : "}\r\n");
            return builder.ToString();
        }

        /// <summary>
        /// A map holding a <c>Func</c> per mapped service, null while the service is not available.
        /// </summary>
        private static string RenderMap(MapData map, string className, List<MapEntry> entries, string toolName, string version)
        {
            var qualifiedTypes = new Dictionary<(string KeyType, string ServiceType), (string KeyType, string ServiceType)>();
            var qualifiedEntries = map.Entries.Select(entry =>
            {
                var keyType = NormalizeDynamicForInterfaceBase(FullyQualifyTypeName(entry.KeyTypeFullName));
                var serviceType = FullyQualifyTypeName(entry.ServiceTypeFullName);
                qualifiedTypes[(entry.KeyTypeFullName, entry.ServiceTypeFullName)] = (keyType, serviceType);
                return new MapEntry(keyType, entry.KeyMemberName, serviceType);
            }).ToImmutableArray();
            var factories = entries.Select((mapEntry, i) =>
            {
                var (keyType, serviceType) = qualifiedTypes[(mapEntry.KeyTypeFullName, mapEntry.ServiceTypeFullName)];
                return (
                    KeyType: keyType,
                    ServiceType: serviceType,
                    Type: $"global::System.Func<{serviceType}>?",
                    Field: "m_entry" + i,
                    Parameter: "entry" + i);
            }).ToList();
            var factoryFields = new Dictionary<(string KeyType, string ServiceType), string>();
            foreach (var factory in factories)
            {
                var key = (factory.KeyType, factory.ServiceType);
                if (!factoryFields.ContainsKey(key))
                    factoryFields[key] = factory.Field;
            }

            var qualifiedMap = new MapData(
                NormalizeDynamicForInterfaceBase(FullyQualifyTypeName(map.ServiceTypeFullName)),
                map.MemberName,
                NormalizeDynamicForInterfaceBase(FullyQualifyTypeName(map.KeyTypeFullName)),
                FullyQualifyTypeName(map.ResultTypeFullName),
                qualifiedEntries,
                map.AmbiguousFamilies);
            var members = GeneratorCore.RenderMapMembers(
                qualifiedMap,
                mapEntry => factoryFields.TryGetValue((mapEntry.KeyTypeFullName, mapEntry.ServiceTypeFullName), out var field)
                        ? field + "?.Invoke()"
                        : null,
                chainContainer: null);
            var implementedMapType = qualifiedMap.ServiceTypeFullName;
            return $@"
        [global::System.CodeDom.Compiler.GeneratedCode(""{toolName}"", ""{version}"")]
        private sealed class {className} : {implementedMapType}
        {{
{string.Concat(factories.Select(factory => $"            private readonly {factory.Type} {factory.Field};\r\n"))}
            public {className}({string.Join(", ", factories.Select(factory => $"{factory.Type} {factory.Parameter}"))})
            {{
{string.Concat(factories.Select(factory => $"                {factory.Field} = {factory.Parameter};\r\n"))}            }}

{"    " + members.Replace("\n", "\n    ")}
        }}
";
        }

        private static string FullyQualifyTypeName(string typeName) =>
            new GlobalTypeNameRewriter().Visit(SyntaxFactory.ParseTypeName(typeName))!.ToFullString();

        private static string NormalizeDynamicForInterfaceBase(string typeName) =>
            new DynamicToObjectTypeRewriter().Visit(SyntaxFactory.ParseTypeName(typeName))!.ToFullString();

        private static HashSet<string> ForwardedMemberNames(string forwarders)
        {
            var members = SyntaxFactory.ParseCompilationUnit($"class __Forwarders {{\r\n{forwarders}\r\n}}")
                                       .DescendantNodes()
                                       .OfType<MemberDeclarationSyntax>();
            return new HashSet<string>(members.Select(member => member switch
                {
                    BaseMethodDeclarationSyntax method => method switch
                    {
                        MethodDeclarationSyntax declaration => declaration.Identifier.ValueText,
                        _ => null
                    },
                    PropertyDeclarationSyntax property => property.Identifier.ValueText,
                    EventDeclarationSyntax @event => @event.Identifier.ValueText,
                    EventFieldDeclarationSyntax eventField => eventField.Declaration.Variables.Select(variable => variable.Identifier.ValueText).FirstOrDefault(),
                    _ => null
                })
                .OfType<string>(), StringComparer.Ordinal);
        }

        private static string GetUniqueMapClassName(string className, HashSet<string> reservedNames)
        {
            var uniqueName = className;
            var suffix = 0;
            while (!reservedNames.Add(uniqueName))
                uniqueName = className + "_" + ++suffix;

            return uniqueName;
        }

        private sealed class GeneratedStatementTypeNameRewriter : CSharpSyntaxRewriter
        {
            private readonly string? m_generatedMapClassName;
            private readonly string? m_renamedMapClassName;

            public GeneratedStatementTypeNameRewriter(string? generatedMapClassName, string? renamedMapClassName)
            {
                m_generatedMapClassName = generatedMapClassName;
                m_renamedMapClassName = renamedMapClassName;
            }

            public override SyntaxNode? VisitVariableDeclaration(VariableDeclarationSyntax node) =>
                base.VisitVariableDeclaration(node.WithType(Qualify(node.Type)));

            public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
            {
                if (m_generatedMapClassName is not null
                    && node.Type is IdentifierNameSyntax identifier
                    && identifier.Identifier.ValueText == m_generatedMapClassName)
                {
                    var renamed = SyntaxFactory.IdentifierName(m_renamedMapClassName!).WithTriviaFrom(node.Type);
                    return base.VisitObjectCreationExpression(node.WithType(renamed));
                }

                return base.VisitObjectCreationExpression(node.WithType(Qualify(node.Type)));
            }

            public override SyntaxNode? VisitCastExpression(CastExpressionSyntax node) =>
                base.VisitCastExpression(node.WithType(Qualify(node.Type)));

            public override SyntaxNode? VisitTypeOfExpression(TypeOfExpressionSyntax node) =>
                base.VisitTypeOfExpression(node.WithType(Qualify(node.Type)));

            public override SyntaxNode? VisitDefaultExpression(DefaultExpressionSyntax node) =>
                base.VisitDefaultExpression(node.WithType(Qualify(node.Type)));

            private TypeSyntax Qualify(TypeSyntax type)
            {
                if (type is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == "var")
                    return type;

                return SyntaxFactory.ParseTypeName(FullyQualifyTypeName(type.WithoutTrivia().ToFullString())).WithTriviaFrom(type);
            }
        }

        private sealed class GlobalTypeNameRewriter : CSharpSyntaxRewriter
        {
            public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node)
            {
                var visited = (QualifiedNameSyntax)base.VisitQualifiedName(node)!;
                return node.Parent is QualifiedNameSyntax parent && parent.Left == node
                    ? visited
                    : AddGlobalQualifier(visited);
            }

            public override SyntaxNode? VisitGenericName(GenericNameSyntax node)
            {
                var visited = (GenericNameSyntax)base.VisitGenericName(node)!;
                return node.Parent is QualifiedNameSyntax parent && parent.Right == node
                    || node.Parent is AliasQualifiedNameSyntax alias && alias.Name == node
                    ? visited
                    : AddGlobalQualifier(visited);
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                var visited = (IdentifierNameSyntax)base.VisitIdentifierName(node)!;
                if (node.Identifier.Text is "dynamic" or "nint" or "nuint")
                    return visited;

                return node.Parent is QualifiedNameSyntax or GenericNameSyntax or AliasQualifiedNameSyntax
                    ? visited
                    : AddGlobalQualifier(visited);
            }

            private static NameSyntax AddGlobalQualifier(NameSyntax name) =>
                name is QualifiedNameSyntax qualified
                    ? qualified.WithLeft(AddGlobalQualifier(qualified.Left))
                    : name is AliasQualifiedNameSyntax
                        ? name
                        : SyntaxFactory.AliasQualifiedName(SyntaxFactory.IdentifierName("global"), (SimpleNameSyntax)name);
        }

        private sealed class DynamicToObjectTypeRewriter : CSharpSyntaxRewriter
        {
            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) =>
                node.Identifier.Text == "dynamic"
                    && node.Parent is not QualifiedNameSyntax
                    && node.Parent is not AliasQualifiedNameSyntax
                    ? SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword)).WithTriviaFrom(node)
                    : base.VisitIdentifierName(node);
        }
    }
}

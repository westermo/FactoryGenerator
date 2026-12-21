using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator.Containerless
{
    /// <summary>
    /// An <c>[assembly: EntryPoint&lt;T&gt;]</c> declaration, reduced to equatable text: everything about
    /// <c>T</c> that rendering its root needs, including the members that forward to the resolved instance.
    /// </summary>
    internal sealed class EntryPointData : IEquatable<EntryPointData>
    {
        public EntryPointData(string serviceFullName, string qualifiedName, string? @namespace, string rootName,
                              bool isPublic, bool isInterface, string forwarders, string? error)
        {
            ServiceFullName = serviceFullName;
            QualifiedName = qualifiedName;
            Namespace = @namespace;
            RootName = rootName;
            IsPublic = isPublic;
            IsInterface = isInterface;
            Forwarders = forwarders;
            Error = error;
        }

        /// <summary>The service name used to look up implementations, as in <see cref="InjectionData.InterfaceFullNames"/>.</summary>
        public string ServiceFullName { get; }

        /// <summary>The <c>global::</c>-qualified type name.</summary>
        public string QualifiedName { get; }

        /// <summary>The namespace the root is generated in; null for the global namespace.</summary>
        public string? Namespace { get; }

        public string RootName { get; }
        public bool IsPublic { get; }

        /// <summary>
        /// True when the entry point is an interface, which the root implements by forwarding; a class entry point
        /// cannot be implemented that way, so its root only holds the resolved instance.
        /// </summary>
        public bool IsInterface { get; }

        /// <summary>The root's members that implement the entry interface by forwarding to the resolved instance; empty for a class.</summary>
        public string Forwarders { get; }

        /// <summary>Why this entry point cannot be generated, or null when it is valid.</summary>
        public string? Error { get; }

        public bool Equals(EntryPointData? other) =>
            other is not null
            && ServiceFullName == other.ServiceFullName
            && QualifiedName == other.QualifiedName
            && Namespace == other.Namespace
            && RootName == other.RootName
            && IsPublic == other.IsPublic
            && IsInterface == other.IsInterface
            && Forwarders == other.Forwarders
            && Error == other.Error;

        public override bool Equals(object? obj) => obj is EntryPointData other && Equals(other);
        public override int GetHashCode() => ServiceFullName.GetHashCode();
    }

    internal static class EntryPoints
    {
        internal const string AttributeName = "EntryPointAttribute";

        private static readonly SymbolDisplayFormat TypeFormat =
            SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        public static EquatableArray<EntryPointData> Discover(Compilation compilation, CancellationToken token)
        {
            var entryPoints = ImmutableArray.CreateBuilder<EntryPointData>();
            var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var attribute in compilation.Assembly.GetAttributes())
            {
                token.ThrowIfCancellationRequested();
                if (attribute.AttributeClass is not { Name: AttributeName, Arity: 1 } attributeClass
                    || attributeClass.ContainingNamespace?.ToDisplayString() != AttributesNamespace
                    || !seen.Add(attributeClass.TypeArguments[0]))
                    continue;

                entryPoints.Add(Create(attributeClass.TypeArguments[0]));
            }

            return new EquatableArray<EntryPointData>(entryPoints.ToImmutable());
        }

        private static EntryPointData Create(ITypeSymbol type)
        {
            var qualifiedName = type.ToDisplayString(TypeFormat);
            var rootName = "RootFor" + RootNameSuffix(type);
            if (type is not INamedTypeSymbol { TypeKind: TypeKind.Interface or TypeKind.Class } service || service.SpecialType == SpecialType.System_Object)
                return Invalid($"Entry point {type} must be an interface or a class other than object.");

            var @namespace = service.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;
            if (service.TypeKind == TypeKind.Class)
                return new EntryPointData(type.ToString()!, qualifiedName, @namespace, rootName, IsEffectivelyPublic(service), isInterface: false, string.Empty, error: null);

            if (service.AllInterfaces.Add(service).SelectMany(iface => iface.GetMembers()).FirstOrDefault(member => member.IsStatic && (member.IsAbstract || member.IsVirtual)) is { } staticMember)
                return Invalid($"Entry point {type} cannot be implemented by a forwarding root because it declares the static abstract member {staticMember}.");

            var reserved = new HashSet<string>(StringComparer.Ordinal) { rootName, "Value", "Overrides", "Switches", "m_value", "m_disposed", "Dispose", "DisposeAsync", "Resolve", "Equals", "GetHashCode", "ToString", "GetType" };
            return new EntryPointData(type.ToString()!, qualifiedName, @namespace, rootName, IsEffectivelyPublic(service), isInterface: true,
                                      RenderForwarders(service, reserved), error: null);

            EntryPointData Invalid(string error) => new(type.ToString()!, qualifiedName, null, rootName, false, false, string.Empty, error);
        }

        private static string RootNameSuffix(ITypeSymbol type) =>
            type is INamedTypeSymbol { IsGenericType: true } named
                ? named.Name + "_" + string.Join("_", named.TypeArguments.Select(RootNameSuffix))
                : type.Name;

        private static bool IsEffectivelyPublic(INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
            {
                if (current.DeclaredAccessibility != Accessibility.Public)
                    return false;
            }

            return type.TypeArguments.OfType<INamedTypeSymbol>().All(IsEffectivelyPublic);
        }

        /// <summary>
        /// Renders a member of the root for every instance member of <paramref name="service"/> and its base
        /// interfaces, forwarding to <c>m_value</c>. Members are implemented implicitly, so they can be called
        /// on the root directly, unless that would clash with another member, in which case they are
        /// implemented explicitly. <c>IDisposable</c>/<c>IAsyncDisposable</c> are implemented by the root itself.
        /// </summary>
        private static string RenderForwarders(INamedTypeSymbol service, HashSet<string> reservedNames)
        {
            var builder = new StringBuilder();
            var methodNames = new HashSet<string>(StringComparer.Ordinal);
            var otherNames = new HashSet<string>(StringComparer.Ordinal);
            var methodSignatures = new HashSet<string>(StringComparer.Ordinal);
            var indexerSignatures = new HashSet<string>(StringComparer.Ordinal);

            foreach (var iface in new[] { service }.Concat(service.AllInterfaces))
            {
                if (IsDisposableInterface(iface)) continue;

                foreach (var member in iface.GetMembers())
                {
                    if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public) continue;

                    switch (member)
                    {
                        case IMethodSymbol { MethodKind: MethodKind.Ordinary } method:
                        {
                            var signature = method.Name + "`" + method.Arity + "(" + string.Join(",", method.Parameters.Select(p => p.RefKind + " " + p.Type.ToDisplayString())) + ")";
                            var isExplicit = reservedNames.Contains(method.Name) || otherNames.Contains(method.Name) || !methodSignatures.Add(signature);
                            methodNames.Add(method.Name);
                            Append(builder, isExplicit, member, () => RenderMethod(iface, method, isExplicit));
                            break;
                        }
                        case IPropertySymbol { IsIndexer: true } indexer:
                        {
                            var signature = string.Join(",", indexer.Parameters.Select(p => p.Type.ToDisplayString()));
                            var isExplicit = !indexerSignatures.Add(signature);
                            Append(builder, isExplicit, member, () => RenderProperty(iface, indexer, isExplicit));
                            break;
                        }
                        case IPropertySymbol property:
                        {
                            var isExplicit = reservedNames.Contains(property.Name) || methodNames.Contains(property.Name) || !otherNames.Add(property.Name);
                            Append(builder, isExplicit, member, () => RenderProperty(iface, property, isExplicit));
                            break;
                        }
                        case IEventSymbol @event:
                        {
                            var isExplicit = reservedNames.Contains(@event.Name) || methodNames.Contains(@event.Name) || !otherNames.Add(@event.Name);
                            Append(builder, isExplicit, member, () => RenderEvent(iface, @event, isExplicit));
                            break;
                        }
                    }
                }
            }

            return builder.ToString();
        }

        /// <summary>A non-virtual (sealed default) interface member cannot be implemented explicitly, so a clashing one is skipped.</summary>
        private static void Append(StringBuilder builder, bool isExplicit, ISymbol member, Func<string> render)
        {
            if (isExplicit && !member.IsAbstract && !member.IsVirtual) return;
            builder.Append(render()).Append("\r\n");
        }

        private static bool IsDisposableInterface(INamedTypeSymbol iface) =>
            iface.SpecialType == SpecialType.System_IDisposable
            || iface is { Name: "IAsyncDisposable", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

        private static string RenderMethod(INamedTypeSymbol iface, IMethodSymbol method, bool isExplicit)
        {
            var refPrefix = method.ReturnsByRefReadonly ? "ref readonly " : method.ReturnsByRef ? "ref " : string.Empty;
            var typeParameters = method.TypeParameters.IsEmpty ? string.Empty : "<" + string.Join(", ", method.TypeParameters.Select(t => t.Name)) + ">";
            var parameters = string.Join(", ", method.Parameters.Select(p => RenderParameter(p, includeDefault: !isExplicit)));
            var arguments = string.Join(", ", method.Parameters.Select(RenderArgument));
            var constraints = isExplicit ? RenderExplicitConstraints(method.TypeParameters) : RenderConstraints(method.TypeParameters);
            var returnAttributes = RenderAttributes(method.GetReturnTypeAttributes(), "return: ");
            var name = Escape(method.Name);
            var declaration = isExplicit
                ? $"{refPrefix}{Type(method.ReturnType, method.ReturnNullableAnnotation)} {Type(iface)}.{name}{typeParameters}({parameters}){constraints}"
                : $"public {refPrefix}{Type(method.ReturnType, method.ReturnNullableAnnotation)} {name}{typeParameters}({parameters}){constraints}";
            var call = method.ReturnsByRef || method.ReturnsByRefReadonly ? "ref " : string.Empty;
            return $"        {returnAttributes}{declaration} => {call}{Target(iface, isExplicit)}.{name}{typeParameters}({arguments});";
        }

        private static string RenderProperty(INamedTypeSymbol iface, IPropertySymbol property, bool isExplicit)
        {
            var refPrefix = property.ReturnsByRefReadonly ? "ref readonly " : property.ReturnsByRef ? "ref " : string.Empty;
            var type = Type(property.Type, property.NullableAnnotation);
            var target = Target(iface, isExplicit);
            string name, access;
            if (property.IsIndexer)
            {
                name = "this[" + string.Join(", ", property.Parameters.Select(p => RenderParameter(p, includeDefault: !isExplicit))) + "]";
                access = $"{target}[{string.Join(", ", property.Parameters.Select(RenderArgument))}]";
            }
            else
            {
                name = Escape(property.Name);
                access = $"{target}.{name}";
            }

            var declaration = isExplicit ? $"{refPrefix}{type} {Type(iface)}.{name}" : $"public {refPrefix}{type} {name}";
            if (refPrefix.Length > 0)
                return $"        {declaration} => ref {access};";

            var accessors = new List<string>(2);
            if (property.GetMethod is { DeclaredAccessibility: Accessibility.Public })
                accessors.Add($"get => {access};");
            if (property.SetMethod is { DeclaredAccessibility: Accessibility.Public } setter)
            {
                // An init accessor can only run inside an object initializer of the instance itself.
                accessors.Add(setter.IsInitOnly
                    ? $"init => throw new global::System.NotSupportedException(\"{property.Name} is init-only and cannot be set through the root.\");"
                    : $"set => {access} = value;");
            }

            return $"        {declaration} {{ {string.Join(" ", accessors)} }}";
        }

        private static string RenderEvent(INamedTypeSymbol iface, IEventSymbol @event, bool isExplicit)
        {
            var name = Escape(@event.Name);
            var target = Target(iface, isExplicit);
            var declaration = isExplicit
                ? $"event {Type(@event.Type, @event.NullableAnnotation)} {Type(iface)}.{name}"
                : $"public event {Type(@event.Type, @event.NullableAnnotation)} {name}";
            return $"        {declaration} {{ add => {target}.{name} += value; remove => {target}.{name} -= value; }}";
        }

        private static string Target(INamedTypeSymbol iface, bool isExplicit) => isExplicit ? $"(({Type(iface)})m_value)" : "m_value";

        private static string RenderParameter(IParameterSymbol parameter, bool includeDefault)
        {
            var modifier = parameter.RefKind switch
            {
                RefKind.Ref => "ref ",
                RefKind.Out => "out ",
                RefKind.In => "in ",
                _ when (int)parameter.RefKind == 4 => "ref readonly ",
                _ => string.Empty
            };
            var @params = parameter.IsParams ? "params " : string.Empty;
            var defaultValue = includeDefault && parameter.HasExplicitDefaultValue ? " = " + RenderDefault(parameter) : string.Empty;
            return $"{RenderAttributes(parameter.GetAttributes(), string.Empty)}{modifier}{@params}{Type(parameter.Type, parameter.NullableAnnotation)} {Escape(parameter.Name)}{defaultValue}";
        }

        private static string RenderArgument(IParameterSymbol parameter)
        {
            var modifier = parameter.RefKind switch
            {
                RefKind.Ref => "ref ",
                RefKind.Out => "out ",
                RefKind.In => "in ",
                _ when (int)parameter.RefKind == 4 => "in ",
                _ => string.Empty
            };
            return modifier + Escape(parameter.Name);
        }

        private static string RenderDefault(IParameterSymbol parameter)
        {
            var value = parameter.ExplicitDefaultValue;
            var type = Type(parameter.Type, parameter.NullableAnnotation);
            if (value is null)
                return parameter.Type.IsValueType && parameter.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T ? "default" : "null";

            var literal = SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false);
            return value is string or bool or char ? literal : $"({type})({literal})";
        }

        /// <summary>Copies the nullable-analysis attributes, which implementations must repeat to avoid nullability warnings.</summary>
        private static string RenderAttributes(ImmutableArray<AttributeData> attributes, string target)
        {
            var rendered = attributes
                .Where(attribute => attribute.AttributeClass?.ContainingNamespace?.ToDisplayString() == "System.Diagnostics.CodeAnalysis")
                .Select(attribute => attribute.ConstructorArguments.IsEmpty
                    ? attribute.AttributeClass!.ToDisplayString(TypeFormat)
                    : $"{attribute.AttributeClass!.ToDisplayString(TypeFormat)}({string.Join(", ", attribute.ConstructorArguments.Select(argument => argument.ToCSharpString()))})")
                .ToList();
            return rendered.Count == 0 ? string.Empty : $"[{target}{string.Join(", ", rendered)}] ";
        }

        private static string RenderConstraints(ImmutableArray<ITypeParameterSymbol> typeParameters)
        {
            var builder = new StringBuilder();
            foreach (var typeParameter in typeParameters)
            {
                var constraints = new List<string>();
                if (typeParameter.HasReferenceTypeConstraint)
                    constraints.Add(typeParameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "class?" : "class");
                else if (typeParameter.HasUnmanagedTypeConstraint)
                    constraints.Add("unmanaged");
                else if (typeParameter.HasValueTypeConstraint)
                    constraints.Add("struct");
                else if (typeParameter.HasNotNullConstraint)
                    constraints.Add("notnull");

                constraints.AddRange(typeParameter.ConstraintTypes.Select((constraint, i) => Type(constraint, typeParameter.ConstraintNullableAnnotations[i])));
                if (typeParameter.HasConstructorConstraint && !typeParameter.HasValueTypeConstraint)
                    constraints.Add("new()");

                if (constraints.Count > 0)
                    builder.Append($" where {typeParameter.Name} : {string.Join(", ", constraints)}");
            }

            return builder.ToString();
        }

        /// <summary>Explicit implementations may only restate <c>class</c>/<c>struct</c> constraints.</summary>
        private static string RenderExplicitConstraints(ImmutableArray<ITypeParameterSymbol> typeParameters) =>
            string.Concat(typeParameters
                .Where(t => t.HasReferenceTypeConstraint || t.HasValueTypeConstraint)
                .Select(t => $" where {t.Name} : {(t.HasReferenceTypeConstraint ? "class" : "struct")}"));

        private static string Type(ITypeSymbol type, NullableAnnotation annotation = NullableAnnotation.None) =>
            (annotation == NullableAnnotation.None ? type : type.WithNullableAnnotation(annotation)).ToDisplayString(TypeFormat);

        private static string Escape(string name) =>
            SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }
}

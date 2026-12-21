using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace FactoryGenerator
{
    internal static class Injection
    {
        /// <param name="services">The service types the injection is registered as; empty when no injection is created.</param>
        internal static InjectionData? Create(ISymbol symbol, ImmutableArray<AttributeData> attributes, CancellationToken token, out ImmutableArray<INamedTypeSymbol> services)
        {
            services = ImmutableArray<INamedTypeSymbol>.Empty;
            INamedTypeSymbol? namedTypeSymbol = null;
            LambdaData? lambdaData = null;

            switch (symbol)
            {
                case INamedTypeSymbol nts:
                    namedTypeSymbol = nts;
                    if (namedTypeSymbol.TypeKind == TypeKind.Interface) return null;
                    if (namedTypeSymbol.IsAbstract) return null;
                    break;
                case IMethodSymbol methodSymbol:
                    namedTypeSymbol = methodSymbol.ReturnType as INamedTypeSymbol;
                    lambdaData = new LambdaData(
                        isMethod: true,
                        containingTypeFullName: methodSymbol.ContainingType.ToString()!,
                        containingTypeMemberName: SymbolUtility.MemberName(methodSymbol.ContainingType),
                        memberName: methodSymbol.Name,
                        methodParameters: methodSymbol.Parameters.Select(ExtractParameter).ToImmutableArray(),
                        genericTypeArguments: methodSymbol.IsGenericMethod && !IsOpenGenericMethod(methodSymbol)
                            ? methodSymbol.TypeArguments.Select(argument => argument.ToString()!).ToImmutableArray()
                            : ImmutableArray<string>.Empty);
                    break;
                case IPropertySymbol propertySymbol:
                    namedTypeSymbol = propertySymbol.Type as INamedTypeSymbol;
                    lambdaData = new LambdaData(
                        isMethod: false,
                        containingTypeFullName: propertySymbol.ContainingType.ToString()!,
                        containingTypeMemberName: SymbolUtility.MemberName(propertySymbol.ContainingType),
                        memberName: propertySymbol.Name,
                        methodParameters: ImmutableArray<ParameterData>.Empty,
                        genericTypeArguments: ImmutableArray<string>.Empty);
                    break;
            }

            if (namedTypeSymbol is null) return null;
            var assembly = symbol.ContainingAssembly ?? namedTypeSymbol.ContainingAssembly;
            var assemblyName = assembly?.Name ?? string.Empty;
            var assemblyPriority = GetAssemblyPriority(assembly);

            var singleInstance = false;
            var acquireChildInterfaces = false;
            var asSelf = namedTypeSymbol.Interfaces.Length == 0;
            var scoped = false;
            if (namedTypeSymbol.TypeKind == TypeKind.Interface)
                asSelf = true;

            string? booleanKey = null;
            var attributedInterfaces = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var preventedInterfaces = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

            foreach (var attributeData in attributes)
            {
                token.ThrowIfCancellationRequested();
                var name = attributeData.AttributeClass!.ToString();
                if (!name.StartsWith("FactoryGenerator.Attributes")) continue;
                name = attributeData.AttributeClass.Name;
                switch (name)
                {
                    case "SingletonAttribute":
                        singleInstance = true;
                        break;
                    case "InheritInterfacesAttribute":
                        acquireChildInterfaces = true;
                        break;
                    case "AsAttribute":
                        if (attributeData.AttributeClass!.TypeArguments[0] is INamedTypeSymbol addedNamed)
                            attributedInterfaces.Add(addedNamed);
                        break;
                    case "ExceptAsAttribute":
                        if (attributeData.AttributeClass!.TypeArguments[0] is INamedTypeSymbol removedNamed)
                            preventedInterfaces.Add(removedNamed);
                        break;
                    case "SelfAttribute":
                        asSelf = true;
                        break;
                    case "BooleanAttribute":
                        booleanKey = attributeData.ConstructorArguments[0].Value as string;
                        break;
                    case "ScopedAttribute":
                        scoped = true;
                        break;
                    default:
                        continue;
                }
            }

            var isDisposable = namedTypeSymbol.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable);
            var isAsyncDisposable = namedTypeSymbol.AllInterfaces.Any(IsAsyncDisposableInterface);

            // Accumulated into a single mutable list rather than chaining Add/AddRange/Remove/
            // RemoveRange calls on an ImmutableArray, each of which would otherwise copy the whole
            // backing array — a list gives amortized O(1) appends and the same O(n) removals
            // (unavoidable either way) without the repeated whole-array copies in between.
            var baseInterfaces = acquireChildInterfaces ? namedTypeSymbol.AllInterfaces : namedTypeSymbol.Interfaces;
            var interfaceList = new List<INamedTypeSymbol>(baseInterfaces.Length + attributedInterfaces.Count + 1);
            interfaceList.AddRange(baseInterfaces);
            if (asSelf)
                interfaceList.Add(namedTypeSymbol);
            interfaceList.AddRange(attributedInterfaces);

            var disposableIface = interfaceList.FirstOrDefault(i => i.SpecialType == SpecialType.System_IDisposable);
            if (disposableIface is not null)
                interfaceList.Remove(disposableIface);
            var asyncDisposableIface = interfaceList.FirstOrDefault(IsAsyncDisposableInterface);
            if (asyncDisposableIface is not null)
                interfaceList.Remove(asyncDisposableIface);

            foreach (var prevented in preventedInterfaces)
                interfaceList.Remove(prevented);

            var interfaces = interfaceList
                .Distinct((IEqualityComparer<INamedTypeSymbol>) SymbolEqualityComparer.Default)
                .ToImmutableArray();

            var ifaceFullNames = interfaces.Select(i => i.ToString()!).ToImmutableArray();
            var ifaceMemberNames = interfaces
                .Select(SymbolUtility.MemberName)
                .ToImmutableArray();

            var typeMemberName = SymbolUtility.MemberName(namedTypeSymbol);

            var constructors = lambdaData is null
                ? namedTypeSymbol.Constructors
                    .Select(c => new ConstructorData(c.Parameters.Select(ExtractParameter).ToImmutableArray()))
                    .ToImmutableArray()
                : ImmutableArray<ConstructorData>.Empty;

            services = interfaces;
            return new InjectionData(
                typeFullName: namedTypeSymbol.ToString()!,
                typeMemberName: typeMemberName,
                assemblyName: assemblyName,
                assemblyPriority: assemblyPriority,
                interfaceFullNames: ifaceFullNames,
                interfaceMemberNames: ifaceMemberNames,
                singleton: singleInstance,
                scoped: scoped,
                disposable: isDisposable,
                asyncDisposable: isAsyncDisposable,
                isPublic: IsEffectivelyPublic(namedTypeSymbol) && (lambdaData is null || IsEffectivelyPublic(symbol.ContainingType)),
                booleanKey: booleanKey,
                constructors: constructors,
                lambda: lambdaData);
        }

        /// <summary>
        /// True for a generic method whose type parameters are still unbound (a factory template such as
        /// <c>ILogger&lt;T&gt; Create&lt;T&gt;()</c>), as opposed to a constructed, closed specialization of one.
        /// </summary>
        internal static bool IsOpenGenericMethod(IMethodSymbol method) =>
            method.IsGenericMethod && method.TypeArguments.Any(argument => argument.TypeKind == TypeKind.TypeParameter);

        private static ParameterData ExtractParameter(IParameterSymbol parameter)
        {
            var typeFullName = parameter.Type.ToString()!;
            var typeMemberName = SymbolUtility.MemberName(parameter.Type);
            var isNullable = parameter.Type.NullableAnnotation == NullableAnnotation.Annotated;

            var collectionKind = SymbolUtility.GetCollectionKind(parameter.Type);
            string? elemFull = null, elemMember = null;
            if (collectionKind != CollectionKind.None)
            {
                ITypeSymbol? elemType = null;
                if (parameter.Type is INamedTypeSymbol namedType && namedType.TypeArguments.Length == 1)
                    elemType = namedType.TypeArguments[0];
                else if (parameter.Type is IArrayTypeSymbol arrType)
                    elemType = arrType.ElementType;

                if (elemType is not null)
                {
                    elemFull = elemType.ToString()!;
                    elemMember = SymbolUtility.MemberName(elemType);
                }
            }

            return new ParameterData(
                typeFullName, typeMemberName,
                parameter.HasExplicitDefaultValue, parameter.IsParams, parameter.Name,
                collectionKind, elemFull, elemMember,
                isNullable,
                parameter.Type is INamedTypeSymbol nullableType && nullableType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T,
                lookupTypeName: GeneratorCore.DeferredServiceType(parameter.Type) is not null
                    ? GeneratorCore.DeferredLookupTypeName(parameter.Type)
                    : null);
        }

        /// <summary>
        /// Checks whether an interface is <c>System.IAsyncDisposable</c> without paying for a full
        /// display-string (<c>ToString()</c>) computation on every interface. Roslyn has no
        /// <see cref="SpecialType"/> entry for it (it postdates the "special type" list), so a name
        /// check first is used to filter out the overwhelming majority of unrelated interfaces before
        /// falling back to the (cheaper, non-generic) containing-namespace comparison.
        /// </summary>
        private static bool IsAsyncDisposableInterface(INamedTypeSymbol i) =>
            i.Name == "IAsyncDisposable" && i.ContainingNamespace?.ToDisplayString() == "System";

        private static bool IsEffectivelyPublic(INamedTypeSymbol? type)
        {
            for (; type is not null; type = type.ContainingType)
            {
                if (type.DeclaredAccessibility != Accessibility.Public)
                    return false;
            }

            return true;
        }

        private static int GetAssemblyPriority(IAssemblySymbol? assemblySymbol)
        {
            if (assemblySymbol is null)
                return 0;

            foreach (var attributeData in assemblySymbol.GetAttributes())
            {
                if (attributeData.AttributeClass?.ToString() != "FactoryGenerator.Attributes.InjectionPriorityAttribute")
                    continue;

                if (attributeData.ConstructorArguments.Length == 1
                    && attributeData.ConstructorArguments[0].Value is int priority)
                    return priority;
            }

            return 0;
        }
    }
}

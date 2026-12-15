using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace FactoryGenerator
{
    internal static class SymbolUtility
    {
        public static IEnumerable<INamedTypeSymbol> GetAllTypes(INamespaceSymbol root)
        {
            foreach (var namespaceOrTypeSymbol in root.GetMembers())
            {
                switch (namespaceOrTypeSymbol)
                {
                    case INamespaceSymbol @namespace:
                    {
                        foreach (var nested in GetAllTypes(@namespace))
                            yield return nested;
                        break;
                    }
                    case INamedTypeSymbol type:

                        foreach (var nested in GetAllTypes(type))
                            yield return nested;
                        yield return type;
                        break;
                }
            }
        }

        public static IEnumerable<INamedTypeSymbol> GetAllTypes(INamedTypeSymbol root)
        {
            // GetTypeMembers() returns only nested types, unlike GetMembers() which would force
            // materializing every field/method/property/event of `root` just to filter them back out.
            // The vast majority of scanned types have zero nested types, so this avoids real work.
            foreach (var type in root.GetTypeMembers())
            {
                foreach (var nested in GetAllTypes(type))
                    yield return nested;
                yield return type;
            }
        }

        internal static CollectionKind GetCollectionKind(ITypeSymbol symbol)
        {
            if (symbol is IArrayTypeSymbol) return CollectionKind.Array;

            if (symbol.SpecialType == SpecialType.System_Collections_IEnumerable)
                return CollectionKind.Enumerable;

            if (symbol is INamedTypeSymbol named)
            {
                var fullName = named.ConstructedFrom.ToDisplayString();
                switch (fullName)
                {
                    case "System.Collections.Generic.IEnumerable<T>": return CollectionKind.Enumerable;
                    case "System.Collections.Generic.List<T>":        return CollectionKind.List;
                    case "System.Collections.Immutable.ImmutableArray<T>": return CollectionKind.ImmutableArray;
                    case "System.ReadOnlySpan<T>":                    return CollectionKind.ReadOnlySpan;
                }
            }

            if (symbol.Name == "IEnumerable" && symbol.ContainingNamespace?.ToDisplayString() is
                    "System.Collections.Generic" or "System.Collections")
                return CollectionKind.Enumerable;

            return CollectionKind.None;
        }

        /// <summary>Turns a symbol's display name into a valid C# identifier fragment, e.g. <c>A.B&lt;C&gt;</c> → <c>A_B_C_</c>.</summary>
        public static string MemberName(ISymbol type)
        {
            var raw = type.ToString()!;
            var sb = new StringBuilder(raw.Length);
            foreach (var c in raw)
            {
                switch (c)
                {
                    case '.':
                    case '<':
                    case '>':
                    case ',':
                        sb.Append('_');
                        break;
                    case '?':
                    case ' ':
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
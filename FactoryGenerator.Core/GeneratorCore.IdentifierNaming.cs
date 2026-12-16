using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace FactoryGenerator
{
    /// <summary>
    /// Implementation selection and collision-free identifiers for generated boolean parameters and
    /// externally-supplied values, shared by the container and static-extension code generators.
    /// </summary>
    internal static partial class GeneratorCore
    {
        /// <summary>
        /// Decides which implementation of a service is used. <c>Fallback</c> is the last unconditional
        /// registration (null if every registration is <c>[Boolean]</c>-gated); <c>Gated</c> lists each boolean
        /// key, most recently registered first, with the last implementation it enables. The first set key wins.
        /// </summary>
        internal static (InjectionData? Fallback, List<(string Key, InjectionData Selected)> Gated) SelectImplementations(
            IReadOnlyList<InjectionData> possibilities)
        {
            var fallback = possibilities.LastOrDefault(possibility => possibility.BooleanKey is null);
            var gated = possibilities.Select(possibility => possibility.BooleanKey)
                                     .OfType<string>()
                                     .Distinct()
                                     .Reverse()
                                     .Select(key => (key, possibilities.Last(possibility => possibility.BooleanKey == key)))
                                     .ToList();
            return (fallback, gated);
        }

        /// <summary>Builds the (possibly boolean-gated) expression that resolves a service.</summary>
        internal static string BuildBooleanSelectionExpression(
            string typeFullName,
            IReadOnlyList<InjectionData> possibilities,
            IReadOnlyDictionary<string, string> booleanIdentifiers,
            Func<InjectionData, string> implementationExpression)
        {
            var (fallback, gated) = SelectImplementations(possibilities);
            var expression = fallback is not null
                ? implementationExpression(fallback)
                : BuildMissingImplementationExpression(typeFullName);

            for (var i = gated.Count - 1; i >= 0; i--)
                expression = $"{booleanIdentifiers[gated[i].Key]} ? {implementationExpression(gated[i].Selected)} : {expression}";

            return expression;
        }

        internal static void ValidateExternalParameterTypes(List<ParameterData> constructorParameters)
        {
            var ambiguousParameters = constructorParameters
                .GroupBy(parameter => parameter.TypeFullName)
                .Select(group => new
                {
                    TypeFullName = group.Key,
                    Names = group.Select(parameter => parameter.Name).Distinct().OrderBy(name => name).ToArray()
                })
                .Where(group => group.Names.Length > 1)
                .ToList();

            if (ambiguousParameters.Count == 0)
                return;

            var details = string.Join("; ", ambiguousParameters.Select(group => $"{group.TypeFullName} ({string.Join(", ", group.Names)})"));
            throw new GeneratorDiagnosticException(AmbiguousExternalValues,
                $"Multiple externally provided values of the same type are not supported because FactoryGenerator resolves external values by type. Conflicting parameters: {details}. Wrap the values in distinct types or inject a dedicated options object.");
        }

        internal static List<T> DistinctByTypeName<T>(IEnumerable<T> values, Func<T, string> typeNameSelector)
        {
            var seenTypes = new HashSet<string>();
            return values.Where(value => seenTypes.Add(typeNameSelector(value))).ToList();
        }

        internal static Dictionary<string, string> BuildBooleanParameterIdentifiers(IEnumerable<string> booleanKeys, IEnumerable<string> reservedNames)
        {
            var usedNames = new HashSet<string>(reservedNames);
            return booleanKeys.ToDictionary(key => key, key => ReserveUniqueName(usedNames, GetSanitizedIdentifier(key, "boolean_")));
        }

        /// <summary>Assigns one identifier per external parameter type (external values are resolved by type).</summary>
        internal static Dictionary<string, string> BuildExternalParameterIdentifiers(IEnumerable<ParameterData> parameters, IEnumerable<string> reservedNames)
        {
            var identifiers = new Dictionary<string, string>();
            var usedNames = new HashSet<string>(reservedNames);

            foreach (var parameter in parameters.OrderBy(parameter => parameter.TypeFullName, StringComparer.Ordinal))
            {
                if (!identifiers.ContainsKey(parameter.TypeFullName))
                    identifiers[parameter.TypeFullName] = ReserveUniqueName(usedNames, GetSanitizedIdentifier(parameter.Name, "argument_"));
            }

            return identifiers;
        }

        internal static string ReserveUniqueName(HashSet<string> usedNames, string candidate)
        {
            var name = candidate;
            for (var suffix = 1; !usedNames.Add(name); suffix++)
                name = $"{candidate}_{suffix}";
            return name;
        }

        internal static string GetSanitizedIdentifier(string value, string prefix)
        {
            if (SyntaxFacts.IsValidIdentifier(value))
                return value;

            var builder = new StringBuilder(prefix);
            foreach (var character in value)
                builder.Append(char.IsLetterOrDigit(character) ? character : '_');

            var candidate = builder.ToString().TrimEnd('_');
            return SyntaxFacts.IsValidIdentifier(candidate) ? candidate : prefix.TrimEnd('_');
        }

        /// <summary>
        /// A static property reading the feature switch <paramref name="key"/>. Its <c>FeatureSwitchDefinition</c> lets
        /// the trimmer substitute a value fixed at build time and remove the code that value disables.
        /// </summary>
        internal static string RenderFeatureSwitch(string key, string identifier, string accessibility, string indent)
        {
            var literal = SymbolDisplay.FormatLiteral(key, quote: true);
            return $@"#if NET9_0_OR_GREATER
{indent}[global::System.Diagnostics.CodeAnalysis.FeatureSwitchDefinition({literal})]
#endif
{indent}{accessibility} static bool {identifier} => global::System.AppContext.TryGetSwitch({literal}, out var enabled) && enabled;";
        }

        internal static string BuildMissingImplementationExpression(string typeFullName)
        {
            return $"throw new global::System.InvalidOperationException(\"Cannot resolve {typeFullName} without a matching implementation\")";
        }
    }
}

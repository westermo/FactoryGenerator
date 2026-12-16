using System;
using System.Collections.Generic;
using System.Linq;

namespace FactoryGenerator.Containerless
{
    /// <summary>
    /// An immutable boolean condition over named atoms, kept in simplified disjunctive normal form.
    /// It records when a node of the world must be constructed: always, never, or only for some
    /// combinations of runtime keys.
    /// </summary>
    internal sealed class Condition
    {
        private readonly List<SortedDictionary<string, bool>> m_terms;

        private Condition(List<SortedDictionary<string, bool>> terms)
        {
            m_terms = terms;
        }

        public static Condition True { get; } = new(new List<SortedDictionary<string, bool>> { new(StringComparer.Ordinal) });
        public static Condition False { get; } = new(new List<SortedDictionary<string, bool>>());

        public bool IsTrue => m_terms.Exists(term => term.Count == 0);
        public bool IsFalse => m_terms.Count == 0;

        public static Condition Atom(string atom, bool value) => True.And(atom, value);

        public Condition And(string atom, bool value)
        {
            var terms = new List<SortedDictionary<string, bool>>(m_terms.Count);
            foreach (var term in m_terms)
            {
                if (term.TryGetValue(atom, out var existing))
                {
                    if (existing == value)
                        terms.Add(term);
                    continue;
                }

                terms.Add(new SortedDictionary<string, bool>(term, StringComparer.Ordinal) { [atom] = value });
            }

            return Simplify(terms);
        }

        public Condition And(Condition other)
        {
            if (IsTrue) return other;
            if (other.IsTrue) return this;

            var terms = new List<SortedDictionary<string, bool>>();
            foreach (var left in m_terms)
            {
                foreach (var right in other.m_terms)
                {
                    if (TryMerge(left, right) is { } merged)
                        terms.Add(merged);
                }
            }

            return Simplify(terms);
        }

        public Condition Or(Condition other)
        {
            if (IsTrue || other.IsFalse) return this;
            if (other.IsTrue || IsFalse) return other;
            return Simplify(m_terms.Concat(other.m_terms).ToList());
        }

        public int TermCount => m_terms.Count;

        /// <summary>Renders the condition as a C# boolean expression; <paramref name="literal"/> renders an atom with its required value.</summary>
        public string Render(Func<string, bool, string> literal)
        {
            if (IsTrue) return "true";
            if (IsFalse) return "false";

            if (m_terms.Count == 1)
                return RenderTerm(m_terms[0], literal);

            // Literals shared by every term are factored out: (a && b) || (a && c) renders as a && (b || c).
            var common = m_terms[0].Where(pair => m_terms.All(term => term.TryGetValue(pair.Key, out var value) && value == pair.Value)).ToList();
            var rest = m_terms.Select(term => term.Where(pair => !common.Any(shared => shared.Key == pair.Key)).ToList()).ToList();
            var disjunction = string.Join(" || ", rest.Select(term => term.Count > 1 ? $"({RenderTerm(term, literal)})" : RenderTerm(term, literal)));
            return common.Count == 0 ? disjunction : $"{RenderTerm(common, literal)} && ({disjunction})";
        }

        private static string RenderTerm(IEnumerable<KeyValuePair<string, bool>> term, Func<string, bool, string> literal) =>
            string.Join(" && ", term.Select(pair => literal(pair.Key, pair.Value)));

        private static SortedDictionary<string, bool>? TryMerge(SortedDictionary<string, bool> left, SortedDictionary<string, bool> right)
        {
            var merged = new SortedDictionary<string, bool>(left, StringComparer.Ordinal);
            foreach (var literal in right)
            {
                if (merged.TryGetValue(literal.Key, out var existing))
                {
                    if (existing != literal.Value)
                        return null;
                    continue;
                }

                merged[literal.Key] = literal.Value;
            }

            return merged;
        }

        /// <summary>Removes subsumed terms and merges terms that differ only in one atom's polarity, until stable.</summary>
        private static Condition Simplify(List<SortedDictionary<string, bool>> terms)
        {
            var changed = true;
            while (changed)
            {
                changed = false;
                for (var i = 0; i < terms.Count && !changed; i++)
                {
                    if (terms[i].Count == 0)
                        return True;

                    for (var j = 0; j < terms.Count && !changed; j++)
                    {
                        if (i == j) continue;

                        if (Subsumes(terms[i], terms[j]))
                        {
                            terms.RemoveAt(j);
                            changed = true;
                        }
                        else if (DifferInOnePolarity(terms[i], terms[j]) is { } atom)
                        {
                            var merged = new SortedDictionary<string, bool>(terms[i], StringComparer.Ordinal);
                            merged.Remove(atom);
                            terms[i] = merged;
                            terms.RemoveAt(j);
                            changed = true;
                        }
                    }
                }
            }

            return terms.Count == 0 ? False : new Condition(terms);
        }

        /// <summary>True when every literal of <paramref name="general"/> also appears in <paramref name="specific"/>.</summary>
        private static bool Subsumes(SortedDictionary<string, bool> general, SortedDictionary<string, bool> specific) =>
            general.Count <= specific.Count && general.All(literal => specific.TryGetValue(literal.Key, out var value) && value == literal.Value);

        private static string? DifferInOnePolarity(SortedDictionary<string, bool> left, SortedDictionary<string, bool> right)
        {
            if (left.Count != right.Count) return null;

            string? difference = null;
            foreach (var literal in left)
            {
                if (!right.TryGetValue(literal.Key, out var value)) return null;
                if (value == literal.Value) continue;
                if (difference is not null) return null;
                difference = literal.Key;
            }

            return difference;
        }
    }
}

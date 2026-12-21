using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using static FactoryGenerator.GeneratorCore;

namespace FactoryGenerator
{
    /// <summary>
    /// Detects cyclic dependencies between injections ahead of code generation, so a misconfigured
    /// dependency graph fails fast with a readable diagnostic instead of producing code that
    /// would recurse infinitely at runtime.
    /// </summary>
    public partial class FactoryGenerator
    {
        private enum VisitState { Unvisited, InProgress, Done }

        private static void CheckForCycles(
            Dictionary<string, List<InjectionData>> interfaceInjectors,
            HashSet<string> availableInterfaceFullNames,
            IReadOnlyDictionary<InjectionData, InjectionResolution> resolutions,
            Deferrals deferrals)
        {
            var graph = new Dictionary<string, HashSet<string>>();
            var nodeOwner = new Dictionary<string, List<InjectionData>>();

            foreach (var pair in interfaceInjectors)
            {
                var (fallback, gated) = SelectImplementations(pair.Value);
                var reachable = Enumerable.Reverse(gated).Select(selection => selection.Selected)
                                          .Append(fallback).OfType<InjectionData>().Distinct().ToList();
                graph[pair.Key] = new HashSet<string>(reachable.SelectMany(injection =>
                    deferrals.RequiresArguments(injection, resolutions[injection])
                        ? Enumerable.Empty<string>()
                        : GetDependencies(injection, resolutions[injection], availableInterfaceFullNames)));
                nodeOwner[pair.Key] = reachable;
            }

            var state = new Dictionary<string, VisitState>();
            var path = new List<string>();
            foreach (var node in graph.Keys)
            {
                if (!state.ContainsKey(node))
                    Visit(node);
            }

            void Visit(string node)
            {
                state[node] = VisitState.InProgress;
                path.Add(node);

                foreach (var dependency in graph[node])
                {
                    state.TryGetValue(dependency, out var dependencyState);
                    if (dependencyState == VisitState.InProgress)
                    {
                        var cycle = path.GetRange(path.IndexOf(dependency), path.Count - path.IndexOf(dependency));
                        cycle.Add(dependency);
                        var owner = string.Join(", ", nodeOwner[node].Select(injection => injection.TypeFullName).Distinct());
                        throw new GeneratorDiagnosticException(CyclicDependency,
                            $"Cyclic Dependency Detected: {string.Join(" \u2192 ", cycle)} (via {owner})");
                    }

                    if (dependencyState == VisitState.Unvisited && graph.ContainsKey(dependency))
                        Visit(dependency);
                }

                path.RemoveAt(path.Count - 1);
                state[node] = VisitState.Done;
            }
        }

        /// <summary>The services an injection's chosen constructor or source member resolves from the container.</summary>
        private static IEnumerable<string> GetDependencies(InjectionData injection, InjectionResolution resolution, HashSet<string> availableInterfaceFullNames)
        {
            var parameters = resolution.ConstructorParameters ?? ImmutableArray<ParameterData>.Empty;
            if (injection.Lambda is LambdaData lambda)
            {
                if (availableInterfaceFullNames.Contains(lambda.ContainingTypeFullName))
                    yield return lambda.ContainingTypeFullName;
                parameters = lambda.MethodParameters;
            }

            foreach (var parameter in parameters)
            {
                if (!parameter.IsCollection && availableInterfaceFullNames.Contains(parameter.LookupTypeName))
                    yield return parameter.LookupTypeName;
            }
        }
    }
}

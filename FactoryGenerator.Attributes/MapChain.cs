#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace FactoryGenerator;

/// <summary>
/// Runtime support for generated <see cref="IMap{TKey,TResult}"/> implementations. Looks up keys the
/// current container cannot map in the local maps of the other generated containers in its chain.
/// Local maps never delegate further, so a lookup visits each container at most once.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MapChain
{
    public static TResult? GetOrDefault<TKey, TResult>(IContainer container, TKey key)
        where TKey : notnull
        where TResult : class
    {
        foreach (var map in LocalMaps<TKey, TResult>(container))
        {
            if (map.GetOrDefault(key) is { } result)
                return result;
        }

        return null;
    }

    public static TResult? GetOrDefault<TKey, TResult, T>(IContainer container)
        where TKey : notnull
        where TResult : class
        where T : TKey
    {
        foreach (var map in LocalMaps<TKey, TResult>(container))
        {
            if (map.GetOrDefault<T>() is { } result)
                return result;
        }

        return null;
    }

    public static InvalidOperationException MissingMapping(Type mapType, Type keyType) =>
        new($"No mapping for key type {keyType} is registered in {mapType}.");

    private static IEnumerable<IMap<TKey, TResult>> LocalMaps<TKey, TResult>(IContainer container)
        where TKey : notnull
        where TResult : class
    {
        for (var other = container.Base; other is not null; other = other.Base)
        {
            if (GetLocalMap<TKey, TResult>(other) is { } map)
                yield return map;
        }

        for (var other = container.Inheritor; other is not null; other = other.Inheritor)
        {
            if (GetLocalMap<TKey, TResult>(other) is { } map)
                yield return map;
        }
    }

    private static IMap<TKey, TResult>? GetLocalMap<TKey, TResult>(IContainer container)
        where TKey : notnull
        where TResult : class
    {
        return container is IContainerLocalMapResolver resolver
               && resolver.TryResolveLocalMap(typeof(IMap<TKey, TResult>), out var map)
            ? map as IMap<TKey, TResult>
            : null;
    }
}

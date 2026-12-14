using System;
using System.Collections.Generic;

namespace FactoryGenerator;
#nullable enable
public interface ILifetimeScope : IDisposable
{
    T Resolve<T>();
    object Resolve(Type type);

    bool TryResolve(Type type, out object? resolved);


    bool TryResolve<T>(out T? resolved);

    bool IsRegistered(Type type);
    bool IsRegistered<T>();
    bool GetBoolean(string key);
    IEnumerable<(string Key, bool Value)> GetBooleans();
    ILifetimeScope BeginLifetimeScope();
}

public interface IContainer : ILifetimeScope
{
    IContainer? Base { get; }
    IContainer? Inheritor { get; set; }
}

public interface IContainerScopeFactory
{
    ILifetimeScope BeginLifetimeScope(IContainer? baseContainer);
}

public interface IContainerRegistrationMetadata
{
    string AssemblyName { get; }
}

public interface IContainerCacheInvalidator
{
    void InvalidateCollectionCaches();
}

public interface IContainerLocalCollectionResolver
{
    bool TryResolveLocalCollection(Type type, out object? resolved);
}

/// <summary>
/// Resolves a generated container's own <see cref="IMap{TKey,TResult}"/> without delegating to the
/// rest of its chain. Used by <see cref="MapChain"/> to fall back across chained containers.
/// </summary>
public interface IContainerLocalMapResolver
{
    bool TryResolveLocalMap(Type type, out object? resolved);
}

public interface IServiceProviderBackedContainer
{
}
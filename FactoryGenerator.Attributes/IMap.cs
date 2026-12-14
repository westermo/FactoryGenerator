#nullable enable
namespace FactoryGenerator;

/// <summary>
/// Maps a key type to a registered service type without runtime type dictionaries.
/// </summary>
public interface IMap<in TKey, out TResult>
    where TKey : notnull
    where TResult : class
{
    TResult Get(TKey key);
    TResult? GetOrDefault(TKey key);
    TResult Get<T>() where T : TKey;
    TResult? GetOrDefault<T>() where T : TKey;
}

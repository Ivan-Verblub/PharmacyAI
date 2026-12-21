using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DataAPI.Infrastructure;

/// <summary>
/// Кэш ответов API с групповой инвалидацией по типу сущности
/// (products, flows, ...). Заменяет кэш, ранее входивший в RavenDbService.
/// </summary>
public interface IDataCache
{
    bool TryGet<T>(string key, out T? value);
    void Set<T>(string key, T value, string entity);
    void Invalidate(params string[] entities);
}

public sealed class DataCache : IDataCache, IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _keysByEntity = new();
    private readonly TimeSpan _duration;

    public DataCache(IOptions<PostgresOptions> options)
    {
        var seconds = options.Value.CacheDurationSeconds;
        _duration = TimeSpan.FromSeconds(seconds > 0 ? seconds : 300);
    }

    public bool TryGet<T>(string key, out T? value)
    {
        if (_cache.TryGetValue(key, out var cached) && cached is CacheEntry entry)
        {
            if (entry.Value is T typed)
            {
                value = typed;
                return true;
            }

            if (entry.Value is null && default(T) is null)
            {
                value = default;
                return true;
            }
        }

        value = default;
        return false;
    }

    public void Set<T>(string key, T value, string entity)
    {
        _cache.Set(key, new CacheEntry(value), _duration);

        _keysByEntity
            .GetOrAdd(entity, _ => new ConcurrentDictionary<string, byte>())
            .TryAdd(key, 0);
    }

    public void Invalidate(params string[] entities)
    {
        foreach (var entity in entities)
        {
            if (_keysByEntity.TryRemove(entity, out var keys))
            {
                foreach (var key in keys.Keys)
                {
                    _cache.Remove(key);
                }
            }
        }
    }

    public void Dispose() => _cache.Dispose();

    /// <summary>
    /// Обёртка позволяет кэшировать null (например, «не найдено» для GetById).
    /// </summary>
    private sealed record CacheEntry(object? Value);
}

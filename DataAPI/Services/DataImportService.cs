using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace DataAPI.Services;

/// <summary>
/// Импорт справочников и регистров из файлов. Таблица полностью заменяется
/// содержимым файла в одной транзакции: если чтение файла или запись
/// завершились ошибкой, прежние данные остаются без изменений.
/// </summary>
public class DataImportService
{
    private readonly PharmacyDbContext _db;
    private readonly FileImportReader _reader;
    private readonly IDataCache _cache;

    public DataImportService(
        PharmacyDbContext db,
        FileImportReader reader,
        IDataCache cache)
    {
        _db = db;
        _reader = reader;
        _cache = cache;
    }

    public async Task<int> ImportAsync(
        string entityType,
        ImportSettings settings,
        CancellationToken cancellationToken = default)
    {
        // Сначала читаем файл, и только потом трогаем базу.
        var importedCount = entityType switch
        {
            "Product" => await ReplaceAllAsync(
                await _reader.ReadProductsAsync(settings, cancellationToken),
                CacheKeys.Products,
                cancellationToken),

            "Flow" => await ReplaceAllAsync(
                await _reader.ReadFlowsAsync(settings, cancellationToken),
                CacheKeys.Flows,
                cancellationToken),

            "Stock" => await ReplaceAllAsync(
                await _reader.ReadStocksAsync(settings, cancellationToken),
                CacheKeys.Stocks,
                cancellationToken),

            "Branch" => await ReplaceAllAsync(
                await _reader.ReadBranchesAsync(settings, cancellationToken),
                CacheKeys.Branches,
                cancellationToken,
                restoreDefaults: true),

            "Unit" => await ReplaceAllAsync(
                await _reader.ReadUnitsAsync(settings, cancellationToken),
                CacheKeys.Units,
                cancellationToken,
                restoreDefaults: true),

            _ => throw new NotSupportedException(
                $"Неизвестный тип импорта: {entityType}")
        };

        return importedCount;
    }

    private async Task<int> ReplaceAllAsync<T>(
        IReadOnlyCollection<T> source,
        string cacheEntity,
        CancellationToken cancellationToken,
        bool restoreDefaults = false)
        where T : class, IEntity
    {
        foreach (var item in source)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                item.Id = Guid.NewGuid().ToString();
            }
        }

        // При повторе идентификатора в файле побеждает последняя строка
        // (так же, как при перезаписи документа в RavenDB).
        var items = source
            .GroupBy(x => x.Id)
            .Select(g => g.Last())
            .ToList();

        var set = _db.Set<T>();

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        await set.ExecuteDeleteAsync(cancellationToken);

        _db.ChangeTracker.AutoDetectChangesEnabled = false;

        try
        {
            set.AddRange(items);
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _db.ChangeTracker.AutoDetectChangesEnabled = true;
            _db.ChangeTracker.Clear();
        }

        if (restoreDefaults)
        {
            // Филиал «Основной» и единица «шт.» обязательны для остальных данных.
            var connection = (NpgsqlConnection)_db.Database.GetDbConnection();
            var npgsqlTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();

            await DatabaseInitializer.SeedDefaultsAsync(connection, npgsqlTransaction, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        _cache.Invalidate(cacheEntity);

        if (cacheEntity == CacheKeys.Units)
        {
            _cache.Invalidate(CacheKeys.Products);
        }

        return items.Count;
    }
}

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
/// Заменяются только данные организации текущего пользователя (или задания планировщика).
/// </summary>
public class DataImportService
{
    private readonly PharmacyDbContext _db;
    private readonly FileImportReader _reader;
    private readonly IDataCache _cache;
    private readonly ITenantContext _tenant;

    public DataImportService(
        PharmacyDbContext db,
        FileImportReader reader,
        IDataCache cache,
        ITenantContext tenant)
    {
        _db = db;
        _reader = reader;
        _cache = cache;
        _tenant = tenant;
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

            "ProductGroup" => await ReplaceAllAsync(
                await _reader.ReadProductGroupsAsync(settings, cancellationToken),
                CacheKeys.ProductGroups,
                cancellationToken),

            "ProductCategory" => await ReplaceAllAsync(
                await _reader.ReadProductCategoriesAsync(settings, cancellationToken),
                CacheKeys.ProductCategories,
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
        where T : class, ITenantEntity
    {
        var organizationId = _tenant.RequireOrganizationId();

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

        // Глобальный фильтр ограничивает удаление организацией текущего пользователя;
        // условие продублировано явно для надёжности.
        await set.Where(x => x.OrganizationId == organizationId)
            .ExecuteDeleteAsync(cancellationToken);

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

            await DatabaseInitializer.SeedDefaultsAsync(connection, npgsqlTransaction, organizationId, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        _cache.Invalidate(cacheEntity);

        if (cacheEntity is CacheKeys.Units or CacheKeys.ProductGroups or CacheKeys.ProductCategories)
        {
            _cache.Invalidate(CacheKeys.Products);
        }

        return items.Count;
    }
}

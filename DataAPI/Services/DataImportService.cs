using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Models;
using DataAPI.Services.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace DataAPI.Services;

/// <summary>
/// Загрузка пакета обмена в базу. Все разделы пакета записываются в одной транзакции
/// в порядке зависимостей (единицы, филиалы, группы, категории, товары, поставщики, цены поставщиков, остатки, движения):
/// при любой ошибке прежние данные остаются без изменений.
/// <list type="bullet">
/// <item>Full — данные раздела организации полностью заменяются записями пакета;</item>
/// <item>Merge — записи с теми же Id заменяются, новые добавляются, остальные не трогаются; Id из delete удаляются;</item>
/// <item>Period — (только движения) заменяются движения за период from–to, при необходимости по филиалам.</item>
/// </list>
/// Разделы, которых нет в пакете, не изменяются. Затрагиваются только данные организации текущего контекста.
/// </summary>
public class DataImportService
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;
    private readonly ITenantContext _tenant;

    public DataImportService(
        PharmacyDbContext db,
        IDataCache cache,
        ITenantContext tenant)
    {
        _db = db;
        _cache = cache;
        _tenant = tenant;
    }

    public async Task<ImportResult> ImportAsync(
        ImportPackage package,
        ImportSettings settings,
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        var organizationId = _tenant.RequireOrganizationId();
        var result = new ImportResult { DryRun = dryRun, Source = package.Source };
        result.Files.AddRange(package.Files);

        var allowed = settings.Sections.Select(ImportSections.Resolve).OfType<string>().ToHashSet();
        var defaultMode = ImportModes.Normalize(package.Mode) ?? ImportModes.Normalize(settings.DefaultMode) ?? ImportModes.Full;
        var mapper = new ImportMapper();
        var plans = new List<SectionPlan>();

        foreach (var name in ImportSections.All)
        {
            if (!package.Sections.TryGetValue(name, out var section) || (!section.HasItems && section.Delete.Count == 0))
            {
                continue;
            }

            if (!allowed.Contains(name))
            {
                result.Warnings.Add($"Раздел «{ImportSections.Title(name)}» есть в файле, но отключён в настройках импорта — пропущен.");
                continue;
            }

            var mode = ImportModes.Normalize(section.Mode) ?? defaultMode;

            if (mode == ImportModes.Period && name != ImportSections.Flows)
            {
                // Для справочников и остатков «за период» не имеет смысла — обновляем записи.
                result.Warnings.Add($"Раздел «{ImportSections.Title(name)}»: режим Period применим только к движениям, использован режим Merge.");
                mode = ImportModes.Merge;
            }

            var plan = new SectionPlan(section, mode);

            if (mode == ImportModes.Period)
            {
                plan.From = mapper.PeriodDate(section, section.From, "from");
                plan.To = mapper.PeriodDate(section, section.To, "to");

                if (plan.From is null || plan.To is null)
                {
                    result.Errors.Add("Движения: для режима Period нужны даты from и to.");
                }
                else if (plan.From > plan.To)
                {
                    result.Errors.Add("Движения: дата from позже даты to.");
                }
            }

            plan.Items = name switch
            {
                ImportSections.Units => mapper.Units(section).Cast<ITenantEntity>().ToList(),
                ImportSections.Branches => mapper.Branches(section).Cast<ITenantEntity>().ToList(),
                ImportSections.ProductGroups => mapper.ProductGroups(section).Cast<ITenantEntity>().ToList(),
                ImportSections.ProductCategories => mapper.ProductCategories(section).Cast<ITenantEntity>().ToList(),
                ImportSections.Products => mapper.Products(section).Cast<ITenantEntity>().ToList(),
                ImportSections.Suppliers => mapper.Suppliers(section).Cast<ITenantEntity>().ToList(),
                ImportSections.SupplierPrices => mapper.SupplierPrices(section).Cast<ITenantEntity>().ToList(),
                ImportSections.Stocks => mapper.Stocks(section).Cast<ITenantEntity>().ToList(),
                ImportSections.Flows => mapper.Flows(section).Cast<ITenantEntity>().ToList(),
                _ => []
            };

            plans.Add(plan);
        }

        foreach (var section in package.Sections.Keys.Where(k => !ImportSections.All.Contains(k)))
        {
            result.Warnings.Add($"Неизвестный раздел «{section}» пропущен.");
        }

        result.Errors.AddRange(mapper.Errors);

        foreach (var plan in plans.Where(p => p.Mode == ImportModes.Period && p.From is not null && p.To is not null))
        {
            var outside = plan.Items.Cast<Flow>().Count(f => f.Date != DateTime.MinValue && (f.Date < plan.From || f.Date >= plan.To!.Value.Date.AddDays(1)));

            if (outside > 0)
            {
                result.Errors.Add($"Движения: {outside} записей вне периода {plan.From:dd.MM.yyyy}–{plan.To:dd.MM.yyyy}.");
            }
        }

        if (result.Errors.Count > 0)
        {
            throw new ImportFormatException(string.Join(Environment.NewLine, result.Errors));
        }

        foreach (var plan in plans)
        {
            PrepareIds(plan, result);
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        _db.ChangeTracker.AutoDetectChangesEnabled = false;

        try
        {
            foreach (var plan in plans)
            {
                result.Sections.Add(await WriteSectionAsync(plan, organizationId, cancellationToken));
            }
        }
        finally
        {
            _db.ChangeTracker.AutoDetectChangesEnabled = true;
            _db.ChangeTracker.Clear();
        }

        if (plans.Any(p => p.Section.Name is ImportSections.Units or ImportSections.Branches))
        {
            // Филиал «Основной» и единица «шт.» обязательны для остальных данных.
            var connection = (NpgsqlConnection)_db.Database.GetDbConnection();
            var npgsqlTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();

            await DatabaseInitializer.SeedDefaultsAsync(connection, npgsqlTransaction, organizationId, cancellationToken);
        }

        await CheckReferencesAsync(plans, result, cancellationToken);

        if (dryRun)
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        else
        {
            await transaction.CommitAsync(cancellationToken);
            InvalidateCache(plans);
        }

        result.Success = true;
        return result;
    }

    private static void PrepareIds(SectionPlan plan, ImportResult result)
    {
        foreach (var item in plan.Items.Where(i => string.IsNullOrWhiteSpace(i.Id)))
        {
            item.Id = Guid.NewGuid().ToString();
        }

        // При повторе Id в файле побеждает последняя запись.
        var distinct = plan.Items.GroupBy(x => x.Id).Select(g => g.Last()).ToList();
        var duplicates = plan.Items.Count - distinct.Count;

        if (duplicates > 0)
        {
            result.Warnings.Add($"{ImportSections.Title(plan.Section.Name)}: повторяющихся Id — {duplicates}, использованы последние записи.");
        }

        plan.Received = plan.Items.Count;
        plan.Items = distinct;
    }

    private async Task<ImportSectionResult> WriteSectionAsync(SectionPlan plan, Guid organizationId, CancellationToken cancellationToken)
    {
        var result = new ImportSectionResult
        {
            Section = plan.Section.Name,
            Title = ImportSections.Title(plan.Section.Name),
            Mode = plan.Mode,
            Received = plan.Received,
            Period = plan.Mode == ImportModes.Period
                ? $"{plan.From:dd.MM.yyyy}–{plan.To:dd.MM.yyyy}" + (plan.Section.BranchIds.Count > 0 ? $", филиалы: {string.Join(", ", plan.Section.BranchIds)}" : string.Empty)
                : null
        };

        result.Deleted = plan.Section.Name switch
        {
            ImportSections.Units => await WriteAsync(_db.Units, plan, organizationId, cancellationToken),
            ImportSections.Branches => await WriteAsync(_db.Branches, plan, organizationId, cancellationToken),
            ImportSections.ProductGroups => await WriteGroupsAsync(plan, organizationId, cancellationToken),
            ImportSections.ProductCategories => await WriteAsync(_db.ProductCategories, plan, organizationId, cancellationToken),
            ImportSections.Products => await WriteAsync(_db.Products, plan, organizationId, cancellationToken),
            ImportSections.Suppliers => await WriteAsync(_db.Suppliers, plan, organizationId, cancellationToken),
            ImportSections.SupplierPrices => await WriteSupplierPricesAsync(plan, organizationId, cancellationToken),
            ImportSections.Stocks => await WriteAsync(_db.Stocks, plan, organizationId, cancellationToken),
            ImportSections.Flows => await WriteFlowsAsync(plan, organizationId, cancellationToken),
            _ => 0
        };

        result.Written = plan.Items.Count;
        return result;
    }

    private async Task<int> WriteGroupsAsync(SectionPlan plan, Guid organizationId, CancellationToken cancellationToken)
    {
        var groups = plan.Items.Cast<ProductGroup>().ToList();
        var ids = groups.Select(g => g.Id).ToHashSet();

        if (plan.Mode == ImportModes.Merge)
        {
            var deleted = plan.Section.Delete.ToHashSet();
            var existing = await _db.ProductGroups.AsNoTracking()
                .Where(g => g.OrganizationId == organizationId)
                .Select(g => g.Id)
                .ToListAsync(cancellationToken);

            ids.UnionWith(existing.Where(id => !deleted.Contains(id)));
        }

        // Ссылка на отсутствующую или на саму себя группу — группа верхнего уровня.
        foreach (var group in groups.Where(g => g.ParentId is not null && (g.ParentId == g.Id || !ids.Contains(g.ParentId))))
        {
            group.ParentId = null;
        }

        return await WriteAsync(_db.ProductGroups, plan, organizationId, cancellationToken);
    }

    /// <summary>
    /// Прайс-листы: в режиме Full заменяются цены только тех поставщиков, которые есть в файле,
    /// — прайс одного поставщика не удаляет цены остальных.
    /// </summary>
    private async Task<int> WriteSupplierPricesAsync(SectionPlan plan, Guid organizationId, CancellationToken cancellationToken)
    {
        if (plan.Mode != ImportModes.Full)
        {
            return await WriteAsync(_db.SupplierPrices, plan, organizationId, cancellationToken);
        }

        var suppliers = plan.Items.Cast<SupplierPrice>().Select(x => x.SupplierId).Distinct().ToList();

        var deleted = await _db.SupplierPrices
            .Where(x => x.OrganizationId == organizationId && suppliers.Contains(x.SupplierId))
            .ExecuteDeleteAsync(cancellationToken);

        await InsertAsync(_db.SupplierPrices, plan.Items.Cast<SupplierPrice>(), cancellationToken);
        return deleted;
    }

    private async Task<int> WriteFlowsAsync(SectionPlan plan, Guid organizationId, CancellationToken cancellationToken)
    {
        if (plan.Mode != ImportModes.Period)
        {
            return await WriteAsync(_db.Flows, plan, organizationId, cancellationToken);
        }

        var from = plan.From!.Value.Date;
        var to = plan.To!.Value.Date.AddDays(1);
        var branches = plan.Section.BranchIds;
        var query = _db.Flows.Where(f => f.OrganizationId == organizationId && f.Date >= from && f.Date < to);

        if (branches.Count > 0)
        {
            query = query.Where(f => branches.Contains(f.BranchId));
        }

        var deleted = await query.ExecuteDeleteAsync(cancellationToken);

        // Записи с теми же Id вне периода заменяются, чтобы не нарушить уникальность.
        var ids = plan.Items.Select(i => i.Id).ToList();
        deleted += await _db.Flows.Where(f => f.OrganizationId == organizationId && ids.Contains(f.Id))
            .ExecuteDeleteAsync(cancellationToken);

        await InsertAsync(_db.Flows, plan.Items.Cast<Flow>(), cancellationToken);
        return deleted;
    }

    private async Task<int> WriteAsync<T>(DbSet<T> set, SectionPlan plan, Guid organizationId, CancellationToken cancellationToken)
        where T : class, ITenantEntity
    {
        int deleted;

        if (plan.Mode == ImportModes.Full)
        {
            // Глобальный фильтр ограничивает удаление организацией; условие продублировано явно.
            deleted = await set.Where(x => x.OrganizationId == organizationId).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            var ids = plan.Items.Select(i => i.Id).Concat(plan.Section.Delete).Distinct().ToList();
            var removed = plan.Section.Delete.ToList();

            deleted = await set.Where(x => x.OrganizationId == organizationId && removed.Contains(x.Id))
                .ExecuteDeleteAsync(cancellationToken);

            await set.Where(x => x.OrganizationId == organizationId && ids.Contains(x.Id))
                .ExecuteDeleteAsync(cancellationToken);
        }

        await InsertAsync(set, plan.Items.Cast<T>(), cancellationToken);
        return deleted;
    }

    private async Task InsertAsync<T>(DbSet<T> set, IEnumerable<T> items, CancellationToken cancellationToken)
        where T : class
    {
        foreach (var chunk in items.Chunk(5000))
        {
            set.AddRange(chunk);
            await _db.SaveChangesAsync(cancellationToken);
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>Предупреждения о ссылках на отсутствующие записи (после записи, внутри транзакции).</summary>
    private async Task CheckReferencesAsync(List<SectionPlan> plans, ImportResult result, CancellationToken cancellationToken)
    {
        var touched = plans.Select(p => p.Section.Name).ToHashSet();

        async Task Warn(bool relevant, Func<Task<int>> count, string message)
        {
            if (!relevant)
            {
                return;
            }

            var value = await count();

            if (value > 0)
            {
                result.Warnings.Add($"{message}: {value}.");
            }
        }

        var products = touched.Overlaps([ImportSections.Products, ImportSections.Units, ImportSections.ProductGroups, ImportSections.ProductCategories]);
        var registers = touched.Overlaps([ImportSections.Products, ImportSections.Branches, ImportSections.Stocks, ImportSections.Flows]);

        await Warn(products, () => _db.Products.CountAsync(p => !_db.Units.Any(u => u.Id == p.UnitId), cancellationToken),
            "Товары с несуществующей единицей измерения");
        await Warn(products, () => _db.Products.CountAsync(p => p.GroupId != null && !_db.ProductGroups.Any(g => g.Id == p.GroupId), cancellationToken),
            "Товары с несуществующей группой");
        await Warn(products, () => _db.Products.CountAsync(p => p.CategoryId != null && !_db.ProductCategories.Any(c => c.Id == p.CategoryId), cancellationToken),
            "Товары с несуществующей категорией");
        var prices = touched.Overlaps([ImportSections.Products, ImportSections.Suppliers, ImportSections.SupplierPrices]);

        await Warn(prices, () => _db.SupplierPrices.CountAsync(x => !_db.Products.Any(p => p.Id == x.ProductId), cancellationToken),
            "Цены поставщиков на несуществующие товары");
        await Warn(prices, () => _db.SupplierPrices.CountAsync(x => !_db.Suppliers.Any(s => s.Id == x.SupplierId), cancellationToken),
            "Цены несуществующих поставщиков");
        await Warn(registers, () => _db.Stocks.CountAsync(s => !_db.Products.Any(p => p.Id == s.ProductId), cancellationToken),
            "Остатки по несуществующим товарам");
        await Warn(registers, () => _db.Stocks.CountAsync(s => !_db.Branches.Any(b => b.Id == s.BranchId), cancellationToken),
            "Остатки по несуществующим филиалам");
        await Warn(registers, () => _db.Flows.CountAsync(f => !_db.Products.Any(p => p.Id == f.ProductId), cancellationToken),
            "Движения по несуществующим товарам");
        await Warn(registers, () => _db.Flows.CountAsync(f => !_db.Branches.Any(b => b.Id == f.BranchId), cancellationToken),
            "Движения по несуществующим филиалам");
    }

    private void InvalidateCache(List<SectionPlan> plans)
    {
        var keys = plans.Select(p => ImportSections.CacheKey(p.Section.Name)).ToHashSet();

        if (keys.Overlaps([CacheKeys.Units, CacheKeys.ProductGroups, CacheKeys.ProductCategories]))
        {
            keys.Add(CacheKeys.Products);
        }

        _cache.Invalidate([.. keys]);
    }

    private sealed class SectionPlan
    {
        public SectionPlan(ImportSection section, string mode)
        {
            Section = section;
            Mode = mode;
        }

        public ImportSection Section { get; }
        public string Mode { get; }
        public DateTime? From { get; set; }
        public DateTime? To { get; set; }
        public int Received { get; set; }
        public List<ITenantEntity> Items { get; set; } = [];
    }
}

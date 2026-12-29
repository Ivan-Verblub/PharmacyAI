using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

/// <summary>
/// Данные печатных форм закупок: заказ поставщику, сводная ведомость и анализ закупок
/// (выбор поставщика, лучшая цена, переплата, минимальная сумма заказа).
/// </summary>
public class PurchaseReportService
{
    private readonly PharmacyDbContext _db;
    private readonly ITenantContext _tenant;
    private readonly OrganizationSettingsStore _settingsStore;
    private readonly SupplierSelectionService _selection;

    public PurchaseReportService(
        PharmacyDbContext db,
        ITenantContext tenant,
        OrganizationSettingsStore settingsStore,
        SupplierSelectionService selection)
    {
        _db = db;
        _tenant = tenant;
        _settingsStore = settingsStore;
        _selection = selection;
    }

    public async Task<PurchaseReport> BuildAsync(PurchaseReportRequest request, CancellationToken cancellationToken = default)
    {
        var query = _db.Recommendations.AsNoTracking().Where(x => x.Quantity > 0);

        if (!string.IsNullOrWhiteSpace(request.BranchId))
        {
            query = query.Where(x => x.BranchId == request.BranchId);
        }

        if (request.SupplierId == "none")
        {
            query = query.Where(x => x.SupplierId == null);
        }
        else if (!string.IsNullOrWhiteSpace(request.SupplierId))
        {
            query = query.Where(x => x.SupplierId == request.SupplierId);
        }
        else if (!request.IncludeUnassigned)
        {
            query = query.Where(x => x.SupplierId != null);
        }

        var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(request.GroupId))
        {
            var groupIds = ProductGroupTree.WithDescendants(groups, request.GroupId).ToList();
            query = query.Where(r => _db.Products.Any(p => p.Id == r.ProductId && p.GroupId != null && groupIds.Contains(p.GroupId)));
        }

        var recommendations = await query.ToListAsync(cancellationToken);
        var productIds = recommendations.Select(x => x.ProductId).Distinct().ToList();

        var products = await _db.Products.AsNoTracking()
            .Where(x => productIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var units = await _db.Units.AsNoTracking().ToDictionaryAsync(x => x.Id, cancellationToken);
        var branches = await _db.Branches.AsNoTracking().ToDictionaryAsync(x => x.Id, cancellationToken);
        var suppliers = await _db.Suppliers.AsNoTracking().ToDictionaryAsync(x => x.Id, cancellationToken);
        var groupPaths = ProductGroupTree.Flatten(groups).ToDictionary(x => x.Id, x => x.Path);

        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var catalog = await _selection.LoadCatalogAsync(settings.Suppliers, null, productIds, cancellationToken);

        var organization = _tenant.OrganizationId is { } orgId
            ? await _db.Organizations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == orgId, cancellationToken)
            : null;

        var report = new PurchaseReport
        {
            OrganizationName = organization?.Name ?? string.Empty,
            OrganizationInn = organization?.Inn ?? string.Empty,
            OrganizationKpp = organization?.Kpp ?? string.Empty,
            PurchaseFrom = recommendations.Min(x => x.PurchaseFrom),
            PurchaseTo = recommendations.Max(x => x.PurchaseTo),
            Algorithm = settings.Suppliers.Algorithm,
            AlgorithmTitle = SupplierAlgorithms.Title(settings.Suppliers.Algorithm)
        };

        foreach (var r in recommendations)
        {
            products.TryGetValue(r.ProductId, out var product);
            branches.TryGetValue(r.BranchId, out var branch);
            Supplier? supplier = r.SupplierId is not null && suppliers.TryGetValue(r.SupplierId, out var s) ? s : null;

            // Сравнение с текущими предложениями: лучшая цена и код товара у поставщика.
            var offers = _selection.BuildOffers(catalog, r.ProductId, r.BranchId, r.Quantity);
            var best = offers.Where(x => x.Eligible).OrderBy(x => x.Price).FirstOrDefault();
            var current = offers.FirstOrDefault(x => x.SupplierId == r.SupplierId);
            var bestPrice = best?.Price ?? r.BestPrice;
            var orderQuantity = r.SupplierQuantity > 0 ? r.SupplierQuantity : r.Quantity;

            var unitId = product?.UnitId;
            var unitName = unitId is not null && units.TryGetValue(unitId, out var unit)
                ? (string.IsNullOrWhiteSpace(unit.ShortName) ? unit.Name : unit.ShortName)
                : "шт.";

            var overpay = r.SupplierPrice is { } price && bestPrice is { } bp && price > bp
                ? Math.Round((price - bp) * orderQuantity, 2)
                : 0m;

            report.Lines.Add(new PurchaseReportLine
            {
                RecommendationId = r.Id,
                ProductId = r.ProductId,
                ProductName = product?.Name ?? r.ProductId,
                GroupPath = product?.GroupId is not null ? groupPaths.GetValueOrDefault(product.GroupId, string.Empty) : string.Empty,
                UnitName = unitName,
                BranchId = r.BranchId,
                BranchName = branch?.Name ?? r.BranchId,
                SupplierId = r.SupplierId,
                SupplierName = supplier?.Name ?? (r.SupplierId is null ? string.Empty : r.SupplierId),
                SupplierProductCode = current?.SupplierProductCode ?? string.Empty,
                Quantity = r.Quantity,
                OrderQuantity = orderQuantity,
                Price = r.SupplierPrice,
                Amount = r.SupplierAmount ?? 0,
                BestPrice = bestPrice,
                BestSupplierName = best?.SupplierName ?? string.Empty,
                Overpay = overpay,
                OffersCount = offers.Count,
                DeliveryDays = current?.DeliveryDays ?? supplier?.DeliveryDays,
                Selection = r.SupplierSelection,
                SelectionReason = r.SupplierReason,
                Reason = r.Reason
            });
        }

        report.Lines = report.Lines
            .OrderBy(x => x.SupplierId is null)
            .ThenBy(x => x.SupplierName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.BranchName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.ProductName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        report.Suppliers = report.Lines
            .GroupBy(x => x.SupplierId ?? string.Empty)
            .Select(g =>
            {
                Supplier? supplier = g.Key.Length > 0 && suppliers.TryGetValue(g.Key, out var s) ? s : null;

                return new PurchaseReportSupplier
                {
                    SupplierId = g.Key.Length > 0 ? g.Key : null,
                    SupplierName = supplier?.Name ?? (g.Key.Length > 0 ? g.Key : "Без поставщика"),
                    Inn = supplier?.Inn ?? string.Empty,
                    Kpp = supplier?.Kpp ?? string.Empty,
                    Phone = supplier?.Phone ?? string.Empty,
                    Email = supplier?.Email ?? string.Empty,
                    Address = supplier?.Address ?? string.Empty,
                    Priority = supplier?.Priority ?? 0,
                    MinOrderAmount = supplier?.MinOrderAmount ?? 0,
                    Positions = g.Count(),
                    Amount = g.Sum(x => x.Amount),
                    Overpay = g.Sum(x => x.Overpay)
                };
            })
            .OrderBy(x => x.SupplierId is null)
            .ThenByDescending(x => x.Amount)
            .ToList();

        report.Branches = report.Lines
            .GroupBy(x => x.BranchId)
            .Select(g => new PurchaseReportBranch
            {
                BranchId = g.Key,
                BranchName = g.First().BranchName,
                Address = branches.TryGetValue(g.Key, out var b) ? b.Address : string.Empty,
                Positions = g.Count(),
                Amount = g.Sum(x => x.Amount)
            })
            .OrderBy(x => x.BranchName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        report.TotalAmount = report.Lines.Sum(x => x.Amount);
        report.TotalOverpay = report.Lines.Sum(x => x.Overpay);
        report.Unassigned = report.Lines.Count(x => x.SupplierId is null);

        return report;
    }
}

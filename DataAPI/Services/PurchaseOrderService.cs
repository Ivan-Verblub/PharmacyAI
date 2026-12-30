using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

/// <summary>
/// Заказы поставщикам: создание из рекомендаций и вручную, правка строк черновика,
/// смена статусов, приёмка. Номер заказа сквозной в пределах организации.
/// </summary>
public class PurchaseOrderService
{
    private readonly PharmacyDbContext _db;
    private readonly ITenantContext _tenant;

    public PurchaseOrderService(PharmacyDbContext db, ITenantContext tenant)
    {
        _db = db;
        _tenant = tenant;
    }

    /// <summary>
    /// Создаёт черновики заказов из рекомендаций: один заказ на пару «поставщик + филиал».
    /// Рекомендации без поставщика пропускаются, включённые в заказ помечаются номером заказа.
    /// </summary>
    public async Task<CreateOrdersResult> CreateFromRecommendationsAsync(
        CreateOrdersFromRecommendationsRequest request,
        CancellationToken cancellationToken = default)
    {
        var query = _db.Recommendations.AsQueryable();

        if (request.RecommendationIds.Count > 0)
        {
            var ids = request.RecommendationIds.ToList();
            query = query.Where(x => ids.Contains(x.Id));
        }

        if (!string.IsNullOrWhiteSpace(request.BranchId))
        {
            query = query.Where(x => x.BranchId == request.BranchId);
        }

        if (!string.IsNullOrWhiteSpace(request.SupplierId))
        {
            query = query.Where(x => x.SupplierId == request.SupplierId);
        }

        if (request.GroupId == "-")
        {
            var withoutGroup = _db.Products.Where(x => x.GroupId == null || x.GroupId == "").Select(x => x.Id);
            query = query.Where(x => withoutGroup.Contains(x.ProductId));
        }
        else if (!string.IsNullOrWhiteSpace(request.GroupId))
        {
            var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);
            var groupIds = ProductGroupTree.WithDescendants(groups, request.GroupId).ToList();
            var productIds = _db.Products.Where(x => x.GroupId != null && groupIds.Contains(x.GroupId)).Select(x => x.Id);
            query = query.Where(x => productIds.Contains(x.ProductId));
        }

        var recommendations = await query.ToListAsync(cancellationToken);
        var result = new CreateOrdersResult();

        // Ссылки на удалённые или отменённые заказы не мешают повторному заказу.
        var linkedOrderIds = recommendations
            .Where(x => x.PurchaseOrderId is not null)
            .Select(x => x.PurchaseOrderId!)
            .Distinct()
            .ToList();

        var activeLinked = await _db.PurchaseOrders.AsNoTracking()
            .Where(x => linkedOrderIds.Contains(x.Id) && x.Status != PurchaseOrderStatuses.Cancelled)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var activeLinkedSet = activeLinked.ToHashSet();

        var candidates = new List<Recommendation>();

        foreach (var recommendation in recommendations)
        {
            if (request.OnlyNotOrdered
                && recommendation.PurchaseOrderId is not null
                && activeLinkedSet.Contains(recommendation.PurchaseOrderId))
            {
                result.SkippedAlreadyOrdered++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(recommendation.SupplierId))
            {
                result.SkippedWithoutSupplier++;
                continue;
            }

            candidates.Add(recommendation);
        }

        if (candidates.Count == 0)
        {
            return result;
        }

        var supplierIds = candidates.Select(x => x.SupplierId!).Distinct().ToList();
        var suppliers = await _db.Suppliers.AsNoTracking()
            .Where(x => supplierIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var productIdsAll = candidates.Select(x => x.ProductId).Distinct().ToList();
        var prices = await _db.SupplierPrices.AsNoTracking()
            .Where(x => supplierIds.Contains(x.SupplierId) && productIdsAll.Contains(x.ProductId))
            .ToDictionaryAsync(x => (x.SupplierId, x.ProductId), cancellationToken);

        var today = DateTime.UtcNow.Date;
        var number = await NextNumberAsync(cancellationToken);
        var created = new List<PurchaseOrder>();

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        foreach (var group in candidates
                     .GroupBy(x => (SupplierId: x.SupplierId!, x.BranchId))
                     .OrderBy(x => suppliers.TryGetValue(x.Key.SupplierId, out var s) ? s.Name : x.Key.SupplierId)
                     .ThenBy(x => x.Key.BranchId))
        {
            suppliers.TryGetValue(group.Key.SupplierId, out var supplier);

            var order = new PurchaseOrder
            {
                Id = Guid.NewGuid().ToString(),
                Number = number++,
                Date = today,
                SupplierId = group.Key.SupplierId,
                BranchId = group.Key.BranchId,
                Status = PurchaseOrderStatuses.Draft,
                Comment = request.Comment ?? string.Empty,
                CreatedBy = _tenant.Login,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            var lineNumber = 1;
            var maxDelivery = supplier?.DeliveryDays ?? 0;

            foreach (var recommendation in group.OrderBy(x => x.ProductId))
            {
                prices.TryGetValue((group.Key.SupplierId, recommendation.ProductId), out var price);

                var quantity = recommendation.SupplierQuantity > 0 ? recommendation.SupplierQuantity : recommendation.Quantity;
                var unitPrice = recommendation.SupplierPrice ?? price?.Price ?? 0;

                if (quantity <= 0)
                {
                    continue;
                }

                maxDelivery = Math.Max(maxDelivery, price?.DeliveryDays ?? supplier?.DeliveryDays ?? 0);

                _db.PurchaseOrderLines.Add(new PurchaseOrderLine
                {
                    Id = Guid.NewGuid().ToString(),
                    OrderId = order.Id,
                    LineNumber = lineNumber++,
                    ProductId = recommendation.ProductId,
                    SupplierProductCode = price?.SupplierProductCode ?? string.Empty,
                    Quantity = quantity,
                    Price = unitPrice,
                    Amount = Math.Round(unitPrice * quantity, 2),
                    RecommendationId = recommendation.Id
                });

                order.Amount += Math.Round(unitPrice * quantity, 2);
                order.LinesCount++;

                recommendation.PurchaseOrderId = order.Id;
                recommendation.PurchaseOrderNumber = order.Number;
            }

            if (order.LinesCount == 0)
            {
                number--;
                continue;
            }

            order.ExpectedDate = today.AddDays(Math.Max(0, maxDelivery));
            order.History = [Event(PurchaseOrderStatuses.Draft, "Создан из рекомендаций")];

            _db.PurchaseOrders.Add(order);
            created.Add(order);
            result.Lines += order.LinesCount;
        }

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        result.Orders = await ListItemsAsync(created.Select(x => x.Id).ToList(), cancellationToken);
        return result;
    }

    public async Task<PurchaseOrder> CreateAsync(CreatePurchaseOrderRequest request, CancellationToken cancellationToken = default)
    {
        var supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.SupplierId, cancellationToken)
            ?? throw new PurchaseOrderException("Поставщик не найден.");

        var branchId = string.IsNullOrWhiteSpace(request.BranchId) ? Branch.DefaultId : request.BranchId;

        if (!await _db.Branches.AnyAsync(x => x.Id == branchId, cancellationToken) && branchId != Branch.DefaultId)
        {
            throw new PurchaseOrderException("Филиал не найден.");
        }

        var today = DateTime.UtcNow.Date;

        var order = new PurchaseOrder
        {
            Id = Guid.NewGuid().ToString(),
            Number = await NextNumberAsync(cancellationToken),
            Date = today,
            SupplierId = supplier.Id,
            BranchId = branchId,
            Status = PurchaseOrderStatuses.Draft,
            ExpectedDate = request.ExpectedDate?.Date ?? today.AddDays(Math.Max(0, supplier.DeliveryDays)),
            Comment = request.Comment ?? string.Empty,
            CreatedBy = _tenant.Login,
            History = [Event(PurchaseOrderStatuses.Draft, "Создан вручную")]
        };

        _db.PurchaseOrders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);
        return order;
    }

    /// <summary>Изменяет реквизиты заказа и (для черновика) строки.</summary>
    public async Task<PurchaseOrder> UpdateAsync(string id, UpdatePurchaseOrderRequest request, CancellationToken cancellationToken = default)
    {
        var order = await FindAsync(id, cancellationToken);

        if (order.Status is PurchaseOrderStatuses.Received or PurchaseOrderStatuses.Cancelled)
        {
            throw new PurchaseOrderException("Полученный или отменённый заказ изменить нельзя.");
        }

        order.ExpectedDate = request.ExpectedDate?.Date;
        order.Comment = request.Comment ?? string.Empty;

        if (request.Lines is not null)
        {
            if (order.Status != PurchaseOrderStatuses.Draft)
            {
                throw new PurchaseOrderException("Строки можно менять только в черновике. Верните заказ в черновик.");
            }

            await ReplaceLinesAsync(order, request.Lines, cancellationToken);
        }

        order.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return order;
    }

    private async Task ReplaceLinesAsync(PurchaseOrder order, List<PurchaseOrderLineInput> input, CancellationToken cancellationToken)
    {
        var existing = await _db.PurchaseOrderLines.Where(x => x.OrderId == order.Id).ToListAsync(cancellationToken);
        var productIds = input.Select(x => x.ProductId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();

        var knownProducts = await _db.Products.AsNoTracking()
            .Where(x => productIds.Contains(x.Id))
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var unknown = productIds.Except(knownProducts).ToList();

        if (unknown.Count > 0)
        {
            throw new PurchaseOrderException($"Товар не найден: {string.Join(", ", unknown)}.");
        }

        var prices = await _db.SupplierPrices.AsNoTracking()
            .Where(x => x.SupplierId == order.SupplierId && productIds.Contains(x.ProductId))
            .ToDictionaryAsync(x => x.ProductId, cancellationToken);

        var keep = new HashSet<string>();
        var lineNumber = 1;
        decimal amount = 0;

        foreach (var item in input.Where(x => !string.IsNullOrWhiteSpace(x.ProductId)))
        {
            if (item.Quantity <= 0)
            {
                continue;
            }

            prices.TryGetValue(item.ProductId, out var price);
            var unitPrice = Math.Max(0, item.Price ?? price?.Price ?? 0);

            var line = item.Id is not null ? existing.FirstOrDefault(x => x.Id == item.Id) : null;

            if (line is null)
            {
                line = new PurchaseOrderLine
                {
                    Id = Guid.NewGuid().ToString(),
                    OrderId = order.Id
                };

                _db.PurchaseOrderLines.Add(line);
            }

            if (line.ProductId != item.ProductId || string.IsNullOrEmpty(line.SupplierProductCode))
            {
                line.SupplierProductCode = price?.SupplierProductCode ?? string.Empty;
            }

            line.ProductId = item.ProductId;
            line.LineNumber = lineNumber++;
            line.Quantity = item.Quantity;
            line.Price = unitPrice;
            line.Amount = Math.Round(unitPrice * item.Quantity, 2);
            line.Comment = item.Comment ?? string.Empty;

            keep.Add(line.Id);
            amount += line.Amount;
        }

        var removed = existing.Where(x => !keep.Contains(x.Id)).ToList();

        if (removed.Count > 0)
        {
            _db.PurchaseOrderLines.RemoveRange(removed);
            await UnlinkRecommendationsAsync(removed.Select(x => x.RecommendationId), cancellationToken);
        }

        order.Amount = amount;
        order.LinesCount = keep.Count;
    }

    public async Task<PurchaseOrder> ChangeStatusAsync(string id, ChangeOrderStatusRequest request, CancellationToken cancellationToken = default)
    {
        var order = await FindAsync(id, cancellationToken);

        if (!PurchaseOrderStatuses.IsValid(request.Status))
        {
            throw new PurchaseOrderException("Неизвестный статус заказа.");
        }

        if (request.Status == PurchaseOrderStatuses.Received)
        {
            throw new PurchaseOrderException("Для приёмки используйте действие «Принять».");
        }

        if (order.Status == request.Status)
        {
            return order;
        }

        if (!PurchaseOrderStatuses.CanChange(order.Status, request.Status))
        {
            throw new PurchaseOrderException(
                $"Нельзя перевести заказ из статуса «{PurchaseOrderStatuses.Title(order.Status)}» в «{PurchaseOrderStatuses.Title(request.Status)}».");
        }

        if (request.Status == PurchaseOrderStatuses.Sent && order.LinesCount == 0)
        {
            throw new PurchaseOrderException("В заказе нет строк.");
        }

        if (request.ExpectedDate.HasValue)
        {
            order.ExpectedDate = request.ExpectedDate.Value.Date;
        }

        if (request.Status == PurchaseOrderStatuses.Sent && order.SentAt is null)
        {
            order.SentAt = DateTime.UtcNow;
            order.SentVia = PurchaseOrderChannels.Manual;
        }

        if (request.Status == PurchaseOrderStatuses.Cancelled)
        {
            var lines = await _db.PurchaseOrderLines.AsNoTracking().Where(x => x.OrderId == order.Id).ToListAsync(cancellationToken);
            await UnlinkRecommendationsAsync(lines.Select(x => x.RecommendationId), cancellationToken);
        }

        order.Status = request.Status;
        order.UpdatedAt = DateTime.UtcNow;
        order.History = [.. order.History, Event(request.Status, request.Comment)];

        await _db.SaveChangesAsync(cancellationToken);
        return order;
    }

    /// <summary>Отмечает заказ отправленным (после отправки по почте или ЭДО).</summary>
    public async Task MarkSentAsync(PurchaseOrder order, string channel, string sentTo, bool inTransit, string comment, CancellationToken cancellationToken)
    {
        order.SentAt = DateTime.UtcNow;
        order.SentVia = channel;
        order.SentTo = sentTo;

        var status = inTransit ? PurchaseOrderStatuses.InTransit : PurchaseOrderStatuses.Sent;

        if (order.Status is PurchaseOrderStatuses.Draft or PurchaseOrderStatuses.Sent or PurchaseOrderStatuses.InTransit)
        {
            order.Status = order.Status == PurchaseOrderStatuses.InTransit ? order.Status : status;
        }

        order.UpdatedAt = DateTime.UtcNow;
        order.History = [.. order.History, Event(order.Status, comment)];

        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Приёмка заказа: фактическое количество по строкам, при необходимости — приход в остатки.</summary>
    public async Task<PurchaseOrder> ReceiveAsync(string id, ReceiveOrderRequest request, CancellationToken cancellationToken = default)
    {
        var order = await FindAsync(id, cancellationToken);

        if (!PurchaseOrderStatuses.CanChange(order.Status, PurchaseOrderStatuses.Received))
        {
            throw new PurchaseOrderException(
                $"Принять можно только отправленный заказ или заказ в пути (сейчас — «{PurchaseOrderStatuses.Title(order.Status)}»).");
        }

        var lines = await _db.PurchaseOrderLines.Where(x => x.OrderId == order.Id).ToListAsync(cancellationToken);
        var received = request.Lines.ToDictionary(x => x.LineId, x => Math.Max(0, x.ReceivedQuantity));

        foreach (var line in lines)
        {
            line.ReceivedQuantity = request.Lines.Count == 0
                ? line.Quantity
                : received.GetValueOrDefault(line.Id, 0);
        }

        if (request.AddToStock)
        {
            var productIds = lines.Select(x => x.ProductId).Distinct().ToList();
            var stocks = await _db.Stocks
                .Where(x => x.BranchId == order.BranchId && productIds.Contains(x.ProductId))
                .ToListAsync(cancellationToken);

            foreach (var line in lines.Where(x => x.ReceivedQuantity > 0))
            {
                var stock = stocks.FirstOrDefault(x => x.ProductId == line.ProductId);

                if (stock is null)
                {
                    stock = new Stock
                    {
                        Id = Guid.NewGuid().ToString(),
                        ProductId = line.ProductId,
                        BranchId = order.BranchId
                    };

                    _db.Stocks.Add(stock);
                    stocks.Add(stock);
                }

                stock.Quantity += line.ReceivedQuantity;
            }
        }

        var ordered = lines.Sum(x => x.Quantity);
        var accepted = lines.Sum(x => x.ReceivedQuantity);
        var comment = accepted >= ordered
            ? "Принят полностью"
            : $"Принят частично: {accepted} из {ordered}";

        if (request.AddToStock)
        {
            comment += ", добавлен в остатки";
        }

        if (!string.IsNullOrWhiteSpace(request.Comment))
        {
            comment += ". " + request.Comment.Trim();
        }

        order.Status = PurchaseOrderStatuses.Received;
        order.ReceivedAt = (request.ReceivedAt ?? DateTime.UtcNow);
        order.UpdatedAt = DateTime.UtcNow;
        order.History = [.. order.History, Event(PurchaseOrderStatuses.Received, comment)];

        await _db.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var order = await FindAsync(id, cancellationToken);

        if (order.Status is not (PurchaseOrderStatuses.Draft or PurchaseOrderStatuses.Cancelled))
        {
            throw new PurchaseOrderException("Удалить можно только черновик или отменённый заказ.");
        }

        var lines = await _db.PurchaseOrderLines.Where(x => x.OrderId == order.Id).ToListAsync(cancellationToken);
        await UnlinkRecommendationsAsync(lines.Select(x => x.RecommendationId), cancellationToken);

        _db.PurchaseOrderLines.RemoveRange(lines);
        _db.PurchaseOrders.Remove(order);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<PurchaseOrder> FindAsync(string id, CancellationToken cancellationToken = default) =>
        await _db.PurchaseOrders.FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
        ?? throw new PurchaseOrderNotFoundException();

    /// <summary>Заказ с реквизитами и строками.</summary>
    public async Task<PurchaseOrderDetails?> GetDetailsAsync(string id, CancellationToken cancellationToken = default)
    {
        var order = await _db.PurchaseOrders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (order is null)
        {
            return null;
        }

        var supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == order.SupplierId, cancellationToken);
        var branch = await _db.Branches.AsNoTracking().FirstOrDefaultAsync(x => x.Id == order.BranchId, cancellationToken);
        var lines = await _db.PurchaseOrderLines.AsNoTracking()
            .Where(x => x.OrderId == order.Id)
            .OrderBy(x => x.LineNumber)
            .ToListAsync(cancellationToken);

        var productIds = lines.Select(x => x.ProductId).Distinct().ToList();
        var products = await _db.Products.AsNoTracking().Where(x => productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var units = await _db.Units.AsNoTracking().ToDictionaryAsync(x => x.Id, cancellationToken);
        var prices = await _db.SupplierPrices.AsNoTracking()
            .Where(x => x.SupplierId == order.SupplierId && productIds.Contains(x.ProductId))
            .ToDictionaryAsync(x => x.ProductId, cancellationToken);

        string UnitName(string? unitId, string fallback) =>
            unitId is not null && units.TryGetValue(unitId, out var unit)
                ? (string.IsNullOrWhiteSpace(unit.ShortName) ? unit.Name : unit.ShortName)
                : fallback;

        return new PurchaseOrderDetails
        {
            Order = order,
            SupplierName = supplier?.Name ?? order.SupplierId,
            SupplierEmail = supplier?.Email ?? string.Empty,
            SupplierGln = supplier?.Gln ?? string.Empty,
            SupplierChannel = string.IsNullOrWhiteSpace(supplier?.OrderChannel) ? PurchaseOrderChannels.Email : supplier!.OrderChannel,
            SupplierMinOrderAmount = supplier?.MinOrderAmount ?? 0,
            BranchName = branch?.Name ?? order.BranchId,
            BranchAddress = branch?.Address ?? string.Empty,
            BranchGln = branch?.Gln ?? string.Empty,
            Lines = lines.Select(line =>
            {
                products.TryGetValue(line.ProductId, out var product);
                prices.TryGetValue(line.ProductId, out var price);
                var unit = UnitName(product?.UnitId, "шт.");

                return new PurchaseOrderLineView
                {
                    Id = line.Id,
                    LineNumber = line.LineNumber,
                    ProductId = line.ProductId,
                    ProductName = product?.Name ?? line.ProductId,
                    UnitName = unit,
                    PurchaseUnitName = UnitName(product?.PurchaseUnitId, unit),
                    PurchaseUnitRatio = Math.Max(1, product?.PurchaseUnitRatio ?? 1),
                    SupplierProductCode = line.SupplierProductCode,
                    Quantity = line.Quantity,
                    ReceivedQuantity = line.ReceivedQuantity,
                    Price = line.Price,
                    Amount = line.Amount,
                    RecommendationId = line.RecommendationId,
                    Comment = line.Comment,
                    SupplierMinQuantity = price?.MinQuantity ?? 0,
                    SupplierMultiplicity = Math.Max(1, price?.Multiplicity ?? 1)
                };
            }).ToList()
        };
    }

    /// <summary>Строки списка для указанных заказов (с наименованиями).</summary>
    public async Task<List<PurchaseOrderListItem>> ListItemsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        var orders = await _db.PurchaseOrders.AsNoTracking().Where(x => ids.Contains(x.Id)).OrderBy(x => x.Number).ToListAsync(cancellationToken);
        return await ToListItemsAsync(orders, cancellationToken);
    }

    public async Task<List<PurchaseOrderListItem>> ToListItemsAsync(IReadOnlyCollection<PurchaseOrder> orders, CancellationToken cancellationToken)
    {
        var supplierIds = orders.Select(x => x.SupplierId).Distinct().ToList();
        var branchIds = orders.Select(x => x.BranchId).Distinct().ToList();

        var suppliers = await _db.Suppliers.AsNoTracking().Where(x => supplierIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        var branches = await _db.Branches.AsNoTracking().Where(x => branchIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        var today = DateTime.UtcNow.Date;

        return orders.Select(x => new PurchaseOrderListItem
        {
            Id = x.Id,
            Number = x.Number,
            DisplayNumber = x.DisplayNumber,
            Date = x.Date,
            SupplierId = x.SupplierId,
            SupplierName = suppliers.GetValueOrDefault(x.SupplierId, x.SupplierId),
            BranchId = x.BranchId,
            BranchName = branches.GetValueOrDefault(x.BranchId, x.BranchId),
            Status = x.Status,
            ExpectedDate = x.ExpectedDate,
            SentAt = x.SentAt,
            SentVia = x.SentVia,
            ReceivedAt = x.ReceivedAt,
            Amount = x.Amount,
            LinesCount = x.LinesCount,
            Comment = x.Comment,
            Overdue = x.IsOpen && x.ExpectedDate.HasValue && x.ExpectedDate.Value.Date < today
        }).ToList();
    }

    private async Task UnlinkRecommendationsAsync(IEnumerable<string?> recommendationIds, CancellationToken cancellationToken)
    {
        var ids = recommendationIds.Where(x => x is not null).Select(x => x!).Distinct().ToList();

        if (ids.Count == 0)
        {
            return;
        }

        var linked = await _db.Recommendations.Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken);

        foreach (var recommendation in linked)
        {
            recommendation.PurchaseOrderId = null;
            recommendation.PurchaseOrderNumber = null;
        }
    }

    private async Task<int> NextNumberAsync(CancellationToken cancellationToken) =>
        (await _db.PurchaseOrders.Select(x => (int?)x.Number).MaxAsync(cancellationToken) ?? 0) + 1;

    private PurchaseOrderEvent Event(string status, string? comment) => new()
    {
        Date = DateTime.UtcNow,
        Status = status,
        User = _tenant.Login,
        Comment = comment?.Trim() ?? string.Empty
    };
}

public class PurchaseOrderException(string message) : Exception(message);

public class PurchaseOrderNotFoundException() : Exception("Заказ не найден.");

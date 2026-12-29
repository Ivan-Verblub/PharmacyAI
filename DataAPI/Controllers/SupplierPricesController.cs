using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

/// <summary>Цены поставщиков и закреплённые за товарами поставщики.</summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public class SupplierPricesController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;
    private readonly OrganizationSettingsStore _settingsStore;
    private readonly SupplierSelectionService _selection;

    public SupplierPricesController(
        PharmacyDbContext db,
        IDataCache cache,
        OrganizationSettingsStore settingsStore,
        SupplierSelectionService selection)
    {
        _db = db;
        _cache = cache;
        _settingsStore = settingsStore;
        _selection = selection;
    }

    /// <param name="status">active — действующие сегодня, expired — истёкшие, future — будущие.</param>
    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<SupplierPrice>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        [FromQuery] string? supplierId = null,
        [FromQuery] string? productId = null,
        [FromQuery] string? status = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var today = DateTime.UtcNow.Date;
        var query = _db.SupplierPrices.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(supplierId))
        {
            query = query.Where(x => x.SupplierId == supplierId);
        }

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query = query.Where(x => x.ProductId == productId);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = QueryHelpers.ContainsPattern(search);
            query = query.Where(x => EF.Functions.ILike(x.SupplierProductCode, pattern)
                                     || _db.Products.Any(p => p.Id == x.ProductId && EF.Functions.ILike(p.Name, pattern)));
        }

        query = status switch
        {
            "active" => query.Where(x => (x.ValidFrom == null || x.ValidFrom <= today) && (x.ValidTo == null || x.ValidTo >= today)),
            "expired" => query.Where(x => x.ValidTo != null && x.ValidTo < today),
            "future" => query.Where(x => x.ValidFrom != null && x.ValidFrom > today),
            _ => query
        };

        IOrderedQueryable<SupplierPrice> ordered = sortBy switch
        {
            nameof(SupplierPrice.SupplierId) => sortDescending ? query.OrderByDescending(x => x.SupplierId) : query.OrderBy(x => x.SupplierId),
            nameof(SupplierPrice.Price) => sortDescending ? query.OrderByDescending(x => x.Price) : query.OrderBy(x => x.Price),
            nameof(SupplierPrice.ValidTo) => sortDescending ? query.OrderByDescending(x => x.ValidTo) : query.OrderBy(x => x.ValidTo),
            nameof(SupplierPrice.UpdatedAt) => sortDescending ? query.OrderByDescending(x => x.UpdatedAt) : query.OrderBy(x => x.UpdatedAt),
            nameof(SupplierPrice.DeliveryDays) => sortDescending ? query.OrderByDescending(x => x.DeliveryDays) : query.OrderBy(x => x.DeliveryDays),
            _ => sortDescending
                ? query.OrderByDescending(x => _db.Products.Where(p => p.Id == x.ProductId).Select(p => p.Name).FirstOrDefault())
                : query.OrderBy(x => _db.Products.Where(p => p.Id == x.ProductId).Select(p => p.Name).FirstOrDefault())
        };

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await ordered
            .ThenBy(x => x.Price)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new PagedResult<SupplierPrice>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    /// <summary>Сравнение предложений по товару для выбранного филиала и количества.</summary>
    [HttpGet("offers")]
    public async Task<ActionResult<SupplierOffersResponse>> GetOffers(
        [FromQuery] string productId,
        [FromQuery] string? branchId = null,
        [FromQuery] int quantity = 1,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var branch = string.IsNullOrWhiteSpace(branchId) ? Branch.DefaultId : branchId;
        var catalog = await _selection.LoadCatalogAsync(settings.Suppliers, null, [productId], cancellationToken);
        var choice = _selection.Choose(catalog, productId, branch, Math.Max(1, quantity));

        return Ok(new SupplierOffersResponse
        {
            ProductId = productId,
            BranchId = branch,
            Quantity = Math.Max(1, quantity),
            Algorithm = settings.Suppliers.Algorithm,
            AlgorithmTitle = SupplierAlgorithms.Title(settings.Suppliers.Algorithm),
            PinnedSupplierId = catalog.FindPin(productId, branch)?.SupplierId,
            RecommendedSupplierId = choice.Selected?.SupplierId,
            RecommendedReason = choice.Reason,
            Offers = [.. choice.Offers]
        });
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<SupplierPrice>> GetById(string id, CancellationToken cancellationToken)
    {
        var price = await _db.SupplierPrices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        return price is null ? NotFound() : Ok(price);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<SupplierPrice>> Create(SupplierPrice price, CancellationToken cancellationToken)
    {
        var error = await ValidateAsync(price, cancellationToken);

        if (error is not null)
        {
            return BadRequest(error);
        }

        price.Id = SupplierPrice.BuildId(price.SupplierId, price.ProductId);
        price.UpdatedAt = DateTime.UtcNow;

        var existing = await _db.SupplierPrices.FirstOrDefaultAsync(x => x.Id == price.Id, cancellationToken);

        if (existing is not null)
        {
            return Conflict("Цена этого поставщика на товар уже есть — измените существующую запись.");
        }

        _db.SupplierPrices.Add(price);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.SupplierPrices);
        HttpContext.Audit().Message = $"Добавлена цена поставщика {price.SupplierId} на товар {price.ProductId}: {price.Price:0.00}";

        return Ok(price);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, SupplierPrice price, CancellationToken cancellationToken)
    {
        var existing = await _db.SupplierPrices.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        price.SupplierId = existing.SupplierId;
        price.ProductId = existing.ProductId;

        var error = await ValidateAsync(price, cancellationToken);

        if (error is not null)
        {
            return BadRequest(error);
        }

        var oldPrice = existing.Price;

        existing.SupplierProductCode = price.SupplierProductCode ?? string.Empty;
        existing.Price = price.Price;
        existing.MinQuantity = price.MinQuantity;
        existing.Multiplicity = Math.Max(1, price.Multiplicity);
        existing.Available = price.Available;
        existing.DeliveryDays = price.DeliveryDays;
        existing.ValidFrom = price.ValidFrom;
        existing.ValidTo = price.ValidTo;
        existing.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.SupplierPrices);
        HttpContext.Audit().Message = $"Изменена цена поставщика {existing.SupplierId} на товар {existing.ProductId}: {oldPrice:0.00} → {existing.Price:0.00}";

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.SupplierPrices.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        _db.SupplierPrices.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.SupplierPrices);
        HttpContext.Audit().Message = $"Удалена цена поставщика {existing.SupplierId} на товар {existing.ProductId}";

        return NoContent();
    }

    // ---------- Закреплённые поставщики ----------

    [HttpGet("pins")]
    public async Task<ActionResult<IReadOnlyList<ProductSupplier>>> GetPins(
        [FromQuery] string? productId = null,
        [FromQuery] string? supplierId = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.ProductSuppliers.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query = query.Where(x => x.ProductId == productId);
        }

        if (!string.IsNullOrWhiteSpace(supplierId))
        {
            query = query.Where(x => x.SupplierId == supplierId);
        }

        return Ok(await query.OrderBy(x => x.ProductId).ThenBy(x => x.BranchId).ToListAsync(cancellationToken));
    }

    /// <summary>Закрепить поставщика за товаром (для филиала или «*» — для всех филиалов).</summary>
    [HttpPut("pins")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<ProductSupplier>> SetPin([FromBody] ProductSupplier pin, CancellationToken cancellationToken)
    {
        if (!await _db.Products.AnyAsync(x => x.Id == pin.ProductId, cancellationToken))
        {
            return BadRequest("Товар не найден.");
        }

        var supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == pin.SupplierId, cancellationToken);

        if (supplier is null)
        {
            return BadRequest("Поставщик не найден.");
        }

        var branchId = string.IsNullOrWhiteSpace(pin.BranchId) ? ProductSupplier.AllBranches : pin.BranchId;

        if (branchId != ProductSupplier.AllBranches && !await _db.Branches.AnyAsync(x => x.Id == branchId, cancellationToken))
        {
            return BadRequest("Филиал не найден.");
        }

        var id = ProductSupplier.BuildId(pin.ProductId, branchId);
        var existing = await _db.ProductSuppliers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            existing = new ProductSupplier { Id = id, ProductId = pin.ProductId, BranchId = branchId };
            _db.ProductSuppliers.Add(existing);
        }

        existing.SupplierId = supplier.Id;
        existing.Comment = pin.Comment ?? string.Empty;
        existing.CreatedBy = User.Identity?.Name ?? string.Empty;
        existing.CreatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);

        HttpContext.Audit().Message = $"Поставщик «{supplier.Name}» закреплён за товаром {pin.ProductId}" +
                                      (branchId == ProductSupplier.AllBranches ? " для всех филиалов" : $" для филиала {branchId}");

        return Ok(existing);
    }

    [HttpDelete("pins/{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> DeletePin(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.ProductSuppliers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        _db.ProductSuppliers.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        HttpContext.Audit().Message = $"Снято закрепление поставщика {existing.SupplierId} за товаром {existing.ProductId}";

        return NoContent();
    }

    private async Task<string?> ValidateAsync(SupplierPrice price, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(price.SupplierId) || !await _db.Suppliers.AnyAsync(x => x.Id == price.SupplierId, cancellationToken))
        {
            return "Поставщик не найден.";
        }

        if (string.IsNullOrWhiteSpace(price.ProductId) || !await _db.Products.AnyAsync(x => x.Id == price.ProductId, cancellationToken))
        {
            return "Товар не найден.";
        }

        if (price.Price < 0)
        {
            return "Цена не может быть отрицательной.";
        }

        if (price.MinQuantity < 0 || price.Multiplicity < 1)
        {
            return "Минимальная партия не может быть отрицательной, кратность — не меньше 1.";
        }

        if (price.Available is < 0 || price.DeliveryDays is < 0)
        {
            return "Остаток и срок поставки не могут быть отрицательными.";
        }

        if (price.ValidFrom is { } from && price.ValidTo is { } to && from > to)
        {
            return "Дата начала действия цены позже даты окончания.";
        }

        return null;
    }
}

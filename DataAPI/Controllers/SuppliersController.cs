using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

/// <summary>Справочник поставщиков организации.</summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public class SuppliersController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public SuppliersController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Supplier>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Suppliers);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Supplier>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Suppliers
            .AsNoTracking()
            .OrderBy(x => x.Priority == 0)
            .ThenBy(x => x.Priority)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Supplier>>(cacheKey, items, CacheKeys.Suppliers);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Supplier>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        [FromQuery] bool? priorityOnly = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var query = _db.Suppliers.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = QueryHelpers.ContainsPattern(search);
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern)
                                     || EF.Functions.ILike(x.Code, pattern)
                                     || EF.Functions.ILike(x.Inn, pattern));
        }

        if (priorityOnly == true)
        {
            query = query.Where(x => x.Priority > 0);
        }

        IOrderedQueryable<Supplier> ordered = sortBy switch
        {
            nameof(Supplier.Code) => sortDescending ? query.OrderByDescending(x => x.Code) : query.OrderBy(x => x.Code),
            nameof(Supplier.Inn) => sortDescending ? query.OrderByDescending(x => x.Inn) : query.OrderBy(x => x.Inn),
            nameof(Supplier.Priority) => sortDescending
                ? query.OrderByDescending(x => x.Priority == 0).ThenByDescending(x => x.Priority)
                : query.OrderBy(x => x.Priority == 0).ThenBy(x => x.Priority),
            nameof(Supplier.DeliveryDays) => sortDescending ? query.OrderByDescending(x => x.DeliveryDays) : query.OrderBy(x => x.DeliveryDays),
            nameof(Supplier.MinOrderAmount) => sortDescending ? query.OrderByDescending(x => x.MinOrderAmount) : query.OrderBy(x => x.MinOrderAmount),
            nameof(Supplier.IsActive) => sortDescending ? query.OrderByDescending(x => x.IsActive) : query.OrderBy(x => x.IsActive),
            _ => sortDescending ? query.OrderByDescending(x => x.Name) : query.OrderBy(x => x.Name)
        };

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await ordered
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new PagedResult<Supplier>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Supplier>> GetById(string id, CancellationToken cancellationToken)
    {
        var supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        return supplier is null ? NotFound() : Ok(supplier);
    }

    /// <summary>Сводка по поставщикам: число цен, закреплений и позиций в рекомендациях.</summary>
    [HttpGet("summary")]
    public async Task<ActionResult<IReadOnlyList<SupplierSummary>>> GetSummary(CancellationToken cancellationToken)
    {
        var today = DateTime.UtcNow.Date;

        var prices = await _db.SupplierPrices.AsNoTracking()
            .GroupBy(x => x.SupplierId)
            .Select(g => new
            {
                SupplierId = g.Key,
                Total = g.Count(),
                Active = g.Count(x => (x.ValidFrom == null || x.ValidFrom <= today) && (x.ValidTo == null || x.ValidTo >= today)),
                LastUpdated = g.Max(x => x.UpdatedAt)
            })
            .ToDictionaryAsync(x => x.SupplierId, cancellationToken);

        var pins = await _db.ProductSuppliers.AsNoTracking()
            .GroupBy(x => x.SupplierId)
            .Select(g => new { SupplierId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SupplierId, x => x.Count, cancellationToken);

        var recommendations = await _db.Recommendations.AsNoTracking()
            .Where(x => x.SupplierId != null)
            .GroupBy(x => x.SupplierId!)
            .Select(g => new { SupplierId = g.Key, Count = g.Count(), Amount = g.Sum(x => x.SupplierAmount ?? 0) })
            .ToDictionaryAsync(x => x.SupplierId, cancellationToken);

        var suppliers = await _db.Suppliers.AsNoTracking().ToListAsync(cancellationToken);

        return Ok(suppliers.Select(s => new SupplierSummary
        {
            SupplierId = s.Id,
            Prices = prices.TryGetValue(s.Id, out var p) ? p.Total : 0,
            ActivePrices = p?.Active ?? 0,
            PricesUpdatedAt = p?.LastUpdated,
            PinnedProducts = pins.TryGetValue(s.Id, out var pinCount) ? pinCount : 0,
            Positions = recommendations.TryGetValue(s.Id, out var r) ? r.Count : 0,
            Amount = r?.Amount ?? 0
        }).ToList());
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Supplier>> Create(Supplier supplier, CancellationToken cancellationToken)
    {
        var error = await ValidateAsync(supplier, null, cancellationToken);

        if (error is not null)
        {
            return BadRequest(error);
        }

        supplier.Id = string.IsNullOrWhiteSpace(supplier.Id) ? Guid.NewGuid().ToString() : supplier.Id.Trim();

        if (await _db.Suppliers.AnyAsync(x => x.Id == supplier.Id, cancellationToken))
        {
            return Conflict($"Поставщик с ID «{supplier.Id}» уже существует.");
        }

        supplier.OrderChannel = PurchaseOrderChannels.IsValid(supplier.OrderChannel) ? supplier.OrderChannel : PurchaseOrderChannels.Email;
        supplier.Gln = supplier.Gln?.Trim() ?? string.Empty;
        _db.Suppliers.Add(supplier);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Suppliers);
        HttpContext.Audit().Message = $"Создан поставщик «{supplier.Name}»";

        return Ok(supplier);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Supplier supplier, CancellationToken cancellationToken)
    {
        if (id != supplier.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        var existing = await _db.Suppliers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var error = await ValidateAsync(supplier, id, cancellationToken);

        if (error is not null)
        {
            return BadRequest(error);
        }

        existing.Code = supplier.Code;
        existing.Name = supplier.Name;
        existing.Inn = supplier.Inn;
        existing.Kpp = supplier.Kpp;
        existing.Priority = supplier.Priority;
        existing.DeliveryDays = supplier.DeliveryDays;
        existing.MinOrderAmount = supplier.MinOrderAmount;
        existing.Phone = supplier.Phone;
        existing.Email = supplier.Email;
        existing.Address = supplier.Address;
        existing.Comment = supplier.Comment;
        existing.IsActive = supplier.IsActive;
        existing.Gln = supplier.Gln?.Trim() ?? string.Empty;
        existing.OrderChannel = PurchaseOrderChannels.IsValid(supplier.OrderChannel) ? supplier.OrderChannel : PurchaseOrderChannels.Email;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Suppliers);
        HttpContext.Audit().Message = $"Изменён поставщик «{existing.Name}»";

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.Suppliers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        if (await _db.PurchaseOrders.AnyAsync(x => x.SupplierId == id, cancellationToken))
        {
            return Conflict($"По поставщику «{existing.Name}» есть заказы. Сделайте его неактивным.");
        }

        if (await _db.Recommendations.AnyAsync(x => x.SupplierId == id, cancellationToken))
        {
            return Conflict($"Поставщик «{existing.Name}» выбран в рекомендациях. Назначьте другого поставщика или сделайте его неактивным.");
        }

        await _db.SupplierPrices.Where(x => x.SupplierId == id).ExecuteDeleteAsync(cancellationToken);
        await _db.ProductSuppliers.Where(x => x.SupplierId == id).ExecuteDeleteAsync(cancellationToken);

        _db.Suppliers.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Suppliers);
        _cache.Invalidate(CacheKeys.SupplierPrices);

        var note = HttpContext.Audit();
        note.Level = AuditLevel.Warning;
        note.Message = $"Удалён поставщик «{existing.Name}» вместе с ценами и закреплениями";

        return NoContent();
    }

    private async Task<string?> ValidateAsync(Supplier supplier, string? id, CancellationToken cancellationToken)
    {
        supplier.Name = supplier.Name?.Trim() ?? string.Empty;
        supplier.Code = supplier.Code?.Trim() ?? string.Empty;
        supplier.Inn = supplier.Inn?.Trim() ?? string.Empty;
        supplier.Kpp = supplier.Kpp?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(supplier.Name))
        {
            return "Наименование поставщика обязательно.";
        }

        if (supplier.Inn.Length > 0 && (supplier.Inn.Length is not (10 or 12) || !supplier.Inn.All(char.IsDigit)))
        {
            return "ИНН поставщика должен содержать 10 или 12 цифр.";
        }

        if (supplier.Kpp.Length > 0 && (supplier.Kpp.Length != 9 || !supplier.Kpp.All(char.IsLetterOrDigit)))
        {
            return "КПП поставщика должен содержать 9 символов.";
        }

        if (supplier.Priority < 0 || supplier.Priority > 1000)
        {
            return "Приоритет — от 0 (не приоритетный) до 1000.";
        }

        if (supplier.DeliveryDays < 0 || supplier.MinOrderAmount < 0)
        {
            return "Срок поставки и минимальная сумма заказа не могут быть отрицательными.";
        }

        if (supplier.Code.Length > 0
            && await _db.Suppliers.AnyAsync(x => x.Code == supplier.Code && x.Id != id, cancellationToken))
        {
            return $"Код поставщика «{supplier.Code}» уже используется.";
        }

        return null;
    }
}

using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

[ApiController]
[Authorize]
[Route("api/[controller]")]
public class ProductsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public ProductsController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    /// <summary>Значение фильтра «не задано» (товары без группы или категории).</summary>
    public const string NoValue = "-";

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Product>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Products);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Product>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Products
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Product>>(cacheKey, items, CacheKeys.Products);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Product>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        [FromQuery] string? groupId = null,
        [FromQuery] bool includeSubgroups = true,
        [FromQuery] string? categoryId = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var query = _db.Products.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = QueryHelpers.ContainsPattern(search);
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern));
        }

        // Отбор по группе: «-» — товары без группы; иначе группа с подгруппами.
        if (groupId == NoValue)
        {
            query = query.Where(x => x.GroupId == null);
        }
        else if (!string.IsNullOrWhiteSpace(groupId))
        {
            if (includeSubgroups)
            {
                var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);
                var groupIds = ProductGroupTree.WithDescendants(groups, groupId).ToList();

                query = query.Where(x => x.GroupId != null && groupIds.Contains(x.GroupId));
            }
            else
            {
                query = query.Where(x => x.GroupId == groupId);
            }
        }

        if (categoryId == NoValue)
        {
            query = query.Where(x => x.CategoryId == null);
        }
        else if (!string.IsNullOrWhiteSpace(categoryId))
        {
            query = query.Where(x => x.CategoryId == categoryId);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await ApplySorting(query, sortBy, sortDescending)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new PagedResult<Product>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    private static IOrderedQueryable<Product> ApplySorting(
        IQueryable<Product> query,
        string? sortBy,
        bool sortDescending)
    {
        return sortBy switch
        {
            nameof(Product.DeliveryDays) => sortDescending
                ? query.OrderByDescending(x => x.DeliveryDays)
                : query.OrderBy(x => x.DeliveryDays),

            nameof(Product.StorageLife) => sortDescending
                ? query.OrderByDescending(x => x.StorageLife)
                : query.OrderBy(x => x.StorageLife),

            nameof(Product.MinPurchaseQuantity) => sortDescending
                ? query.OrderByDescending(x => x.MinPurchaseQuantity)
                : query.OrderBy(x => x.MinPurchaseQuantity),

            nameof(Product.Price) => sortDescending
                ? query.OrderByDescending(x => x.Price)
                : query.OrderBy(x => x.Price),

            nameof(Product.GroupId) => sortDescending
                ? query.OrderByDescending(x => x.GroupId)
                : query.OrderBy(x => x.GroupId),

            nameof(Product.CategoryId) => sortDescending
                ? query.OrderByDescending(x => x.CategoryId)
                : query.OrderBy(x => x.CategoryId),

            nameof(Product.UnitId) => sortDescending
                ? query.OrderByDescending(x => x.UnitId)
                : query.OrderBy(x => x.UnitId),

            _ => sortDescending
                ? query.OrderByDescending(x => x.Name)
                : query.OrderBy(x => x.Name)
        };
    }

    [HttpGet("count")]
    public async Task<ActionResult<int>> GetCount(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.Count(CacheKeys.Products);

        if (_cache.TryGet(cacheKey, out int cached))
        {
            return Ok(cached);
        }

        var count = await _db.Products.CountAsync(cancellationToken);

        _cache.Set(cacheKey, count, CacheKeys.Products);

        return Ok(count);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Product>> GetById(string id, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.ById(CacheKeys.Products, id);

        if (_cache.TryGet(cacheKey, out Product? cached))
        {
            return cached is null ? NotFound() : Ok(cached);
        }

        var product = await _db.Products
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        _cache.Set(cacheKey, product, CacheKeys.Products);

        return product is null ? NotFound() : Ok(product);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Product>> Create(Product product, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(product.Name))
        {
            return BadRequest("Product name is required.");
        }

        product.Id = Guid.NewGuid().ToString();

        var validationError = await ValidateProductAsync(product, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        _db.Products.Add(product);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Products);

        return CreatedAtAction(nameof(GetById), new { id = product.Id }, product);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Product product, CancellationToken cancellationToken)
    {
        if (id != product.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        var existing = await _db.Products.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var validationError = await ValidateProductAsync(product, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        existing.Name = product.Name;
        existing.DeliveryDays = product.DeliveryDays;
        existing.StorageLife = product.StorageLife;
        existing.UnitId = product.UnitId;
        existing.PurchaseUnitId = product.PurchaseUnitId;
        existing.PurchaseUnitRatio = product.PurchaseUnitRatio;
        existing.MinPurchaseQuantity = product.MinPurchaseQuantity;
        existing.GroupId = product.GroupId;
        existing.CategoryId = product.CategoryId;
        existing.Price = product.Price;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Products);

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.Products.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        // Цены поставщиков и закрепления удаляются вместе с товаром.
        await _db.SupplierPrices.Where(x => x.ProductId == id).ExecuteDeleteAsync(cancellationToken);
        await _db.ProductSuppliers.Where(x => x.ProductId == id).ExecuteDeleteAsync(cancellationToken);

        _db.Products.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Products);
        _cache.Invalidate(CacheKeys.SupplierPrices);

        return NoContent();
    }

    private async Task<string?> ValidateProductAsync(
        Product product,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(product.UnitId))
        {
            product.UnitId = Unit.DefaultId;
        }

        if (string.IsNullOrWhiteSpace(product.PurchaseUnitId))
        {
            product.PurchaseUnitId = null;
        }

        if (product.PurchaseUnitRatio < 1)
        {
            return "Коэффициент единицы закупки должен быть не меньше 1.";
        }

        if (product.MinPurchaseQuantity < 0)
        {
            return "Минимальное количество закупки не может быть отрицательным.";
        }

        if (!await _db.Units.AnyAsync(x => x.Id == product.UnitId, cancellationToken))
        {
            return $"Единица измерения '{product.UnitId}' не найдена.";
        }

        if (product.PurchaseUnitId is not null
            && !await _db.Units.AnyAsync(x => x.Id == product.PurchaseUnitId, cancellationToken))
        {
            return $"Единица закупки '{product.PurchaseUnitId}' не найдена.";
        }

        product.GroupId = string.IsNullOrWhiteSpace(product.GroupId) ? null : product.GroupId;
        product.CategoryId = string.IsNullOrWhiteSpace(product.CategoryId) ? null : product.CategoryId;

        if (product.Price < 0)
        {
            return "Цена не может быть отрицательной.";
        }

        if (product.GroupId is not null
            && !await _db.ProductGroups.AnyAsync(x => x.Id == product.GroupId, cancellationToken))
        {
            return $"Группа товаров '{product.GroupId}' не найдена.";
        }

        if (product.CategoryId is not null
            && !await _db.ProductCategories.AnyAsync(x => x.Id == product.CategoryId, cancellationToken))
        {
            return $"Категория товаров '{product.CategoryId}' не найдена.";
        }

        return null;
    }
}

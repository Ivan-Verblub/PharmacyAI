using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

/// <summary>
/// Категории товаров организации.
/// </summary>
[ApiController]
[Authorize]
[Route("api/productcategories")]
public class ProductCategoriesController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public ProductCategoriesController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProductCategory>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.ProductCategories);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<ProductCategory>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.ProductCategories
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<ProductCategory>>(cacheKey, items, CacheKeys.ProductCategories);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<ProductCategory>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var query = _db.ProductCategories.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = QueryHelpers.ContainsPattern(search);
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern)
                                  || EF.Functions.ILike(x.Code, pattern)
                                  || EF.Functions.ILike(x.Description, pattern));
        }

        IOrderedQueryable<ProductCategory> ordered = sortBy switch
        {
            nameof(ProductCategory.Code) => sortDescending
                ? query.OrderByDescending(x => x.Code)
                : query.OrderBy(x => x.Code),

            nameof(ProductCategory.Description) => sortDescending
                ? query.OrderByDescending(x => x.Description)
                : query.OrderBy(x => x.Description),

            _ => sortDescending
                ? query.OrderByDescending(x => x.Name)
                : query.OrderBy(x => x.Name)
        };

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await ordered
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new PagedResult<ProductCategory>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<ProductCategory>> GetById(string id, CancellationToken cancellationToken)
    {
        var category = await _db.ProductCategories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        return category is null ? NotFound() : Ok(category);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<ProductCategory>> Create(ProductCategory category, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(category.Name))
        {
            return BadRequest("Наименование категории обязательно.");
        }

        category.Id = string.IsNullOrWhiteSpace(category.Id) ? Guid.NewGuid().ToString() : category.Id.Trim();
        category.Name = category.Name.Trim();
        category.Code = category.Code?.Trim() ?? string.Empty;
        category.Description = category.Description?.Trim() ?? string.Empty;

        if (await _db.ProductCategories.AnyAsync(x => x.Id == category.Id, cancellationToken))
        {
            return BadRequest($"Категория с идентификатором «{category.Id}» уже существует.");
        }

        _db.ProductCategories.Add(category);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.ProductCategories);
        HttpContext.Audit().Message = $"Создана категория товаров «{category.Name}»";

        return Ok(category);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, ProductCategory category, CancellationToken cancellationToken)
    {
        if (id != category.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        if (string.IsNullOrWhiteSpace(category.Name))
        {
            return BadRequest("Наименование категории обязательно.");
        }

        var existing = await _db.ProductCategories.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        existing.Code = category.Code?.Trim() ?? string.Empty;
        existing.Name = category.Name.Trim();
        existing.Description = category.Description?.Trim() ?? string.Empty;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.ProductCategories);
        HttpContext.Audit().Message = $"Изменена категория товаров «{existing.Name}»";

        return NoContent();
    }

    /// <summary>Удаление категории. У товаров категория очищается.</summary>
    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.ProductCategories.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        var cleared = await _db.Products
            .Where(x => x.CategoryId == id)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.CategoryId, (string?)null), cancellationToken);

        _db.ProductCategories.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.ProductCategories, CacheKeys.Products);
        HttpContext.Audit().Message = $"Удалена категория товаров «{existing.Name}»; категория очищена у товаров: {cleared}";

        return NoContent();
    }
}

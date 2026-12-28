using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

/// <summary>
/// Иерархия групп товаров организации.
/// </summary>
[ApiController]
[Authorize]
[Route("api/productgroups")]
public class ProductGroupsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public ProductGroupsController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    /// <summary>Все группы (плоский список).</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProductGroup>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.ProductGroups);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<ProductGroup>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.ProductGroups
            .AsNoTracking()
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<ProductGroup>>(cacheKey, items, CacheKeys.ProductGroups);

        return Ok(items);
    }

    /// <summary>Дерево групп в порядке обхода с уровнями, путями и количеством товаров.</summary>
    [HttpGet("tree")]
    public async Task<ActionResult<IReadOnlyList<ProductGroupNode>>> GetTree(CancellationToken cancellationToken)
    {
        var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);

        var counts = await _db.Products
            .AsNoTracking()
            .Where(x => x.GroupId != null)
            .GroupBy(x => x.GroupId!)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        return Ok(ProductGroupTree.Flatten(groups, counts));
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<ProductGroup>> GetById(string id, CancellationToken cancellationToken)
    {
        var group = await _db.ProductGroups.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        return group is null ? NotFound() : Ok(group);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<ProductGroup>> Create(ProductGroup group, CancellationToken cancellationToken)
    {
        group.Id = string.IsNullOrWhiteSpace(group.Id) ? Guid.NewGuid().ToString() : group.Id.Trim();

        var error = await ValidateAsync(group, isNew: true, cancellationToken);

        if (error is not null)
        {
            return BadRequest(error);
        }

        _db.ProductGroups.Add(group);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.ProductGroups);
        HttpContext.Audit().Message = $"Создана группа товаров «{group.Name}»";

        return Ok(group);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, ProductGroup group, CancellationToken cancellationToken)
    {
        if (id != group.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        var existing = await _db.ProductGroups.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var error = await ValidateAsync(group, isNew: false, cancellationToken);

        if (error is not null)
        {
            return BadRequest(error);
        }

        existing.Code = group.Code.Trim();
        existing.Name = group.Name.Trim();
        existing.ParentId = group.ParentId;
        existing.SortOrder = group.SortOrder;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.ProductGroups);
        HttpContext.Audit().Message = $"Изменена группа товаров «{existing.Name}»";

        return NoContent();
    }

    /// <summary>
    /// Удаление группы. Подгруппы и товары переносятся в родительскую группу
    /// (для группы верхнего уровня — становятся без группы).
    /// </summary>
    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.ProductGroups.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        var parentId = existing.ParentId;

        var movedGroups = await _db.ProductGroups
            .Where(x => x.ParentId == id)
            .ExecuteUpdateAsync(x => x.SetProperty(g => g.ParentId, parentId), cancellationToken);

        var movedProducts = await _db.Products
            .Where(x => x.GroupId == id)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.GroupId, parentId), cancellationToken);

        _db.ProductGroups.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.ProductGroups, CacheKeys.Products);

        HttpContext.Audit().Message =
            $"Удалена группа товаров «{existing.Name}»; перенесено подгрупп: {movedGroups}, товаров: {movedProducts}";

        return NoContent();
    }

    private async Task<string?> ValidateAsync(ProductGroup group, bool isNew, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(group.Name))
        {
            return "Наименование группы обязательно.";
        }

        group.Name = group.Name.Trim();
        group.Code = group.Code?.Trim() ?? string.Empty;
        group.ParentId = string.IsNullOrWhiteSpace(group.ParentId) ? null : group.ParentId.Trim();

        if (isNew && await _db.ProductGroups.AnyAsync(x => x.Id == group.Id, cancellationToken))
        {
            return $"Группа с идентификатором «{group.Id}» уже существует.";
        }

        if (group.ParentId is null)
        {
            return null;
        }

        if (group.ParentId == group.Id)
        {
            return "Группа не может быть родителем самой себя.";
        }

        var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);

        if (groups.All(x => x.Id != group.ParentId))
        {
            return "Родительская группа не найдена.";
        }

        // Родителем не может быть потомок группы — иначе образуется цикл.
        if (!isNew && ProductGroupTree.WithDescendants(groups, group.Id).Contains(group.ParentId))
        {
            return "Нельзя переместить группу внутрь её собственной подгруппы.";
        }

        return null;
    }
}

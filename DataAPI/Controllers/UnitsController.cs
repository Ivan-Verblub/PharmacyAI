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
public class UnitsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public UnitsController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Unit>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Units);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Unit>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Units
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Unit>>(cacheKey, items, CacheKeys.Units);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Unit>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var query = _db.Units.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = QueryHelpers.ContainsPattern(search);
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern)
                                  || EF.Functions.ILike(x.ShortName, pattern));
        }

        IOrderedQueryable<Unit> ordered = sortBy switch
        {
            nameof(Unit.Code) => sortDescending
                ? query.OrderByDescending(x => x.Code)
                : query.OrderBy(x => x.Code),

            nameof(Unit.ShortName) => sortDescending
                ? query.OrderByDescending(x => x.ShortName)
                : query.OrderBy(x => x.ShortName),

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

        return Ok(new PagedResult<Unit>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Unit>> GetById(string id, CancellationToken cancellationToken)
    {
        var unit = await _db.Units
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        return unit is null ? NotFound() : Ok(unit);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Unit>> Create(Unit unit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(unit.Name))
        {
            return BadRequest("Наименование единицы измерения обязательно.");
        }

        unit.Id = Guid.NewGuid().ToString();

        _db.Units.Add(unit);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Units);

        return Ok(unit);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Unit unit, CancellationToken cancellationToken)
    {
        if (id != unit.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        if (string.IsNullOrWhiteSpace(unit.Name))
        {
            return BadRequest("Наименование единицы измерения обязательно.");
        }

        var existing = await _db.Units.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        existing.Code = unit.Code;
        existing.Name = unit.Name;
        existing.ShortName = unit.ShortName;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Units, CacheKeys.Products);

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        if (id == Unit.DefaultId)
        {
            return Conflict("Базовую единицу «шт.» нельзя удалить.");
        }

        var existing = await _db.Units.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var used = await _db.Products
            .AnyAsync(x => x.UnitId == id || x.PurchaseUnitId == id, cancellationToken);

        if (used)
        {
            return Conflict("Единица измерения используется в товарах.");
        }

        _db.Units.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Units);

        return NoContent();
    }
}

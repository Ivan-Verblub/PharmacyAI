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
public class BranchesController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public BranchesController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Branch>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Branches);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Branch>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Branches
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Branch>>(cacheKey, items, CacheKeys.Branches);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Branch>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var query = _db.Branches.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = QueryHelpers.ContainsPattern(search);
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern)
                                  || EF.Functions.ILike(x.Code, pattern));
        }

        IOrderedQueryable<Branch> ordered = sortBy switch
        {
            nameof(Branch.Code) => sortDescending
                ? query.OrderByDescending(x => x.Code)
                : query.OrderBy(x => x.Code),

            nameof(Branch.Address) => sortDescending
                ? query.OrderByDescending(x => x.Address)
                : query.OrderBy(x => x.Address),

            nameof(Branch.IsActive) => sortDescending
                ? query.OrderByDescending(x => x.IsActive)
                : query.OrderBy(x => x.IsActive),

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

        return Ok(new PagedResult<Branch>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Branch>> GetById(string id, CancellationToken cancellationToken)
    {
        var branch = await _db.Branches
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        return branch is null ? NotFound() : Ok(branch);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Branch>> Create(Branch branch, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(branch.Name))
        {
            return BadRequest("Наименование филиала обязательно.");
        }

        branch.Id = Guid.NewGuid().ToString();

        _db.Branches.Add(branch);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Branches);

        return Ok(branch);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Branch branch, CancellationToken cancellationToken)
    {
        if (id != branch.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        if (string.IsNullOrWhiteSpace(branch.Name))
        {
            return BadRequest("Наименование филиала обязательно.");
        }

        var existing = await _db.Branches.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        existing.Code = branch.Code;
        existing.Name = branch.Name;
        existing.Address = branch.Address;
        existing.IsActive = branch.IsActive;
        existing.Gln = branch.Gln?.Trim() ?? string.Empty;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Branches);

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        if (id == Branch.DefaultId)
        {
            return Conflict("Основной филиал нельзя удалить.");
        }

        var existing = await _db.Branches.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var used = await _db.Flows.AnyAsync(x => x.BranchId == id, cancellationToken)
                || await _db.Stocks.AnyAsync(x => x.BranchId == id, cancellationToken);

        if (used)
        {
            return Conflict("Филиал используется в движениях или остатках. Сделайте его неактивным.");
        }

        _db.Branches.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Branches);

        return NoContent();
    }
}

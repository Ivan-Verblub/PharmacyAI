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
public class FlowsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public FlowsController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Flow>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Flows);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Flow>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Flows
            .AsNoTracking()
            .OrderByDescending(x => x.Date)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Flow>>(cacheKey, items, CacheKeys.Flows);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Flow>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        [FromQuery] string? branchId = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var productId = search;

        var cacheKey = CacheKeys.Paged(
            CacheKeys.Flows,
            page,
            pageSize,
            $"{productId}|branch={branchId}",
            sortBy,
            sortDescending);

        if (_cache.TryGet(cacheKey, out PagedResult<Flow>? cached))
        {
            return Ok(cached);
        }

        var query = _db.Flows.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query = query.Where(x => x.ProductId == productId);
        }

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            query = query.Where(x => x.BranchId == branchId);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await ApplySorting(query, sortBy, sortDescending)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var result = new PagedResult<Flow>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };

        _cache.Set(cacheKey, result, CacheKeys.Flows);

        return Ok(result);
    }

    private static IOrderedQueryable<Flow> ApplySorting(
        IQueryable<Flow> query,
        string? sortBy,
        bool sortDescending)
    {
        return sortBy switch
        {
            nameof(Flow.BranchId) => sortDescending
                ? query.OrderByDescending(x => x.BranchId)
                : query.OrderBy(x => x.BranchId),

            nameof(Flow.ProductId) => sortDescending
                ? query.OrderByDescending(x => x.ProductId)
                : query.OrderBy(x => x.ProductId),

            nameof(Flow.QuantityIncome) => sortDescending
                ? query.OrderByDescending(x => x.QuantityIncome)
                : query.OrderBy(x => x.QuantityIncome),

            nameof(Flow.QuantityOutcome) => sortDescending
                ? query.OrderByDescending(x => x.QuantityOutcome)
                : query.OrderBy(x => x.QuantityOutcome),

            _ => sortDescending
                ? query.OrderByDescending(x => x.Date)
                : query.OrderBy(x => x.Date)
        };
    }

    [HttpGet("count")]
    public async Task<ActionResult<int>> GetCount(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.Count(CacheKeys.Flows);

        if (_cache.TryGet(cacheKey, out int cached))
        {
            return Ok(cached);
        }

        var count = await _db.Flows.CountAsync(cancellationToken);

        _cache.Set(cacheKey, count, CacheKeys.Flows);

        return Ok(count);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Flow>> GetById(string id, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.ById(CacheKeys.Flows, id);

        if (_cache.TryGet(cacheKey, out Flow? cached))
        {
            return cached is null ? NotFound() : Ok(cached);
        }

        var flow = await _db.Flows
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        _cache.Set(cacheKey, flow, CacheKeys.Flows);

        return flow is null ? NotFound() : Ok(flow);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Flow>> Create(Flow flow, CancellationToken cancellationToken)
    {
        var validationError = await ValidateAsync(flow, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        flow.Id = Guid.NewGuid().ToString();

        _db.Flows.Add(flow);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Flows);

        return CreatedAtAction(nameof(GetById), new { id = flow.Id }, flow);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Flow flow, CancellationToken cancellationToken)
    {
        if (id != flow.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        var existing = await _db.Flows.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var validationError = await ValidateAsync(flow, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        existing.Date = flow.Date;
        existing.ProductId = flow.ProductId;
        existing.BranchId = flow.BranchId;
        existing.QuantityIncome = flow.QuantityIncome;
        existing.QuantityOutcome = flow.QuantityOutcome;
        existing.ReserveIncome = flow.ReserveIncome;
        existing.ReserveOutcome = flow.ReserveOutcome;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Flows);

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.Flows.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        _db.Flows.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Flows);

        return NoContent();
    }

    private async Task<string?> ValidateAsync(Flow flow, CancellationToken cancellationToken)
    {
        if (!await _db.Products.AnyAsync(x => x.Id == flow.ProductId, cancellationToken))
        {
            return $"Product '{flow.ProductId}' does not exist.";
        }

        if (string.IsNullOrWhiteSpace(flow.BranchId))
        {
            flow.BranchId = Branch.DefaultId;
        }

        if (!await _db.Branches.AnyAsync(x => x.Id == flow.BranchId, cancellationToken))
        {
            return $"Branch '{flow.BranchId}' does not exist.";
        }

        return null;
    }
}

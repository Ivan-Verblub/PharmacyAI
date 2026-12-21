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
public class StocksController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;

    public StocksController(PharmacyDbContext db, IDataCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Stock>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Stocks);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Stock>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Stocks
            .AsNoTracking()
            .OrderBy(x => x.ProductId)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Stock>>(cacheKey, items, CacheKeys.Stocks);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Stock>>> GetPaged(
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
            CacheKeys.Stocks,
            page,
            pageSize,
            $"{productId}|branch={branchId}",
            sortBy,
            sortDescending);

        if (_cache.TryGet(cacheKey, out PagedResult<Stock>? cached))
        {
            return Ok(cached);
        }

        var query = _db.Stocks.AsNoTracking();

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

        var result = new PagedResult<Stock>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };

        _cache.Set(cacheKey, result, CacheKeys.Stocks);

        return Ok(result);
    }

    private static IOrderedQueryable<Stock> ApplySorting(
        IQueryable<Stock> query,
        string? sortBy,
        bool sortDescending)
    {
        return sortBy switch
        {
            nameof(Stock.BranchId) => sortDescending
                ? query.OrderByDescending(x => x.BranchId)
                : query.OrderBy(x => x.BranchId),

            nameof(Stock.Quantity) => sortDescending
                ? query.OrderByDescending(x => x.Quantity)
                : query.OrderBy(x => x.Quantity),

            nameof(Stock.Reserve) => sortDescending
                ? query.OrderByDescending(x => x.Reserve)
                : query.OrderBy(x => x.Reserve),

            nameof(Stock.Transit) => sortDescending
                ? query.OrderByDescending(x => x.Transit)
                : query.OrderBy(x => x.Transit),

            _ => sortDescending
                ? query.OrderByDescending(x => x.ProductId)
                : query.OrderBy(x => x.ProductId)
        };
    }

    [HttpGet("count")]
    public async Task<ActionResult<int>> GetCount(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.Count(CacheKeys.Stocks);

        if (_cache.TryGet(cacheKey, out int cached))
        {
            return Ok(cached);
        }

        var count = await _db.Stocks.CountAsync(cancellationToken);

        _cache.Set(cacheKey, count, CacheKeys.Stocks);

        return Ok(count);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Stock>> GetById(string id, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.ById(CacheKeys.Stocks, id);

        if (_cache.TryGet(cacheKey, out Stock? cached))
        {
            return cached is null ? NotFound() : Ok(cached);
        }

        var stock = await _db.Stocks
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        _cache.Set(cacheKey, stock, CacheKeys.Stocks);

        return stock is null ? NotFound() : Ok(stock);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Stock>> Create(Stock stock, CancellationToken cancellationToken)
    {
        var validationError = await ValidateAsync(stock, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        stock.Id = Guid.NewGuid().ToString();

        _db.Stocks.Add(stock);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Stocks);

        return CreatedAtAction(nameof(GetById), new { id = stock.Id }, stock);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Stock stock, CancellationToken cancellationToken)
    {
        if (id != stock.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        var existing = await _db.Stocks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var validationError = await ValidateAsync(stock, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        existing.ProductId = stock.ProductId;
        existing.BranchId = stock.BranchId;
        existing.Quantity = stock.Quantity;
        existing.Reserve = stock.Reserve;
        existing.Transit = stock.Transit;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Stocks);

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.Stocks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        _db.Stocks.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Stocks);

        return NoContent();
    }

    private async Task<string?> ValidateAsync(Stock stock, CancellationToken cancellationToken)
    {
        if (!await _db.Products.AnyAsync(x => x.Id == stock.ProductId, cancellationToken))
        {
            return $"Product '{stock.ProductId}' does not exist.";
        }

        if (string.IsNullOrWhiteSpace(stock.BranchId))
        {
            stock.BranchId = Branch.DefaultId;
        }

        if (!await _db.Branches.AnyAsync(x => x.Id == stock.BranchId, cancellationToken))
        {
            return $"Branch '{stock.BranchId}' does not exist.";
        }

        return null;
    }
}

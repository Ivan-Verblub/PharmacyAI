using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

[ApiController]
[Authorize]
[Route("api/[controller]")]
public class RecommendationsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly IDataCache _cache;
    private readonly RecommendationPreparationService _recommendationPreparationService;
    private readonly RecommendationAnalysisService _recommendationAnalysisService;
    private readonly OrganizationSettingsStore _settingsStore;

    public RecommendationsController(
        PharmacyDbContext db,
        IDataCache cache,
        RecommendationPreparationService recommendationPreparationService,
        RecommendationAnalysisService recommendationAnalysisService,
        OrganizationSettingsStore settingsStore)
    {
        _db = db;
        _cache = cache;
        _recommendationPreparationService = recommendationPreparationService;
        _recommendationAnalysisService = recommendationAnalysisService;
        _settingsStore = settingsStore;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Recommendation>>> GetAll(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.All(CacheKeys.Recommendations);

        if (_cache.TryGet(cacheKey, out IReadOnlyList<Recommendation>? cached))
        {
            return Ok(cached);
        }

        var items = await _db.Recommendations
            .AsNoTracking()
            .OrderByDescending(x => x.Date)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        _cache.Set<IReadOnlyList<Recommendation>>(cacheKey, items, CacheKeys.Recommendations);

        return Ok(items);
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<Recommendation>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = false,
        [FromQuery] string? branchId = null,
        [FromQuery] string? groupId = null,
        [FromQuery] string? categoryId = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var productId = search;

        var cacheKey = CacheKeys.Paged(
            CacheKeys.Recommendations,
            page,
            pageSize,
            $"{productId}|branch={branchId}|group={groupId}|category={categoryId}",
            sortBy,
            sortDescending);

        if (_cache.TryGet(cacheKey, out PagedResult<Recommendation>? cached))
        {
            return Ok(cached);
        }

        var query = _db.Recommendations.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query = query.Where(x => x.ProductId == productId);
        }

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            query = query.Where(x => x.BranchId == branchId);
        }

        if (!string.IsNullOrWhiteSpace(groupId))
        {
            var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);
            var groupIds = ProductGroupTree.WithDescendants(groups, groupId).ToList();

            query = query.Where(r => _db.Products.Any(p =>
                p.Id == r.ProductId && p.GroupId != null && groupIds.Contains(p.GroupId)));
        }

        if (!string.IsNullOrWhiteSpace(categoryId))
        {
            query = query.Where(r => _db.Products.Any(p => p.Id == r.ProductId && p.CategoryId == categoryId));
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await ApplySorting(query, sortBy, sortDescending)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var result = new PagedResult<Recommendation>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };

        _cache.Set(cacheKey, result, CacheKeys.Recommendations);

        return Ok(result);
    }

    private static IOrderedQueryable<Recommendation> ApplySorting(
        IQueryable<Recommendation> query,
        string? sortBy,
        bool sortDescending)
    {
        return sortBy switch
        {
            nameof(Recommendation.BranchId) => sortDescending
                ? query.OrderByDescending(x => x.BranchId)
                : query.OrderBy(x => x.BranchId),

            nameof(Recommendation.CalculatedQuantity) => sortDescending
                ? query.OrderByDescending(x => x.CalculatedQuantity)
                : query.OrderBy(x => x.CalculatedQuantity),

            nameof(Recommendation.ProductId) => sortDescending
                ? query.OrderByDescending(x => x.ProductId)
                : query.OrderBy(x => x.ProductId),

            nameof(Recommendation.Quantity) => sortDescending
                ? query.OrderByDescending(x => x.Quantity)
                : query.OrderBy(x => x.Quantity),

            _ => sortDescending
                ? query.OrderByDescending(x => x.Date)
                : query.OrderBy(x => x.Date)
        };
    }

    [HttpGet("count")]
    public async Task<ActionResult<int>> GetCount(CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.Count(CacheKeys.Recommendations);

        if (_cache.TryGet(cacheKey, out int cached))
        {
            return Ok(cached);
        }

        var count = await _db.Recommendations.CountAsync(cancellationToken);

        _cache.Set(cacheKey, count, CacheKeys.Recommendations);

        return Ok(count);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Recommendation>> GetById(string id, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeys.ById(CacheKeys.Recommendations, id);

        if (_cache.TryGet(cacheKey, out Recommendation? cached))
        {
            return cached is null ? NotFound() : Ok(cached);
        }

        var recommendation = await _db.Recommendations
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        _cache.Set(cacheKey, recommendation, CacheKeys.Recommendations);

        return recommendation is null ? NotFound() : Ok(recommendation);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<Recommendation>> Create(Recommendation recommendation, CancellationToken cancellationToken)
    {
        var validationError = await ValidateAsync(recommendation, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        recommendation.Id = Guid.NewGuid().ToString();

        _db.Recommendations.Add(recommendation);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Recommendations);

        return CreatedAtAction(nameof(GetById), new { id = recommendation.Id }, recommendation);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(string id, Recommendation recommendation, CancellationToken cancellationToken)
    {
        if (id != recommendation.Id)
        {
            return BadRequest("Route ID and body ID must match.");
        }

        var existing = await _db.Recommendations.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        var validationError = await ValidateAsync(recommendation, cancellationToken);

        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        // Ручное изменение количества фиксируется последним шагом расчёта.
        if (existing.Calculation is not null && existing.Quantity != recommendation.Quantity)
        {
            var calculation = System.Text.Json.JsonSerializer.Deserialize<RecommendationCalculation>(
                System.Text.Json.JsonSerializer.Serialize(existing.Calculation))!;

            calculation.Steps.RemoveAll(x => x.Code == "manual");
            calculation.Steps.Add(new CalculationStep
            {
                Code = "manual",
                Title = "Изменено пользователем",
                Formula = "Q = значение, введённое вручную",
                Substitution = $"{existing.Quantity} → {recommendation.Quantity}",
                Result = $"{recommendation.Quantity} {calculation.UnitName}",
                Note = $"Изменил {User.Identity?.Name} {DateTime.UtcNow:dd.MM.yyyy HH:mm} (UTC)."
            });
            calculation.FinalQuantity = recommendation.Quantity;
            existing.Calculation = calculation;
        }

        existing.Date = recommendation.Date;
        existing.ProductId = recommendation.ProductId;
        existing.BranchId = recommendation.BranchId;
        existing.Quantity = recommendation.Quantity;
        existing.Reason = recommendation.Reason;

        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Recommendations);

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await _db.Recommendations.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (existing is null)
        {
            return NotFound();
        }

        _db.Recommendations.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken);

        _cache.Invalidate(CacheKeys.Recommendations);

        return NoContent();
    }

    private async Task<string?> ValidateAsync(Recommendation recommendation, CancellationToken cancellationToken)
    {
        if (!await _db.Products.AnyAsync(x => x.Id == recommendation.ProductId, cancellationToken))
        {
            return $"Product '{recommendation.ProductId}' does not exist.";
        }

        if (string.IsNullOrWhiteSpace(recommendation.BranchId))
        {
            recommendation.BranchId = Branch.DefaultId;
        }

        if (!await _db.Branches.AnyAsync(x => x.Id == recommendation.BranchId, cancellationToken))
        {
            return $"Branch '{recommendation.BranchId}' does not exist.";
        }

        return null;
    }

    [HttpGet("analysis/status")]
    public async Task<ActionResult<RecommendationAnalysisStatus>> GetAnalysisStatus(
        CancellationToken cancellationToken)
    {
        var lastRecommendation = await _db.Recommendations
            .AsNoTracking()
            .OrderByDescending(x => x.Date)
            .FirstOrDefaultAsync(cancellationToken);

        var count = await _db.Recommendations.CountAsync(cancellationToken);

        return Ok(new RecommendationAnalysisStatus
        {
            HasRecommendations = count > 0,
            LastRecommendationDate = lastRecommendation?.Date,
            TotalCount = count,
            AnalysisFrom = lastRecommendation?.AnalysisFrom,
            AnalysisTo = lastRecommendation?.AnalysisTo,
            PurchaseFrom = lastRecommendation?.PurchaseFrom,
            PurchaseTo = lastRecommendation?.PurchaseTo,
            PurchasePeriod = lastRecommendation?.PurchasePeriod ?? string.Empty
        });
    }

    /// <summary>
    /// Сводка рекомендаций в разрезе филиалов. Агрегация выполняется в PostgreSQL.
    /// </summary>
    [HttpGet("analysis/branches")]
    public async Task<ActionResult<IReadOnlyList<BranchRecommendationSummary>>> GetBranchSummary(
        CancellationToken cancellationToken)
    {
        var groups = await _db.Recommendations
            .AsNoTracking()
            .GroupBy(x => x.BranchId)
            .Select(g => new
            {
                BranchId = g.Key,
                Positions = g.Count(),
                TotalQuantity = g.Sum(x => x.Quantity),
                CalculatedQuantity = g.Sum(x => x.CalculatedQuantity),
                MinAppliedPositions = g.Count(x =>
                    x.MinPurchaseQuantity > 0 && x.CalculatedQuantity < x.MinPurchaseQuantity)
            })
            .ToListAsync(cancellationToken);

        var branches = await _db.Branches
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);

        var summary = groups
            .Select(g => new BranchRecommendationSummary
            {
                BranchId = g.BranchId,
                BranchName = branches.TryGetValue(g.BranchId, out var name) ? name : g.BranchId,
                Positions = g.Positions,
                TotalQuantity = g.TotalQuantity,
                CalculatedQuantity = g.CalculatedQuantity,
                MinAppliedPositions = g.MinAppliedPositions
            })
            .OrderBy(x => x.BranchName)
            .ToList();

        return Ok(summary);
    }

    /// <summary>
    /// Пошаговый расчёт рекомендации с формулами. Доступность для наблюдателей
    /// определяется настройкой организации «Показывать расчёт».
    /// </summary>
    [HttpGet("{id}/calculation")]
    public async Task<ActionResult<RecommendationCalculationResponse>> GetCalculation(
        string id,
        CancellationToken cancellationToken)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);

        if (!CanViewCalculation(settings.Analysis))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Просмотр расчёта доступен администраторам и менеджерам организации.");
        }

        var recommendation = await _db.Recommendations
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (recommendation is null)
        {
            return NotFound();
        }

        return Ok(new RecommendationCalculationResponse
        {
            RecommendationId = recommendation.Id,
            Quantity = recommendation.Quantity,
            Reason = recommendation.Reason,
            Calculation = recommendation.Calculation
        });
    }

    private bool CanViewCalculation(AnalysisSettings settings) =>
        settings.CalculationVisibility != CalculationVisibilityModes.Editors
        || User.IsInRole(UserRoles.Administrator)
        || User.IsInRole(UserRoles.Manager);

    [HttpPost("analysis")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Analyze(
        [FromBody] RecommendationAnalysisRequest request,
        CancellationToken cancellationToken)
    {
        if (request.PurchasePeriod == PurchasePeriods.Custom
            && request.PurchaseTo.HasValue
            && request.PurchaseTo.Value.Date < request.TargetDate.Date)
        {
            return BadRequest("Дата окончания периода закупки раньше даты начала.");
        }

        if (request.AnalysisFrom.HasValue && request.AnalysisTo.HasValue
            && request.AnalysisFrom.Value.Date > request.AnalysisTo.Value.Date)
        {
            return BadRequest("Дата начала периода анализа позже даты окончания.");
        }

        var settings = await _settingsStore.LoadAsync(cancellationToken);

        var prompt = await _recommendationPreparationService
            .BuildPromptAsync(request, settings.Analysis, settings.Anomalies, cancellationToken);

        var progress = new Progress<int>();

        var result = await _recommendationAnalysisService
            .AnalyzeAsync(prompt, progress, cancellationToken);

        await _recommendationPreparationService.SaveRecommendationsAsync(
            prompt,
            result,
            cancellationToken);

        _cache.Invalidate(CacheKeys.Recommendations);

        var note = HttpContext.Audit();
        note.Message = $"Расчёт рекомендаций на {prompt.TargetDate:dd.MM.yyyy}: {result.Count} позиций, " +
                       $"закупка {prompt.PurchaseFrom:dd.MM.yyyy}–{prompt.PurchaseTo:dd.MM.yyyy}";

        if (_recommendationAnalysisService.FailedBatches > 0)
        {
            note.Level = Models.AuditLevel.Warning;
            note.Message += $". ИИ-модель не обработала пакетов: {_recommendationAnalysisService.FailedBatches}, " +
                            "для них сохранены расчётные значения";
            note.Details = _recommendationAnalysisService.LastError;
        }

        return Ok(new
        {
            prompt.AnalysisFrom,
            prompt.AnalysisTo,
            prompt.PurchaseFrom,
            prompt.PurchaseTo,
            prompt.PurchasePeriod,
            Count = result.Count
        });
    }
}

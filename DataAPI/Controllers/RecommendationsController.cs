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
    private readonly SupplierSelectionService _suppliers;

    public RecommendationsController(
        PharmacyDbContext db,
        IDataCache cache,
        RecommendationPreparationService recommendationPreparationService,
        RecommendationAnalysisService recommendationAnalysisService,
        OrganizationSettingsStore settingsStore,
        SupplierSelectionService suppliers)
    {
        _suppliers = suppliers;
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
        [FromQuery] string? supplierId = null,
        [FromQuery] string? ordered = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var productId = search;

        var cacheKey = CacheKeys.Paged(
            CacheKeys.Recommendations,
            page,
            pageSize,
            $"{productId}|branch={branchId}|group={groupId}|category={categoryId}|supplier={supplierId}|ordered={ordered}",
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

        // Отбор по включению в заказы поставщикам: yes — в заказе, no — не заказано.
        if (ordered == "yes")
        {
            query = query.Where(x => x.PurchaseOrderId != null);
        }
        else if (ordered == "no")
        {
            query = query.Where(x => x.PurchaseOrderId == null);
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

        // supplierId = «none» — позиции без поставщика.
        if (supplierId == "none")
        {
            query = query.Where(x => x.SupplierId == null);
        }
        else if (!string.IsNullOrWhiteSpace(supplierId))
        {
            query = query.Where(x => x.SupplierId == supplierId);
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

            nameof(Recommendation.SupplierId) => sortDescending
                ? query.OrderByDescending(x => x.SupplierId)
                : query.OrderBy(x => x.SupplierId),

            nameof(Recommendation.SupplierAmount) => sortDescending
                ? query.OrderByDescending(x => x.SupplierAmount)
                : query.OrderBy(x => x.SupplierAmount),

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
        recommendation.Calculation = null;

        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var requestedSupplier = recommendation.SupplierId;
        SupplierSelectionService.Clear(recommendation, string.Empty);

        var catalog = await _suppliers.LoadCatalogAsync(settings.Suppliers, recommendation.Date, [recommendation.ProductId], cancellationToken);
        var choice = !string.IsNullOrWhiteSpace(requestedSupplier)
            ? _suppliers.ChooseManual(catalog, recommendation.ProductId, recommendation.BranchId, recommendation.Quantity, requestedSupplier, User.Identity?.Name ?? string.Empty)
            : settings.Suppliers.AutoSelect
                ? _suppliers.Choose(catalog, recommendation.ProductId, recommendation.BranchId, recommendation.Quantity)
                : null;

        if (choice is not null)
        {
            SupplierSelectionService.Apply(recommendation, choice);
        }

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

        var supplierChanged = (recommendation.SupplierId ?? string.Empty) != (existing.SupplierId ?? string.Empty)
                              && recommendation.SupplierSelection == SupplierSelectionModes.Manual;
        var positionChanged = existing.Quantity != recommendation.Quantity
                              || existing.ProductId != recommendation.ProductId
                              || existing.BranchId != recommendation.BranchId;

        existing.Date = recommendation.Date;
        existing.ProductId = recommendation.ProductId;
        existing.BranchId = recommendation.BranchId;
        existing.Quantity = recommendation.Quantity;
        existing.Reason = recommendation.Reason;

        // Количество или товар изменились — пересчитываем количество и сумму у поставщика.
        if (positionChanged || supplierChanged)
        {
            var settings = await _settingsStore.LoadAsync(cancellationToken);
            var catalog = await _suppliers.LoadCatalogAsync(settings.Suppliers, existing.Date, [existing.ProductId], cancellationToken);
            var manualSupplier = supplierChanged ? recommendation.SupplierId
                : existing.SupplierSelection == SupplierSelectionModes.Manual ? existing.SupplierId : null;

            ApplyChoice(existing, string.IsNullOrWhiteSpace(manualSupplier)
                ? settings.Suppliers.AutoSelect || existing.SupplierId is not null
                    ? _suppliers.Choose(catalog, existing.ProductId, existing.BranchId, existing.Quantity)
                    : null
                : _suppliers.ChooseManual(catalog, existing.ProductId, existing.BranchId, existing.Quantity, manualSupplier, User.Identity?.Name ?? string.Empty));
        }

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
                    x.MinPurchaseQuantity > 0 && x.CalculatedQuantity < x.MinPurchaseQuantity),
                Amount = g.Sum(x => x.SupplierAmount ?? 0),
                WithoutSupplier = g.Count(x => x.SupplierId == null)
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
                MinAppliedPositions = g.MinAppliedPositions,
                Amount = g.Amount,
                WithoutSupplier = g.WithoutSupplier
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

    /// <summary>Предложения поставщиков по позиции рекомендации — для ручного выбора.</summary>
    [HttpGet("{id}/offers")]
    public async Task<ActionResult<SupplierOffersResponse>> GetOffers(string id, CancellationToken cancellationToken)
    {
        var recommendation = await _db.Recommendations
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (recommendation is null)
        {
            return NotFound();
        }

        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var catalog = await _suppliers.LoadCatalogAsync(settings.Suppliers, recommendation.Date, [recommendation.ProductId], cancellationToken);
        var choice = _suppliers.Choose(catalog, recommendation.ProductId, recommendation.BranchId, recommendation.Quantity);

        foreach (var offer in choice.Offers)
        {
            // В списке отмечается текущий выбор рекомендации, а не результат алгоритма.
            offer.IsSelected = offer.SupplierId == recommendation.SupplierId;
        }

        return Ok(new SupplierOffersResponse
        {
            ProductId = recommendation.ProductId,
            BranchId = recommendation.BranchId,
            Quantity = recommendation.Quantity,
            Algorithm = settings.Suppliers.Algorithm,
            AlgorithmTitle = SupplierAlgorithms.Title(settings.Suppliers.Algorithm),
            PinnedSupplierId = catalog.FindPin(recommendation.ProductId, recommendation.BranchId)?.SupplierId,
            RecommendedSupplierId = choice.Selected?.SupplierId,
            RecommendedReason = choice.Reason,
            Offers = [.. choice.Offers]
        });
    }

    /// <summary>
    /// Ручной выбор поставщика для одной или нескольких рекомендаций. Пустой поставщик —
    /// вернуть автоматический подбор. Pin — дополнительно закрепить поставщика за товаром.
    /// </summary>
    [HttpPut("suppliers")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<SupplierAssignResult>> AssignSupplier(
        [FromBody] SupplierAssignRequest request,
        CancellationToken cancellationToken)
    {
        var ids = request.RecommendationIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();

        if (ids.Count == 0)
        {
            return BadRequest("Не выбраны рекомендации.");
        }

        Supplier? supplier = null;

        if (!string.IsNullOrWhiteSpace(request.SupplierId))
        {
            supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.SupplierId, cancellationToken);

            if (supplier is null)
            {
                return BadRequest("Поставщик не найден.");
            }

            if (!supplier.IsActive)
            {
                return BadRequest($"Поставщик «{supplier.Name}» неактивен.");
            }
        }

        var recommendations = await _db.Recommendations
            .Where(x => ids.Contains(x.Id))
            .ToListAsync(cancellationToken);

        var userName = User.Identity?.Name ?? string.Empty;
        var result = new SupplierAssignResult();

        if (supplier is not null && request.Pin)
        {
            foreach (var key in recommendations
                         .Select(x => (x.ProductId, Branch: request.PinAllBranches ? ProductSupplier.AllBranches : x.BranchId))
                         .Distinct())
            {
                var pinId = ProductSupplier.BuildId(key.ProductId, key.Branch);
                var pin = await _db.ProductSuppliers.FirstOrDefaultAsync(x => x.Id == pinId, cancellationToken);

                if (pin is null)
                {
                    _db.ProductSuppliers.Add(new ProductSupplier
                    {
                        Id = pinId,
                        ProductId = key.ProductId,
                        BranchId = key.Branch,
                        SupplierId = supplier.Id,
                        CreatedBy = userName,
                        CreatedAt = DateTime.UtcNow
                    });
                }
                else
                {
                    pin.SupplierId = supplier.Id;
                    pin.CreatedBy = userName;
                    pin.CreatedAt = DateTime.UtcNow;
                }

                result.Pinned++;
            }

            await _db.SaveChangesAsync(cancellationToken);
        }

        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var catalog = await _suppliers.LoadCatalogAsync(
            settings.Suppliers,
            null,
            recommendations.Select(x => x.ProductId).ToList(),
            cancellationToken);

        foreach (var recommendation in recommendations)
        {
            var choice = supplier is null || request.Pin
                ? _suppliers.Choose(catalog, recommendation.ProductId, recommendation.BranchId, recommendation.Quantity)
                : _suppliers.ChooseManual(catalog, recommendation.ProductId, recommendation.BranchId,
                    recommendation.Quantity, supplier.Id, userName);

            if (choice is null || (supplier is not null && choice.Selected?.SupplierId != supplier.Id))
            {
                result.WithoutPrice++;
                continue;
            }

            ApplyChoice(recommendation, choice);
            result.Updated++;
        }

        await _db.SaveChangesAsync(cancellationToken);
        _cache.Invalidate(CacheKeys.Recommendations);

        var note = HttpContext.Audit();
        note.Message = supplier is null
            ? $"Автоподбор поставщика для {result.Updated} рекомендаций"
            : $"Поставщик «{supplier.Name}» назначен вручную для {result.Updated} рекомендаций" +
              (result.Pinned > 0 ? $", закреплено за товарами: {result.Pinned}" : string.Empty);

        if (result.WithoutPrice > 0)
        {
            note.Level = Models.AuditLevel.Warning;
            note.Message += $". Без действующей цены поставщика: {result.WithoutPrice}";
        }

        return Ok(result);
    }

    /// <summary>Повторный подбор поставщиков (после загрузки цен или смены алгоритма).</summary>
    [HttpPost("suppliers/reselect")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<SupplierAssignResult>> ReselectSuppliers(
        [FromBody] SupplierReselectRequest request,
        CancellationToken cancellationToken)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var query = _db.Recommendations.AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.BranchId))
        {
            query = query.Where(x => x.BranchId == request.BranchId);
        }

        var recommendations = await query.ToListAsync(cancellationToken);
        var catalog = await _suppliers.LoadCatalogAsync(settings.Suppliers, null, null, cancellationToken);
        var result = new SupplierAssignResult();

        foreach (var recommendation in recommendations)
        {
            SupplierChoice? choice = null;

            if (recommendation.SupplierSelection == SupplierSelectionModes.Manual && recommendation.SupplierId is not null)
            {
                if (!request.IncludeManual)
                {
                    // Ручной выбор сохраняется, обновляются только цена и сумма.
                    choice = _suppliers.ChooseManual(catalog, recommendation.ProductId, recommendation.BranchId,
                        recommendation.Quantity, recommendation.SupplierId, "ранее");

                    if (choice is not null)
                    {
                        ApplyChoice(recommendation, choice);
                        result.Updated++;
                        continue;
                    }
                }
            }

            choice = _suppliers.Choose(catalog, recommendation.ProductId, recommendation.BranchId, recommendation.Quantity);
            ApplyChoice(recommendation, choice);

            if (choice.Selected is null)
            {
                result.WithoutPrice++;
            }
            else
            {
                result.Updated++;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
        _cache.Invalidate(CacheKeys.Recommendations);

        var note = HttpContext.Audit();
        note.Message = $"Подбор поставщиков ({SupplierAlgorithms.Title(settings.Suppliers.Algorithm)}): " +
                       $"назначено {result.Updated}, без поставщика {result.WithoutPrice}";

        if (result.WithoutPrice > 0)
        {
            note.Level = Models.AuditLevel.Warning;
        }

        return Ok(result);
    }

    /// <summary>
    /// Применяет выбор к отслеживаемой рекомендации. Расчёт (jsonb) копируется,
    /// чтобы EF Core зафиксировал изменение документа.
    /// </summary>
    private static void ApplyChoice(Recommendation recommendation, SupplierChoice? choice)
    {
        if (recommendation.Calculation is not null)
        {
            recommendation.Calculation = System.Text.Json.JsonSerializer.Deserialize<RecommendationCalculation>(
                System.Text.Json.JsonSerializer.Serialize(recommendation.Calculation))!;
        }

        if (choice is null)
        {
            SupplierSelectionService.Clear(recommendation, string.Empty);
            return;
        }

        SupplierSelectionService.Apply(recommendation, choice);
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
            .BuildPromptAsync(request, settings, cancellationToken);

        var progress = new Progress<int>();

        var result = await _recommendationAnalysisService
            .AnalyzeAsync(prompt, progress, cancellationToken);

        await _recommendationPreparationService.SaveRecommendationsAsync(
            prompt,
            result,
            settings.Suppliers,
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

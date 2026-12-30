using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

/// <summary>
/// Аналитические отчёты: ABC/XYZ-анализ и аномальные продажи.
/// </summary>
[ApiController]
[Authorize]
[Route("api/reports")]
public class ReportsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly SalesReportService _reports;
    private readonly IDataCache _cache;
    private readonly ITenantContext _tenant;
    private readonly PurchaseReportService _purchases;
    private readonly SeasonalityService _seasonality;
    private readonly OrganizationSettingsStore _settings;

    public ReportsController(
        PharmacyDbContext db,
        SalesReportService reports,
        IDataCache cache,
        ITenantContext tenant,
        PurchaseReportService purchases,
        SeasonalityService seasonality,
        OrganizationSettingsStore settings)
    {
        _purchases = purchases;
        _seasonality = seasonality;
        _settings = settings;
        _db = db;
        _reports = reports;
        _cache = cache;
        _tenant = tenant;
    }

    /// <summary>Годовые профили сезонности товаров (индексы месяцев) по настройкам организации.</summary>
    [HttpGet("seasonality")]
    public async Task<ActionResult<SeasonalityReport>> Seasonality(
        [FromQuery] string? groupId = null,
        [FromQuery] string? search = null,
        [FromQuery] int? historyYears = null,
        CancellationToken cancellationToken = default)
    {
        var settings = (await _settings.LoadAsync(cancellationToken)).Seasonality;

        if (historyYears is >= 1 and <= 5)
        {
            settings.HistoryYears = historyYears.Value;
        }

        return Ok(await _seasonality.BuildReportAsync(settings, groupId, search, cancellationToken));
    }

    /// <summary>
    /// Данные печатных форм закупок: заказы поставщикам, сводная ведомость, анализ выбора поставщиков.
    /// </summary>
    [HttpPost("purchases")]
    public async Task<ActionResult<PurchaseReport>> Purchases(
        [FromBody] PurchaseReportRequest request,
        CancellationToken cancellationToken)
    {
        var report = await _purchases.BuildAsync(request, cancellationToken);

        HttpContext.Audit().Message = $"Печатная форма закупок: {report.Lines.Count} позиций, " +
                                      $"{report.Suppliers.Count} поставщиков, сумма {report.TotalAmount:0.00}";

        return Ok(report);
    }

    /// <summary>ABC/XYZ-анализ ассортимента за период.</summary>
    [HttpPost("abc-xyz")]
    public async Task<ActionResult<AbcXyzReport>> AbcXyz(
        [FromBody] AbcXyzRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var report = await _reports.BuildAbcXyzAsync(request ?? new AbcXyzRequest(), cancellationToken);

            HttpContext.Audit().Message =
                $"ABC/XYZ-анализ {report.From:dd.MM.yyyy}–{report.To:dd.MM.yyyy}: {report.ProductCount} товаров, " +
                $"критерий «{report.CriterionTitle}»";

            return Ok(report);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Аномальные продажи. status: All | Applied | Detected | Manual | Pending (выявлены, решение не принято).
    /// </summary>
    [HttpGet("anomalies")]
    public async Task<ActionResult<SalesAnomalyList>> Anomalies(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? branchId = null,
        [FromQuery] string? productId = null,
        [FromQuery] string? groupId = null,
        [FromQuery] string? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _reports.GetAnomaliesAsync(
                from, to,
                NullIfEmpty(branchId), NullIfEmpty(productId), NullIfEmpty(groupId), NullIfEmpty(status),
                page, pageSize, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>Дневной ряд продаж товара в филиале с отметкой аномалий.</summary>
    [HttpGet("anomalies/series")]
    public async Task<ActionResult<SalesSeries>> Series(
        [FromQuery] string productId,
        [FromQuery] string branchId,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productId) || string.IsNullOrWhiteSpace(branchId))
        {
            return BadRequest("Укажите товар и филиал.");
        }

        try
        {
            return Ok(await _reports.GetSeriesAsync(productId, branchId, from, to, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Решение пользователя по дню продаж: Exclude — исключить как аномалию,
    /// Keep — учитывать как обычные продажи, пусто — вернуть автоматическое выявление.
    /// </summary>
    [HttpPut("anomalies/mark")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Mark(
        [FromBody] SalesAnomalyMarkRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ProductId) || request.Date == default)
        {
            return BadRequest("Укажите товар и дату.");
        }

        var branchId = string.IsNullOrWhiteSpace(request.BranchId) ? Branch.DefaultId : request.BranchId;
        var date = request.Date.Date;
        var decision = string.IsNullOrWhiteSpace(request.Decision) ? null : request.Decision;

        if (decision is not null && !AnomalyDecisions.IsValid(decision))
        {
            return BadRequest("Решение должно быть Exclude или Keep.");
        }

        var product = await _db.Products.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.ProductId, cancellationToken);

        if (product is null)
        {
            return BadRequest("Товар не найден.");
        }

        var id = SalesAnomalyMark.BuildId(request.ProductId, branchId, date);
        var existing = await _db.SalesAnomalyMarks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (decision is null)
        {
            if (existing is not null)
            {
                _db.SalesAnomalyMarks.Remove(existing);
                await _db.SaveChangesAsync(cancellationToken);
            }

            HttpContext.Audit().Message = $"Снято решение по продажам «{product.Name}» за {date:dd.MM.yyyy}";
            _cache.Invalidate(CacheKeys.Recommendations);

            return NoContent();
        }

        if (existing is null)
        {
            existing = new SalesAnomalyMark
            {
                Id = id,
                ProductId = request.ProductId,
                BranchId = branchId,
                Date = date
            };

            _db.SalesAnomalyMarks.Add(existing);
        }

        existing.Decision = decision;
        existing.Comment = request.Comment?.Trim() ?? string.Empty;
        existing.CreatedBy = _tenant.Login;
        existing.CreatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);

        HttpContext.Audit().Message = decision == AnomalyDecisions.Exclude
            ? $"Продажи «{product.Name}» за {date:dd.MM.yyyy} отмечены как аномальные"
            : $"Продажи «{product.Name}» за {date:dd.MM.yyyy} отмечены как обычные";

        return NoContent();
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

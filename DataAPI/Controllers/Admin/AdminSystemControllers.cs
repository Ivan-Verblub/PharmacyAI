using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Infrastructure.Auth;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DataAPI.Controllers.Admin;

/// <summary>Активные сеансы (пользователи в системе).</summary>
[ApiController]
[Route("api/admin/sessions")]
[Authorize(Policy = AuthPolicies.Admin)]
public class AdminSessionsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly SessionService _sessions;
    private readonly ITenantContext _tenant;
    private readonly AuthOptions _options;

    public AdminSessionsController(PharmacyDbContext db, SessionService sessions, ITenantContext tenant, IOptions<AuthOptions> options)
    {
        _db = db;
        _sessions = sessions;
        _tenant = tenant;
        _options = options.Value;
    }

    /// <summary>
    /// Открытые сеансы. По умолчанию — только активные (обращения за последние
    /// Auth:ActiveUserWindowMinutes минут); all=true — все незавершённые.
    /// </summary>
    [HttpGet]
    [SkipAudit]
    public async Task<ActionResult<IReadOnlyList<SessionDto>>> GetActive([FromQuery] bool all, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var border = now.AddMinutes(-Math.Max(1, _options.ActiveUserWindowMinutes));

        var query = _db.UserSessions.AsNoTracking()
            .Where(s => s.RevokedAt == null && s.ExpiresAt > now && s.User!.IsActive);

        if (!all)
        {
            query = query.Where(s => s.LastActivityAt >= border);
        }

        var items = await query
            .OrderByDescending(s => s.LastActivityAt)
            .Select(s => new SessionDto
            {
                Id = s.Id,
                UserId = s.UserId,
                Login = s.User!.Login,
                Role = s.User.Role,
                OrganizationId = s.User.OrganizationId,
                OrganizationName = s.User.Organization!.Name,
                Client = s.Client,
                CreatedAt = s.CreatedAt,
                LastActivityAt = s.LastActivityAt,
                ExpiresAt = s.ExpiresAt,
                IpAddress = s.IpAddress,
                UserAgent = s.UserAgent
            })
            .ToListAsync(cancellationToken);

        return Ok(items);
    }

    [HttpPost("{id:guid}/revoke")]
    public async Task<IActionResult> RevokeSession(Guid id, CancellationToken cancellationToken)
    {
        if (id == _tenant.SessionId)
        {
            return BadRequest("Чтобы завершить текущий сеанс, выполните выход.");
        }

        var login = await _db.UserSessions.Where(s => s.Id == id).Select(s => s.User!.Login).FirstOrDefaultAsync(cancellationToken);

        if (login is null)
        {
            return NotFound("Сеанс не найден.");
        }

        await _sessions.RevokeAsync(_db, q => q.Where(s => s.Id == id), cancellationToken);

        HttpContext.Audit().Message = $"Завершён сеанс пользователя {login}";

        return NoContent();
    }
}

/// <summary>Системные настройки: ИИ-модель и журналирование.</summary>
[ApiController]
[Route("api/admin/settings")]
[Authorize(Policy = AuthPolicies.Admin)]
public class AdminSettingsController : ControllerBase
{
    private readonly SystemSettingsStore _store;
    private readonly ITenantContext _tenant;
    private readonly PurchaseOrderSendingService _sending;

    public AdminSettingsController(SystemSettingsStore store, ITenantContext tenant, PurchaseOrderSendingService sending)
    {
        _store = store;
        _tenant = tenant;
        _sending = sending;
    }

    /// <summary>Настройки почтового сервера. Пароль не возвращается — только признак HasPassword.</summary>
    [HttpGet("smtp")]
    public async Task<ActionResult<SmtpSettings>> GetSmtp(CancellationToken cancellationToken)
    {
        var settings = await _store.GetSmtpAsync(cancellationToken);
        settings.HasPassword = !string.IsNullOrEmpty(settings.Password);
        settings.Password = string.Empty;
        return Ok(settings);
    }

    [HttpPut("smtp")]
    public async Task<IActionResult> UpdateSmtp(SmtpSettings settings, CancellationToken cancellationToken)
    {
        var error = ValidateSmtp(settings);

        if (error is not null)
        {
            return BadRequest(error);
        }

        await _store.SaveSmtpAsync(settings, _tenant.Login, cancellationToken);

        HttpContext.Audit().Message = settings.Enabled
            ? $"Изменены настройки почты: {settings.Host}:{settings.Port}, отправитель {settings.FromAddress}"
            : "Отправка почты выключена";

        return NoContent();
    }

    /// <summary>Тестовое письмо с переданными (ещё не сохранёнными) настройками.</summary>
    [HttpPost("smtp/test")]
    public async Task<IActionResult> TestSmtp([FromBody] SmtpTestRequest request, CancellationToken cancellationToken)
    {
        var settings = request.Settings;
        var error = ValidateSmtp(settings);

        if (error is null && PurchaseOrderSendingService.ParseAddresses(request.To).Count == 0)
        {
            error = "Укажите адрес для тестового письма.";
        }

        if (error is not null)
        {
            return BadRequest(error);
        }

        if (string.IsNullOrEmpty(settings.Password))
        {
            settings.Password = (await _store.GetSmtpAsync(cancellationToken)).Password;
        }

        try
        {
            await _sending.SendTestAsync(settings, request.To.Trim(), cancellationToken);
        }
        catch (PurchaseOrderException ex)
        {
            HttpContext.Audit().Level = AuditLevel.Warning;
            HttpContext.Audit().Message = "Ошибка тестового письма";
            HttpContext.Audit().Details = ex.Message;
            return BadRequest(ex.Message);
        }

        HttpContext.Audit().Message = $"Отправлено тестовое письмо на {request.To.Trim()}";
        return NoContent();
    }

    private static string? ValidateSmtp(SmtpSettings settings)
    {
        settings.Host = settings.Host?.Trim() ?? string.Empty;
        settings.FromAddress = settings.FromAddress?.Trim() ?? string.Empty;
        settings.UserName = settings.UserName?.Trim() ?? string.Empty;

        if (settings.Security is not ("Auto" or "StartTls" or "SslOnConnect" or "None"))
        {
            return "Неизвестный режим защиты соединения.";
        }

        if (!settings.Enabled)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            return "Укажите адрес SMTP-сервера.";
        }

        if (settings.Port is < 1 or > 65535)
        {
            return "Порт должен быть от 1 до 65535.";
        }

        if (PurchaseOrderSendingService.ParseAddresses(settings.FromAddress).Count != 1)
        {
            return "Укажите адрес отправителя.";
        }

        if (settings.TimeoutSeconds is < 5 or > 300)
        {
            return "Таймаут — от 5 до 300 секунд.";
        }

        return null;
    }

    [HttpGet("ai")]
    public async Task<ActionResult<AiSettings>> GetAi(CancellationToken cancellationToken) =>
        Ok(await _store.GetAiAsync(cancellationToken));

    [HttpPut("ai")]
    public async Task<IActionResult> UpdateAi(AiSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)
            || !Uri.TryCreate(settings.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return BadRequest("Укажите адрес API модели (http или https).");
        }

        if (string.IsNullOrWhiteSpace(settings.Model))
        {
            return BadRequest("Укажите модель.");
        }

        if (settings.TimeoutSeconds is <= 0 or > 3600)
        {
            return BadRequest("Таймаут должен быть от 1 до 3600 секунд.");
        }

        settings.BaseUrl = settings.BaseUrl.Trim();
        settings.Model = settings.Model.Trim();

        await _store.SaveAiAsync(settings, _tenant.Login, cancellationToken);

        HttpContext.Audit().Message = $"Изменены настройки ИИ: {settings.Provider}, модель {settings.Model}, {settings.BaseUrl}";

        return NoContent();
    }

    [HttpGet("logging")]
    public async Task<ActionResult<LoggingSettings>> GetLogging(CancellationToken cancellationToken) =>
        Ok(await _store.GetLoggingAsync(cancellationToken));

    [HttpPut("logging")]
    public async Task<IActionResult> UpdateLogging(LoggingSettings settings, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(settings.MinimumLevel))
        {
            return BadRequest("Неизвестный уровень журналирования.");
        }

        if (settings.RetentionDays is < 0 or > 3650)
        {
            return BadRequest("Срок хранения должен быть от 0 до 3650 дней.");
        }

        // Изменение настроек журнала — событие класса «Внимание»; оно записывается
        // и тогда, когда новый минимальный уровень выше.
        HttpContext.Audit().Level = settings.MinimumLevel > AuditLevel.Warning ? settings.MinimumLevel : AuditLevel.Warning;
        HttpContext.Audit().Message =
            $"Изменены настройки журналирования: уровень «{AuditLevelNames.Name(settings.MinimumLevel)}», " +
            $"просмотр данных — {(settings.LogReadOperations ? "записывать" : "не записывать")}, " +
            $"хранить {(settings.RetentionDays == 0 ? "бессрочно" : settings.RetentionDays + " дн.")}";

        await _store.SaveLoggingAsync(settings, _tenant.Login, cancellationToken);

        return NoContent();
    }
}

public class SmtpTestRequest
{
    public SmtpSettings Settings { get; set; } = new();
    public string To { get; set; } = string.Empty;
}

/// <summary>Журнал действий пользователей.</summary>
[ApiController]
[Route("api/admin/audit")]
[Authorize(Policy = AuthPolicies.Admin)]
public class AdminAuditController : ControllerBase
{
    private readonly PharmacyDbContext _db;

    public AdminAuditController(PharmacyDbContext db) => _db = db;

    [HttpGet]
    [SkipAudit]
    public async Task<ActionResult<AuditPageDto>> Get(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] AuditLevel? level = null,
        [FromQuery] bool levelAndAbove = false,
        [FromQuery] Guid? organizationId = null,
        [FromQuery] string? login = null,
        [FromQuery] string? search = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 500);

        var query = _db.AuditLog.AsNoTracking();

        if (level.HasValue)
        {
            query = levelAndAbove ? query.Where(x => x.Level >= level.Value) : query.Where(x => x.Level == level.Value);
        }

        if (organizationId.HasValue)
        {
            query = query.Where(x => x.OrganizationId == organizationId.Value);
        }

        if (!string.IsNullOrWhiteSpace(login))
        {
            var pattern = Common.QueryHelpers.ContainsPattern(login.Trim());
            query = query.Where(x => EF.Functions.ILike(x.Login, pattern));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = Common.QueryHelpers.ContainsPattern(search.Trim());
            query = query.Where(x => EF.Functions.ILike(x.Message, pattern)
                                     || EF.Functions.ILike(x.Entity, pattern)
                                     || EF.Functions.ILike(x.Path, pattern));
        }

        // Границы периода приходят в UTC.
        if (from.HasValue)
        {
            query = query.Where(x => x.CreatedAt >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(x => x.CreatedAt < to.Value);
        }

        var total = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new AuditPageDto { Items = items, TotalCount = total, Page = page, PageSize = pageSize });
    }
}

/// <summary>Сводка для главной страницы админ-панели.</summary>
[ApiController]
[Route("api/admin/stats")]
[Authorize(Policy = AuthPolicies.Admin)]
public class AdminStatsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly AuthOptions _options;

    public AdminStatsController(PharmacyDbContext db, IOptions<AuthOptions> options)
    {
        _db = db;
        _options = options.Value;
    }

    [HttpGet]
    [SkipAudit]
    public async Task<ActionResult<AdminStatsDto>> Get(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var window = Math.Max(1, _options.ActiveUserWindowMinutes);
        var border = now.AddMinutes(-window);
        var day = now.AddDays(-1);

        var openSessions = _db.UserSessions.Where(s => s.RevokedAt == null && s.ExpiresAt > now && s.User!.IsActive);

        var levels = await _db.AuditLog.AsNoTracking()
            .Where(x => x.CreatedAt >= day)
            .GroupBy(x => x.Level)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        return Ok(new AdminStatsDto
        {
            Organizations = await _db.Organizations.CountAsync(cancellationToken),
            ActiveOrganizations = await _db.Organizations.CountAsync(o => o.IsActive, cancellationToken),
            Users = await _db.Users.CountAsync(cancellationToken),
            ActiveUsers = await _db.Users.CountAsync(u => u.IsActive && u.Organization!.IsActive, cancellationToken),
            OnlineUsers = await openSessions.Where(s => s.LastActivityAt >= border).Select(s => s.UserId).Distinct().CountAsync(cancellationToken),
            OpenSessions = await openSessions.CountAsync(cancellationToken),
            ActiveUserWindowMinutes = window,
            Information24h = levels.FirstOrDefault(l => l.Key == AuditLevel.Information)?.Count ?? 0,
            Warnings24h = levels.FirstOrDefault(l => l.Key == AuditLevel.Warning)?.Count ?? 0,
            Errors24h = levels.FirstOrDefault(l => l.Key == AuditLevel.Error)?.Count ?? 0
        });
    }
}

public static class AuditLevelNames
{
    public static string Name(AuditLevel level) => level switch
    {
        AuditLevel.Information => "Информация",
        AuditLevel.Warning => "Внимание",
        AuditLevel.Error => "Ошибка",
        _ => level.ToString()
    };
}

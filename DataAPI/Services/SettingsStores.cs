using System.Text.Json;
using System.Text.Json.Serialization;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DataAPI.Services;

internal static class SettingsJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
}

/// <summary>
/// Системные настройки (ИИ, журналирование) в таблице system_settings.
/// Значения кешируются в памяти; при отсутствии записи используются значения конфигурации.
/// </summary>
public class SystemSettingsStore
{
    public const string AiKey = "ai";
    public const string LoggingKey = "logging";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AiSettings _defaultAi;
    private readonly LoggingSettings _defaultLogging;
    private readonly ILogger<SystemSettingsStore> _logger;

    private volatile AiSettings? _ai;
    private volatile LoggingSettings? _logging;

    public SystemSettingsStore(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<SystemSettingsStore> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _defaultAi = configuration.GetSection("Integration:Ai").Get<AiSettings>() ?? new AiSettings();
        _defaultLogging = configuration.GetSection("AuditLog").Get<LoggingSettings>() ?? new LoggingSettings();
    }

    /// <summary>Последнее известное значение настроек журнала (без обращения к базе).</summary>
    public LoggingSettings CurrentLogging => _logging ?? _defaultLogging;

    public async Task<AiSettings> GetAiAsync(CancellationToken cancellationToken = default) =>
        _ai ??= await LoadAsync(AiKey, _defaultAi, cancellationToken);

    public async Task<LoggingSettings> GetLoggingAsync(CancellationToken cancellationToken = default) =>
        _logging ??= await LoadAsync(LoggingKey, _defaultLogging, cancellationToken);

    public async Task SaveAiAsync(AiSettings settings, string updatedBy, CancellationToken cancellationToken = default)
    {
        await SaveAsync(AiKey, settings, updatedBy, cancellationToken);
        _ai = SettingsJson.Clone(settings);
    }

    public async Task SaveLoggingAsync(LoggingSettings settings, string updatedBy, CancellationToken cancellationToken = default)
    {
        await SaveAsync(LoggingKey, settings, updatedBy, cancellationToken);
        _logging = SettingsJson.Clone(settings);
    }

    private async Task<T> LoadAsync<T>(string key, T fallback, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PharmacyDbContext>();

            var json = await db.SystemSettings.AsNoTracking()
                .Where(x => x.Key == key)
                .Select(x => x.Value)
                .FirstOrDefaultAsync(cancellationToken);

            return json is null
                ? SettingsJson.Clone(fallback)
                : JsonSerializer.Deserialize<T>(json, SettingsJson.Options) ?? SettingsJson.Clone(fallback);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Не удалось прочитать системную настройку {Key}. Используются значения конфигурации.", key);
            return SettingsJson.Clone(fallback);
        }
    }

    private async Task SaveAsync<T>(string key, T value, string updatedBy, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PharmacyDbContext>();

        var record = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == key, cancellationToken);

        if (record is null)
        {
            record = new SystemSetting { Key = key };
            db.SystemSettings.Add(record);
        }

        record.Value = JsonSerializer.Serialize(value, SettingsJson.Options);
        record.UpdatedAt = DateTime.UtcNow;
        record.UpdatedBy = updatedBy;

        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
/// Настройки импорта и анализа организаций (таблица organization_settings).
/// Если организация ещё не сохраняла настройки, возвращаются значения секции Integration.
/// </summary>
public class OrganizationSettingsStore
{
    private readonly PharmacyDbContext _db;
    private readonly ITenantContext _tenant;
    private readonly IntegrationSettings _defaults;

    public OrganizationSettingsStore(
        PharmacyDbContext db,
        ITenantContext tenant,
        IOptions<IntegrationSettings> defaults)
    {
        _db = db;
        _tenant = tenant;
        _defaults = defaults.Value;
    }

    public Task<IntegrationSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(_tenant.RequireOrganizationId(), cancellationToken);

    public async Task<IntegrationSettings> LoadAsync(Guid organizationId, CancellationToken cancellationToken = default)
    {
        var json = await _db.OrganizationSettings.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);

        return json is null
            ? SettingsJson.Clone(_defaults)
            : JsonSerializer.Deserialize<IntegrationSettings>(json, SettingsJson.Options) ?? SettingsJson.Clone(_defaults);
    }

    public async Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default)
    {
        var organizationId = _tenant.RequireOrganizationId();

        var record = await _db.OrganizationSettings
            .FirstOrDefaultAsync(x => x.OrganizationId == organizationId, cancellationToken);

        if (record is null)
        {
            record = new OrganizationSettingsRecord { OrganizationId = organizationId };
            _db.OrganizationSettings.Add(record);
        }

        record.Value = JsonSerializer.Serialize(settings, SettingsJson.Options);
        record.UpdatedAt = DateTime.UtcNow;
        record.UpdatedBy = _tenant.Login;

        await _db.SaveChangesAsync(cancellationToken);
    }
}

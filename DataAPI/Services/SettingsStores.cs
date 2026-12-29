using System.Text.Json.Nodes;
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
    public const string SmtpKey = "smtp";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AiSettings _defaultAi;
    private readonly LoggingSettings _defaultLogging;
    private readonly SmtpSettings _defaultSmtp;
    private readonly ILogger<SystemSettingsStore> _logger;

    private volatile AiSettings? _ai;
    private volatile LoggingSettings? _logging;
    private volatile SmtpSettings? _smtp;

    public SystemSettingsStore(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<SystemSettingsStore> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _defaultAi = configuration.GetSection("Integration:Ai").Get<AiSettings>() ?? new AiSettings();
        _defaultLogging = configuration.GetSection("AuditLog").Get<LoggingSettings>() ?? new LoggingSettings();
        _defaultSmtp = configuration.GetSection("Smtp").Get<SmtpSettings>() ?? new SmtpSettings();
    }

    /// <summary>Последнее известное значение настроек журнала (без обращения к базе).</summary>
    public LoggingSettings CurrentLogging => _logging ?? _defaultLogging;

    public async Task<AiSettings> GetAiAsync(CancellationToken cancellationToken = default) =>
        _ai ??= await LoadAsync(AiKey, _defaultAi, cancellationToken);

    public async Task<LoggingSettings> GetLoggingAsync(CancellationToken cancellationToken = default) =>
        _logging ??= await LoadAsync(LoggingKey, _defaultLogging, cancellationToken);

    /// <summary>Настройки почтового сервера (с паролем — только для внутреннего использования).</summary>
    public async Task<SmtpSettings> GetSmtpAsync(CancellationToken cancellationToken = default) =>
        SettingsJson.Clone(_smtp ??= await LoadAsync(SmtpKey, _defaultSmtp, cancellationToken));

    /// <summary>Сохраняет настройки почты. Пустой пароль означает «оставить прежний».</summary>
    public async Task SaveSmtpAsync(SmtpSettings settings, string updatedBy, CancellationToken cancellationToken = default)
    {
        var stored = SettingsJson.Clone(settings);

        if (string.IsNullOrEmpty(stored.Password))
        {
            stored.Password = (await GetSmtpAsync(cancellationToken)).Password;
        }

        stored.HasPassword = false;

        await SaveAsync(SmtpKey, stored, updatedBy, cancellationToken);
        _smtp = stored;
    }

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

        // Привязка конфигурации дополняет список значений по умолчанию — убираем повторы.
        _defaults.Import.Sections = _defaults.Import.Sections.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<IntegrationSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(_tenant.RequireOrganizationId(), cancellationToken);

    public async Task<IntegrationSettings> LoadAsync(Guid organizationId, CancellationToken cancellationToken = default)
    {
        var json = await _db.OrganizationSettings.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);

        if (json is null)
        {
            return SettingsJson.Clone(_defaults);
        }

        var settings = JsonSerializer.Deserialize<IntegrationSettings>(json, SettingsJson.Options) ?? SettingsJson.Clone(_defaults);
        LegacyImportSettings.Upgrade(json, settings);
        UpgradeSupplierSections(json, settings);
        return settings;
    }

    /// <summary>
    /// Настройки, сохранённые до появления поставщиков, не содержат секции suppliers:
    /// разделы импорта поставщиков и цен включаются для них автоматически.
    /// </summary>
    private static void UpgradeSupplierSections(string json, IntegrationSettings settings)
    {
        if (JsonNode.Parse(json) is JsonObject root && root.ContainsKey("suppliers"))
        {
            return;
        }

        foreach (var section in new[] { DataAPI.Services.Import.ImportSections.Suppliers, DataAPI.Services.Import.ImportSections.SupplierPrices })
        {
            if (!settings.Import.Sections.Contains(section, StringComparer.OrdinalIgnoreCase))
            {
                settings.Import.Sections.Add(section);
            }
        }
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

/// <summary>
/// Перенос прежних настроек импорта (отдельные разделы product, flow, stock… со своими файлами
/// и расписаниями) в единую настройку: каталог общих файлов, имена файлов разделов,
/// расписание первого включённого раздела. Сохраняется при следующем сохранении настроек.
/// </summary>
internal static class LegacyImportSettings
{
    private static readonly (string Key, string Section)[] Legacy =
    [
        ("unit", "units"), ("branch", "branches"), ("productGroup", "productGroups"),
        ("productCategory", "productCategories"), ("product", "products"), ("stock", "stocks"), ("flow", "flows")
    ];

    public static void Upgrade(string json, IntegrationSettings settings)
    {
        JsonObject? root;

        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (root is null || root.ContainsKey("import"))
        {
            return;
        }

        var legacy = Legacy
            .Select(x => (x.Section, Node: root[x.Key] as JsonObject))
            .Where(x => x.Node is not null && !string.IsNullOrWhiteSpace((string?)x.Node["filePath"]))
            .Select(x => (x.Section,
                Path: ((string)x.Node!["filePath"]!).Trim(),
                Enabled: (bool?)x.Node["isEnabled"] == true,
                Schedule: x.Node["schedule"]))
            .ToList();

        if (legacy.Count == 0)
        {
            return;
        }

        var import = settings.Import;
        var directories = legacy.Select(x => System.IO.Path.GetDirectoryName(x.Path) ?? string.Empty).Distinct().ToList();

        import.SourceType = ImportSourceTypes.Folder;
        import.Path = directories.Count == 1 ? directories[0] : directories.OrderBy(d => d.Length).First();
        import.FileMask = string.Join(";", legacy.Select(x => System.IO.Path.GetFileName(x.Path)).Distinct());
        import.AfterImport = ImportAfterActions.Keep;
        import.SkipUnchanged = true;
        import.DefaultMode = ImportModes.Full;
        import.Sections = legacy.Select(x => x.Section).ToList();
        import.FileNames = legacy.ToDictionary(x => x.Section, x => System.IO.Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase);
        import.IsEnabled = legacy.Any(x => x.Enabled);

        var schedule = legacy.FirstOrDefault(x => x.Enabled && (bool?)x.Schedule?["isEnabled"] == true).Schedule
                       ?? legacy.First().Schedule;

        if (schedule is not null)
        {
            import.Schedule = schedule.Deserialize<ImportScheduleSettings>(SettingsJson.Options) ?? new ImportScheduleSettings();
        }
    }
}

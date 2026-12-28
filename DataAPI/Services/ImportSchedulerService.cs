using System.Collections.Concurrent;
using DataAPI.Controllers;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

/// <summary>
/// Запланированный импорт по настройкам каждой активной организации.
/// Каждая организация обрабатывается в отдельной области DI с её контекстом,
/// поэтому импорт затрагивает только её данные. Интервал повтора
/// (RepeatIntervalSeconds) и число попыток учитываются для пары «организация — тип данных».
/// </summary>
public class ImportSchedulerService : BackgroundService
{
    private static readonly string[] EntityTypes = ["Branch", "Unit", "ProductGroup", "ProductCategory", "Product", "Flow", "Stock"];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AuditLogger _audit;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ImportSchedulerService> _logger;

    private readonly ConcurrentDictionary<(Guid Organization, string Entity), ScheduleState> _state = new();

    public ImportSchedulerService(
        IServiceScopeFactory scopeFactory,
        AuditLogger audit,
        IConfiguration configuration,
        ILogger<ImportSchedulerService> logger)
    {
        _scopeFactory = scopeFactory;
        _audit = audit;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);

                List<(Guid Id, string Name)> organizations;

                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<PharmacyDbContext>();

                    organizations = (await db.Organizations.AsNoTracking()
                            .Where(o => o.IsActive)
                            .Select(o => new { o.Id, o.Name })
                            .ToListAsync(stoppingToken))
                        .Select(o => (o.Id, o.Name))
                        .ToList();
                }

                foreach (var organization in organizations)
                {
                    await ProcessOrganizationAsync(organization.Id, organization.Name, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка при выполнении запланированного импорта.");
            }
        }
    }

    private async Task ProcessOrganizationAsync(Guid organizationId, string organizationName, CancellationToken cancellationToken)
    {
        IntegrationSettings settings;

        await using (var scope = CreateTenantScope(organizationId))
        {
            settings = await scope.ServiceProvider
                .GetRequiredService<OrganizationSettingsStore>()
                .LoadAsync(organizationId, cancellationToken);
        }

        foreach (var entityType in EntityTypes)
        {
            var importSettings = SettingsController.Select(settings, entityType);

            if (!IsDue(organizationId, entityType, importSettings))
            {
                continue;
            }

            await RunAsync(organizationId, organizationName, entityType, importSettings, cancellationToken);
        }
    }

    private bool IsDue(Guid organizationId, string entityType, ImportSettings settings)
    {
        var schedule = settings.Schedule;

        if (!settings.IsEnabled || !schedule.IsEnabled || string.IsNullOrWhiteSpace(settings.FilePath))
        {
            return false;
        }

        var now = DateTime.Now;
        var time = TimeOnly.FromDateTime(now);

        if (time < schedule.StartTime || time > schedule.EndTime)
        {
            return false;
        }

        if (schedule.RepeatMode == "Weekly"
            && !schedule.DaysOfWeek.Contains(now.DayOfWeek.ToString()))
        {
            return false;
        }

        if (schedule.RepeatMode == "Monthly"
            && schedule.DayOfMonth is int day
            && now.Day != day)
        {
            return false;
        }

        var state = _state.GetOrAdd((organizationId, entityType), _ => new ScheduleState());

        // После исчерпания попыток (при StopOnError) — до следующего дня.
        if (state.StoppedUntil is { } stoppedUntil && now < stoppedUntil)
        {
            return false;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(10, schedule.RepeatIntervalSeconds));

        return state.LastRun is not { } lastRun || now - lastRun >= interval;
    }

    private async Task RunAsync(
        Guid organizationId,
        string organizationName,
        string entityType,
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var state = _state.GetOrAdd((organizationId, entityType), _ => new ScheduleState());
        state.LastRun = DateTime.Now;

        var actor = new TenantContext();
        actor.Set(organizationId, null, "Планировщик");

        try
        {
            ImportPathGuard.Check(settings.FilePath, _configuration);

            await using var scope = CreateTenantScope(organizationId);

            var count = await scope.ServiceProvider
                .GetRequiredService<DataImportService>()
                .ImportAsync(entityType, settings, cancellationToken);

            state.Failures = 0;

            _audit.Write(AuditLevel.Information, "Импорт по расписанию",
                $"Импорт «{ImportNames.Name(entityType)}» по расписанию: загружено {count}",
                actor, ImportNames.Name(entityType), entityType, settings.FilePath);

            _logger.LogInformation(
                "Запланированный импорт {EntityType} организации {Organization} завершён. Загружено записей: {Count}.",
                entityType, organizationName, count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            state.Failures++;

            var attempts = Math.Max(1, settings.Schedule.MaxAttempts);
            var stop = settings.Schedule.StopOnError && state.Failures >= attempts;

            if (stop)
            {
                state.StoppedUntil = DateTime.Today.AddDays(1);
                state.Failures = 0;
            }

            _audit.Write(AuditLevel.Error, "Импорт по расписанию",
                $"Ошибка импорта «{ImportNames.Name(entityType)}» по расписанию: {ex.Message}"
                + (stop ? $". Попытки исчерпаны ({attempts}), импорт приостановлен до завтра" : string.Empty),
                actor, ImportNames.Name(entityType), entityType, ex.ToString());

            _logger.LogError(ex,
                "Ошибка запланированного импорта {EntityType} организации {Organization}.",
                entityType, organizationName);
        }
    }

    private AsyncServiceScope CreateTenantScope(Guid organizationId)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(organizationId, null, "Планировщик");
        return scope;
    }

    private sealed class ScheduleState
    {
        public DateTime? LastRun { get; set; }
        public int Failures { get; set; }
        public DateTime? StoppedUntil { get; set; }
    }
}

using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DataAPI.Controllers;

/// <summary>
/// Настройки импорта и анализа организации текущего пользователя.
/// Настройки ИИ-модели — общие для системы и задаются в админ-панели.
/// </summary>
[ApiController]
[Authorize]
[Route("api/settings")]
public class SettingsController : ControllerBase
{
    private static readonly string[] EntityTypes = ["ProductGroup", "ProductCategory", "Product", "Flow", "Stock", "Branch", "Unit"];

    private readonly OrganizationSettingsStore _settingsStore;
    private readonly DataImportService _importService;
    private readonly IConfiguration _configuration;

    public SettingsController(
        OrganizationSettingsStore settingsStore,
        DataImportService importService,
        IConfiguration configuration)
    {
        _settingsStore = settingsStore;
        _importService = importService;
        _configuration = configuration;
    }

    [HttpGet]
    public async Task<ActionResult<IntegrationSettings>> Get(CancellationToken cancellationToken)
    {
        return Ok(await _settingsStore.LoadAsync(cancellationToken));
    }

    [HttpPut]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> Update(
        [FromBody] IntegrationSettings settings,
        CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return BadRequest("Настройки не переданы.");
        }

        try
        {
            ValidateSettings(settings);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }

        await _settingsStore.SaveAsync(settings, cancellationToken);

        HttpContext.Audit().Message = "Изменены настройки импорта и анализа";

        return NoContent();
    }

    [HttpPost("import/{entityType}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<IActionResult> ImportNow(
        string entityType,
        CancellationToken cancellationToken)
    {
        if (!EntityTypes.Contains(entityType))
        {
            return BadRequest($"Неизвестный тип импорта: {entityType}");
        }

        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var importSettings = Select(settings, entityType);

        try
        {
            ImportPathGuard.Check(importSettings.FilePath, _configuration);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }

        var count = await _importService.ImportAsync(
            entityType,
            importSettings,
            cancellationToken);

        HttpContext.Audit().Message = $"Импорт «{ImportNames.Name(entityType)}» из {importSettings.FilePath}: загружено {count}";

        return Ok(new
        {
            entityType,
            importedCount = count
        });
    }

    public static ImportSettings Select(IntegrationSettings settings, string entityType) => entityType switch
    {
        "Branch" => settings.Branch,
        "Unit" => settings.Unit,
        "ProductGroup" => settings.ProductGroup,
        "ProductCategory" => settings.ProductCategory,
        "Product" => settings.Product,
        "Flow" => settings.Flow,
        "Stock" => settings.Stock,
        _ => throw new NotSupportedException($"Неизвестный тип импорта: {entityType}")
    };

    private void ValidateSettings(IntegrationSettings settings)
    {
        ValidateImportSettings(settings.Product, "товаров");
        ValidateImportSettings(settings.Flow, "движений");
        ValidateImportSettings(settings.Stock, "остатков");
        ValidateImportSettings(settings.Branch, "филиалов");
        ValidateImportSettings(settings.Unit, "единиц измерения");
        ValidateImportSettings(settings.ProductGroup, "групп товаров");
        ValidateImportSettings(settings.ProductCategory, "категорий товаров");

        if (settings.Analysis.HistoryDays < 7 || settings.Analysis.HistoryDays > 3 * 366)
        {
            throw new ArgumentException(
                "Период анализа должен быть от 7 до 1098 дней.");
        }

        if (settings.Analysis.ServiceLevelZ <= 0)
        {
            throw new ArgumentException(
                "Коэффициент уровня сервиса должен быть больше нуля.");
        }

        if (!CalculationVisibilityModes.IsValid(settings.Analysis.CalculationVisibility))
        {
            throw new ArgumentException("Некорректное значение видимости расчёта.");
        }

        var anomalies = settings.Anomalies;

        if (anomalies.Threshold < 1 || anomalies.Threshold > 20)
        {
            throw new ArgumentException("Порог аномальности должен быть от 1 до 20.");
        }

        if (anomalies.MinRatio < 1 || anomalies.MinRatio > 50)
        {
            throw new ArgumentException("Минимальная кратность к медиане должна быть от 1 до 50.");
        }

        if (anomalies.MinSalesDays < 3 || anomalies.MinSalesDays > 365)
        {
            throw new ArgumentException("Минимум дней с продажами для выявления аномалий — от 3 до 365.");
        }

        if (anomalies.Treatment is not (Models.AnomalyTreatments.Cap or Models.AnomalyTreatments.Median))
        {
            throw new ArgumentException("Некорректный способ замены аномальных продаж.");
        }

        var abc = settings.AbcXyz;

        if (abc.HistoryDays < 28 || abc.HistoryDays > 3 * 366)
        {
            throw new ArgumentException("Период ABC/XYZ-анализа должен быть от 28 до 1098 дней.");
        }

        if (!AbcCriteria.IsValid(abc.Criterion) || !XyzPeriodicities.IsValid(abc.Periodicity))
        {
            throw new ArgumentException("Некорректный критерий ABC или периодичность XYZ.");
        }

        if (abc.AThreshold <= 0 || abc.AThreshold >= abc.BThreshold || abc.BThreshold >= 100)
        {
            throw new ArgumentException("Границы ABC: 0 < A < B < 100 %.");
        }

        if (abc.XThreshold <= 0 || abc.XThreshold >= abc.YThreshold)
        {
            throw new ArgumentException("Границы XYZ: 0 < X < Y.");
        }
    }

    private void ValidateImportSettings(
        ImportSettings settings,
        string name)
    {
        if (settings.Schedule.RepeatIntervalSeconds <= 0)
        {
            throw new ArgumentException(
                $"Интервал повтора импорта {name} должен быть больше нуля.");
        }

        if (settings.Schedule.StartTime > settings.Schedule.EndTime)
        {
            throw new ArgumentException(
                $"Время начала импорта {name} не может быть позже времени окончания.");
        }

        if (settings.Schedule.MaxAttempts <= 0)
        {
            throw new ArgumentException(
                $"Количество попыток импорта {name} должно быть больше нуля.");
        }

        if (!string.IsNullOrWhiteSpace(settings.FilePath))
        {
            ImportPathGuard.Check(settings.FilePath, _configuration);
        }
    }
}

public static class ImportNames
{
    public static string Name(string entityType) => entityType switch
    {
        "Product" => "Товары",
        "Flow" => "Движения",
        "Stock" => "Остатки",
        "Branch" => "Филиалы",
        "Unit" => "Единицы измерения",
        "ProductGroup" => "Группы товаров",
        "ProductCategory" => "Категории товаров",
        _ => entityType
    };
}

/// <summary>
/// Ограничение путей файлов импорта каталогом Import:AllowedRootPath (если он задан),
/// чтобы пользователи разных организаций не могли читать произвольные файлы сервера.
/// </summary>
public static class ImportPathGuard
{
    public static void Check(string? filePath, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Не указан путь к файлу импорта.");
        }

        var root = configuration["Import:AllowedRootPath"];

        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(filePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!fullPath.StartsWith(fullRoot, comparison))
        {
            throw new ArgumentException($"Файл импорта должен находиться в каталоге {root}.");
        }
    }
}

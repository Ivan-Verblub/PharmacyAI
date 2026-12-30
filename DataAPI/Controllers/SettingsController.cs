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
    private readonly OrganizationSettingsStore _settingsStore;
    private readonly IConfiguration _configuration;

    public SettingsController(
        OrganizationSettingsStore settingsStore,
        IConfiguration configuration)
    {
        _settingsStore = settingsStore;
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

    private void ValidateSettings(IntegrationSettings settings)
    {
        ValidateImportSettings(settings.Import);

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

        var suppliers = settings.Suppliers ??= new SupplierSelectionSettings();

        if (!Models.SupplierAlgorithms.IsValid(suppliers.Algorithm))
        {
            throw new ArgumentException("Некорректный алгоритм подбора поставщиков.");
        }

        if (suppliers.PriceTolerancePercent < 0 || suppliers.PriceTolerancePercent > 100)
        {
            throw new ArgumentException("Допуск по цене должен быть от 0 до 100 %.");
        }

        if (suppliers.PriceWeight < 0 || suppliers.DeliveryWeight < 0 || suppliers.PriorityWeight < 0
            || suppliers.PriceWeight + suppliers.DeliveryWeight + suppliers.PriorityWeight <= 0)
        {
            throw new ArgumentException("Веса взвешенной оценки не могут быть отрицательными, и хотя бы один должен быть больше нуля.");
        }

        if (suppliers.PriceMaxAgeDays < 0 || suppliers.PriceMaxAgeDays > 3660)
        {
            throw new ArgumentException("Срок актуальности цен — от 0 до 3660 дней.");
        }

        if (string.IsNullOrWhiteSpace(settings.Analysis.TransitSource))
        {
            settings.Analysis.TransitSource = TransitSources.Max;
        }

        if (!TransitSources.IsValid(settings.Analysis.TransitSource))
        {
            throw new ArgumentException("Некорректный источник товара в пути.");
        }

        var seasonality = settings.Seasonality ??= new SeasonalitySettings();

        if (!SeasonalityModes.IsValid(seasonality.Mode) || !SeasonalityLevels.IsValid(seasonality.Level))
        {
            throw new ArgumentException("Некорректный режим или уровень сезонности.");
        }

        if (seasonality.HistoryYears < 1 || seasonality.HistoryYears > 5)
        {
            throw new ArgumentException("Глубина истории для сезонности — от 1 до 5 лет.");
        }

        if (seasonality.MinMonths < 12 || seasonality.MinMonths > 60)
        {
            throw new ArgumentException("Минимум месяцев истории для профиля — от 12 до 60.");
        }

        if (seasonality.Strength < 0 || seasonality.Strength > 1)
        {
            throw new ArgumentException("Сила учёта сезонности — от 0 до 1.");
        }

        if (seasonality.MinIndex <= 0 || seasonality.MinIndex > 1 || seasonality.MaxIndex < 1 || seasonality.MaxIndex > 10)
        {
            throw new ArgumentException("Границы индекса сезонности: 0 < минимум ≤ 1 ≤ максимум ≤ 10.");
        }

        var orders = settings.Orders ??= new PurchaseOrderSettings();

        foreach (var (title, value) in new[] { ("Адрес для ответов", orders.ReplyTo), ("Скрытая копия", orders.CopyTo) })
        {
            if (!string.IsNullOrWhiteSpace(value) && PurchaseOrderSendingService.ParseAddresses(value).Count == 0)
            {
                throw new ArgumentException($"{title}: укажите корректный email.");
            }
        }

        if (!string.IsNullOrWhiteSpace(orders.BuyerGln) && !orders.BuyerGln.Trim().All(char.IsDigit))
        {
            throw new ArgumentException("GLN организации должен состоять из цифр (обычно 13).");
        }

        if (!string.IsNullOrWhiteSpace(orders.EdiOutboxFolder) && !Path.IsPathFullyQualified(orders.EdiOutboxFolder.Trim()))
        {
            throw new ArgumentException("Каталог ЭДО должен быть полным путём на сервере API (например, C:\\EDI\\Outbox).");
        }
    }

    private void ValidateImportSettings(ImportSettings settings)
    {
        if (!ImportSourceTypes.IsValid(settings.SourceType))
        {
            throw new ArgumentException("Источник импорта: File (файл) или Folder (каталог).");
        }

        if (!ImportAfterActions.IsValid(settings.AfterImport))
        {
            throw new ArgumentException("Действие после загрузки: Keep, Move или Delete.");
        }

        if (ImportModes.Normalize(settings.DefaultMode) is not (ImportModes.Full or ImportModes.Merge))
        {
            throw new ArgumentException("Режим по умолчанию: Full (замена) или Merge (обновление).");
        }

        if (settings.CsvDelimiter is not ("Auto" or ";" or "," or "\\t" or "|"))
        {
            throw new ArgumentException("Разделитель CSV: Auto, «;», «,», «\\t» или «|».");
        }

        if (settings.Encoding is not ("Auto" or "utf-8" or "windows-1251"))
        {
            throw new ArgumentException("Кодировка: Auto, utf-8 или windows-1251.");
        }

        var unknown = settings.Sections.Where(x => Services.Import.ImportSections.Resolve(x) is null).ToList();

        if (unknown.Count > 0)
        {
            throw new ArgumentException($"Неизвестные разделы импорта: {string.Join(", ", unknown)}.");
        }

        settings.Sections = settings.Sections.Select(x => Services.Import.ImportSections.Resolve(x)!).Distinct().ToList();

        foreach (var key in settings.FileNames.Keys.ToList())
        {
            if (Services.Import.ImportSections.Resolve(key) is null)
            {
                throw new ArgumentException($"Имена файлов: неизвестный раздел «{key}».");
            }

            if (string.IsNullOrWhiteSpace(settings.FileNames[key]))
            {
                settings.FileNames.Remove(key);
            }
        }

        if (settings.Schedule.RepeatIntervalSeconds <= 0)
        {
            throw new ArgumentException("Интервал повтора импорта должен быть больше нуля.");
        }

        if (settings.Schedule.StartTime > settings.Schedule.EndTime)
        {
            throw new ArgumentException("Время начала импорта не может быть позже времени окончания.");
        }

        if (settings.Schedule.MaxAttempts <= 0)
        {
            throw new ArgumentException("Количество попыток импорта должно быть больше нуля.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Path))
        {
            ImportPathGuard.Check(settings.Path, _configuration);
        }
        else if (settings.IsEnabled)
        {
            throw new ArgumentException("Для импорта по расписанию укажите путь к файлу или каталогу.");
        }
    }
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
            throw new ArgumentException("Не указан путь к файлу или каталогу импорта.");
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

        if (!(fullPath + Path.DirectorySeparatorChar).StartsWith(fullRoot, comparison))
        {
            throw new ArgumentException($"Файл или каталог импорта должен находиться в каталоге {root}.");
        }
    }
}

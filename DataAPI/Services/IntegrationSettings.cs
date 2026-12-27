namespace DataAPI.Services;

/// <summary>
/// Настройки импорта и анализа организации. Хранятся в таблице organization_settings;
/// значения секции Integration файла конфигурации используются для новых организаций.
/// </summary>
public class IntegrationSettings
{
    public const string SectionName = "Integration";

    public AnalysisSettings Analysis { get; set; } = new();

    /// <summary>Выявление и обработка аномальных продаж.</summary>
    public AnomalySettings Anomalies { get; set; } = new();

    /// <summary>Параметры ABC/XYZ-анализа по умолчанию.</summary>
    public AbcXyzSettings AbcXyz { get; set; } = new();

    public ImportSettings ProductGroup { get; set; } = new();
    public ImportSettings ProductCategory { get; set; } = new();
    public ImportSettings Product { get; set; } = new();
    public ImportSettings Flow { get; set; } = new();
    public ImportSettings Stock { get; set; } = new();
    public ImportSettings Branch { get; set; } = new();
    public ImportSettings Unit { get; set; } = new();
}

/// <summary>Настройки ИИ-модели (общие для системы, задаются в админ-панели).</summary>
public class AiSettings
{
    public string Provider { get; set; } = "Ollama";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gemma4:31b";
    public string BaseUrl { get; set; } = "http://localhost:11434/v1/";
    public int TimeoutSeconds { get; set; } = 60;
}

/// <summary>Настройки журнала действий пользователей (задаются в админ-панели).</summary>
public class LoggingSettings
{
    /// <summary>Минимальный уровень записываемых событий.</summary>
    public DataAPI.Models.AuditLevel MinimumLevel { get; set; } = DataAPI.Models.AuditLevel.Information;

    /// <summary>Записывать просмотр данных (GET-запросы). Действует на уровне «Информация».</summary>
    public bool LogReadOperations { get; set; } = true;

    /// <summary>Срок хранения записей журнала, дней (0 — хранить бессрочно).</summary>
    public int RetentionDays { get; set; } = 180;
}

public class AnalysisSettings
{
    /// <summary>Глубина анализа истории движений по умолчанию, дней.</summary>
    public int HistoryDays { get; set; } = 90;

    /// <summary>Z-коэффициент уровня сервиса для страхового запаса (1.65 ≈ 95%).</summary>
    public double ServiceLevelZ { get; set; } = 1.65;

    /// <summary>Период закупки по умолчанию на странице анализа.</summary>
    public string DefaultPurchasePeriod { get; set; } = "Month";

    /// <summary>
    /// Кому показывать пошаговый расчёт рекомендаций с формулами:
    /// All — всем пользователям организации, Editors — администраторам и менеджерам.
    /// </summary>
    public string CalculationVisibility { get; set; } = CalculationVisibilityModes.All;
}

public static class CalculationVisibilityModes
{
    public const string All = "All";
    public const string Editors = "Editors";

    public static bool IsValid(string? value) => value is All or Editors;
}

/// <summary>
/// Аномальные продажи — разовые всплески (оптовая продажа, ошибка ввода, ажиотаж),
/// которые не должны переноситься в прогноз и искажать классификацию.
/// Выявляются по дням с продажами каждого товара в филиале робастным методом:
/// граница = max(медиана + порог × 1,4826 × MAD; медиана × минимальная кратность).
/// </summary>
public class AnomalySettings
{
    /// <summary>Автоматически выявлять аномалии. Ручные решения действуют всегда.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Порог робастного отклонения (рекомендуется 3–5).</summary>
    public double Threshold { get; set; } = 3.5;

    /// <summary>Минимальная кратность к медиане, ниже которой всплеск не считается аномалией.</summary>
    public double MinRatio { get; set; } = 2.0;

    /// <summary>Минимум дней с продажами для автоматического выявления.</summary>
    public int MinSalesDays { get; set; } = 8;

    /// <summary>Cap — срезать до верхней границы, Median — заменить медианой.</summary>
    public string Treatment { get; set; } = DataAPI.Models.AnomalyTreatments.Cap;

    /// <summary>Исключать аномалии в ABC/XYZ-анализе по умолчанию.</summary>
    public bool ApplyToAbcXyz { get; set; } = true;
}

public class AbcXyzSettings
{
    /// <summary>Период анализа по умолчанию, дней.</summary>
    public int HistoryDays { get; set; } = 365;

    /// <summary>Критерий ABC: Quantity — продажи в базовых единицах, Amount — выручка, SalesDays — частота продаж.</summary>
    public string Criterion { get; set; } = AbcCriteria.Quantity;

    /// <summary>Периодичность XYZ: Week или Month.</summary>
    public string Periodicity { get; set; } = XyzPeriodicities.Month;

    /// <summary>Граница класса A, % накопленной доли.</summary>
    public double AThreshold { get; set; } = 80;

    /// <summary>Граница класса B, % накопленной доли.</summary>
    public double BThreshold { get; set; } = 95;

    /// <summary>Граница класса X, коэффициент вариации %.</summary>
    public double XThreshold { get; set; } = 10;

    /// <summary>Граница класса Y, коэффициент вариации %.</summary>
    public double YThreshold { get; set; } = 25;
}

public static class AbcCriteria
{
    public const string Quantity = "Quantity";
    public const string Amount = "Amount";
    public const string SalesDays = "SalesDays";

    public static bool IsValid(string? value) => value is Quantity or Amount or SalesDays;

    public static string GetTitle(string? value) => value switch
    {
        Amount => "Выручка",
        SalesDays => "Число дней с продажами",
        _ => "Количество продаж"
    };
}

public static class XyzPeriodicities
{
    public const string Week = "Week";
    public const string Month = "Month";

    public static bool IsValid(string? value) => value is Week or Month;
}

public class ImportSettings
{
    public string FilePath { get; set; } = string.Empty;
    public string FileType { get; set; } = "Csv";
    public bool IsEnabled { get; set; }
    public ImportScheduleSettings Schedule { get; set; } = new();
}

public class ImportScheduleSettings
{
    public bool IsEnabled { get; set; }
    public List<string> DaysOfWeek { get; set; } = [];
    public TimeOnly StartTime { get; set; } = new(8, 0);
    public TimeOnly EndTime { get; set; } = new(18, 0);
    public int RepeatIntervalSeconds { get; set; } = 60;
    public string RepeatMode { get; set; } = "Interval";
    public int? EveryDays { get; set; }
    public int? DayOfMonth { get; set; }
    public bool SkipHolidays { get; set; }
    public bool RunImmediatelyAfterSave { get; set; }
    public bool StopOnError { get; set; }
    public int MaxAttempts { get; set; } = 3;
}
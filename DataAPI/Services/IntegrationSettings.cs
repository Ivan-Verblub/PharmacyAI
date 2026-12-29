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

    /// <summary>Подбор поставщиков для рекомендаций.</summary>
    public SupplierSelectionSettings Suppliers { get; set; } = new();

    /// <summary>Учёт сезонности спроса в прогнозе.</summary>
    public SeasonalitySettings Seasonality { get; set; } = new();

    /// <summary>Заказы поставщикам: отправка по почте и через ЭДО.</summary>
    public PurchaseOrderSettings Orders { get; set; } = new();

    /// <summary>
    /// Импорт данных: один источник (файл или каталог), одно расписание,
    /// пакет обмена PharmacyAI.Exchange со всеми разделами (см. docs/import-format.md).
    /// </summary>
    public ImportSettings Import { get; set; } = new();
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

/// <summary>Почтовый сервер для отправки заказов поставщикам (общий, задаётся в админ-панели).</summary>
public class SmtpSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;

    /// <summary>Auto | StartTls | SslOnConnect | None.</summary>
    public string Security { get; set; } = "Auto";

    public string UserName { get; set; } = string.Empty;

    /// <summary>Пароль. В ответах API не возвращается (см. HasPassword).</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Пароль сохранён (заполняется сервером при чтении).</summary>
    public bool HasPassword { get; set; }

    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = "PharmacyAI";
    public int TimeoutSeconds { get; set; } = 30;

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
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

    /// <summary>
    /// Источник товара в пути: Stocks — колонка «в пути» из остатков (1С),
    /// Orders — открытые заказы поставщикам, Max — большее из двух, Sum — сумма.
    /// </summary>
    public string TransitSource { get; set; } = TransitSources.Max;
}

public static class TransitSources
{
    public const string Stocks = "Stocks";
    public const string Orders = "Orders";
    public const string Max = "Max";
    public const string Sum = "Sum";

    public static bool IsValid(string? value) => value is Stocks or Orders or Max or Sum;

    public static string Title(string? value) => value switch
    {
        Stocks => "Из остатков (1С)",
        Orders => "Из заказов поставщикам",
        Max => "Большее из двух",
        Sum => "Сумма",
        _ => value ?? string.Empty
    };
}

/// <summary>
/// Сезонность спроса. В режиме Yearly индексы месяцев считаются по истории продаж
/// за несколько лет (метод отношения к скользящей средней), базовый спрос периода анализа
/// очищается от сезонности и умножается на индексы месяцев периода закупки.
/// </summary>
public class SeasonalitySettings
{
    /// <summary>Off — без сезонности месяцев, Window — только по периоду анализа (прежний режим), Yearly — годовой профиль.</summary>
    public string Mode { get; set; } = SeasonalityModes.Yearly;

    /// <summary>Глубина истории для годового профиля, лет (1–5).</summary>
    public int HistoryYears { get; set; } = 2;

    /// <summary>Auto — профиль товара, при нехватке истории — профиль группы; Product — только товара; Group — только группы.</summary>
    public string Level { get; set; } = SeasonalityLevels.Auto;

    /// <summary>Минимум полных месяцев истории для собственного профиля товара.</summary>
    public int MinMonths { get; set; } = 12;

    /// <summary>Сила учёта α (0–1): K = 1 + α × (Kсыр − 1).</summary>
    public double Strength { get; set; } = 0.8;

    /// <summary>Нижняя граница индекса месяца.</summary>
    public double MinIndex { get; set; } = 0.5;

    /// <summary>Верхняя граница индекса месяца.</summary>
    public double MaxIndex { get; set; } = 2.5;

    /// <summary>Учитывать сезонность по дням недели (по периоду анализа).</summary>
    public bool UseWeekday { get; set; } = true;
}

public static class SeasonalityModes
{
    public const string Off = "Off";
    public const string Window = "Window";
    public const string Yearly = "Yearly";

    public static bool IsValid(string? value) => value is Off or Window or Yearly;
}

public static class SeasonalityLevels
{
    public const string Auto = "Auto";
    public const string Product = "Product";
    public const string Group = "Group";

    public static bool IsValid(string? value) => value is Auto or Product or Group;
}

/// <summary>Отправка заказов поставщикам (настройки организации).</summary>
public class PurchaseOrderSettings
{
    /// <summary>Тема письма. Подстановки: {number}, {date}, {organization}, {supplier}, {branch}, {amount}.</summary>
    public string EmailSubject { get; set; } = "Заказ {number} от {date} — {organization}";

    /// <summary>Текст письма (те же подстановки, плюс {expected}).</summary>
    public string EmailBody { get; set; } =
        "Здравствуйте.\n\nНаправляем заказ {number} от {date} на сумму {amount} руб.\n" +
        "Адрес доставки: {branch}.\nОжидаемая дата поставки: {expected}.\n\n" +
        "Просим подтвердить заказ ответным письмом.\n\nС уважением,\n{organization}";

    /// <summary>Адрес для ответов поставщика (Reply-To). Пусто — адрес отправителя.</summary>
    public string ReplyTo { get; set; } = string.Empty;

    /// <summary>Скрытая копия каждого отправленного заказа.</summary>
    public string CopyTo { get; set; } = string.Empty;

    public bool AttachPdf { get; set; } = true;
    public bool AttachExcel { get; set; } = true;

    /// <summary>GLN организации-покупателя для ЭДО.</summary>
    public string BuyerGln { get; set; } = string.Empty;

    /// <summary>
    /// Каталог исходящих документов ЭДО на сервере API. Файлы ORDERS забирает
    /// коннектор оператора ЭДО (Контур.EDI, СБИС, Такском и т. п.).
    /// </summary>
    public string EdiOutboxFolder { get; set; } = string.Empty;

    /// <summary>Переводить отправленный заказ в статус «В пути» сразу (без подтверждения поставщика).</summary>
    public bool MarkInTransitOnSend { get; set; }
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

/// <summary>
/// Подбор приоритетного поставщика. Закреплённый за товаром поставщик и ручной выбор
/// в рекомендации имеют приоритет над алгоритмом.
/// </summary>
public class SupplierSelectionSettings
{
    /// <summary>Подбирать поставщика автоматически при расчёте рекомендаций.</summary>
    public bool AutoSelect { get; set; } = true;

    /// <summary>Алгоритм: Priority, MinPrice, PriorityWithTolerance, FastestDelivery, Weighted.</summary>
    public string Algorithm { get; set; } = DataAPI.Models.SupplierAlgorithms.PriorityWithTolerance;

    /// <summary>Допуск по цене для алгоритма «Приоритет с допуском», %.</summary>
    public double PriceTolerancePercent { get; set; } = 5;

    /// <summary>Вес цены во взвешенной оценке.</summary>
    public double PriceWeight { get; set; } = 0.6;

    /// <summary>Вес срока поставки во взвешенной оценке.</summary>
    public double DeliveryWeight { get; set; } = 0.25;

    /// <summary>Вес приоритета поставщика во взвешенной оценке.</summary>
    public double PriorityWeight { get; set; } = 0.15;

    /// <summary>Выбирать только среди приоритетных поставщиков, если у товара есть их цены.</summary>
    public bool OnlyPrioritySuppliers { get; set; }

    /// <summary>Учитывать минимальную партию и кратность поставщика при расчёте количества к заказу.</summary>
    public bool RespectSupplierLimits { get; set; } = true;

    /// <summary>Исключать поставщиков, у которых доступный остаток меньше количества к заказу.</summary>
    public bool RequireAvailability { get; set; }

    /// <summary>Не учитывать цены, обновлённые раньше указанного числа дней (0 — не ограничивать).</summary>
    public int PriceMaxAgeDays { get; set; }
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

/// <summary>Единая настройка импорта данных организации.</summary>
public class ImportSettings
{
    /// <summary>Импорт по расписанию включён.</summary>
    public bool IsEnabled { get; set; }

    /// <summary>File — один файл (JSON, XML, ZIP или CSV одного раздела); Folder — каталог с файлами.</summary>
    public string SourceType { get; set; } = ImportSourceTypes.File;

    /// <summary>Путь к файлу или каталогу.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Маски файлов каталога через «;».</summary>
    public string FileMask { get; set; } = "*.json;*.xml;*.zip;*.csv";

    /// <summary>Что делать с файлами каталога после загрузки: Keep, Move (в подкаталоги processed/error), Delete.</summary>
    public string AfterImport { get; set; } = ImportAfterActions.Keep;

    /// <summary>Не загружать повторно по расписанию файлы, которые не изменились с прошлой успешной загрузки.</summary>
    public bool SkipUnchanged { get; set; } = true;

    /// <summary>Режим разделов, для которых он не указан в файле: Full — замена, Merge — добавление и обновление.</summary>
    public string DefaultMode { get; set; } = ImportModes.Full;

    /// <summary>Кодировка CSV: Auto (UTF-8, при ошибке — Windows-1251), utf-8, windows-1251.</summary>
    public string Encoding { get; set; } = "Auto";

    /// <summary>Разделитель CSV: Auto, «;», «,», «\t», «|».</summary>
    public string CsvDelimiter { get; set; } = "Auto";

    /// <summary>Загружаемые разделы. Разделы, которых нет в списке, пропускаются, даже если есть в файле.</summary>
    public List<string> Sections { get; set; } = [.. DataAPI.Services.Import.ImportSections.All];

    /// <summary>
    /// Имена файлов разделов, если они отличаются от стандартных (products.csv и т. п.):
    /// раздел → имя файла без каталога. Нужен для файлов прежнего формата.
    /// </summary>
    public Dictionary<string, string> FileNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ImportScheduleSettings Schedule { get; set; } = new();
}

public static class ImportSourceTypes
{
    public const string File = "File";
    public const string Folder = "Folder";

    public static bool IsValid(string? value) => value is File or Folder;
}

public static class ImportAfterActions
{
    public const string Keep = "Keep";
    public const string Move = "Move";
    public const string Delete = "Delete";

    public static bool IsValid(string? value) => value is Keep or Move or Delete;
}

public static class ImportModes
{
    /// <summary>Полная замена данных раздела.</summary>
    public const string Full = "Full";

    /// <summary>Добавление новых и обновление существующих записей по Id, удаление — по списку delete.</summary>
    public const string Merge = "Merge";

    /// <summary>Только движения: замена движений за период from–to (по филиалам, если указаны).</summary>
    public const string Period = "Period";

    public static string? Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "full" or "replace" or "полная" or "замена" => Full,
        "merge" or "upsert" or "incremental" or "update" or "обновление" or "дополнение" => Merge,
        "period" or "период" => Period,
        null or "" => null,
        _ => throw new FormatException($"Неизвестный режим загрузки «{value}». Допустимо: Full, Merge, Period.")
    };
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
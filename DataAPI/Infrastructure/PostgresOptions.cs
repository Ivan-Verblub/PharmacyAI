namespace DataAPI.Infrastructure;

/// <summary>
/// Настройки подключения к PostgreSQL и инициализации схемы.
/// Строка подключения берётся из ConnectionStrings:PharmacyDb,
/// а если её нет — из Postgres:ConnectionString.
/// </summary>
public class PostgresOptions
{
    public const string SectionName = "Postgres";
    public const string ConnectionStringName = "PharmacyDb";

    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Служебная база, через которую создаётся рабочая база, если её нет.
    /// </summary>
    public string MaintenanceDatabase { get; set; } = "postgres";

    /// <summary>
    /// Выполнять инициализацию (база, таблицы, индексы, справочники по умолчанию) при запуске.
    /// </summary>
    public bool InitializeOnStartup { get; set; } = true;

    /// <summary>
    /// Создавать базу данных, если она отсутствует. Требует права CREATEDB.
    /// </summary>
    public bool CreateDatabaseIfMissing { get; set; } = true;

    /// <summary>
    /// Пытаться подключить расширение pg_trgm для ускорения поиска по подстроке.
    /// Если прав нет — поиск работает без триграммных индексов.
    /// </summary>
    public bool UseTrigramIndexes { get; set; } = true;

    public int CommandTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Время жизни записей во внутреннем кэше API, секунд.
    /// </summary>
    public int CacheDurationSeconds { get; set; } = 300;

    public static string ResolveConnectionString(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            connectionString = configuration[$"{SectionName}:{nameof(ConnectionString)}"];
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Не задана строка подключения к PostgreSQL: ConnectionStrings:{ConnectionStringName} " +
                $"или {SectionName}:{nameof(ConnectionString)}.");
        }

        return connectionString;
    }
}

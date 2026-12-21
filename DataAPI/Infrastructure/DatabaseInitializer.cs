using DataAPI.Models;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DataAPI.Infrastructure;

/// <summary>
/// Идемпотентная инициализация PostgreSQL при запуске API:
/// 1) создаёт базу данных, если её нет;
/// 2) создаёт отсутствующие таблицы и добавляет недостающие колонки;
/// 3) создаёт отсутствующие индексы;
/// 4) добавляет филиал и единицы измерения по умолчанию;
/// 5) нормализует старые данные (пустой филиал, единица, коэффициент закупки).
/// Повторный запуск ничего не ломает. Параллельный запуск нескольких экземпляров
/// сериализуется advisory-блокировкой.
/// </summary>
public class DatabaseInitializer
{
    private const long AdvisoryLockKey = 0x50_68_61_72_6D_41_49; // "PharmAI"
    private const string DuplicateDatabase = "42P04";
    private const string InsufficientPrivilege = "42501";

    private readonly string _connectionString;
    private readonly PostgresOptions _options;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        IConfiguration configuration,
        IOptions<PostgresOptions> options,
        ILogger<DatabaseInitializer> logger)
    {
        _connectionString = PostgresOptions.ResolveConnectionString(configuration);
        _options = options.Value;
        _logger = logger;
    }

    public static IReadOnlyList<Branch> DefaultBranches { get; } =
    [
        new Branch { Id = Branch.DefaultId, Code = "MAIN", Name = "Основной", Address = "", IsActive = true }
    ];

    public static IReadOnlyList<Unit> DefaultUnits { get; } =
    [
        new Unit { Id = Unit.DefaultId, Code = "796", Name = "Штука", ShortName = "шт." },
        new Unit { Id = "unit-pack", Code = "778", Name = "Упаковка", ShortName = "уп." }
    ];

    // ---------------------------------------------------------------------
    // Описание схемы. Колонки перечислены один раз: из них строится и
    // CREATE TABLE, и ALTER TABLE ... ADD COLUMN IF NOT EXISTS для уже
    // существующих таблиц более ранних версий.
    // ---------------------------------------------------------------------

    private sealed record TableDefinition(string Name, IReadOnlyList<(string Name, string Definition)> Columns);

    private sealed record IndexDefinition(string Name, string Table, string Body, bool RequiresTrigram = false);

    private static readonly TableDefinition[] Tables =
    [
        new("units",
        [
            ("id", "text NOT NULL"),
            ("code", "text NOT NULL DEFAULT ''"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("short_name", "text NOT NULL DEFAULT ''")
        ]),

        new("branches",
        [
            ("id", "text NOT NULL"),
            ("code", "text NOT NULL DEFAULT ''"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("address", "text NOT NULL DEFAULT ''"),
            ("is_active", "boolean NOT NULL DEFAULT true")
        ]),

        new("products",
        [
            ("id", "text NOT NULL"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("delivery_days", "integer NOT NULL DEFAULT 0"),
            ("storage_life", "integer NOT NULL DEFAULT 0"),
            ("unit_id", $"text NOT NULL DEFAULT '{Unit.DefaultId}'"),
            ("purchase_unit_id", "text NULL"),
            ("purchase_unit_ratio", "integer NOT NULL DEFAULT 1"),
            ("min_purchase_quantity", "integer NOT NULL DEFAULT 0")
        ]),

        new("flows",
        [
            ("id", "text NOT NULL"),
            ("date", "timestamp without time zone NOT NULL"),
            ("product_id", "text NOT NULL"),
            ("branch_id", $"text NOT NULL DEFAULT '{Branch.DefaultId}'"),
            ("quantity_income", "integer NOT NULL DEFAULT 0"),
            ("quantity_outcome", "integer NOT NULL DEFAULT 0"),
            ("reserve_income", "integer NOT NULL DEFAULT 0"),
            ("reserve_outcome", "integer NOT NULL DEFAULT 0")
        ]),

        new("stocks",
        [
            ("id", "text NOT NULL"),
            ("product_id", "text NOT NULL"),
            ("branch_id", $"text NOT NULL DEFAULT '{Branch.DefaultId}'"),
            ("quantity", "integer NOT NULL DEFAULT 0"),
            ("reserve", "integer NOT NULL DEFAULT 0"),
            ("transit", "integer NOT NULL DEFAULT 0")
        ]),

        new("recommendations",
        [
            ("id", "text NOT NULL"),
            ("date", "timestamp without time zone NOT NULL"),
            ("product_id", "text NOT NULL"),
            ("branch_id", $"text NOT NULL DEFAULT '{Branch.DefaultId}'"),
            ("quantity", "integer NOT NULL DEFAULT 0"),
            ("calculated_quantity", "integer NOT NULL DEFAULT 0"),
            ("min_purchase_quantity", "integer NOT NULL DEFAULT 0"),
            ("purchase_unit_quantity", "integer NOT NULL DEFAULT 0"),
            ("reason", "text NOT NULL DEFAULT ''"),
            ("analysis_from", "timestamp without time zone NULL"),
            ("analysis_to", "timestamp without time zone NULL"),
            ("purchase_from", "timestamp without time zone NULL"),
            ("purchase_to", "timestamp without time zone NULL"),
            ("purchase_period", "text NOT NULL DEFAULT ''")
        ])
    ];

    private static readonly IndexDefinition[] Indexes =
    [
        // Справочники: сортировка по наименованию и поиск.
        new("ix_units_name", "units", "(name)"),
        new("ix_branches_name", "branches", "(name)"),
        new("ix_branches_code", "branches", "(code)"),
        new("ix_branches_active", "branches", "(is_active) WHERE is_active"),
        new("ix_products_name", "products", "(name)"),
        new("ix_products_unit_id", "products", "(unit_id)"),
        new("ix_products_purchase_unit_id", "products", "(purchase_unit_id) WHERE purchase_unit_id IS NOT NULL"),

        // Движения: выборка истории по товару/филиалу за период и постраничный список.
        new("ix_flows_product_branch_date", "flows", "(product_id, branch_id, date)"),
        new("ix_flows_branch_date", "flows", "(branch_id, date)"),
        new("ix_flows_date", "flows", "(date)"),

        // Остатки: поиск по товару и филиалу.
        new("ix_stocks_product_branch", "stocks", "(product_id, branch_id)"),
        new("ix_stocks_branch_id", "stocks", "(branch_id)"),

        // Рекомендации: последняя дата расчёта, фильтры, удаление по филиалу.
        new("ix_recommendations_date", "recommendations", "(date DESC)"),
        new("ix_recommendations_branch_id", "recommendations", "(branch_id)"),
        new("ix_recommendations_product_branch", "recommendations", "(product_id, branch_id)"),

        // Поиск по подстроке (ILIKE '%...%') — только при наличии pg_trgm.
        new("ix_products_name_trgm", "products", "USING gin (name gin_trgm_ops)", RequiresTrigram: true),
        new("ix_branches_name_trgm", "branches", "USING gin (name gin_trgm_ops)", RequiresTrigram: true),
        new("ix_units_name_trgm", "units", "USING gin (name gin_trgm_ops)", RequiresTrigram: true)
    ];

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_options.CreateDatabaseIfMissing)
        {
            await EnsureDatabaseAsync(cancellationToken);
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await ExecuteAsync(connection, $"SELECT pg_advisory_lock({AdvisoryLockKey})", cancellationToken);

        try
        {
            var trigramAvailable = _options.UseTrigramIndexes
                && await EnsureTrigramExtensionAsync(connection, cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            await EnsureTablesAsync(connection, transaction, cancellationToken);
            await EnsureIndexesAsync(connection, transaction, trigramAvailable, cancellationToken);
            await SeedDefaultsAsync(connection, transaction, cancellationToken);
            await NormalizeDataAsync(connection, transaction, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            await ExecuteAsync(connection, $"SELECT pg_advisory_unlock({AdvisoryLockKey})", CancellationToken.None);
        }

        _logger.LogInformation("PostgreSQL schema is ready.");
    }

    /// <summary>
    /// Добавляет отсутствующие филиал и единицы по умолчанию. Вызывается также
    /// после импорта справочников, который полностью заменяет таблицу.
    /// </summary>
    public static async Task SeedDefaultsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        foreach (var branch in DefaultBranches)
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO branches (id, code, name, address, is_active)
                VALUES (@id, @code, @name, @address, @is_active)
                ON CONFLICT (id) DO NOTHING
                """,
                connection,
                transaction);

            command.Parameters.AddWithValue("id", branch.Id);
            command.Parameters.AddWithValue("code", branch.Code);
            command.Parameters.AddWithValue("name", branch.Name);
            command.Parameters.AddWithValue("address", branch.Address);
            command.Parameters.AddWithValue("is_active", branch.IsActive);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var unit in DefaultUnits)
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO units (id, code, name, short_name)
                VALUES (@id, @code, @name, @short_name)
                ON CONFLICT (id) DO NOTHING
                """,
                connection,
                transaction);

            command.Parameters.AddWithValue("id", unit.Id);
            command.Parameters.AddWithValue("code", unit.Code);
            command.Parameters.AddWithValue("name", unit.Name);
            command.Parameters.AddWithValue("short_name", unit.ShortName);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task EnsureDatabaseAsync(CancellationToken cancellationToken)
    {
        var target = new NpgsqlConnectionStringBuilder(_connectionString);
        var databaseName = target.Database;

        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new InvalidOperationException("В строке подключения не указана база данных (Database=...).");
        }

        var maintenance = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Database = string.IsNullOrWhiteSpace(_options.MaintenanceDatabase)
                ? "postgres"
                : _options.MaintenanceDatabase,
            Pooling = false
        };

        await using var connection = new NpgsqlConnection(maintenance.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var exists = new NpgsqlCommand(
            "SELECT 1 FROM pg_database WHERE datname = @name", connection))
        {
            exists.Parameters.AddWithValue("name", databaseName);

            if (await exists.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        try
        {
            // CREATE DATABASE не поддерживает параметры и не выполняется в транзакции.
            await ExecuteAsync(
                connection,
                $"CREATE DATABASE {QuoteIdentifier(databaseName)} ENCODING 'UTF8' TEMPLATE template0",
                cancellationToken);

            _logger.LogInformation("Database {Database} created.", databaseName);
        }
        catch (PostgresException ex) when (ex.SqlState == DuplicateDatabase)
        {
            // Базу успел создать другой экземпляр приложения.
        }
        catch (PostgresException ex) when (ex.SqlState == InsufficientPrivilege)
        {
            throw new InvalidOperationException(
                $"База данных '{databaseName}' не найдена, а у пользователя '{target.Username}' нет права CREATEDB. " +
                "Создайте базу вручную или выдайте право CREATEDB.", ex);
        }
    }

    private async Task<bool> EnsureTrigramExtensionAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, "CREATE EXTENSION IF NOT EXISTS pg_trgm", cancellationToken);
        }
        catch (PostgresException ex)
        {
            _logger.LogWarning(
                "Extension pg_trgm is not available ({Message}). Substring search will work without trigram indexes.",
                ex.MessageText);
        }

        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm'", connection);

        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task EnsureTablesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        foreach (var table in Tables)
        {
            var columns = string.Join(",\n    ", table.Columns.Select(c => $"{c.Name} {c.Definition}"));

            await ExecuteAsync(
                connection,
                $"""
                CREATE TABLE IF NOT EXISTS {table.Name} (
                    {columns},
                    CONSTRAINT pk_{table.Name} PRIMARY KEY (id)
                )
                """,
                cancellationToken,
                transaction);

            // Таблица могла остаться от предыдущей версии — досоздаём новые колонки.
            foreach (var column in table.Columns.Where(c => c.Name != "id"))
            {
                await ExecuteAsync(
                    connection,
                    $"ALTER TABLE {table.Name} ADD COLUMN IF NOT EXISTS {column.Name} {column.Definition}",
                    cancellationToken,
                    transaction);
            }
        }
    }

    private static async Task EnsureIndexesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool trigramAvailable,
        CancellationToken cancellationToken)
    {
        foreach (var index in Indexes)
        {
            if (index.RequiresTrigram && !trigramAvailable)
            {
                continue;
            }

            await ExecuteAsync(
                connection,
                $"CREATE INDEX IF NOT EXISTS {index.Name} ON {index.Table} {index.Body}",
                cancellationToken,
                transaction);
        }
    }

    /// <summary>
    /// Аналог прежнего DataMigrationService для RavenDB: проставляет значения
    /// по умолчанию в записях, где они не заполнены.
    /// </summary>
    private static async Task NormalizeDataAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        foreach (var table in new[] { "flows", "stocks", "recommendations" })
        {
            await ExecuteAsync(
                connection,
                $"UPDATE {table} SET branch_id = '{Branch.DefaultId}' WHERE branch_id IS NULL OR btrim(branch_id) = ''",
                cancellationToken,
                transaction);
        }

        await ExecuteAsync(
            connection,
            $"""
            UPDATE products SET unit_id = '{Unit.DefaultId}' WHERE unit_id IS NULL OR btrim(unit_id) = '';
            UPDATE products SET purchase_unit_id = NULL WHERE purchase_unit_id IS NOT NULL AND btrim(purchase_unit_id) = '';
            UPDATE products SET purchase_unit_ratio = 1 WHERE purchase_unit_ratio IS NULL OR purchase_unit_ratio < 1;
            UPDATE products SET min_purchase_quantity = 0 WHERE min_purchase_quantity IS NULL;
            """,
            cancellationToken,
            transaction);
    }

    private async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection)
        {
            CommandTimeout = _options.CommandTimeoutSeconds
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken,
        NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"") + "\"";
}

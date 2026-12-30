using DataAPI.Models;
using DataAPI.Services;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DataAPI.Infrastructure;

/// <summary>
/// Идемпотентная инициализация PostgreSQL при запуске API:
/// 1) создаёт базу данных, если её нет;
/// 2) создаёт отсутствующие таблицы и добавляет недостающие колонки;
/// 3) переводит данные прежней (однопользовательской) версии в организацию по умолчанию;
/// 4) создаёт первого администратора из секции Bootstrap, если активного администратора нет;
/// 5) создаёт отсутствующие индексы;
/// 6) добавляет филиал и единицы измерения по умолчанию каждой организации;
/// 7) нормализует данные.
/// Повторный запуск ничего не ломает. Параллельный запуск нескольких экземпляров
/// сериализуется advisory-блокировкой.
/// </summary>
public class DatabaseInitializer
{
    private const long AdvisoryLockKey = 0x50_68_61_72_6D_41_49; // "PharmAI"
    private const string DuplicateDatabase = "42P04";
    private const string InsufficientPrivilege = "42501";
    private const string UtcNow = "(now() AT TIME ZONE 'utc')";

    private readonly string _connectionString;
    private readonly PostgresOptions _options;
    private readonly BootstrapOptions _bootstrap;
    private readonly PasswordService _passwords;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        IConfiguration configuration,
        IOptions<PostgresOptions> options,
        IOptions<BootstrapOptions> bootstrap,
        PasswordService passwords,
        ILogger<DatabaseInitializer> logger)
    {
        _connectionString = PostgresOptions.ResolveConnectionString(configuration);
        _options = options.Value;
        _bootstrap = bootstrap.Value;
        _passwords = passwords;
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

    private sealed record TableDefinition(
        string Name,
        IReadOnlyList<(string Name, string Definition)> Columns,
        string PrimaryKey = "id",
        IReadOnlyList<string>? Constraints = null);

    private sealed record IndexDefinition(string Name, string Table, string Body, bool Unique = false, bool RequiresTrigram = false);

    private static readonly TableDefinition[] AccountTables =
    [
        new("organizations",
        [
            ("id", "uuid NOT NULL"),
            ("inn", "text NOT NULL DEFAULT ''"),
            ("kpp", "text NOT NULL DEFAULT ''"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("legal_form", "integer NOT NULL DEFAULT 1"),
            ("is_active", "boolean NOT NULL DEFAULT true"),
            ("tariff", "text NOT NULL DEFAULT ''"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}")
        ]),

        new("organization_contacts",
        [
            ("id", "uuid NOT NULL"),
            ("organization_id", "uuid NOT NULL"),
            ("kind", "integer NOT NULL DEFAULT 1"),
            ("value", "text NOT NULL DEFAULT ''"),
            ("sort_order", "integer NOT NULL DEFAULT 0")
        ],
        Constraints:
        [
            "CONSTRAINT fk_organization_contacts_organization FOREIGN KEY (organization_id) REFERENCES organizations (id) ON DELETE CASCADE"
        ]),

        new("users",
        [
            ("id", "uuid NOT NULL"),
            ("organization_id", "uuid NOT NULL"),
            ("login", "text NOT NULL"),
            ("email", "text NOT NULL DEFAULT ''"),
            ("password_hash", "text NOT NULL DEFAULT ''"),
            ("role", $"text NOT NULL DEFAULT '{UserRoles.Viewer}'"),
            ("is_active", "boolean NOT NULL DEFAULT true"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("last_login_at", "timestamp without time zone NULL")
        ],
        Constraints:
        [
            "CONSTRAINT fk_users_organization FOREIGN KEY (organization_id) REFERENCES organizations (id) ON DELETE CASCADE"
        ]),

        new("user_sessions",
        [
            ("id", "uuid NOT NULL"),
            ("user_id", "uuid NOT NULL"),
            ("token_hash", "bytea NOT NULL"),
            ("client", "text NOT NULL DEFAULT ''"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("last_activity_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("expires_at", "timestamp without time zone NOT NULL"),
            ("revoked_at", "timestamp without time zone NULL"),
            ("ip_address", "text NOT NULL DEFAULT ''"),
            ("user_agent", "text NOT NULL DEFAULT ''")
        ],
        Constraints:
        [
            "CONSTRAINT fk_user_sessions_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE"
        ]),

        // Журнал не ссылается на организации и пользователей внешними ключами:
        // записи сохраняются и после их удаления.
        new("audit_log",
        [
            ("id", "bigint GENERATED ALWAYS AS IDENTITY"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("level", "integer NOT NULL DEFAULT 0"),
            ("organization_id", "uuid NULL"),
            ("user_id", "uuid NULL"),
            ("login", "text NOT NULL DEFAULT ''"),
            ("action", "text NOT NULL DEFAULT ''"),
            ("entity", "text NOT NULL DEFAULT ''"),
            ("entity_id", "text NOT NULL DEFAULT ''"),
            ("message", "text NOT NULL DEFAULT ''"),
            ("details", "text NOT NULL DEFAULT ''"),
            ("ip_address", "text NOT NULL DEFAULT ''"),
            ("method", "text NOT NULL DEFAULT ''"),
            ("path", "text NOT NULL DEFAULT ''"),
            ("status_code", "integer NULL"),
            ("duration_ms", "integer NULL")
        ]),

        new("system_settings",
        [
            ("key", "text NOT NULL"),
            ("value", "jsonb NOT NULL DEFAULT '{}'::jsonb"),
            ("updated_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("updated_by", "text NOT NULL DEFAULT ''")
        ],
        PrimaryKey: "key"),

        new("organization_settings",
        [
            ("organization_id", "uuid NOT NULL"),
            ("value", "jsonb NOT NULL DEFAULT '{}'::jsonb"),
            ("updated_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("updated_by", "text NOT NULL DEFAULT ''")
        ],
        PrimaryKey: "organization_id",
        Constraints:
        [
            "CONSTRAINT fk_organization_settings_organization FOREIGN KEY (organization_id) REFERENCES organizations (id) ON DELETE CASCADE"
        ])
    ];

    /// <summary>
    /// Таблицы данных организаций. Колонка organization_id и составной ключ
    /// (organization_id, id) добавляются отдельно — см. <see cref="EnsureTenantTablesAsync"/>.
    /// </summary>
    private static readonly TableDefinition[] TenantTables =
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
            ("is_active", "boolean NOT NULL DEFAULT true"),
            ("gln", "text NOT NULL DEFAULT ''")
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
            ("min_purchase_quantity", "integer NOT NULL DEFAULT 0"),
            ("group_id", "text NULL"),
            ("category_id", "text NULL"),
            ("price", "numeric(18,2) NOT NULL DEFAULT 0")
        ]),

        // Иерархия групп товаров (parent_id ссылается на группу той же организации).
        new("product_groups",
        [
            ("id", "text NOT NULL"),
            ("code", "text NOT NULL DEFAULT ''"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("parent_id", "text NULL"),
            ("sort_order", "integer NOT NULL DEFAULT 0")
        ]),

        new("product_categories",
        [
            ("id", "text NOT NULL"),
            ("code", "text NOT NULL DEFAULT ''"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("description", "text NOT NULL DEFAULT ''")
        ]),

        // Ручные решения по аномальным продажам (id = «товар|филиал|дата»).
        new("sales_anomaly_marks",
        [
            ("id", "text NOT NULL"),
            ("product_id", "text NOT NULL"),
            ("branch_id", $"text NOT NULL DEFAULT '{Branch.DefaultId}'"),
            ("date", "timestamp without time zone NOT NULL"),
            ("decision", "text NOT NULL DEFAULT 'Exclude'"),
            ("comment", "text NOT NULL DEFAULT ''"),
            ("created_by", "text NOT NULL DEFAULT ''"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}")
        ],
        Constraints:
        [
            "CONSTRAINT ck_sales_anomaly_marks_decision CHECK (decision IN ('Exclude', 'Keep'))"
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
            ("purchase_period", "text NOT NULL DEFAULT ''"),
            ("calculation", "jsonb NULL"),
            ("supplier_id", "text NULL"),
            ("supplier_price", "numeric(18,2) NULL"),
            ("supplier_quantity", "integer NOT NULL DEFAULT 0"),
            ("supplier_amount", "numeric(18,2) NULL"),
            ("best_price", "numeric(18,2) NULL"),
            ("supplier_selection", "text NOT NULL DEFAULT 'None'"),
            ("supplier_reason", "text NOT NULL DEFAULT ''"),
            ("purchase_order_id", "text NULL"),
            ("purchase_order_number", "integer NULL")
        ]),

        // Поставщики организации (priority: 0 — обычный, 1.. — приоритетный).
        new("suppliers",
        [
            ("id", "text NOT NULL"),
            ("code", "text NOT NULL DEFAULT ''"),
            ("name", "text NOT NULL DEFAULT ''"),
            ("inn", "text NOT NULL DEFAULT ''"),
            ("kpp", "text NOT NULL DEFAULT ''"),
            ("priority", "integer NOT NULL DEFAULT 0"),
            ("delivery_days", "integer NOT NULL DEFAULT 0"),
            ("min_order_amount", "numeric(18,2) NOT NULL DEFAULT 0"),
            ("phone", "text NOT NULL DEFAULT ''"),
            ("email", "text NOT NULL DEFAULT ''"),
            ("address", "text NOT NULL DEFAULT ''"),
            ("comment", "text NOT NULL DEFAULT ''"),
            ("is_active", "boolean NOT NULL DEFAULT true"),
            ("gln", "text NOT NULL DEFAULT ''"),
            ("order_channel", "text NOT NULL DEFAULT 'Email'")
        ],
        Constraints:
        [
            "CONSTRAINT ck_suppliers_priority CHECK (priority >= 0)"
        ]),

        // Цены поставщиков (id = «поставщик|товар»), цена за базовую единицу товара.
        new("supplier_prices",
        [
            ("id", "text NOT NULL"),
            ("supplier_id", "text NOT NULL"),
            ("product_id", "text NOT NULL"),
            ("supplier_product_code", "text NOT NULL DEFAULT ''"),
            ("price", "numeric(18,2) NOT NULL DEFAULT 0"),
            ("min_quantity", "integer NOT NULL DEFAULT 0"),
            ("multiplicity", "integer NOT NULL DEFAULT 1"),
            ("available", "integer NULL"),
            ("delivery_days", "integer NULL"),
            ("valid_from", "timestamp without time zone NULL"),
            ("valid_to", "timestamp without time zone NULL"),
            ("updated_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}")
        ],
        Constraints:
        [
            "CONSTRAINT ck_supplier_prices_price CHECK (price >= 0)",
            "CONSTRAINT ck_supplier_prices_multiplicity CHECK (multiplicity >= 1)"
        ]),

        // Закреплённые поставщики товаров (id = «товар|филиал», «*» — все филиалы).
        new("product_suppliers",
        [
            ("id", "text NOT NULL"),
            ("product_id", "text NOT NULL"),
            ("branch_id", "text NOT NULL DEFAULT '*'"),
            ("supplier_id", "text NOT NULL"),
            ("comment", "text NOT NULL DEFAULT ''"),
            ("created_by", "text NOT NULL DEFAULT ''"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}")
        ]),

        // Заказы поставщикам (документ со статусами) и их строки.
        new("purchase_orders",
        [
            ("id", "text NOT NULL"),
            ("number", "integer NOT NULL"),
            ("date", "timestamp without time zone NOT NULL"),
            ("supplier_id", "text NOT NULL"),
            ("branch_id", $"text NOT NULL DEFAULT '{Branch.DefaultId}'"),
            ("status", "text NOT NULL DEFAULT 'Draft'"),
            ("expected_date", "timestamp without time zone NULL"),
            ("sent_at", "timestamp without time zone NULL"),
            ("sent_via", "text NOT NULL DEFAULT ''"),
            ("sent_to", "text NOT NULL DEFAULT ''"),
            ("received_at", "timestamp without time zone NULL"),
            ("comment", "text NOT NULL DEFAULT ''"),
            ("amount", "numeric(18,2) NOT NULL DEFAULT 0"),
            ("lines_count", "integer NOT NULL DEFAULT 0"),
            ("created_by", "text NOT NULL DEFAULT ''"),
            ("created_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("updated_at", $"timestamp without time zone NOT NULL DEFAULT {UtcNow}"),
            ("history", "jsonb NOT NULL DEFAULT '[]'::jsonb")
        ],
        Constraints:
        [
            "CONSTRAINT ck_purchase_orders_status CHECK (status IN ('Draft', 'Sent', 'InTransit', 'Received', 'Cancelled'))"
        ]),

        new("purchase_order_lines",
        [
            ("id", "text NOT NULL"),
            ("order_id", "text NOT NULL"),
            ("line_number", "integer NOT NULL DEFAULT 0"),
            ("product_id", "text NOT NULL"),
            ("supplier_product_code", "text NOT NULL DEFAULT ''"),
            ("quantity", "integer NOT NULL DEFAULT 0"),
            ("received_quantity", "integer NOT NULL DEFAULT 0"),
            ("price", "numeric(18,2) NOT NULL DEFAULT 0"),
            ("amount", "numeric(18,2) NOT NULL DEFAULT 0"),
            ("recommendation_id", "text NULL"),
            ("comment", "text NOT NULL DEFAULT ''")
        ],
        Constraints:
        [
            "CONSTRAINT ck_purchase_order_lines_quantity CHECK (quantity >= 0 AND received_quantity >= 0)"
        ])
    ];

    /// <summary>Индексы однопользовательской версии, заменённые индексами с organization_id.</summary>
    private static readonly string[] ObsoleteIndexes =
    [
        "ix_units_name", "ix_branches_name", "ix_branches_code", "ix_branches_active",
        "ix_products_name", "ix_products_unit_id", "ix_products_purchase_unit_id",
        "ix_flows_product_branch_date", "ix_flows_branch_date", "ix_flows_date",
        "ix_stocks_product_branch", "ix_stocks_branch_id",
        "ix_recommendations_date", "ix_recommendations_branch_id", "ix_recommendations_product_branch"
    ];

    private static readonly IndexDefinition[] Indexes =
    [
        // Организации и пользователи.
        new("ux_organizations_inn_kpp", "organizations", "(inn, kpp)", Unique: true),
        new("ix_organizations_name", "organizations", "(name)"),
        new("ix_organization_contacts_organization", "organization_contacts", "(organization_id, sort_order)"),
        new("ux_users_login", "users", "(lower(login))", Unique: true),
        new("ux_users_email", "users", "(lower(email)) WHERE email <> ''", Unique: true),
        new("ix_users_organization", "users", "(organization_id)"),
        new("ux_user_sessions_token_hash", "user_sessions", "(token_hash)", Unique: true),
        new("ix_user_sessions_user", "user_sessions", "(user_id)"),
        new("ix_user_sessions_active", "user_sessions", "(last_activity_at DESC) WHERE revoked_at IS NULL"),

        // Журнал действий: просмотр по дате, уровню, организации и пользователю.
        new("ix_audit_log_created", "audit_log", "(created_at DESC)"),
        new("ix_audit_log_level_created", "audit_log", "(level, created_at DESC)"),
        new("ix_audit_log_org_created", "audit_log", "(organization_id, created_at DESC)"),
        new("ix_audit_log_user_created", "audit_log", "(user_id, created_at DESC)"),

        // Справочники организаций: сортировка по наименованию и поиск.
        new("ix_units_org_name", "units", "(organization_id, name)"),
        new("ix_branches_org_name", "branches", "(organization_id, name)"),
        new("ix_branches_org_code", "branches", "(organization_id, code)"),
        new("ix_branches_org_active", "branches", "(organization_id) WHERE is_active"),
        new("ix_products_org_name", "products", "(organization_id, name)"),
        new("ix_products_org_unit", "products", "(organization_id, unit_id)"),
        new("ix_products_org_purchase_unit", "products", "(organization_id, purchase_unit_id) WHERE purchase_unit_id IS NOT NULL"),
        new("ix_products_org_group", "products", "(organization_id, group_id) WHERE group_id IS NOT NULL"),
        new("ix_products_org_category", "products", "(organization_id, category_id) WHERE category_id IS NOT NULL"),

        // Группы и категории товаров.
        new("ix_product_groups_org_parent", "product_groups", "(organization_id, parent_id, sort_order, name)"),
        new("ix_product_groups_org_name", "product_groups", "(organization_id, name)"),
        new("ix_product_categories_org_name", "product_categories", "(organization_id, name)"),

        // Решения по аномальным продажам: один день товара в филиале — одно решение.
        new("ux_sales_anomaly_marks_org_product_branch_date", "sales_anomaly_marks", "(organization_id, product_id, branch_id, date)", Unique: true),
        new("ix_sales_anomaly_marks_org_date", "sales_anomaly_marks", "(organization_id, date)"),

        // Движения: история по товару/филиалу за период и постраничный список.
        new("ix_flows_org_product_branch_date", "flows", "(organization_id, product_id, branch_id, date)"),
        new("ix_flows_org_branch_date", "flows", "(organization_id, branch_id, date)"),
        new("ix_flows_org_date", "flows", "(organization_id, date)"),

        // Остатки.
        new("ix_stocks_org_product_branch", "stocks", "(organization_id, product_id, branch_id)"),
        new("ix_stocks_org_branch", "stocks", "(organization_id, branch_id)"),

        // Рекомендации.
        new("ix_recommendations_org_date", "recommendations", "(organization_id, date DESC)"),
        new("ix_recommendations_org_branch", "recommendations", "(organization_id, branch_id)"),
        new("ix_recommendations_org_product_branch", "recommendations", "(organization_id, product_id, branch_id)"),
        new("ix_recommendations_org_supplier", "recommendations", "(organization_id, supplier_id) WHERE supplier_id IS NOT NULL"),

        // Поставщики и цены.
        new("ix_suppliers_org_name", "suppliers", "(organization_id, name)"),
        new("ix_suppliers_org_code", "suppliers", "(organization_id, code)"),
        new("ix_suppliers_org_priority", "suppliers", "(organization_id, priority) WHERE is_active"),
        new("ux_supplier_prices_org_supplier_product", "supplier_prices", "(organization_id, supplier_id, product_id)", Unique: true),
        new("ix_supplier_prices_org_product", "supplier_prices", "(organization_id, product_id)"),
        new("ix_supplier_prices_org_valid_to", "supplier_prices", "(organization_id, valid_to) WHERE valid_to IS NOT NULL"),
        new("ux_product_suppliers_org_product_branch", "product_suppliers", "(organization_id, product_id, branch_id)", Unique: true),
        new("ix_product_suppliers_org_supplier", "product_suppliers", "(organization_id, supplier_id)"),
        new("ux_purchase_orders_org_number", "purchase_orders", "(organization_id, number)", Unique: true),
        new("ix_purchase_orders_org_status", "purchase_orders", "(organization_id, status, date DESC)"),
        new("ix_purchase_orders_org_supplier", "purchase_orders", "(organization_id, supplier_id, date DESC)"),
        new("ix_purchase_orders_org_branch", "purchase_orders", "(organization_id, branch_id, date DESC)"),
        new("ix_purchase_orders_open", "purchase_orders", "(organization_id, branch_id, expected_date) WHERE status IN ('Sent', 'InTransit')"),
        new("ix_purchase_order_lines_org_order", "purchase_order_lines", "(organization_id, order_id, line_number)"),
        new("ix_purchase_order_lines_org_product", "purchase_order_lines", "(organization_id, product_id)"),
        new("ix_recommendations_org_order", "recommendations", "(organization_id, purchase_order_id) WHERE purchase_order_id IS NOT NULL"),
        new("ix_suppliers_name_trgm", "suppliers", "USING gin (name gin_trgm_ops)", RequiresTrigram: true),

        // Поиск по подстроке (ILIKE '%...%') — только при наличии pg_trgm.
        new("ix_products_name_trgm", "products", "USING gin (name gin_trgm_ops)", RequiresTrigram: true),
        new("ix_branches_name_trgm", "branches", "USING gin (name gin_trgm_ops)", RequiresTrigram: true),
        new("ix_units_name_trgm", "units", "USING gin (name gin_trgm_ops)", RequiresTrigram: true),
        new("ix_organizations_name_trgm", "organizations", "USING gin (name gin_trgm_ops)", RequiresTrigram: true)
    ];

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_options.CreateDatabaseIfMissing)
        {
            await EnsureDatabaseAsync(cancellationToken);
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await ExecuteAsync(connection, null, $"SELECT pg_advisory_lock({AdvisoryLockKey})", cancellationToken);

        try
        {
            var trigramAvailable = _options.UseTrigramIndexes
                && await EnsureTrigramExtensionAsync(connection, cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            foreach (var table in AccountTables)
            {
                await EnsureTableAsync(connection, transaction, table, tenant: false, cancellationToken);
            }

            var ownerOrganizationId = await EnsureBootstrapAsync(connection, transaction, cancellationToken);

            await EnsureTenantTablesAsync(connection, transaction, ownerOrganizationId, cancellationToken);
            await EnsureIndexesAsync(connection, transaction, trigramAvailable, cancellationToken);
            await SeedDefaultsAsync(connection, transaction, organizationId: null, cancellationToken);
            await NormalizeDataAsync(connection, transaction, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            await ExecuteAsync(connection, null, $"SELECT pg_advisory_unlock({AdvisoryLockKey})", CancellationToken.None);
        }

        _logger.LogInformation("PostgreSQL schema is ready.");
    }

    /// <summary>
    /// Добавляет отсутствующие филиал и единицы по умолчанию. Если организация не указана —
    /// всем организациям. Вызывается также при создании организации и после импорта справочников.
    /// </summary>
    public static async Task SeedDefaultsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid? organizationId,
        CancellationToken cancellationToken)
    {
        var filter = organizationId.HasValue ? "WHERE o.id = @org" : string.Empty;

        foreach (var branch in DefaultBranches)
        {
            await using var command = new NpgsqlCommand(
                $"""
                INSERT INTO branches (organization_id, id, code, name, address, is_active)
                SELECT o.id, @id, @code, @name, @address, @is_active FROM organizations o {filter}
                ON CONFLICT (organization_id, id) DO NOTHING
                """,
                connection,
                transaction);

            command.Parameters.AddWithValue("id", branch.Id);
            command.Parameters.AddWithValue("code", branch.Code);
            command.Parameters.AddWithValue("name", branch.Name);
            command.Parameters.AddWithValue("address", branch.Address);
            command.Parameters.AddWithValue("is_active", branch.IsActive);
            AddOrganization(command, organizationId);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var unit in DefaultUnits)
        {
            await using var command = new NpgsqlCommand(
                $"""
                INSERT INTO units (organization_id, id, code, name, short_name)
                SELECT o.id, @id, @code, @name, @short_name FROM organizations o {filter}
                ON CONFLICT (organization_id, id) DO NOTHING
                """,
                connection,
                transaction);

            command.Parameters.AddWithValue("id", unit.Id);
            command.Parameters.AddWithValue("code", unit.Code);
            command.Parameters.AddWithValue("name", unit.Name);
            command.Parameters.AddWithValue("short_name", unit.ShortName);
            AddOrganization(command, organizationId);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        static void AddOrganization(NpgsqlCommand command, Guid? organizationId)
        {
            if (organizationId.HasValue)
            {
                command.Parameters.AddWithValue("org", organizationId.Value);
            }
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
                null,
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
            await ExecuteAsync(connection, null, "CREATE EXTENSION IF NOT EXISTS pg_trgm", cancellationToken);
        }
        catch (PostgresException ex)
        {
            _logger.LogWarning(
                "Extension pg_trgm is not available ({Message}). Substring search will work without trigram indexes.",
                ex.MessageText);
        }

        return await ScalarAsync<int?>(
            connection, null, "SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm'", cancellationToken) is not null;
    }

    private async Task EnsureTableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableDefinition table,
        bool tenant,
        CancellationToken cancellationToken)
    {
        var parts = new List<string>();

        if (tenant)
        {
            parts.Add("organization_id uuid NOT NULL");
        }

        parts.AddRange(table.Columns.Select(c => $"{c.Name} {c.Definition}"));
        parts.Add($"CONSTRAINT pk_{table.Name} PRIMARY KEY ({(tenant ? "organization_id, id" : table.PrimaryKey)})");

        if (tenant)
        {
            parts.Add($"CONSTRAINT fk_{table.Name}_organization FOREIGN KEY (organization_id) REFERENCES organizations (id) ON DELETE CASCADE");
        }

        parts.AddRange(table.Constraints ?? []);

        await ExecuteAsync(
            connection,
            transaction,
            $"CREATE TABLE IF NOT EXISTS {table.Name} (\n    {string.Join(",\n    ", parts)}\n)",
            cancellationToken);

        // Таблица могла остаться от предыдущей версии — досоздаём новые колонки.
        foreach (var column in table.Columns.Where(c => c.Name != table.PrimaryKey))
        {
            await ExecuteAsync(
                connection,
                transaction,
                $"ALTER TABLE {table.Name} ADD COLUMN IF NOT EXISTS {column.Name} {column.Definition}",
                cancellationToken);
        }
    }

    /// <summary>
    /// Создаёт таблицы данных организаций. Таблицы однопользовательской версии
    /// получают колонку organization_id (существующие строки переходят к организации
    /// по умолчанию), составной первичный ключ и внешний ключ на organizations.
    /// </summary>
    private async Task EnsureTenantTablesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerOrganizationId,
        CancellationToken cancellationToken)
    {
        foreach (var table in TenantTables)
        {
            await EnsureTableAsync(connection, transaction, table, tenant: true, cancellationToken);

            await ExecuteAsync(
                connection,
                transaction,
                $"ALTER TABLE {table.Name} ADD COLUMN IF NOT EXISTS organization_id uuid NULL",
                cancellationToken);

            await using (var update = new NpgsqlCommand(
                $"UPDATE {table.Name} SET organization_id = @org WHERE organization_id IS NULL",
                connection,
                transaction))
            {
                update.Parameters.AddWithValue("org", ownerOrganizationId);

                var moved = await update.ExecuteNonQueryAsync(cancellationToken);

                if (moved > 0)
                {
                    _logger.LogInformation(
                        "Table {Table}: {Count} rows assigned to organization {Organization}.",
                        table.Name, moved, ownerOrganizationId);
                }
            }

            await ExecuteAsync(
                connection,
                transaction,
                $"ALTER TABLE {table.Name} ALTER COLUMN organization_id SET NOT NULL",
                cancellationToken);

            var primaryKeyColumns = await ScalarAsync<int?>(
                connection,
                transaction,
                $"""
                SELECT array_length(conkey, 1) FROM pg_constraint
                WHERE conrelid = '{table.Name}'::regclass AND contype = 'p'
                """,
                cancellationToken);

            if (primaryKeyColumns != 2)
            {
                await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                    ALTER TABLE {table.Name} DROP CONSTRAINT IF EXISTS pk_{table.Name};
                    ALTER TABLE {table.Name} ADD CONSTRAINT pk_{table.Name} PRIMARY KEY (organization_id, id);
                    """,
                    cancellationToken);
            }

            var hasForeignKey = await ScalarAsync<int?>(
                connection,
                transaction,
                $"SELECT 1 FROM pg_constraint WHERE conname = 'fk_{table.Name}_organization'",
                cancellationToken) is not null;

            if (!hasForeignKey)
            {
                await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                    ALTER TABLE {table.Name} ADD CONSTRAINT fk_{table.Name}_organization
                        FOREIGN KEY (organization_id) REFERENCES organizations (id) ON DELETE CASCADE
                    """,
                    cancellationToken);
            }
        }
    }

    /// <summary>
    /// Организация и первый администратор из секции Bootstrap. Администратор создаётся
    /// (или восстанавливается: активируется и получает пароль из конфигурации),
    /// только если в системе нет ни одного активного администратора.
    /// Возвращает организацию, к которой относятся данные прежней версии.
    /// </summary>
    private async Task<Guid> EnsureBootstrapAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var org = _bootstrap.Organization;
        var admin = _bootstrap.Administrator;

        var activeAdmins = await ScalarAsync<long>(
            connection,
            transaction,
            $"""
            SELECT count(*) FROM users u JOIN organizations o ON o.id = u.organization_id
            WHERE u.role = '{UserRoles.Administrator}' AND u.is_active AND o.is_active
            """,
            cancellationToken);

        var bootstrapOrganizationId = await FindBootstrapOrganizationAsync(connection, transaction, cancellationToken);

        if (activeAdmins > 0)
        {
            return bootstrapOrganizationId
                ?? await ScalarAsync<Guid?>(
                    connection, transaction, "SELECT id FROM organizations ORDER BY created_at LIMIT 1", cancellationToken)
                ?? await CreateBootstrapOrganizationAsync(connection, transaction, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(admin.Login) || string.IsNullOrWhiteSpace(admin.Password))
        {
            throw new InvalidOperationException(
                "В системе нет активного администратора. Укажите Bootstrap:Administrator:Login и " +
                "Bootstrap:Administrator:Password в appsettings.json (или переменных окружения).");
        }

        if (string.IsNullOrWhiteSpace(org.Inn))
        {
            throw new InvalidOperationException("Не указан Bootstrap:Organization:Inn для организации администратора.");
        }

        var organizationId = bootstrapOrganizationId
            ?? await CreateBootstrapOrganizationAsync(connection, transaction, cancellationToken);

        await ExecuteAsync(
            connection,
            transaction,
            $"UPDATE organizations SET is_active = true WHERE id = '{organizationId}'",
            cancellationToken);

        var passwordHash = _passwords.Hash(admin.Password);

        await using (var find = new NpgsqlCommand(
            "SELECT id FROM users WHERE lower(login) = lower(@login)", connection, transaction))
        {
            find.Parameters.AddWithValue("login", admin.Login.Trim());

            if (await find.ExecuteScalarAsync(cancellationToken) is Guid existingId)
            {
                await using var restore = new NpgsqlCommand(
                    $"""
                    UPDATE users SET role = '{UserRoles.Administrator}', is_active = true, password_hash = @hash
                    WHERE id = @id
                    """,
                    connection,
                    transaction);

                restore.Parameters.AddWithValue("hash", passwordHash);
                restore.Parameters.AddWithValue("id", existingId);
                await restore.ExecuteNonQueryAsync(cancellationToken);

                _logger.LogWarning(
                    "No active administrator found. User {Login} restored as administrator with the password from configuration.",
                    admin.Login);

                return organizationId;
            }
        }

        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO users (id, organization_id, login, email, password_hash, role, is_active, created_at)
            VALUES (@id, @org, @login, @email, @hash, '{UserRoles.Administrator}', true, {UtcNow})
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("login", admin.Login.Trim());
            insert.Parameters.AddWithValue("email", admin.Email.Trim());
            insert.Parameters.AddWithValue("hash", passwordHash);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        _logger.LogWarning(
            "First administrator {Login} created from configuration. Change the password in the admin panel " +
            "and remove Bootstrap:Administrator:Password from the configuration.",
            admin.Login);

        return organizationId;
    }

    private async Task<Guid?> FindBootstrapOrganizationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_bootstrap.Organization.Inn))
        {
            return null;
        }

        await using var command = new NpgsqlCommand(
            "SELECT id FROM organizations WHERE inn = @inn AND kpp = @kpp", connection, transaction);

        command.Parameters.AddWithValue("inn", _bootstrap.Organization.Inn.Trim());
        command.Parameters.AddWithValue("kpp", _bootstrap.Organization.Kpp.Trim());

        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private async Task<Guid> CreateBootstrapOrganizationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var org = _bootstrap.Organization;
        var id = Guid.NewGuid();

        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO organizations (id, inn, kpp, name, legal_form, is_active, tariff, created_at)
            VALUES (@id, @inn, @kpp, @name, @legal_form, true, @tariff, {UtcNow})
            """,
            connection,
            transaction);

        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("inn", org.Inn.Trim());
        command.Parameters.AddWithValue("kpp", org.Kpp.Trim());
        command.Parameters.AddWithValue("name", string.IsNullOrWhiteSpace(org.Name) ? "Администрирование" : org.Name.Trim());
        command.Parameters.AddWithValue("legal_form", (int)org.LegalForm);
        command.Parameters.AddWithValue("tariff", org.Tariff.Trim());

        await command.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogInformation("Organization {Name} ({Inn}) created from configuration.", org.Name, org.Inn);

        return id;
    }

    private static async Task EnsureIndexesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool trigramAvailable,
        CancellationToken cancellationToken)
    {
        foreach (var name in ObsoleteIndexes)
        {
            await ExecuteAsync(connection, transaction, $"DROP INDEX IF EXISTS {name}", cancellationToken);
        }

        foreach (var index in Indexes)
        {
            if (index.RequiresTrigram && !trigramAvailable)
            {
                continue;
            }

            await ExecuteAsync(
                connection,
                transaction,
                $"CREATE {(index.Unique ? "UNIQUE " : string.Empty)}INDEX IF NOT EXISTS {index.Name} ON {index.Table} {index.Body}",
                cancellationToken);
        }
    }

    /// <summary>
    /// Проставляет значения по умолчанию в записях, где они не заполнены.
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
                transaction,
                $"UPDATE {table} SET branch_id = '{Branch.DefaultId}' WHERE branch_id IS NULL OR btrim(branch_id) = ''",
                cancellationToken);
        }

        await ExecuteAsync(
            connection,
            transaction,
            $"""
            UPDATE products SET unit_id = '{Unit.DefaultId}' WHERE unit_id IS NULL OR btrim(unit_id) = '';
            UPDATE products SET purchase_unit_id = NULL WHERE purchase_unit_id IS NOT NULL AND btrim(purchase_unit_id) = '';
            UPDATE products SET purchase_unit_ratio = 1 WHERE purchase_unit_ratio IS NULL OR purchase_unit_ratio < 1;
            UPDATE products SET min_purchase_quantity = 0 WHERE min_purchase_quantity IS NULL;
            """,
            cancellationToken);
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T?> ScalarAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);

        return value is null or DBNull ? default : (T)value;
    }

    private static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"") + "\"";
}

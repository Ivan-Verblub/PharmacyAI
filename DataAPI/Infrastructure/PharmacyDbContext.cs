using System.Text;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DataAPI.Infrastructure;

/// <summary>
/// Контекст EF Core для PostgreSQL. Схема создаётся и поддерживается
/// <see cref="DatabaseInitializer"/>, поэтому имена таблиц и колонок здесь
/// должны совпадать с DDL инициализатора (snake_case).
/// </summary>
public class PharmacyDbContext : DbContext
{
    private readonly ITenantContext _tenant;

    public PharmacyDbContext(DbContextOptions<PharmacyDbContext> options, ITenantContext tenant)
        : base(options)
    {
        _tenant = tenant;
    }

    /// <summary>
    /// Организация, данными которой ограничены запросы. Используется глобальным
    /// фильтром EF Core и вычисляется для каждого экземпляра контекста.
    /// </summary>
    public Guid CurrentOrganizationId => _tenant.OrganizationId ?? Guid.Empty;

    public DbSet<Product> Products => Set<Product>();
    public DbSet<Flow> Flows => Set<Flow>();
    public DbSet<Stock> Stocks => Set<Stock>();
    public DbSet<Recommendation> Recommendations => Set<Recommendation>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<Unit> Units => Set<Unit>();
    public DbSet<ProductGroup> ProductGroups => Set<ProductGroup>();
    public DbSet<ProductCategory> ProductCategories => Set<ProductCategory>();
    public DbSet<SalesAnomalyMark> SalesAnomalyMarks => Set<SalesAnomalyMark>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<SupplierPrice> SupplierPrices => Set<SupplierPrice>();
    public DbSet<ProductSupplier> ProductSuppliers => Set<ProductSupplier>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<OrganizationContact> OrganizationContacts => Set<OrganizationContact>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<AuditLogEntry> AuditLog => Set<AuditLogEntry>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();
    public DbSet<OrganizationSettingsRecord> OrganizationSettings => Set<OrganizationSettingsRecord>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // Даты в системе — учётные (день движения, период закупки), а не моменты времени.
        // Храним их как timestamp without time zone и приводим Kind к Unspecified,
        // чтобы Npgsql принимал значения с любым DateTimeKind (в т.ч. DateTime.UtcNow.Date).
        configurationBuilder.Properties<DateTime>()
            .HaveColumnType("timestamp without time zone")
            .HaveConversion<UnspecifiedDateTimeConverter>();

        configurationBuilder.Properties<DateTime?>()
            .HaveColumnType("timestamp without time zone")
            .HaveConversion<NullableUnspecifiedDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Данные организаций.
        ConfigureTenantEntity<Product>(modelBuilder, "products");
        ConfigureTenantEntity<Flow>(modelBuilder, "flows");
        ConfigureTenantEntity<Stock>(modelBuilder, "stocks");
        ConfigureTenantEntity<Recommendation>(modelBuilder, "recommendations");
        ConfigureTenantEntity<Branch>(modelBuilder, "branches");
        ConfigureTenantEntity<Unit>(modelBuilder, "units");
        ConfigureTenantEntity<ProductGroup>(modelBuilder, "product_groups");
        ConfigureTenantEntity<ProductCategory>(modelBuilder, "product_categories");
        ConfigureTenantEntity<SalesAnomalyMark>(modelBuilder, "sales_anomaly_marks");
        ConfigureTenantEntity<Supplier>(modelBuilder, "suppliers");
        ConfigureTenantEntity<SupplierPrice>(modelBuilder, "supplier_prices");
        ConfigureTenantEntity<ProductSupplier>(modelBuilder, "product_suppliers");
        ConfigureTenantEntity<PurchaseOrder>(modelBuilder, "purchase_orders");
        ConfigureTenantEntity<PurchaseOrderLine>(modelBuilder, "purchase_order_lines");

        modelBuilder.Entity<PurchaseOrder>(e =>
        {
            e.Property(x => x.Amount).HasColumnType("numeric(18,2)");
            e.Ignore(x => x.DisplayNumber);
            e.Ignore(x => x.IsOpen);

            // История хранится jsonb; при изменении присваивается новый список.
            e.Property(x => x.History)
                .HasColumnType("jsonb")
                .HasConversion(
                    v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                    v => System.Text.Json.JsonSerializer.Deserialize<List<PurchaseOrderEvent>>(v, (System.Text.Json.JsonSerializerOptions?)null) ?? new List<PurchaseOrderEvent>(),
                    new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<PurchaseOrderEvent>>(
                        (a, b) => ReferenceEquals(a, b),
                        v => v.GetHashCode(),
                        v => v));
        });

        modelBuilder.Entity<PurchaseOrderLine>(e =>
        {
            e.Property(x => x.Price).HasColumnType("numeric(18,2)");
            e.Property(x => x.Amount).HasColumnType("numeric(18,2)");
        });

        modelBuilder.Entity<Supplier>(e =>
        {
            e.Property(x => x.MinOrderAmount).HasColumnType("numeric(18,2)");
            e.Ignore(x => x.IsPriority);
        });

        modelBuilder.Entity<SupplierPrice>(e =>
        {
            e.Property(x => x.Price).HasColumnType("numeric(18,2)");
        });

        modelBuilder.Entity<Product>(e =>
        {
            e.Property(x => x.Price).HasColumnType("numeric(18,2)");
        });

        // Пошаговый расчёт хранится документом jsonb.
        modelBuilder.Entity<Recommendation>(e =>
        {
            e.Property(x => x.SupplierPrice).HasColumnType("numeric(18,2)");
            e.Property(x => x.SupplierAmount).HasColumnType("numeric(18,2)");
            e.Property(x => x.BestPrice).HasColumnType("numeric(18,2)");

            e.Property(x => x.Calculation)
                .HasColumnType("jsonb")
                .HasConversion(
                    v => v == null ? null : System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                    v => v == null ? null : System.Text.Json.JsonSerializer.Deserialize<RecommendationCalculation>(v, (System.Text.Json.JsonSerializerOptions?)null),
                    new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<RecommendationCalculation?>(
                        (a, b) => ReferenceEquals(a, b),
                        v => v == null ? 0 : v.GetHashCode(),
                        v => v));
        });

        // Организации и пользователи.
        modelBuilder.Entity<Organization>(e =>
        {
            e.ToTable("organizations");
            e.HasKey(x => x.Id);
            e.HasMany(x => x.Contacts)
                .WithOne()
                .HasForeignKey(x => x.OrganizationId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Users)
                .WithOne(x => x.Organization)
                .HasForeignKey(x => x.OrganizationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OrganizationContact>(e =>
        {
            e.ToTable("organization_contacts");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<AppUser>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<UserSession>(e =>
        {
            e.ToTable("user_sessions");
            e.HasKey(x => x.Id);
            e.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditLogEntry>(e =>
        {
            e.ToTable("audit_log");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
        });

        modelBuilder.Entity<SystemSetting>(e =>
        {
            e.ToTable("system_settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Value).HasColumnType("jsonb");
        });

        modelBuilder.Entity<OrganizationSettingsRecord>(e =>
        {
            e.ToTable("organization_settings");
            e.HasKey(x => x.OrganizationId);
            e.Property(x => x.Value).HasColumnType("jsonb");
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            entity.FindPrimaryKey()?.SetName($"pk_{entity.GetTableName()}");

            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }
    }

    private void ConfigureTenantEntity<T>(ModelBuilder modelBuilder, string table)
        where T : class, ITenantEntity
    {
        modelBuilder.Entity<T>(e =>
        {
            e.ToTable(table);
            e.HasKey(x => new { x.OrganizationId, x.Id });
            e.Property(x => x.Id).ValueGeneratedNever();

            // Пользователь видит и изменяет только данные своей организации.
            e.HasQueryFilter(x => x.OrganizationId == CurrentOrganizationId);
        });
    }

    /// <summary>
    /// Новые записи данных всегда получают организацию текущего пользователя,
    /// независимо от того, что пришло от клиента.
    /// </summary>
    private void StampTenant()
    {
        foreach (var entry in ChangeTracker.Entries<ITenantEntity>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.OrganizationId = _tenant.RequireOrganizationId();
            }
            else if (entry.State is EntityState.Modified or EntityState.Deleted
                     && entry.Entity.OrganizationId != _tenant.OrganizationId)
            {
                throw new InvalidOperationException("Попытка изменить данные другой организации.");
            }
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTenant();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampTenant();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    public static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1])
                    || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))))
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private sealed class UnspecifiedDateTimeConverter : ValueConverter<DateTime, DateTime>
    {
        public UnspecifiedDateTimeConverter()
            : base(
                v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified),
                v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified))
        {
        }
    }

    private sealed class NullableUnspecifiedDateTimeConverter : ValueConverter<DateTime?, DateTime?>
    {
        public NullableUnspecifiedDateTimeConverter()
            : base(
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v)
        {
        }
    }
}

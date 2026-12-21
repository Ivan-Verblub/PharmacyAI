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
    public PharmacyDbContext(DbContextOptions<PharmacyDbContext> options)
        : base(options)
    {
    }

    public DbSet<Product> Products => Set<Product>();
    public DbSet<Flow> Flows => Set<Flow>();
    public DbSet<Stock> Stocks => Set<Stock>();
    public DbSet<Recommendation> Recommendations => Set<Recommendation>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<Unit> Units => Set<Unit>();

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
        modelBuilder.Entity<Product>().ToTable("products");
        modelBuilder.Entity<Flow>().ToTable("flows");
        modelBuilder.Entity<Stock>().ToTable("stocks");
        modelBuilder.Entity<Recommendation>().ToTable("recommendations");
        modelBuilder.Entity<Branch>().ToTable("branches");
        modelBuilder.Entity<Unit>().ToTable("units");

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            entity.FindPrimaryKey()?.SetName($"pk_{entity.GetTableName()}");

            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }

        // Идентификаторы задаются приложением (Guid или код из файла импорта).
        modelBuilder.Entity<Product>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<Flow>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<Stock>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<Recommendation>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<Branch>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<Unit>().Property(x => x.Id).ValueGeneratedNever();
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

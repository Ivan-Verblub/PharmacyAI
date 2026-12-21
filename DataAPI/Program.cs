using DataAPI.Infrastructure;
using DataAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile(
    "integration-settings.json",
    optional: true,
    reloadOnChange: true);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// PostgreSQL
builder.Services.Configure<PostgresOptions>(
    builder.Configuration.GetSection(PostgresOptions.SectionName));

var connectionString = PostgresOptions.ResolveConnectionString(builder.Configuration);
var commandTimeout = builder.Configuration
    .GetSection(PostgresOptions.SectionName)
    .GetValue<int?>(nameof(PostgresOptions.CommandTimeoutSeconds)) ?? 60;

builder.Services.AddDbContext<PharmacyDbContext>(options =>
    options.UseNpgsql(connectionString, npgsql => npgsql.CommandTimeout(commandTimeout)));

builder.Services.AddSingleton<IDataCache, DataCache>();
builder.Services.AddSingleton<DatabaseInitializer>();

builder.Services.AddHttpClient<RecommendationAnalysisService>();
builder.Services.AddScoped<RecommendationPreparationService>();

builder.Services.Configure<IntegrationSettings>(
    builder.Configuration.GetSection(IntegrationSettings.SectionName));

builder.Services.AddSingleton<IntegrationSettingsStore>();
builder.Services.AddSingleton<FileImportReader>();
builder.Services.AddScoped<DataImportService>();
builder.Services.AddHostedService<ImportSchedulerService>();

var app = builder.Build();

// Создание базы, таблиц и индексов при их отсутствии — до старта фоновых служб импорта.
var postgresOptions = app.Services.GetRequiredService<IOptions<PostgresOptions>>().Value;

if (postgresOptions.InitializeOnStartup)
{
    await app.Services
        .GetRequiredService<DatabaseInitializer>()
        .InitializeAsync();
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthorization();
app.MapControllers();

app.Run();

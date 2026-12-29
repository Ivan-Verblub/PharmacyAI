using System.Text.Json.Serialization;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Infrastructure.Auth;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// При запуске как служба Windows: корректная работа с диспетчером служб и журнал событий Windows.
// В консоли, на Linux и в Docker вызов ничего не меняет.
builder.Host.UseWindowsService();

builder.Services
    .AddControllers()
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        Description = "Токен из POST /api/auth/login"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = []
    });
});

// PostgreSQL
builder.Services.Configure<PostgresOptions>(
    builder.Configuration.GetSection(PostgresOptions.SectionName));

var connectionString = PostgresOptions.ResolveConnectionString(builder.Configuration);
var commandTimeout = builder.Configuration
    .GetSection(PostgresOptions.SectionName)
    .GetValue<int?>(nameof(PostgresOptions.CommandTimeoutSeconds)) ?? 60;

var dataSource = new NpgsqlDataSourceBuilder(connectionString).Build();
builder.Services.AddSingleton(dataSource);

builder.Services.AddDbContext<PharmacyDbContext>(options =>
    options.UseNpgsql(dataSource, npgsql => npgsql.CommandTimeout(commandTimeout)));

// Организация и пользователь текущего запроса.
builder.Services.AddScoped<TenantContext>();
builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

builder.Services.AddSingleton<DataCache>();
builder.Services.AddScoped<IDataCache, TenantDataCache>();
builder.Services.AddSingleton<PasswordService>();
builder.Services.AddSingleton<DatabaseInitializer>();

// Пользователи, сеансы и права.
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<BootstrapOptions>(builder.Configuration.GetSection(BootstrapOptions.SectionName));
builder.Services.AddSingleton<SessionService>();

builder.Services
    .AddAuthentication(SessionAuthenticationHandler.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, SessionAuthenticationHandler>(
        SessionAuthenticationHandler.SchemeName, null);

builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(AuthPolicies.Edit, policy => policy.RequireRole(UserRoles.Administrator, UserRoles.Manager))
    .AddPolicy(AuthPolicies.Admin, policy => policy.RequireRole(UserRoles.Administrator));

// Настройки: системные (ИИ, журнал) и организаций (импорт, анализ).
builder.Services.Configure<IntegrationSettings>(
    builder.Configuration.GetSection(IntegrationSettings.SectionName));
builder.Services.AddSingleton<SystemSettingsStore>();
builder.Services.AddScoped<OrganizationSettingsStore>();

// Журнал действий пользователей.
builder.Services.AddSingleton<AuditLogger>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AuditLogger>());

builder.Services.AddHttpClient<RecommendationAnalysisService>();
builder.Services.AddScoped<SupplierSelectionService>();
builder.Services.AddScoped<PurchaseReportService>();
builder.Services.AddScoped<SeasonalityService>();
builder.Services.AddScoped<PurchaseOrderService>();
builder.Services.AddScoped<PurchaseOrderDocumentService>();
builder.Services.AddScoped<PurchaseOrderSendingService>();
builder.Services.AddScoped<RecommendationPreparationService>();
builder.Services.AddScoped<SalesReportService>();

builder.Services.AddSingleton<DataAPI.Services.Import.ExchangePackageReader>();
builder.Services.AddSingleton<DataAPI.Services.Import.ImportStatusStore>();
builder.Services.AddScoped<DataImportService>();
builder.Services.AddScoped<DataAPI.Services.Import.ImportRunner>();
builder.Services.AddHostedService<ImportSchedulerService>();

var app = builder.Build();

// Создание базы, таблиц, индексов и первого администратора — до старта фоновых служб.
var postgresOptions = app.Services.GetRequiredService<IOptions<PostgresOptions>>().Value;

if (postgresOptions.InitializeOnStartup)
{
    await app.Services
        .GetRequiredService<DatabaseInitializer>()
        .InitializeAsync();
}

await app.Services.GetRequiredService<SystemSettingsStore>().GetLoggingAsync();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Журнал стоит до аутентификации, чтобы фиксировать и отказы в доступе.
app.UseRouting();
app.UseMiddleware<AuditMiddleware>();
app.UseAuthentication();
app.UseMiddleware<TenantMiddleware>();
app.UseAuthorization();
app.MapControllers();

app.Run();

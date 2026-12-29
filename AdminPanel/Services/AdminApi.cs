using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdminPanel.Models;

namespace AdminPanel.Services;

/// <summary>Клиент административного API (api/admin/*) сервиса DataAPI.</summary>
public sealed class AdminApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _http;

    public AdminApi(HttpClient http) => _http = http;

    // ---------- Сводка и сеансы ----------

    public Task<AdminStatsDto> GetStatsAsync() => GetAsync<AdminStatsDto>("api/admin/stats");

    public Task<List<SessionDto>> GetSessionsAsync(bool all) =>
        GetAsync<List<SessionDto>>($"api/admin/sessions?all={all.ToString().ToLowerInvariant()}");

    public Task RevokeSessionAsync(Guid id) => SendAsync(HttpMethod.Post, $"api/admin/sessions/{id}/revoke");

    // ---------- Организации ----------

    public Task<List<OrganizationDto>> GetOrganizationsAsync(string? search = null) =>
        GetAsync<List<OrganizationDto>>("api/admin/organizations" + Query(("search", search)));

    public Task CreateOrganizationAsync(OrganizationRequest request) =>
        SendAsync(HttpMethod.Post, "api/admin/organizations", request);

    public Task UpdateOrganizationAsync(Guid id, OrganizationRequest request) =>
        SendAsync(HttpMethod.Put, $"api/admin/organizations/{id}", request);

    public Task DeleteOrganizationAsync(Guid id) =>
        SendAsync(HttpMethod.Delete, $"api/admin/organizations/{id}");

    // ---------- Пользователи ----------

    public Task<List<UserDto>> GetUsersAsync(Guid? organizationId = null, string? search = null) =>
        GetAsync<List<UserDto>>("api/admin/users" + Query(("organizationId", organizationId?.ToString()), ("search", search)));

    public Task CreateUserAsync(UserRequest request) => SendAsync(HttpMethod.Post, "api/admin/users", request);

    public Task UpdateUserAsync(Guid id, UserRequest request) => SendAsync(HttpMethod.Put, $"api/admin/users/{id}", request);

    public Task DeleteUserAsync(Guid id) => SendAsync(HttpMethod.Delete, $"api/admin/users/{id}");

    public Task RevokeUserSessionsAsync(Guid id) => SendAsync(HttpMethod.Post, $"api/admin/users/{id}/sessions/revoke");

    // ---------- Настройки ----------

    public Task<AiSettings> GetAiSettingsAsync() => GetAsync<AiSettings>("api/admin/settings/ai");

    public Task SaveAiSettingsAsync(AiSettings settings) => SendAsync(HttpMethod.Put, "api/admin/settings/ai", settings);

    public Task<LoggingSettings> GetLoggingSettingsAsync() => GetAsync<LoggingSettings>("api/admin/settings/logging");

    public Task SaveLoggingSettingsAsync(LoggingSettings settings) =>
        SendAsync(HttpMethod.Put, "api/admin/settings/logging", settings);

    public Task<SmtpSettings> GetSmtpSettingsAsync() => GetAsync<SmtpSettings>("api/admin/settings/smtp");

    public Task SaveSmtpSettingsAsync(SmtpSettings settings) => SendAsync(HttpMethod.Put, "api/admin/settings/smtp", settings);

    public Task TestSmtpAsync(SmtpTestRequest request) => SendAsync(HttpMethod.Post, "api/admin/settings/smtp/test", request);

    // ---------- Журнал ----------

    /// <param name="offsetMinutes">Смещение часового пояса пользователя относительно UTC (минуты).</param>
    public Task<AuditPageDto> GetAuditAsync(AuditFilter filter, int page, int pageSize, int offsetMinutes) =>
        GetAsync<AuditPageDto>("api/admin/audit" + Query(
            ("page", page.ToString()),
            ("pageSize", pageSize.ToString()),
            ("level", filter.Level?.ToString()),
            ("levelAndAbove", filter.Level.HasValue ? filter.LevelAndAbove.ToString().ToLowerInvariant() : null),
            ("organizationId", filter.OrganizationId?.ToString()),
            ("login", filter.Login),
            ("search", filter.Search),
            ("from", ToUtcQuery(filter.From, offsetMinutes)),
            ("to", ToUtcQuery(filter.To?.Date.AddDays(1), offsetMinutes))));

    // ---------- Общие методы ----------

    private static string? ToUtcQuery(DateTime? local, int offsetMinutes) =>
        local.HasValue ? local.Value.AddMinutes(-offsetMinutes).ToString("yyyy-MM-ddTHH:mm:ss") : null;

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var parts = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();

        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }

    private async Task<T> GetAsync<T>(string url) where T : new()
    {
        using var response = await _http.GetAsync(url);
        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<T>(Json) ?? new T();
    }

    private async Task SendAsync(HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Сеанс завершён. Войдите снова.",
            HttpStatusCode.Forbidden => "Недостаточно прав для выполнения операции.",
            _ => await ReadErrorAsync(response)
        };

        throw new HttpRequestException(message, null, response.StatusCode);
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        var text = (await response.Content.ReadAsStringAsync()).Trim();

        if (text.StartsWith('{'))
        {
            // ProblemDetails / ошибки валидации ASP.NET Core.
            try
            {
                using var doc = JsonDocument.Parse(text);

                if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                {
                    return string.Join(" ", errors.EnumerateObject()
                        .SelectMany(e => e.Value.EnumerateArray().Select(v => v.GetString())));
                }

                if (doc.RootElement.TryGetProperty("title", out var title))
                {
                    return title.GetString() ?? text;
                }
            }
            catch (JsonException)
            {
            }
        }

        text = text.Trim('"');

        return string.IsNullOrWhiteSpace(text)
            ? $"Ошибка сервиса данных: {(int)response.StatusCode} {response.ReasonPhrase}"
            : text;
    }
}

/// <summary>
/// Смещение часового пояса браузера пользователя.
/// Даты в API хранятся в UTC, на экран выводятся в местном времени.
/// </summary>
public sealed class ClientTime
{
    public int OffsetMinutes { get; private set; } = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes;

    public bool IsKnown { get; private set; }

    public event Action? Changed;

    public void SetOffset(int offsetMinutes)
    {
        var changed = !IsKnown || OffsetMinutes != offsetMinutes;
        OffsetMinutes = offsetMinutes;
        IsKnown = true;

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public DateTime ToLocal(DateTime utc) => utc.AddMinutes(OffsetMinutes);

    public string Format(DateTime? utc, string format = "dd.MM.yyyy HH:mm:ss") =>
        utc.HasValue ? ToLocal(utc.Value).ToString(format) : "—";
}

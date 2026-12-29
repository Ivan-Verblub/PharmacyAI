namespace AdminPanel.Models;

public enum LegalForm
{
    Legal = 1,
    Individual = 2
}

public enum ContactKind
{
    Phone = 1,
    Email = 2,
    LegalAddress = 3,
    ActualAddress = 4,
    Website = 5,
    Messenger = 6,
    ContactPerson = 7,
    Other = 99
}

public enum AuditLevel
{
    Information = 0,
    Warning = 1,
    Error = 2
}

public static class Names
{
    public static readonly string[] Roles = ["Administrator", "Manager", "Viewer"];

    public static readonly ContactKind[] ContactKinds = Enum.GetValues<ContactKind>();

    public static readonly AuditLevel[] Levels = Enum.GetValues<AuditLevel>();

    public static readonly string[] AiProviders = ["Ollama", "OpenAI", "AzureOpenAI"];

    public static string Role(string? role) => role switch
    {
        "Administrator" => "Администратор",
        "Manager" => "Менеджер",
        "Viewer" => "Наблюдатель",
        _ => role ?? string.Empty
    };

    public static string RoleDescription(string? role) => role switch
    {
        "Administrator" => "Админ-панель и полный доступ к данным своей организации",
        "Manager" => "Просмотр и изменение данных, импорт, настройки и анализ",
        "Viewer" => "Только просмотр данных",
        _ => string.Empty
    };

    public static string LegalFormName(LegalForm form) => form switch
    {
        LegalForm.Legal => "Юридическое лицо",
        LegalForm.Individual => "Физическое лицо / ИП",
        _ => form.ToString()
    };

    public static string Contact(ContactKind kind) => kind switch
    {
        ContactKind.Phone => "Телефон",
        ContactKind.Email => "Электронная почта",
        ContactKind.LegalAddress => "Юридический адрес",
        ContactKind.ActualAddress => "Фактический адрес",
        ContactKind.Website => "Сайт",
        ContactKind.Messenger => "Мессенджер",
        ContactKind.ContactPerson => "Контактное лицо",
        _ => "Другое"
    };

    public static string Level(AuditLevel level) => level switch
    {
        AuditLevel.Error => "Ошибка",
        AuditLevel.Warning => "Внимание",
        _ => "Информация"
    };

    public static string LevelCss(AuditLevel level) => level switch
    {
        AuditLevel.Error => "bg-danger",
        AuditLevel.Warning => "bg-warning text-dark",
        _ => "bg-info text-dark"
    };

    public static string Client(string? client) => client switch
    {
        "Admin" => "Админ-панель",
        "UI" => "Приложение",
        _ => client ?? string.Empty
    };
}

public sealed class ContactDto
{
    public ContactKind Kind { get; set; } = ContactKind.Phone;
    public string Value { get; set; } = string.Empty;
}

public sealed class OrganizationDto
{
    public Guid Id { get; set; }
    public string Inn { get; set; } = string.Empty;
    public string Kpp { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public LegalForm LegalForm { get; set; } = LegalForm.Legal;
    public bool IsActive { get; set; } = true;
    public string Tariff { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public List<ContactDto> Contacts { get; set; } = [];
    public int UserCount { get; set; }
}

public sealed class OrganizationRequest
{
    public string Inn { get; set; } = string.Empty;
    public string Kpp { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public LegalForm LegalForm { get; set; } = LegalForm.Legal;
    public bool IsActive { get; set; } = true;
    public string Tariff { get; set; } = string.Empty;
    public List<ContactDto> Contacts { get; set; } = [];
}

public sealed class UserDto
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public string OrganizationName { get; set; } = string.Empty;
    public string Login { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime? LastActivityAt { get; set; }
    public bool IsOnline { get; set; }
}

public sealed class UserRequest
{
    public Guid OrganizationId { get; set; }
    public string Login { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = "Viewer";
    public bool IsActive { get; set; } = true;
    public string? Password { get; set; }
}

public sealed class SessionDto
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Login { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public Guid OrganizationId { get; set; }
    public string OrganizationName { get; set; } = string.Empty;
    public string Client { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime LastActivityAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
}

public sealed class AdminStatsDto
{
    public int Organizations { get; set; }
    public int ActiveOrganizations { get; set; }
    public int Users { get; set; }
    public int ActiveUsers { get; set; }
    public int OnlineUsers { get; set; }
    public int OpenSessions { get; set; }
    public int ActiveUserWindowMinutes { get; set; }
    public int Information24h { get; set; }
    public int Warnings24h { get; set; }
    public int Errors24h { get; set; }
}

public sealed class AuditLogEntry
{
    public long Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public AuditLevel Level { get; set; }
    public Guid? OrganizationId { get; set; }
    public Guid? UserId { get; set; }
    public string Login { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Entity { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public int? StatusCode { get; set; }
    public int? DurationMs { get; set; }
}

public sealed class AuditPageDto
{
    public List<AuditLogEntry> Items { get; set; } = [];
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

public sealed class AuditFilter
{
    public AuditLevel? Level { get; set; }
    public bool LevelAndAbove { get; set; } = true;
    public Guid? OrganizationId { get; set; }
    public string? Login { get; set; }
    public string? Search { get; set; }

    /// <summary>Начало периода (местное время пользователя).</summary>
    public DateTime? From { get; set; }

    /// <summary>Конец периода (местное время пользователя).</summary>
    public DateTime? To { get; set; }
}

public sealed class AiSettings
{
    public string Provider { get; set; } = "Ollama";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 60;
}

public sealed class LoggingSettings
{
    public AuditLevel MinimumLevel { get; set; } = AuditLevel.Information;
    public bool LogReadOperations { get; set; } = true;
    public int RetentionDays { get; set; } = 180;
}

/// <summary>Почтовый сервер для отправки заказов поставщикам (общий для всех организаций).</summary>
public sealed class SmtpSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;

    /// <summary>Auto, StartTls, SslOnConnect, None.</summary>
    public string Security { get; set; } = "Auto";

    public string UserName { get; set; } = string.Empty;

    /// <summary>Пароль не возвращается сервером; пустое значение при сохранении оставляет прежний.</summary>
    public string Password { get; set; } = string.Empty;

    public bool HasPassword { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 30;
    public bool IsConfigured { get; set; }
}

public sealed class SmtpTestRequest
{
    public SmtpSettings Settings { get; set; } = new();
    public string To { get; set; } = string.Empty;
}


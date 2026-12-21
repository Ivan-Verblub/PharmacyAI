using System.Text.Json.Serialization;

namespace DataAPI.Models
{
    /// <summary>Организационно-правовой статус организации.</summary>
    public enum LegalForm
    {
        /// <summary>Юридическое лицо.</summary>
        Legal = 1,

        /// <summary>Физическое лицо (в т.ч. ИП).</summary>
        Individual = 2
    }

    /// <summary>Вид контактной информации.</summary>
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

    /// <summary>Классы событий журнала (уровни журналирования).</summary>
    public enum AuditLevel
    {
        Information = 0,
        Warning = 1,
        Error = 2
    }

    /// <summary>Роли пользователей.</summary>
    public static class UserRoles
    {
        /// <summary>Администратор системы: админ-панель и полный доступ к данным своей организации.</summary>
        public const string Administrator = "Administrator";

        /// <summary>Менеджер: просмотр и изменение данных, импорт, настройки и расчёт рекомендаций своей организации.</summary>
        public const string Manager = "Manager";

        /// <summary>Наблюдатель: только просмотр данных своей организации.</summary>
        public const string Viewer = "Viewer";

        public static readonly string[] All = [Administrator, Manager, Viewer];

        public static bool IsValid(string? role) => role is not null && All.Contains(role);
    }

    /// <summary>Политики авторизации API.</summary>
    public static class AuthPolicies
    {
        /// <summary>Изменение данных организации (Менеджер, Администратор).</summary>
        public const string Edit = "Edit";

        /// <summary>Админ-панель (Администратор).</summary>
        public const string Admin = "Admin";
    }

    public class Organization
    {
        public Guid Id { get; set; }
        public string Inn { get; set; } = string.Empty;
        public string Kpp { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public LegalForm LegalForm { get; set; } = LegalForm.Legal;
        public bool IsActive { get; set; } = true;
        public string Tariff { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }

        public List<OrganizationContact> Contacts { get; set; } = [];

        [JsonIgnore]
        public List<AppUser> Users { get; set; } = [];
    }

    public class OrganizationContact
    {
        public Guid Id { get; set; }

        [JsonIgnore]
        public Guid OrganizationId { get; set; }

        public ContactKind Kind { get; set; } = ContactKind.Phone;

        /// <summary>Представление контакта: номер, адрес, ссылка и т.п.</summary>
        public string Value { get; set; } = string.Empty;

        public int SortOrder { get; set; }
    }

    public class AppUser
    {
        public Guid Id { get; set; }
        public Guid OrganizationId { get; set; }
        public string Login { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;

        [JsonIgnore]
        public string PasswordHash { get; set; } = string.Empty;

        public string Role { get; set; } = UserRoles.Viewer;
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; }
        public DateTime? LastLoginAt { get; set; }

        [JsonIgnore]
        public Organization? Organization { get; set; }
    }

    /// <summary>
    /// Сеанс пользователя. Клиент получает случайный токен, в базе хранится только его SHA-256.
    /// </summary>
    public class UserSession
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public byte[] TokenHash { get; set; } = [];

        /// <summary>Приложение, из которого выполнен вход: UI или Admin.</summary>
        public string Client { get; set; } = string.Empty;

        public DateTime CreatedAt { get; set; }
        public DateTime LastActivityAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? RevokedAt { get; set; }
        public string IpAddress { get; set; } = string.Empty;
        public string UserAgent { get; set; } = string.Empty;

        public AppUser? User { get; set; }
    }

    public class AuditLogEntry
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

    /// <summary>Системная настройка (ИИ, журналирование) в формате JSON.</summary>
    public class SystemSetting
    {
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = "{}";
        public DateTime UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = string.Empty;
    }

    /// <summary>Настройки импорта и анализа организации в формате JSON.</summary>
    public class OrganizationSettingsRecord
    {
        public Guid OrganizationId { get; set; }
        public string Value { get; set; } = "{}";
        public DateTime UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = string.Empty;
    }
}

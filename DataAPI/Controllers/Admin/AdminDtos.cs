using DataAPI.Models;

namespace DataAPI.Controllers.Admin;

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
    public LegalForm LegalForm { get; set; }
    public bool IsActive { get; set; }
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
    public string Role { get; set; } = UserRoles.Viewer;
    public bool IsActive { get; set; } = true;

    /// <summary>Пароль. Обязателен при создании; при изменении — только если нужно сменить.</summary>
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

public sealed class AuditPageDto
{
    public IReadOnlyList<AuditLogEntry> Items { get; set; } = [];
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

using System.Security.Claims;

namespace DataAPI.Infrastructure;

/// <summary>
/// Текущая организация и пользователь в пределах запроса (или фонового задания).
/// Заполняется из claims после аутентификации, а планировщиком импорта — явно.
/// </summary>
public interface ITenantContext
{
    Guid? OrganizationId { get; }
    Guid? UserId { get; }
    string Login { get; }
    string Role { get; }
    Guid? SessionId { get; }
    string IpAddress { get; }

    Guid RequireOrganizationId();

    void Set(Guid organizationId, Guid? userId, string login, string role = "", Guid? sessionId = null, string ipAddress = "");
}

public sealed class TenantContext : ITenantContext
{
    public Guid? OrganizationId { get; private set; }
    public Guid? UserId { get; private set; }
    public string Login { get; private set; } = string.Empty;
    public string Role { get; private set; } = string.Empty;
    public Guid? SessionId { get; private set; }
    public string IpAddress { get; private set; } = string.Empty;

    public Guid RequireOrganizationId() =>
        OrganizationId ?? throw new InvalidOperationException("Организация текущего пользователя не определена.");

    public void Set(Guid organizationId, Guid? userId, string login, string role = "", Guid? sessionId = null, string ipAddress = "")
    {
        OrganizationId = organizationId;
        UserId = userId;
        Login = login;
        Role = role;
        SessionId = sessionId;
        IpAddress = ipAddress;
    }

    public void SetFromPrincipal(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return;
        }

        if (!Guid.TryParse(principal.FindFirstValue(AppClaims.OrganizationId), out var organizationId))
        {
            return;
        }

        Set(
            organizationId,
            Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null,
            principal.FindFirstValue(ClaimTypes.Name) ?? string.Empty,
            principal.FindFirstValue(ClaimTypes.Role) ?? string.Empty,
            Guid.TryParse(principal.FindFirstValue(AppClaims.SessionId), out var sessionId) ? sessionId : null,
            principal.FindFirstValue(AppClaims.IpAddress) ?? string.Empty);
    }
}

public static class AppClaims
{
    public const string OrganizationId = "org_id";
    public const string OrganizationName = "org_name";
    public const string SessionId = "sid";
    public const string IpAddress = "client_ip";
}

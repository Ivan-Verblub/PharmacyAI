using System.Security.Claims;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Infrastructure.Auth;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

public sealed class LoginRequest
{
    /// <summary>Логин или адрес электронной почты.</summary>
    public string Login { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Приложение: UI (рабочее место) или Admin (админ-панель).</summary>
    public string Client { get; set; } = "UI";

    /// <summary>Адрес и браузер пользователя, которые передаёт веб-приложение.</summary>
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
}

public sealed record CurrentUserDto(
    Guid Id,
    string Login,
    string Email,
    string Role,
    Guid OrganizationId,
    string OrganizationName);

public sealed record LoginResponse(string Token, DateTime ExpiresAt, CurrentUserDto User);

[ApiController]
[Route("api/auth")]
[SkipAudit]
public class AuthController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly PasswordService _passwords;
    private readonly SessionService _sessions;
    private readonly AuditLogger _audit;

    public AuthController(PharmacyDbContext db, PasswordService passwords, SessionService sessions, AuditLogger audit)
    {
        _db = db;
        _passwords = passwords;
        _sessions = sessions;
        _audit = audit;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResponse>> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var login = (request.Login ?? string.Empty).Trim();
        var client = string.Equals(request.Client, "Admin", StringComparison.OrdinalIgnoreCase) ? "Admin" : "UI";
        var ip = string.IsNullOrWhiteSpace(request.IpAddress) ? ClientInfo.IpAddress(HttpContext) : request.IpAddress.Trim();
        var appName = client == "Admin" ? "админ-панель" : "рабочее место";

        if (login.Length == 0 || string.IsNullOrEmpty(request.Password))
        {
            return BadRequest("Укажите логин и пароль.");
        }

        var normalized = login.ToLowerInvariant();

        var user = await _db.Users
            .Include(u => u.Organization)
            .FirstOrDefaultAsync(u => u.Login.ToLower() == normalized || (u.Email != "" && u.Email.ToLower() == normalized),
                cancellationToken);

        AuditLogEntry Entry(AuditLevel level, string message) => new()
        {
            Level = level,
            Action = "Вход",
            Entity = "Вход в систему",
            EntityId = client,
            Message = message,
            OrganizationId = user?.OrganizationId,
            UserId = user?.Id,
            Login = user?.Login ?? login,
            IpAddress = ip,
            Method = Request.Method,
            Path = Request.Path
        };

        if (user is null || !_passwords.Verify(user.PasswordHash, request.Password, out var needsRehash))
        {
            _audit.Write(Entry(AuditLevel.Warning, $"Неудачная попытка входа ({appName}): неверный логин или пароль"));
            return Unauthorized("Неверный логин или пароль.");
        }

        if (!user.IsActive || user.Organization is not { IsActive: true })
        {
            _audit.Write(Entry(AuditLevel.Warning,
                $"Отказано во входе ({appName}): {(user.IsActive ? "организация отключена" : "пользователь отключён")}"));
            return StatusCode(StatusCodes.Status403Forbidden,
                user.IsActive ? "Организация отключена. Обратитесь к администратору." : "Учётная запись отключена.");
        }

        if (client == "Admin" && user.Role != UserRoles.Administrator)
        {
            _audit.Write(Entry(AuditLevel.Warning, "Отказано во входе в админ-панель: нет прав администратора"));
            return StatusCode(StatusCodes.Status403Forbidden, "Вход в админ-панель разрешён только администраторам.");
        }

        if (needsRehash)
        {
            user.PasswordHash = _passwords.Hash(request.Password);
        }

        user.LastLoginAt = DateTime.UtcNow;

        var (token, session) = await _sessions.CreateAsync(
            _db, user, client, ip, request.UserAgent ?? Request.Headers.UserAgent.ToString(), cancellationToken);

        var entry = Entry(AuditLevel.Information, $"Вход в систему ({appName})");
        entry.StatusCode = StatusCodes.Status200OK;
        _audit.Write(entry);

        return Ok(new LoginResponse(token, session.ExpiresAt, ToDto(user)));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (Guid.TryParse(User.FindFirstValue(AppClaims.SessionId), out var sessionId))
        {
            await _sessions.RevokeAsync(_db, q => q.Where(s => s.Id == sessionId), cancellationToken);
        }

        _audit.Write(new AuditLogEntry
        {
            Level = AuditLevel.Information,
            Action = "Выход",
            Entity = "Вход в систему",
            Message = "Выход из системы",
            OrganizationId = Guid.TryParse(User.FindFirstValue(AppClaims.OrganizationId), out var org) ? org : null,
            UserId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null,
            Login = User.Identity?.Name ?? string.Empty,
            IpAddress = ClientInfo.IpAddress(HttpContext),
            Method = Request.Method,
            Path = Request.Path,
            StatusCode = StatusCodes.Status204NoContent
        });

        return NoContent();
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<CurrentUserDto>> Me(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Unauthorized();
        }

        var user = await _db.Users.AsNoTracking()
            .Include(u => u.Organization)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        return user is null ? Unauthorized() : Ok(ToDto(user));
    }

    private static CurrentUserDto ToDto(AppUser user) => new(
        user.Id, user.Login, user.Email, user.Role, user.OrganizationId, user.Organization?.Name ?? string.Empty);
}

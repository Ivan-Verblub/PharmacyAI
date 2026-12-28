using System.Net.Mail;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Infrastructure.Auth;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DataAPI.Controllers.Admin;

[ApiController]
[Route("api/admin/users")]
[Authorize(Policy = AuthPolicies.Admin)]
public class AdminUsersController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly ITenantContext _tenant;
    private readonly PasswordService _passwords;
    private readonly SessionService _sessions;
    private readonly AuthOptions _options;

    public AdminUsersController(
        PharmacyDbContext db,
        ITenantContext tenant,
        PasswordService passwords,
        SessionService sessions,
        IOptions<AuthOptions> options)
    {
        _db = db;
        _tenant = tenant;
        _passwords = passwords;
        _sessions = sessions;
        _options = options.Value;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<UserDto>>> GetAll(
        [FromQuery] Guid? organizationId,
        [FromQuery] string? search,
        CancellationToken cancellationToken)
    {
        var query = _db.Users.AsNoTracking();

        if (organizationId.HasValue)
        {
            query = query.Where(u => u.OrganizationId == organizationId.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = Common.QueryHelpers.ContainsPattern(search.Trim());
            query = query.Where(u => EF.Functions.ILike(u.Login, pattern) || EF.Functions.ILike(u.Email, pattern));
        }

        return Ok(await Project(query.OrderBy(u => u.Organization!.Name).ThenBy(u => u.Login), cancellationToken));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<UserDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var items = await Project(_db.Users.AsNoTracking().Where(u => u.Id == id), cancellationToken);

        return items.Count == 0 ? NotFound("Пользователь не найден.") : Ok(items[0]);
    }

    [HttpPost]
    public async Task<ActionResult<UserDto>> Create(UserRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.Password))
        {
            return BadRequest("Укажите пароль.");
        }

        var error = await ValidateAsync(request, null, cancellationToken);

        if (error is not null)
        {
            return error;
        }

        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow
        };

        Apply(user, request);
        user.PasswordHash = _passwords.Hash(request.Password);

        _db.Users.Add(user);
        await _db.SaveChangesAsync(cancellationToken);

        HttpContext.Audit().EntityId = user.Id.ToString();
        HttpContext.Audit().Message = $"Создан пользователь {user.Login} ({RoleName(user.Role)})";

        return CreatedAtAction(nameof(GetById), new { id = user.Id }, (await Project(_db.Users.Where(u => u.Id == user.Id), cancellationToken))[0]);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, UserRequest request, CancellationToken cancellationToken)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);

        if (user is null)
        {
            return NotFound("Пользователь не найден.");
        }

        var error = await ValidateAsync(request, user, cancellationToken);

        if (error is not null)
        {
            return error;
        }

        var changes = new List<string>();

        if (user.Role != request.Role) changes.Add($"роль: {RoleName(user.Role)} → {RoleName(request.Role)}");
        if (user.IsActive != request.IsActive) changes.Add(request.IsActive ? "включён" : "отключён");
        if (user.OrganizationId != request.OrganizationId) changes.Add("переведён в другую организацию");
        if (!string.IsNullOrEmpty(request.Password)) changes.Add("изменён пароль");

        // При отключении, смене роли, организации или пароля действующие сеансы завершаются.
        var revokeSessions = user.IsActive && !request.IsActive
            || user.Role != request.Role
            || user.OrganizationId != request.OrganizationId
            || !string.IsNullOrEmpty(request.Password);

        Apply(user, request);

        if (!string.IsNullOrEmpty(request.Password))
        {
            user.PasswordHash = _passwords.Hash(request.Password);
        }

        await _db.SaveChangesAsync(cancellationToken);

        if (revokeSessions && user.Id != _tenant.UserId)
        {
            await _sessions.RevokeAsync(_db, q => q.Where(s => s.UserId == id), cancellationToken);
        }

        HttpContext.Audit().Message = $"Изменён пользователь {user.Login}"
            + (changes.Count > 0 ? ": " + string.Join(", ", changes) : string.Empty);

        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (id == _tenant.UserId)
        {
            return BadRequest("Нельзя удалить собственную учётную запись.");
        }

        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken);

        if (user is null)
        {
            return NotFound("Пользователь не найден.");
        }

        if (user.Role == UserRoles.Administrator && user.IsActive && !await OtherActiveAdminExistsAsync(id, cancellationToken))
        {
            return BadRequest("Нельзя удалить последнего активного администратора.");
        }

        await _db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(cancellationToken);
        _sessions.ResetCache();

        HttpContext.Audit().Message = $"Удалён пользователь {user.Login}";

        return NoContent();
    }

    /// <summary>Завершает все сеансы пользователя.</summary>
    [HttpPost("{id:guid}/sessions/revoke")]
    public async Task<IActionResult> RevokeUserSessions(Guid id, CancellationToken cancellationToken)
    {
        var login = await _db.Users.Where(u => u.Id == id).Select(u => u.Login).FirstOrDefaultAsync(cancellationToken);

        if (login is null)
        {
            return NotFound("Пользователь не найден.");
        }

        var count = await _sessions.RevokeAsync(_db, q => q.Where(s => s.UserId == id), cancellationToken);

        HttpContext.Audit().Message = $"Завершены сеансы пользователя {login}: {count}";

        return Ok(new { revoked = count });
    }

    private async Task<List<UserDto>> Project(IQueryable<AppUser> query, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var onlineBorder = now.AddMinutes(-Math.Max(1, _options.ActiveUserWindowMinutes));

        var items = await query
            .Select(u => new UserDto
            {
                Id = u.Id,
                OrganizationId = u.OrganizationId,
                OrganizationName = u.Organization!.Name,
                Login = u.Login,
                Email = u.Email,
                Role = u.Role,
                IsActive = u.IsActive,
                CreatedAt = u.CreatedAt,
                LastLoginAt = u.LastLoginAt,
                LastActivityAt = _db.UserSessions
                    .Where(s => s.UserId == u.Id)
                    .Max(s => (DateTime?)s.LastActivityAt)
            })
            .ToListAsync(cancellationToken);

        var online = await _db.UserSessions.AsNoTracking()
            .Where(s => s.RevokedAt == null && s.ExpiresAt > now && s.LastActivityAt >= onlineBorder)
            .Select(s => s.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        foreach (var item in items)
        {
            item.IsOnline = item.IsActive && online.Contains(item.Id);
        }

        return items;
    }

    private async Task<ActionResult?> ValidateAsync(UserRequest request, AppUser? existing, CancellationToken cancellationToken)
    {
        var login = (request.Login ?? string.Empty).Trim();
        var email = (request.Email ?? string.Empty).Trim();

        if (login.Length < 3 || login.Length > 64 || login.Any(char.IsWhiteSpace))
        {
            return BadRequest("Логин должен содержать от 3 до 64 символов без пробелов.");
        }

        if (email.Length > 0 && !MailAddress.TryCreate(email, out _))
        {
            return BadRequest("Некорректный адрес электронной почты.");
        }

        if (!UserRoles.IsValid(request.Role))
        {
            return BadRequest($"Неизвестная роль. Допустимые значения: {string.Join(", ", UserRoles.All)}.");
        }

        if (!string.IsNullOrEmpty(request.Password) && request.Password.Length < _options.MinPasswordLength)
        {
            return BadRequest($"Пароль должен содержать не менее {_options.MinPasswordLength} символов.");
        }

        if (!await _db.Organizations.AnyAsync(o => o.Id == request.OrganizationId, cancellationToken))
        {
            return BadRequest("Организация не найдена.");
        }

        var exceptId = existing?.Id ?? Guid.Empty;
        var lowerLogin = login.ToLowerInvariant();

        if (await _db.Users.AnyAsync(u => u.Id != exceptId && u.Login.ToLower() == lowerLogin, cancellationToken))
        {
            return Conflict("Пользователь с таким логином уже существует.");
        }

        if (email.Length > 0)
        {
            var lowerEmail = email.ToLowerInvariant();

            if (await _db.Users.AnyAsync(u => u.Id != exceptId && u.Email.ToLower() == lowerEmail, cancellationToken))
            {
                return Conflict("Пользователь с таким адресом электронной почты уже существует.");
            }
        }

        if (existing is not null && existing.Id == _tenant.UserId)
        {
            if (!request.IsActive || request.Role != UserRoles.Administrator)
            {
                return BadRequest("Нельзя отключить себя или снять с себя роль администратора.");
            }
        }

        if (existing is { Role: UserRoles.Administrator, IsActive: true }
            && (request.Role != UserRoles.Administrator || !request.IsActive)
            && !await OtherActiveAdminExistsAsync(existing.Id, cancellationToken))
        {
            return BadRequest("В системе должен остаться хотя бы один активный администратор.");
        }

        return null;
    }

    private Task<bool> OtherActiveAdminExistsAsync(Guid exceptUserId, CancellationToken cancellationToken) =>
        _db.Users.AnyAsync(u => u.Id != exceptUserId
                                && u.Role == UserRoles.Administrator
                                && u.IsActive
                                && u.Organization!.IsActive,
            cancellationToken);

    private static void Apply(AppUser user, UserRequest request)
    {
        user.OrganizationId = request.OrganizationId;
        user.Login = request.Login.Trim();
        user.Email = (request.Email ?? string.Empty).Trim();
        user.Role = request.Role;
        user.IsActive = request.IsActive;
    }

    public static string RoleName(string role) => role switch
    {
        UserRoles.Administrator => "Администратор",
        UserRoles.Manager => "Менеджер",
        UserRoles.Viewer => "Наблюдатель",
        _ => role
    };
}

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DataAPI.Infrastructure.Auth;

/// <summary>Сведения о действующем сеансе (кэшируются на короткое время).</summary>
public sealed record SessionInfo(
    Guid SessionId,
    Guid UserId,
    string Login,
    string Role,
    Guid OrganizationId,
    string OrganizationName,
    string Client,
    DateTime ExpiresAt);

/// <summary>
/// Сеансы пользователей: выдача и проверка токенов, завершение сеансов,
/// отметка активности (не чаще раза в минуту на сеанс).
/// </summary>
public sealed class SessionService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ActivityThrottle = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AuthOptions _options;
    private readonly ConcurrentDictionary<string, (SessionInfo? Info, DateTime CachedAt)> _cache = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastTouched = new();

    public SessionService(IServiceScopeFactory scopeFactory, IOptions<AuthOptions> options)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
    }

    public static byte[] HashToken(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    /// <summary>Создаёт сеанс и возвращает токен (в базе сохраняется только его хеш).</summary>
    public async Task<(string Token, UserSession Session)> CreateAsync(
        PharmacyDbContext db,
        AppUser user,
        string client,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var now = DateTime.UtcNow;

        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = HashToken(token),
            Client = client,
            CreatedAt = now,
            LastActivityAt = now,
            ExpiresAt = now.AddHours(Math.Max(1, _options.SessionLifetimeHours)),
            IpAddress = ipAddress.Length > 100 ? ipAddress[..100] : ipAddress,
            UserAgent = userAgent.Length > 500 ? userAgent[..500] : userAgent
        };

        db.UserSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);

        return (token, session);
    }

    public async Task<SessionInfo?> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(token, out var cached) && DateTime.UtcNow - cached.CachedAt < CacheTtl)
        {
            return cached.Info is not null && cached.Info.ExpiresAt > DateTime.UtcNow ? cached.Info : null;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PharmacyDbContext>();
        var hash = HashToken(token);
        var now = DateTime.UtcNow;

        var info = await db.UserSessions.AsNoTracking()
            .Where(s => s.TokenHash == hash
                        && s.RevokedAt == null
                        && s.ExpiresAt > now
                        && s.User!.IsActive
                        && s.User.Organization!.IsActive)
            .Select(s => new SessionInfo(
                s.Id,
                s.UserId,
                s.User!.Login,
                s.User.Role,
                s.User.OrganizationId,
                s.User.Organization!.Name,
                s.Client,
                s.ExpiresAt))
            .FirstOrDefaultAsync(cancellationToken);

        if (_cache.Count > 10_000)
        {
            _cache.Clear();
        }

        _cache[token] = (info, now);

        return info;
    }

    /// <summary>Отмечает активность сеанса (для списка активных пользователей).</summary>
    public async Task TouchAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        if (_lastTouched.TryGetValue(sessionId, out var last) && now - last < ActivityThrottle)
        {
            return;
        }

        _lastTouched[sessionId] = now;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PharmacyDbContext>();

        await db.UserSessions
            .Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastActivityAt, now), cancellationToken);
    }

    /// <summary>Сбрасывает кэш проверенных токенов (после завершения сеансов, блокировки пользователей и т.п.).</summary>
    public void ResetCache()
    {
        _cache.Clear();
    }

    public async Task<int> RevokeAsync(
        PharmacyDbContext db,
        Func<IQueryable<UserSession>, IQueryable<UserSession>> filter,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        var count = await filter(db.UserSessions.Where(s => s.RevokedAt == null))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken);

        ResetCache();

        return count;
    }
}

/// <summary>
/// Аутентификация API по токену сеанса: заголовок <c>Authorization: Bearer &lt;токен&gt;</c>.
/// </summary>
public sealed class SessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Session";

    private readonly SessionService _sessions;

    public SessionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        SessionService sessions)
        : base(options, logger, encoder)
    {
        _sessions = sessions;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();

        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var token = header["Bearer ".Length..].Trim();

        if (token.Length == 0)
        {
            return AuthenticateResult.NoResult();
        }

        var session = await _sessions.ValidateAsync(token, Context.RequestAborted);

        if (session is null)
        {
            return AuthenticateResult.Fail("Сеанс не найден, завершён или истёк.");
        }

        await _sessions.TouchAsync(session.SessionId, Context.RequestAborted);

        var clientIp = Request.Headers[ClientInfo.ClientIpHeader].ToString();

        if (string.IsNullOrWhiteSpace(clientIp))
        {
            clientIp = Context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, session.UserId.ToString()),
            new(ClaimTypes.Name, session.Login),
            new(ClaimTypes.Role, session.Role),
            new(AppClaims.OrganizationId, session.OrganizationId.ToString()),
            new(AppClaims.OrganizationName, session.OrganizationName),
            new(AppClaims.SessionId, session.SessionId.ToString()),
            new(AppClaims.IpAddress, clientIp)
        };

        var identity = new ClaimsIdentity(claims, SchemeName);

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

/// <summary>Переносит организацию и пользователя из claims в <see cref="ITenantContext"/>.</summary>
public sealed class TenantMiddleware
{
    private readonly RequestDelegate _next;

    public TenantMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context, ITenantContext tenant)
    {
        if (tenant is TenantContext concrete)
        {
            concrete.SetFromPrincipal(context.User);
        }

        return _next(context);
    }
}

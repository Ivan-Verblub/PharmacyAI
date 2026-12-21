using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace AdminPanel.Services;

/// <summary>Дополнительные claims пользователя в cookie веб-приложения.</summary>
public static class UserClaims
{
    /// <summary>Токен сеанса DataAPI.</summary>
    public const string AccessToken = "access_token";
    public const string OrganizationId = "org_id";
    public const string OrganizationName = "org_name";
    public const string ClientIp = "client_ip";
    public const string Email = "email";

    public static string RoleName(string? role) => role switch
    {
        "Administrator" => "Администратор",
        "Manager" => "Менеджер",
        "Viewer" => "Наблюдатель",
        _ => role ?? string.Empty
    };
}

public sealed record ApiCurrentUser(Guid Id, string Login, string Email, string Role, Guid OrganizationId, string OrganizationName);

public sealed record ApiLoginResponse(string Token, DateTime ExpiresAt, ApiCurrentUser User);

/// <summary>Вход и выход через DataAPI (без токена).</summary>
public sealed class AuthApi
{
    public const string ClientName = "Admin";
    public const string HttpClientName = "DataApiAnonymous";

    private readonly IHttpClientFactory _factory;

    public AuthApi(IHttpClientFactory factory) => _factory = factory;

    public async Task<(ApiLoginResponse? Result, string? Error)> LoginAsync(
        string login, string password, string ipAddress, string userAgent, CancellationToken cancellationToken = default)
    {
        try
        {
            var http = _factory.CreateClient(HttpClientName);

            using var response = await http.PostAsJsonAsync("api/auth/login", new
            {
                login,
                password,
                client = ClientName,
                ipAddress,
                userAgent
            }, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<ApiLoginResponse>(cancellationToken), null);
            }

            var text = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim().Trim('"');

            return (null, string.IsNullOrWhiteSpace(text) || text.StartsWith('{')
                ? response.StatusCode == HttpStatusCode.Unauthorized ? "Неверный логин или пароль." : $"Ошибка входа: {(int)response.StatusCode}"
                : text);
        }
        catch (HttpRequestException)
        {
            return (null, "Сервис данных недоступен. Попробуйте позже.");
        }
    }

    public async Task LogoutAsync(string? token, string ipAddress)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        try
        {
            var http = _factory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/logout");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("X-Client-IP", ipAddress);
            using var _ = await http.SendAsync(request);
        }
        catch (HttpRequestException)
        {
            // Сеанс в API истечёт сам.
        }
    }

    /// <summary>Создаёт cookie веб-приложения с данными пользователя и токеном API.</summary>
    public static async Task SignInAsync(HttpContext context, ApiLoginResponse login, string ipAddress)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, login.User.Id.ToString()),
            new(ClaimTypes.Name, login.User.Login),
            new(ClaimTypes.Role, login.User.Role),
            new(UserClaims.Email, login.User.Email ?? string.Empty),
            new(UserClaims.OrganizationId, login.User.OrganizationId.ToString()),
            new(UserClaims.OrganizationName, login.User.OrganizationName ?? string.Empty),
            new(UserClaims.AccessToken, login.Token),
            new(UserClaims.ClientIp, ipAddress)
        };

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));

        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties
        {
            IsPersistent = false,
            ExpiresUtc = DateTime.SpecifyKind(login.ExpiresAt, DateTimeKind.Utc)
        });
    }

    public static string ClientIp(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;

    /// <summary>Разрешает возврат только на локальные адреса приложения.</summary>
    public static string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrWhiteSpace(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\")
            && !returnUrl.StartsWith("/account", StringComparison.OrdinalIgnoreCase)
            ? returnUrl
            : "/";
}

/// <summary>
/// Добавляет к запросам в DataAPI токен сеанса текущего пользователя и его IP-адрес.
/// При ответе 401 (сеанс завершён администратором или истёк) переводит на страницу входа.
/// </summary>
public sealed class ApiAuthHandler : DelegatingHandler
{
    private readonly AuthenticationStateProvider _authState;
    private readonly NavigationManager _navigation;

    public ApiAuthHandler(AuthenticationStateProvider authState, NavigationManager navigation)
    {
        _authState = authState;
        _navigation = navigation;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var user = (await _authState.GetAuthenticationStateAsync()).User;
        var token = user.FindFirst(UserClaims.AccessToken)?.Value;

        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var ip = user.FindFirst(UserClaims.ClientIp)?.Value;

        if (!string.IsNullOrEmpty(ip))
        {
            request.Headers.TryAddWithoutValidation("X-Client-IP", ip);
        }

        var response = await base.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            try
            {
                _navigation.NavigateTo("account/expired", forceLoad: true);
            }
            catch (NavigationException)
            {
                throw;
            }
            catch (InvalidOperationException)
            {
                // NavigationManager ещё не инициализирован.
            }
        }

        return response;
    }
}

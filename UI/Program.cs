using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Mvc;
using UI.Components;
using UI.Services;

var builder = WebApplication.CreateBuilder(args);

// При запуске как служба Windows: корректная работа с диспетчером служб и журнал событий Windows.
// В консоли, на Linux и в Docker вызов ничего не меняет.
builder.Host.UseWindowsService();

var apiBaseUrl = new Uri(builder.Configuration["DataApi:BaseUrl"] ?? "http://localhost:5298/");

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddCircuitOptions(options =>
    {
        options.DetailedErrors = builder.Environment.IsDevelopment();
    });

builder.Services.AddBlazorBootstrap();

// Вход пользователей: cookie веб-приложения хранит токен сеанса DataAPI.
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = ".PharmacyAI.UI";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.LoginPath = "/account/login";
        options.AccessDeniedPath = "/account/login";
        options.SlidingExpiration = false;
    });

builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddHttpClient(AuthApi.HttpClientName, client =>
{
    client.BaseAddress = apiBaseUrl;
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddScoped<AuthApi>();

builder.Services.AddScoped(sp =>
{
    var handler = new ApiAuthHandler(
        sp.GetRequiredService<AuthenticationStateProvider>(),
        sp.GetRequiredService<NavigationManager>())
    {
        InnerHandler = new HttpClientHandler()
    };

    return new HttpClient(handler)
    {
        BaseAddress = apiBaseUrl,
        // Анализ по нескольким филиалам и длинному периоду может занимать несколько минут.
        Timeout = TimeSpan.FromMinutes(15)
    };
});

builder.Services.AddScoped<ApiClient>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Выход: завершает сеанс в DataAPI и удаляет cookie.
app.MapPost("/account/logout", async (HttpContext context, AuthApi auth, [FromForm] string? returnUrl) =>
{
    await auth.LogoutAsync(
        context.User.FindFirst(UserClaims.AccessToken)?.Value,
        AuthApi.ClientIp(context));

    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

    return Results.LocalRedirect("~/account/login");
});

// Сеанс в DataAPI истёк или завершён администратором.
app.MapGet("/account/expired", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("~/account/login?expired=true");
});

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

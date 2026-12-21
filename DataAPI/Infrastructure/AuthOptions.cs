using DataAPI.Models;

namespace DataAPI.Infrastructure;

/// <summary>Параметры сеансов пользователей (секция Auth).</summary>
public class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>Срок жизни сеанса с момента входа, часов.</summary>
    public int SessionLifetimeHours { get; set; } = 12;

    /// <summary>Пользователь считается активным, если обращался к системе за последние N минут.</summary>
    public int ActiveUserWindowMinutes { get; set; } = 15;

    /// <summary>Минимальная длина пароля.</summary>
    public int MinPasswordLength { get; set; } = 8;
}

/// <summary>
/// Первичная настройка системы (секция Bootstrap): организация и первый администратор.
/// Администратор создаётся при запуске, если в системе нет ни одного активного администратора.
/// </summary>
public class BootstrapOptions
{
    public const string SectionName = "Bootstrap";

    public BootstrapOrganization Organization { get; set; } = new();
    public BootstrapAdministrator Administrator { get; set; } = new();
}

public class BootstrapOrganization
{
    public string Inn { get; set; } = string.Empty;
    public string Kpp { get; set; } = string.Empty;
    public string Name { get; set; } = "Администрирование";
    public LegalForm LegalForm { get; set; } = LegalForm.Legal;
    public string Tariff { get; set; } = "Системный";
}

public class BootstrapAdministrator
{
    public string Login { get; set; } = "admin";
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

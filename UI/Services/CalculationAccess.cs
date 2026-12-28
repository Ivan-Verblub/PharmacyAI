using Microsoft.AspNetCore.Components.Authorization;
using UI.Models;

namespace UI.Services;

/// <summary>
/// Видимость пошагового расчёта рекомендаций. Повторяет проверку API, чтобы не показывать
/// кнопку, которая вернёт «нет доступа». Окончательное решение всегда за API.
/// </summary>
public static class CalculationAccess
{
    public const string All = "All";
    public const string Editors = "Editors";

    public static async Task<bool> CanViewAsync(IntegrationSettings settings, Task<AuthenticationState>? stateTask)
    {
        if (settings.Analysis.CalculationVisibility != Editors)
        {
            return true;
        }

        if (stateTask is null)
        {
            return false;
        }

        var user = (await stateTask).User;

        return user.IsInRole("Administrator") || user.IsInRole("Manager");
    }
}

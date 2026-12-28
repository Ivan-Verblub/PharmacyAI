using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using DataAPI.Services;
using DataAPI.Services.Import;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DataAPI.Controllers;

/// <summary>
/// Импорт данных организации текущего пользователя по единой настройке импорта.
/// Формат пакета обмена описан в docs/import-format.md.
/// </summary>
[ApiController]
[Authorize]
[Route("api/import")]
public class ImportController : ControllerBase
{
    /// <summary>Наибольший размер файла, загружаемого через браузер.</summary>
    public const long MaxUploadBytes = 100L * 1024 * 1024;

    private readonly OrganizationSettingsStore _settingsStore;
    private readonly ImportRunner _runner;
    private readonly ImportStatusStore _status;
    private readonly ITenantContext _tenant;

    public ImportController(
        OrganizationSettingsStore settingsStore,
        ImportRunner runner,
        ImportStatusStore status,
        ITenantContext tenant)
    {
        _settingsStore = settingsStore;
        _runner = runner;
        _status = status;
        _tenant = tenant;
    }

    /// <summary>Последние загрузки организации (с момента запуска сервиса).</summary>
    [HttpGet("history")]
    public ActionResult<List<ImportResult>> History() =>
        Ok(_status.Get(_tenant.RequireOrganizationId()));

    /// <summary>
    /// Загрузить сейчас из файла или каталога, указанного в настройках.
    /// dryRun=true — только проверить файлы, ничего не записывая.
    /// </summary>
    [HttpPost("run")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public async Task<ActionResult<List<ImportResult>>> Run(
        [FromQuery] bool dryRun,
        CancellationToken cancellationToken)
    {
        var settings = (await _settingsStore.LoadAsync(cancellationToken)).Import;

        List<ImportResult> results;

        try
        {
            results = await _runner.RunConfiguredAsync(settings, "Manual", dryRun, skipUnchanged: false, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or ImportFormatException or IOException or UnauthorizedAccessException)
        {
            HttpContext.Audit().Message = $"Ошибка импорта из {settings.Path}: {ex.Message}";
            return BadRequest(ex.Message);
        }

        Audit(results, settings.Path);

        return results.All(r => r.Success) ? Ok(results) : UnprocessableEntity(results);
    }

    /// <summary>Загрузить файл пакета (JSON, XML, CSV раздела или ZIP), выбранный в браузере.</summary>
    [HttpPost("upload")]
    [Authorize(Policy = AuthPolicies.Edit)]
    [RequestSizeLimit(MaxUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes)]
    public async Task<ActionResult<ImportResult>> Upload(
        IFormFile? file,
        [FromQuery] bool dryRun,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest("Файл не передан.");
        }

        var settings = (await _settingsStore.LoadAsync(cancellationToken)).Import;

        await using var stream = file.OpenReadStream();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);

        var fileName = Path.GetFileName(file.FileName);
        var result = await _runner.RunUploadedAsync(fileName, buffer.ToArray(), settings, dryRun, cancellationToken);

        Audit([result], fileName);

        return result.Success ? Ok(result) : UnprocessableEntity(result);
    }

    private void Audit(List<ImportResult> results, string source)
    {
        var note = HttpContext.Audit();
        var dryRun = results.Any(r => r.DryRun) ? "Проверка файла" : "Импорт";
        var failed = results.FirstOrDefault(r => !r.Success);

        if (failed is not null)
        {
            note.Level = AuditLevel.Error;
            note.Message = $"{dryRun} из {source}: ошибка — {string.Join("; ", failed.Errors.Take(3))}";
        }
        else
        {
            note.Level = results.Any(r => r.Warnings.Count > 0) ? AuditLevel.Warning : AuditLevel.Information;
            note.Message = $"{dryRun} из {source}: " + string.Join(" | ", results.Select(r => r.Skipped ? "пропущено" : r.Summary()));
        }

        note.Details = string.Join(Environment.NewLine, results.SelectMany(r => r.Files.Select(f => "Файл: " + f)
            .Concat(r.Warnings.Select(w => "Внимание: " + w))
            .Concat(r.Errors.Select(e => "Ошибка: " + e))));
    }
}

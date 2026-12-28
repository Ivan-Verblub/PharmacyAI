using System.Collections.Concurrent;
using DataAPI.Controllers;
using DataAPI.Infrastructure;

namespace DataAPI.Services.Import;

/// <summary>
/// Журнал последних загрузок и отпечатки загруженных файлов (для пропуска неизменённых).
/// Хранится в памяти: после перезапуска сервиса файлы загружаются заново один раз.
/// </summary>
public sealed class ImportStatusStore
{
    private const int HistorySize = 20;

    private readonly ConcurrentDictionary<Guid, List<ImportResult>> _history = new();
    private readonly ConcurrentDictionary<(Guid, string), string> _fingerprints = new();

    public void Add(Guid organizationId, ImportResult result)
    {
        var list = _history.GetOrAdd(organizationId, _ => []);

        lock (list)
        {
            list.Insert(0, result);

            if (list.Count > HistorySize)
            {
                list.RemoveRange(HistorySize, list.Count - HistorySize);
            }
        }
    }

    public List<ImportResult> Get(Guid organizationId)
    {
        if (!_history.TryGetValue(organizationId, out var list))
        {
            return [];
        }

        lock (list)
        {
            return [.. list];
        }
    }

    public bool IsUnchanged(Guid organizationId, string key, string fingerprint) =>
        _fingerprints.TryGetValue((organizationId, key), out var value) && value == fingerprint;

    public void Remember(Guid organizationId, string key, string fingerprint) =>
        _fingerprints[(organizationId, key)] = fingerprint;
}

/// <summary>
/// Загрузка из источника, заданного в настройках (файл или каталог), и из файла, переданного через браузер.
/// <para>Каталог: каждый пакет (ZIP или JSON/XML с разделами) загружается отдельно в порядке имён файлов;
/// отдельные файлы разделов (products.csv, flows.json…) собираются в одну загрузку и идут первыми.
/// Загрузка останавливается на первом ошибочном пакете, чтобы не нарушить порядок выгрузок.</para>
/// </summary>
public class ImportRunner
{
    private readonly ExchangePackageReader _reader;
    private readonly DataImportService _importService;
    private readonly ImportStatusStore _status;
    private readonly ITenantContext _tenant;
    private readonly IConfiguration _configuration;

    public ImportRunner(
        ExchangePackageReader reader,
        DataImportService importService,
        ImportStatusStore status,
        ITenantContext tenant,
        IConfiguration configuration)
    {
        _reader = reader;
        _importService = importService;
        _status = status;
        _tenant = tenant;
        _configuration = configuration;
    }

    /// <summary>Загрузка из источника настроек. Возвращает результат по каждому пакету.</summary>
    public async Task<List<ImportResult>> RunConfiguredAsync(
        ImportSettings settings,
        string trigger,
        bool dryRun,
        bool skipUnchanged,
        CancellationToken cancellationToken)
    {
        var organizationId = _tenant.RequireOrganizationId();
        ImportPathGuard.Check(settings.Path, _configuration);

        var units = await CollectAsync(settings, cancellationToken);
        var results = new List<ImportResult>();

        if (units.Count == 0)
        {
            var empty = NewResult(trigger, dryRun);
            empty.Skipped = true;
            empty.Success = true;
            empty.Warnings.Add($"В каталоге {settings.Path} нет файлов по маске {settings.FileMask}.");
            empty.FinishedAt = DateTime.UtcNow;
            results.Add(empty);
            return results;
        }

        foreach (var unit in units)
        {
            var fingerprint = string.Join("|", unit.Files.Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));

            if (skipUnchanged && !dryRun && _status.IsUnchanged(organizationId, unit.Key, fingerprint))
            {
                continue;
            }

            var result = NewResult(trigger, dryRun);
            result.Files.AddRange(unit.Files.Select(f => f.Name));

            try
            {
                var package = unit.Package ?? await ReadUnitAsync(unit, settings, cancellationToken);
                await ImportAsync(package, settings, result, cancellationToken);

                if (!dryRun)
                {
                    _status.Remember(organizationId, unit.Key, fingerprint);
                    AfterImport(settings, unit, success: true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(result, ex);

                if (!dryRun)
                {
                    AfterImport(settings, unit, success: false);
                }
            }

            result.FinishedAt = DateTime.UtcNow;
            _status.Add(organizationId, result);
            results.Add(result);

            if (!result.Success)
            {
                break;
            }
        }

        if (results.Count == 0)
        {
            var skipped = NewResult(trigger, dryRun);
            skipped.Skipped = true;
            skipped.Success = true;
            skipped.Warnings.Add("Файлы не изменились с прошлой загрузки.");
            skipped.FinishedAt = DateTime.UtcNow;
            results.Add(skipped);
        }

        return results;
    }

    /// <summary>Загрузка файла, переданного через браузер (JSON, XML, CSV или ZIP).</summary>
    public async Task<ImportResult> RunUploadedAsync(
        string fileName,
        byte[] content,
        ImportSettings settings,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var result = NewResult("Upload", dryRun);
        result.Files.Add(fileName);

        try
        {
            var package = _reader.Read(fileName, content, settings);
            await ImportAsync(package, settings, result, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(result, ex);
        }

        result.FinishedAt = DateTime.UtcNow;
        _status.Add(_tenant.RequireOrganizationId(), result);
        return result;
    }

    private async Task ImportAsync(ImportPackage package, ImportSettings settings, ImportResult result, CancellationToken cancellationToken)
    {
        var imported = await _importService.ImportAsync(package, settings, result.DryRun, cancellationToken);

        result.Source = imported.Source;
        result.Sections = imported.Sections;
        result.Warnings.AddRange(imported.Warnings);
        result.Success = true;
    }

    private static void Fail(ImportResult result, Exception ex)
    {
        result.Success = false;
        var message = ex is ImportFormatException or IOException or UnauthorizedAccessException
            ? ex.Message
            : "Ошибка записи в базу: " + (ex.InnerException?.Message ?? ex.Message);

        result.Errors.AddRange(message.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private ImportResult NewResult(string trigger, bool dryRun) => new()
    {
        StartedAt = DateTime.UtcNow,
        Trigger = trigger,
        DryRun = dryRun,
        Actor = _tenant.Login
    };

    private async Task<List<SourceUnit>> CollectAsync(ImportSettings settings, CancellationToken cancellationToken)
    {
        if (settings.SourceType == ImportSourceTypes.File)
        {
            var file = new FileInfo(settings.Path);

            if (!file.Exists)
            {
                throw new ImportFormatException($"Файл импорта не найден: {settings.Path}");
            }

            return [new SourceUnit(file.FullName, [file], null)];
        }

        var directory = new DirectoryInfo(settings.Path);

        if (!directory.Exists)
        {
            throw new ImportFormatException($"Каталог импорта не найден: {settings.Path}");
        }

        var masks = ExchangePackageReader.SplitList(settings.FileMask).DefaultIfEmpty("*.*").ToList();
        var files = masks
            .SelectMany(mask => directory.EnumerateFiles(mask, SearchOption.TopDirectoryOnly))
            .Where(f => ExchangePackageReader.SupportedExtensions.Contains(f.Extension.ToLowerInvariant()))
            .DistinctBy(f => f.FullName)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var loose = new List<(FileInfo File, ImportPackage Package)>();
        var packages = new List<SourceUnit>();

        foreach (var file in files)
        {
            var package = _reader.Read(file.Name, await File.ReadAllBytesAsync(file.FullName, cancellationToken), settings);

            if (package.IsPackage)
            {
                packages.Add(new SourceUnit(file.FullName, [file], package));
            }
            else
            {
                loose.Add((file, package));
            }
        }

        var result = new List<SourceUnit>();

        if (loose.Count > 0)
        {
            var batch = new ImportPackage();

            foreach (var (_, package) in loose)
            {
                batch.Merge(package);
            }

            result.Add(new SourceUnit(directory.FullName + "|sections", loose.Select(l => l.File).ToList(), batch));
        }

        result.AddRange(packages);
        return result;
    }

    private async Task<ImportPackage> ReadUnitAsync(SourceUnit unit, ImportSettings settings, CancellationToken cancellationToken)
    {
        var file = unit.Files[0];
        return _reader.Read(file.Name, await File.ReadAllBytesAsync(file.FullName, cancellationToken), settings);
    }

    private static void AfterImport(ImportSettings settings, SourceUnit unit, bool success)
    {
        if (settings.SourceType != ImportSourceTypes.Folder || settings.AfterImport == ImportAfterActions.Keep)
        {
            return;
        }

        foreach (var file in unit.Files.Where(f => File.Exists(f.FullName)))
        {
            if (settings.AfterImport == ImportAfterActions.Delete && success)
            {
                file.Delete();
                continue;
            }

            // Move, а также ошибочные файлы при Delete — в подкаталоги processed / error.
            var target = Path.Combine(file.DirectoryName!, success ? "processed" : "error");
            Directory.CreateDirectory(target);
            file.MoveTo(Path.Combine(target, $"{DateTime.Now:yyyyMMdd-HHmmss}_{file.Name}"), overwrite: true);
        }
    }

    private sealed record SourceUnit(string Key, List<FileInfo> Files, ImportPackage? Package);
}

using System.Threading.Channels;
using DataAPI.Models;
using DataAPI.Services;
using Npgsql;
using NpgsqlTypes;

namespace DataAPI.Infrastructure.Audit;

/// <summary>
/// Журнал действий пользователей. Записи ставятся в очередь и сохраняются
/// в таблицу audit_log пакетами фоновой задачей, чтобы не замедлять запросы.
/// Учитывает минимальный уровень из настроек журналирования (админ-панель)
/// и удаляет записи старше срока хранения.
/// </summary>
public sealed class AuditLogger : BackgroundService
{
    private const int MaxBatchSize = 500;
    private const int QueueCapacity = 50_000;

    private readonly Channel<AuditLogEntry> _queue = Channel.CreateBounded<AuditLogEntry>(
        new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    private readonly NpgsqlDataSource _dataSource;
    private readonly SystemSettingsStore _settings;
    private readonly ILogger<AuditLogger> _logger;
    private DateTime _nextCleanup = DateTime.MinValue;

    public AuditLogger(NpgsqlDataSource dataSource, SystemSettingsStore settings, ILogger<AuditLogger> logger)
    {
        _dataSource = dataSource;
        _settings = settings;
        _logger = logger;
    }

    public LoggingSettings Settings => _settings.CurrentLogging;

    public bool IsEnabled(AuditLevel level) => level >= Settings.MinimumLevel;

    public void Write(AuditLogEntry entry)
    {
        if (!IsEnabled(entry.Level))
        {
            return;
        }

        if (entry.CreatedAt == default)
        {
            entry.CreatedAt = DateTime.UtcNow;
        }

        entry.Message = Truncate(entry.Message, 2000);
        entry.Details = Truncate(entry.Details, 8000);
        entry.Path = Truncate(entry.Path, 1000);
        entry.EntityId = Truncate(entry.EntityId, 200);

        _queue.Writer.TryWrite(entry);
    }

    public void Write(
        AuditLevel level,
        string action,
        string message,
        ITenantContext? actor = null,
        string entity = "",
        string entityId = "",
        string details = "") =>
        Write(new AuditLogEntry
        {
            Level = level,
            Action = action,
            Message = message,
            Entity = entity,
            EntityId = entityId,
            Details = details,
            OrganizationId = actor?.OrganizationId,
            UserId = actor?.UserId,
            Login = actor?.Login ?? string.Empty,
            IpAddress = actor?.IpAddress ?? string.Empty
        });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Загружаем актуальные настройки уровня журналирования.
        await _settings.GetLoggingAsync(stoppingToken);

        var batch = new List<AuditLogEntry>(MaxBatchSize);

        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                while (batch.Count < MaxBatchSize && _queue.Reader.TryRead(out var entry))
                {
                    batch.Add(entry);
                }

                await FlushAsync(batch, stoppingToken);
                await CleanupIfDueAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }

        // Дописываем то, что осталось в очереди при остановке.
        while (_queue.Reader.TryRead(out var entry))
        {
            batch.Add(entry);
        }

        await FlushAsync(batch, CancellationToken.None);
    }

    private async Task FlushAsync(List<AuditLogEntry> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return;
        }

        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var writer = await connection.BeginBinaryImportAsync(
                """
                COPY audit_log (created_at, level, organization_id, user_id, login, action, entity, entity_id,
                                message, details, ip_address, method, path, status_code, duration_ms)
                FROM STDIN (FORMAT BINARY)
                """,
                cancellationToken);

            foreach (var e in batch)
            {
                await writer.StartRowAsync(cancellationToken);
                await writer.WriteAsync(DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Unspecified), NpgsqlDbType.Timestamp, cancellationToken);
                await writer.WriteAsync((int)e.Level, NpgsqlDbType.Integer, cancellationToken);
                await WriteNullableAsync(writer, e.OrganizationId, NpgsqlDbType.Uuid, cancellationToken);
                await WriteNullableAsync(writer, e.UserId, NpgsqlDbType.Uuid, cancellationToken);
                await writer.WriteAsync(e.Login ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.Action ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.Entity ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.EntityId ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.Message ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.Details ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.IpAddress ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.Method ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(e.Path ?? string.Empty, NpgsqlDbType.Text, cancellationToken);
                await WriteNullableAsync(writer, e.StatusCode, NpgsqlDbType.Integer, cancellationToken);
                await WriteNullableAsync(writer, e.DurationMs, NpgsqlDbType.Integer, cancellationToken);
            }

            await writer.CompleteAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Не удалось записать {Count} событий в журнал действий.", batch.Count);
        }
        finally
        {
            batch.Clear();
        }
    }

    private static Task WriteNullableAsync<T>(NpgsqlBinaryImporter writer, T? value, NpgsqlDbType type, CancellationToken cancellationToken)
        where T : struct =>
        value.HasValue
            ? writer.WriteAsync(value.Value, type, cancellationToken)
            : writer.WriteNullAsync(cancellationToken);

    private async Task CleanupIfDueAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _nextCleanup)
        {
            return;
        }

        _nextCleanup = DateTime.UtcNow.AddHours(1);

        var days = Settings.RetentionDays;

        if (days <= 0)
        {
            return;
        }

        try
        {
            await using var command = _dataSource.CreateCommand("DELETE FROM audit_log WHERE created_at < @border");
            command.Parameters.AddWithValue("border", NpgsqlDbType.Timestamp, DateTime.SpecifyKind(DateTime.UtcNow.AddDays(-days), DateTimeKind.Unspecified));

            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);

            if (deleted > 0)
            {
                _logger.LogInformation("Из журнала действий удалено {Count} записей старше {Days} дней.", deleted, days);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Не удалось очистить журнал действий.");
        }
    }

    private static string Truncate(string? value, int length) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= length ? value : value[..length];
}

using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using DataAPI.Models;

namespace DataAPI.Infrastructure.Audit;

/// <summary>Не записывать запрос к действию в журнал автоматически (действие пишет журнал само).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SkipAuditAttribute : Attribute;

/// <summary>Дополнительные сведения, которые действие контроллера передаёт в журнал.</summary>
public sealed class AuditNote
{
    public string? Message { get; set; }
    public string? Details { get; set; }
    public string? EntityId { get; set; }
    public AuditLevel? Level { get; set; }
}

public static class AuditHttpContextExtensions
{
    private const string Key = "__audit_note";

    /// <summary>Уточняет запись журнала для текущего запроса.</summary>
    public static AuditNote Audit(this HttpContext context)
    {
        if (context.Items[Key] is not AuditNote note)
        {
            note = new AuditNote();
            context.Items[Key] = note;
        }

        return note;
    }

    internal static AuditNote? FindAuditNote(this HttpContext context) => context.Items[Key] as AuditNote;
}

/// <summary>
/// Записывает в журнал каждое обращение к API: кто, что, над какой записью, результат и длительность.
/// Класс события: ошибка сервера и исключения — «Ошибка», отказ в доступе и ошибки
/// в запросе (4xx) — «Внимание», остальные — «Информация».
/// Должен стоять до UseAuthentication, чтобы фиксировать и отказы аутентификации.
/// </summary>
public sealed class AuditMiddleware
{
    private const int CaptureLimit = 1024;

    private readonly RequestDelegate _next;
    private readonly AuditLogger _audit;

    public AuditMiddleware(RequestDelegate next, AuditLogger audit)
    {
        _next = next;
        _audit = audit;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api") || HttpMethods.IsOptions(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var originalBody = context.Response.Body;
        var capture = new CaptureStream(originalBody, CaptureLimit);
        context.Response.Body = capture;

        Exception? failure = null;

        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            context.Response.Body = originalBody;
            stopwatch.Stop();

            try
            {
                Write(context, failure, capture.Captured, (int)stopwatch.ElapsedMilliseconds);
            }
            catch
            {
                // Журнал не должен ломать обработку запроса.
            }
        }
    }

    private void Write(HttpContext context, Exception? failure, string responseText, int durationMs)
    {
        var endpoint = context.GetEndpoint();

        if (endpoint?.Metadata.GetMetadata<SkipAuditAttribute>() is not null)
        {
            return;
        }

        var status = failure is null ? context.Response.StatusCode : StatusCodes.Status500InternalServerError;
        var note = context.FindAuditNote();

        var level = note?.Level ?? (failure is not null || status >= 500
            ? AuditLevel.Error
            : status >= 400 ? AuditLevel.Warning : AuditLevel.Information);

        var isRead = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);

        if (level == AuditLevel.Information && isRead && !_audit.Settings.LogReadOperations)
        {
            return;
        }

        if (!_audit.IsEnabled(level))
        {
            return;
        }

        var controller = context.GetRouteValue("controller")?.ToString() ?? string.Empty;
        var actionName = context.GetRouteValue("action")?.ToString() ?? string.Empty;
        var entity = AuditDescriptions.Entity(controller, context.Request.Path);
        var action = AuditDescriptions.Action(actionName, context.Request.Method);
        var entityId = note?.EntityId ?? context.GetRouteValue("id")?.ToString()
            ?? context.GetRouteValue("entityType")?.ToString() ?? string.Empty;

        var message = note?.Message;

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"{action}: {entity}";

            if (!string.IsNullOrEmpty(entityId))
            {
                message += $" ({entityId})";
            }

            message += status switch
            {
                StatusCodes.Status401Unauthorized => " — требуется вход в систему",
                StatusCodes.Status403Forbidden => " — недостаточно прав",
                StatusCodes.Status404NotFound => " — запись не найдена",
                >= 500 => " — ошибка сервера",
                >= 400 => " — отклонено",
                _ => string.Empty
            };

            // Короткий текстовый ответ (сообщение валидации) — в текст события.
            var reason = responseText.Trim().Trim('"');

            if (status is >= 400 and < 500 && reason.Length is > 0 and <= 300
                && !reason.StartsWith('{') && !reason.StartsWith('['))
            {
                message += ": " + reason;
            }
        }

        var details = note?.Details ?? string.Empty;

        if (failure is not null)
        {
            details = AppendLine(details, failure.ToString());
        }
        else if (status >= 400 && !string.IsNullOrWhiteSpace(responseText))
        {
            details = AppendLine(details, responseText);
        }

        var user = context.User;

        _audit.Write(new AuditLogEntry
        {
            Level = level,
            OrganizationId = Guid.TryParse(user.FindFirstValue(AppClaims.OrganizationId), out var org) ? org : null,
            UserId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null,
            Login = user.FindFirstValue(ClaimTypes.Name) ?? string.Empty,
            Action = action,
            Entity = entity,
            EntityId = entityId,
            Message = message,
            Details = details,
            IpAddress = ClientInfo.IpAddress(context),
            Method = context.Request.Method,
            Path = context.Request.Path + context.Request.QueryString,
            StatusCode = status,
            DurationMs = durationMs
        });
    }

    private static string AppendLine(string text, string line) =>
        string.IsNullOrEmpty(text) ? line : text + Environment.NewLine + line;

    /// <summary>Пропускает ответ клиенту и запоминает его начало для журнала.</summary>
    private sealed class CaptureStream : Stream
    {
        private readonly Stream _inner;
        private readonly MemoryStream _buffer = new();
        private readonly int _limit;

        public CaptureStream(Stream inner, int limit)
        {
            _inner = inner;
            _limit = limit;
        }

        public string Captured => Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, (int)_buffer.Length);

        private void Remember(ReadOnlySpan<byte> data)
        {
            var free = _limit - (int)_buffer.Length;

            if (free > 0)
            {
                _buffer.Write(data[..Math.Min(free, data.Length)]);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Remember(buffer.AsSpan(offset, count));
            _inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Remember(buffer.AsSpan(offset, count));
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Remember(buffer.Span);
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>Русские наименования разделов и действий для журнала.</summary>
public static class AuditDescriptions
{
    private static readonly Dictionary<string, string> Entities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Products"] = "Товары",
        ["Flows"] = "Движения",
        ["Stocks"] = "Остатки",
        ["Recommendations"] = "Рекомендации",
        ["Branches"] = "Филиалы",
        ["Units"] = "Единицы измерения",
        ["Settings"] = "Настройки импорта и анализа",
        ["Auth"] = "Вход в систему",
        ["AdminOrganizations"] = "Организации",
        ["AdminUsers"] = "Пользователи",
        ["AdminSessions"] = "Сеансы пользователей",
        ["AdminSettings"] = "Системные настройки",
        ["AdminAudit"] = "Журнал действий",
        ["AdminStats"] = "Сводка админ-панели"
    };

    private static readonly Dictionary<string, string> Actions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Create"] = "Создание",
        ["Update"] = "Изменение",
        ["Delete"] = "Удаление",
        ["ImportNow"] = "Импорт",
        ["Analyze"] = "Расчёт рекомендаций",
        ["Login"] = "Вход",
        ["Logout"] = "Выход",
        ["RevokeSession"] = "Завершение сеанса",
        ["RevokeUserSessions"] = "Завершение сеансов пользователя",
        ["UpdateAi"] = "Изменение настроек ИИ",
        ["UpdateLogging"] = "Изменение настроек журналирования"
    };

    public static string Entity(string controller, PathString path) =>
        Entities.TryGetValue(controller, out var name) ? name : string.IsNullOrEmpty(controller) ? path.Value ?? string.Empty : controller;

    public static string Action(string action, string method)
    {
        if (Actions.TryGetValue(action, out var name))
        {
            return name;
        }

        return method.ToUpperInvariant() switch
        {
            "GET" or "HEAD" => "Просмотр",
            "POST" => "Создание",
            "PUT" or "PATCH" => "Изменение",
            "DELETE" => "Удаление",
            _ => method
        };
    }
}

/// <summary>Адрес клиента: UI и админ-панель передают адрес пользователя в заголовке X-Client-IP.</summary>
public static class ClientInfo
{
    public const string ClientIpHeader = "X-Client-IP";

    public static string IpAddress(HttpContext context)
    {
        var claim = context.User.FindFirstValue(AppClaims.IpAddress);

        if (!string.IsNullOrWhiteSpace(claim))
        {
            return claim;
        }

        var header = context.Request.Headers[ClientIpHeader].ToString();

        return !string.IsNullOrWhiteSpace(header)
            ? header
            : context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
    }
}

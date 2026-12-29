using System.Globalization;
using DataAPI.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace DataAPI.Services;

/// <summary>
/// Отправка заказов поставщикам: письмо с вложениями PDF/Excel через SMTP
/// или файл ORDERS в каталог исходящих документов ЭДО.
/// </summary>
public class PurchaseOrderSendingService
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly SystemSettingsStore _systemSettings;
    private readonly ILogger<PurchaseOrderSendingService> _logger;

    public PurchaseOrderSendingService(SystemSettingsStore systemSettings, ILogger<PurchaseOrderSendingService> logger)
    {
        _systemSettings = systemSettings;
        _logger = logger;
    }

    /// <summary>Подстановка значений в шаблон темы или текста письма.</summary>
    public static string ApplyTemplate(string template, PurchaseOrderDetails details, OrderBuyer buyer) =>
        (template ?? string.Empty)
            .Replace("{number}", details.Order.DisplayNumber)
            .Replace("{date}", details.Order.Date.ToString("dd.MM.yyyy", Ru))
            .Replace("{organization}", buyer.Name)
            .Replace("{supplier}", details.SupplierName)
            .Replace("{branch}", string.IsNullOrWhiteSpace(details.BranchAddress)
                ? details.BranchName
                : $"{details.BranchName}, {details.BranchAddress}")
            .Replace("{amount}", details.Order.Amount.ToString("N2", Ru))
            .Replace("{expected}", details.Order.ExpectedDate?.ToString("dd.MM.yyyy", Ru) ?? "по согласованию");

    public static List<string> ParseAddresses(string? value) =>
        (value ?? string.Empty)
            .Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Contains('@'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public async Task<bool> IsSmtpConfiguredAsync(CancellationToken cancellationToken) =>
        (await _systemSettings.GetSmtpAsync(cancellationToken)).IsConfigured;

    /// <summary>Отправляет письмо. Возвращает список адресатов.</summary>
    public async Task<string> SendEmailAsync(
        IReadOnlyList<string> to,
        IReadOnlyList<string> cc,
        IReadOnlyList<string> bcc,
        string? replyTo,
        string subject,
        string body,
        IReadOnlyList<OrderDocument> attachments,
        CancellationToken cancellationToken)
    {
        var smtp = await _systemSettings.GetSmtpAsync(cancellationToken);

        if (!smtp.IsConfigured)
        {
            throw new PurchaseOrderException("Почтовый сервер не настроен. Администратор задаёт его в админ-панели («Почта»).");
        }

        if (to.Count == 0)
        {
            throw new PurchaseOrderException("Не указан адрес получателя. Заполните email в карточке поставщика или в окне отправки.");
        }

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.IsNullOrWhiteSpace(smtp.FromName) ? smtp.FromAddress : smtp.FromName, smtp.FromAddress));

        foreach (var address in to)
        {
            message.To.Add(MailboxAddress.Parse(address));
        }

        foreach (var address in cc)
        {
            message.Cc.Add(MailboxAddress.Parse(address));
        }

        foreach (var address in bcc)
        {
            message.Bcc.Add(MailboxAddress.Parse(address));
        }

        foreach (var address in ParseAddresses(replyTo))
        {
            message.ReplyTo.Add(MailboxAddress.Parse(address));
        }

        message.Subject = subject;

        var builder = new BodyBuilder { TextBody = body };

        foreach (var attachment in attachments)
        {
            builder.Attachments.Add(attachment.FileName, attachment.Content, ContentType.Parse(attachment.ContentType));
        }

        message.Body = builder.ToMessageBody();

        await SendAsync(smtp, message, cancellationToken);

        return string.Join(", ", to);
    }

    /// <summary>Тестовое письмо из админ-панели.</summary>
    public async Task SendTestAsync(SmtpSettings smtp, string to, CancellationToken cancellationToken)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.IsNullOrWhiteSpace(smtp.FromName) ? smtp.FromAddress : smtp.FromName, smtp.FromAddress));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = "PharmacyAI: проверка почтового сервера";
        message.Body = new TextPart("plain")
        {
            Text = $"Тестовое письмо PharmacyAI от {DateTime.Now:dd.MM.yyyy HH:mm}. Настройки почты работают."
        };

        await SendAsync(smtp, message, cancellationToken);
    }

    private async Task SendAsync(SmtpSettings smtp, MimeMessage message, CancellationToken cancellationToken)
    {
        var security = smtp.Security switch
        {
            "StartTls" => SecureSocketOptions.StartTls,
            "SslOnConnect" => SecureSocketOptions.SslOnConnect,
            "None" => SecureSocketOptions.None,
            _ => SecureSocketOptions.Auto
        };

        using var client = new SmtpClient
        {
            Timeout = Math.Clamp(smtp.TimeoutSeconds, 5, 300) * 1000
        };

        try
        {
            await client.ConnectAsync(smtp.Host, smtp.Port, security, cancellationToken);

            if (!string.IsNullOrWhiteSpace(smtp.UserName))
            {
                await client.AuthenticateAsync(smtp.UserName, smtp.Password, cancellationToken);
            }

            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PurchaseOrderException)
        {
            _logger.LogWarning(ex, "Ошибка отправки письма через {Host}:{Port}", smtp.Host, smtp.Port);
            throw new PurchaseOrderException($"Не удалось отправить письмо через {smtp.Host}:{smtp.Port}: {ex.Message}");
        }
    }

    /// <summary>Записывает файл ORDERS в каталог исходящих ЭДО. Возвращает полный путь.</summary>
    public static string WriteToEdiOutbox(PurchaseOrderSettings settings, OrderDocument document)
    {
        var folder = settings.EdiOutboxFolder?.Trim();

        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new PurchaseOrderException("Не задан каталог исходящих документов ЭДО (Настройки → Заказы поставщикам).");
        }

        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, document.FileName);
            var temp = path + ".tmp";

            // Запись через временный файл: коннектор ЭДО не заберёт недописанный документ.
            File.WriteAllBytes(temp, document.Content);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new PurchaseOrderException($"Не удалось записать файл в каталог ЭДО «{folder}»: {ex.Message}");
        }
    }
}

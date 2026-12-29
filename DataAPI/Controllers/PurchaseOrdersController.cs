using DataAPI.Common;
using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Models;
using DataAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Controllers;

/// <summary>Документы «Заказ поставщику»: статусы, приёмка, печатные формы и отправка.</summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public class PurchaseOrdersController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly PurchaseOrderService _orders;
    private readonly PurchaseOrderDocumentService _documents;
    private readonly PurchaseOrderSendingService _sending;
    private readonly OrganizationSettingsStore _settings;
    private readonly IDataCache _cache;

    public PurchaseOrdersController(
        PharmacyDbContext db,
        PurchaseOrderService orders,
        PurchaseOrderDocumentService documents,
        PurchaseOrderSendingService sending,
        OrganizationSettingsStore settings,
        IDataCache cache)
    {
        _db = db;
        _orders = orders;
        _documents = documents;
        _sending = sending;
        _settings = settings;
        _cache = cache;
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<PurchaseOrderListItem>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = true,
        [FromQuery] string? branchId = null,
        [FromQuery] string? status = null,
        [FromQuery] string? supplierId = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] bool? overdue = null,
        CancellationToken cancellationToken = default)
    {
        (page, pageSize) = QueryHelpers.NormalizePaging(page, pageSize);

        var query = _db.PurchaseOrders.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = status == "Open"
                ? query.Where(x => x.Status == PurchaseOrderStatuses.Sent || x.Status == PurchaseOrderStatuses.InTransit)
                : query.Where(x => x.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            query = query.Where(x => x.BranchId == branchId);
        }

        if (!string.IsNullOrWhiteSpace(supplierId))
        {
            query = query.Where(x => x.SupplierId == supplierId);
        }

        if (from.HasValue)
        {
            query = query.Where(x => x.Date >= from.Value.Date);
        }

        if (to.HasValue)
        {
            var toExclusive = to.Value.Date.AddDays(1);
            query = query.Where(x => x.Date < toExclusive);
        }

        if (overdue == true)
        {
            var today = DateTime.UtcNow.Date;
            query = query.Where(x => (x.Status == PurchaseOrderStatuses.Sent || x.Status == PurchaseOrderStatuses.InTransit)
                                     && x.ExpectedDate != null && x.ExpectedDate < today);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            var digits = new string(text.Where(char.IsDigit).ToArray());
            var pattern = QueryHelpers.ContainsPattern(text);
            var supplierIds = _db.Suppliers.Where(s => EF.Functions.ILike(s.Name, pattern)).Select(s => s.Id);

            if (int.TryParse(digits, out var number) && digits.Length > 0)
            {
                query = query.Where(x => x.Number == number || supplierIds.Contains(x.SupplierId) || EF.Functions.ILike(x.Comment, pattern));
            }
            else
            {
                query = query.Where(x => supplierIds.Contains(x.SupplierId) || EF.Functions.ILike(x.Comment, pattern));
            }
        }

        IOrderedQueryable<PurchaseOrder> ordered = sortBy switch
        {
            nameof(PurchaseOrderListItem.Date) => sortDescending ? query.OrderByDescending(x => x.Date) : query.OrderBy(x => x.Date),
            nameof(PurchaseOrderListItem.Amount) => sortDescending ? query.OrderByDescending(x => x.Amount) : query.OrderBy(x => x.Amount),
            nameof(PurchaseOrderListItem.ExpectedDate) => sortDescending ? query.OrderByDescending(x => x.ExpectedDate) : query.OrderBy(x => x.ExpectedDate),
            nameof(PurchaseOrderListItem.Status) => sortDescending ? query.OrderByDescending(x => x.Status) : query.OrderBy(x => x.Status),
            _ => sortDescending ? query.OrderByDescending(x => x.Number) : query.OrderBy(x => x.Number)
        };

        var totalCount = await query.CountAsync(cancellationToken);

        var orders = await ordered
            .ThenByDescending(x => x.Number)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new PagedResult<PurchaseOrderListItem>
        {
            Items = await _orders.ToListItemsAsync(orders, cancellationToken),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    /// <summary>Количество и сумма заказов по статусам (с учётом отбора по филиалу и поставщику).</summary>
    [HttpGet("summary")]
    public async Task<ActionResult<IReadOnlyList<PurchaseOrderStatusSummary>>> GetSummary(
        [FromQuery] string? branchId = null,
        [FromQuery] string? supplierId = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.PurchaseOrders.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            query = query.Where(x => x.BranchId == branchId);
        }

        if (!string.IsNullOrWhiteSpace(supplierId))
        {
            query = query.Where(x => x.SupplierId == supplierId);
        }

        var rows = await query
            .GroupBy(x => x.Status)
            .Select(g => new PurchaseOrderStatusSummary { Status = g.Key, Count = g.Count(), Amount = g.Sum(x => x.Amount) })
            .ToListAsync(cancellationToken);

        return Ok(PurchaseOrderStatuses.All
            .Select(status => rows.FirstOrDefault(x => x.Status == status) ?? new PurchaseOrderStatusSummary { Status = status })
            .ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<PurchaseOrderDetails>> Get(string id, CancellationToken cancellationToken)
    {
        var details = await _orders.GetDetailsAsync(id, cancellationToken);
        return details is null ? NotFound() : Ok(details);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> Create(CreatePurchaseOrderRequest request, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var order = await _orders.CreateAsync(request, cancellationToken);
            HttpContext.Audit().Message = $"Создан заказ поставщику {order.DisplayNumber}";
            return Ok(order);
        });

    [HttpPost("from-recommendations")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> CreateFromRecommendations(CreateOrdersFromRecommendationsRequest request, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var result = await _orders.CreateFromRecommendationsAsync(request, cancellationToken);
            _cache.Invalidate(CacheKeys.Recommendations);

            HttpContext.Audit().Message = result.Orders.Count == 0
                ? "Заказы из рекомендаций не созданы: нет подходящих позиций"
                : $"Созданы заказы поставщикам из рекомендаций: {string.Join(", ", result.Orders.Select(x => x.DisplayNumber))} ({result.Lines} строк)";

            return Ok(result);
        });

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> Update(string id, UpdatePurchaseOrderRequest request, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var order = await _orders.UpdateAsync(id, request, cancellationToken);
            _cache.Invalidate(CacheKeys.Recommendations);
            HttpContext.Audit().Message = request.Lines is null
                ? $"Изменён заказ {order.DisplayNumber}"
                : $"Изменён заказ {order.DisplayNumber}: {order.LinesCount} строк на {order.Amount:N2} руб.";
            return Ok(order);
        });

    [HttpPost("{id}/status")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> ChangeStatus(string id, ChangeOrderStatusRequest request, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var order = await _orders.ChangeStatusAsync(id, request, cancellationToken);
            _cache.Invalidate(CacheKeys.Recommendations);
            HttpContext.Audit().Message = $"Заказ {order.DisplayNumber}: статус «{PurchaseOrderStatuses.Title(order.Status)}»";
            return Ok(order);
        });

    [HttpPost("{id}/receive")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> Receive(string id, ReceiveOrderRequest request, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var order = await _orders.ReceiveAsync(id, request, cancellationToken);

            if (request.AddToStock)
            {
                _cache.Invalidate(CacheKeys.Stocks);
            }

            HttpContext.Audit().Message = $"Принят заказ {order.DisplayNumber}" + (request.AddToStock ? " с приходом в остатки" : string.Empty);
            return Ok(order);
        });

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> Delete(string id, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var order = await _orders.FindAsync(id, cancellationToken);
            var number = order.DisplayNumber;
            await _orders.DeleteAsync(id, cancellationToken);
            _cache.Invalidate(CacheKeys.Recommendations);
            HttpContext.Audit().Message = $"Удалён заказ {number}";
            return NoContent();
        });

    /// <summary>Файл заказа: pdf, xlsx или xml (ORDERS для ЭДО).</summary>
    [HttpGet("{id}/document/{format}")]
    public async Task<IActionResult> Document(string id, string format, CancellationToken cancellationToken)
    {
        var details = await _orders.GetDetailsAsync(id, cancellationToken);

        if (details is null)
        {
            return NotFound();
        }

        var document = await BuildDocumentAsync(details, format, cancellationToken);

        if (document is null)
        {
            return BadRequest("Формат: pdf, xlsx или xml.");
        }

        HttpContext.Audit().Message = $"Выгружен заказ {details.Order.DisplayNumber} ({format.ToLowerInvariant()})";
        return File(document.Content, document.ContentType, document.FileName);
    }

    /// <summary>Черновик письма поставщику по шаблонам организации.</summary>
    [HttpGet("{id}/email-draft")]
    public async Task<ActionResult<OrderEmailDraft>> EmailDraft(string id, CancellationToken cancellationToken)
    {
        var details = await _orders.GetDetailsAsync(id, cancellationToken);

        if (details is null)
        {
            return NotFound();
        }

        var settings = (await _settings.LoadAsync(cancellationToken)).Orders;
        var buyer = await _documents.GetBuyerAsync(settings, cancellationToken);

        return Ok(new OrderEmailDraft
        {
            To = details.SupplierEmail,
            Subject = PurchaseOrderSendingService.ApplyTemplate(settings.EmailSubject, details, buyer),
            Body = PurchaseOrderSendingService.ApplyTemplate(settings.EmailBody, details, buyer),
            AttachPdf = settings.AttachPdf,
            AttachExcel = settings.AttachExcel,
            Channel = details.SupplierChannel,
            SmtpConfigured = await _sending.IsSmtpConfiguredAsync(cancellationToken),
            EdiConfigured = !string.IsNullOrWhiteSpace(settings.EdiOutboxFolder)
        });
    }

    /// <summary>Отправка заказа: по почте (PDF/Excel), через ЭДО (файл ORDERS) или отметка «отправлен вручную».</summary>
    [HttpPost("{id}/send")]
    [Authorize(Policy = AuthPolicies.Edit)]
    public Task<IActionResult> Send(string id, SendOrderRequest request, CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var details = await _orders.GetDetailsAsync(id, cancellationToken)
                ?? throw new PurchaseOrderNotFoundException();

            var order = details.Order;

            if (order.Status is PurchaseOrderStatuses.Received or PurchaseOrderStatuses.Cancelled)
            {
                throw new PurchaseOrderException("Полученный или отменённый заказ отправить нельзя.");
            }

            if (details.Lines.Count == 0)
            {
                throw new PurchaseOrderException("В заказе нет строк.");
            }

            if (!PurchaseOrderChannels.IsValid(request.Channel))
            {
                throw new PurchaseOrderException("Способ отправки: Email, Edi или Manual.");
            }

            var settings = (await _settings.LoadAsync(cancellationToken)).Orders;
            var buyer = await _documents.GetBuyerAsync(settings, cancellationToken);
            var supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == order.SupplierId, cancellationToken);
            var result = new SendOrderResult { Channel = request.Channel };

            switch (request.Channel)
            {
                case PurchaseOrderChannels.Email:
                {
                    var attachments = new List<OrderDocument>();

                    if (request.AttachPdf)
                    {
                        attachments.Add(_documents.BuildPdf(details, buyer, supplier));
                    }

                    if (request.AttachExcel)
                    {
                        attachments.Add(_documents.BuildExcel(details, buyer, supplier));
                    }

                    if (request.AttachXml)
                    {
                        attachments.Add(_documents.BuildEdiXml(details, buyer, supplier));
                    }

                    if (attachments.Count == 0)
                    {
                        throw new PurchaseOrderException("Выберите хотя бы одно вложение: PDF, Excel или XML.");
                    }

                    var to = PurchaseOrderSendingService.ParseAddresses(string.IsNullOrWhiteSpace(request.To) ? details.SupplierEmail : request.To);
                    var cc = PurchaseOrderSendingService.ParseAddresses(request.Cc);
                    var bcc = PurchaseOrderSendingService.ParseAddresses(settings.CopyTo);

                    var subject = string.IsNullOrWhiteSpace(request.Subject)
                        ? PurchaseOrderSendingService.ApplyTemplate(settings.EmailSubject, details, buyer)
                        : request.Subject.Trim();

                    var body = string.IsNullOrWhiteSpace(request.Body)
                        ? PurchaseOrderSendingService.ApplyTemplate(settings.EmailBody, details, buyer)
                        : request.Body;

                    result.SentTo = await _sending.SendEmailAsync(to, cc, bcc, settings.ReplyTo, subject, body, attachments, cancellationToken);
                    result.Files = attachments.Select(x => x.FileName).ToList();
                    result.Message = $"Заказ отправлен на {result.SentTo}";
                    break;
                }

                case PurchaseOrderChannels.Edi:
                {
                    if (string.IsNullOrWhiteSpace(supplier?.Gln))
                    {
                        throw new PurchaseOrderException("У поставщика не заполнен GLN — идентификатор участника ЭДО.");
                    }

                    if (string.IsNullOrWhiteSpace(buyer.Gln))
                    {
                        throw new PurchaseOrderException("Не задан GLN организации (Настройки → Заказы поставщикам).");
                    }

                    var document = _documents.BuildEdiXml(details, buyer, supplier);
                    var path = PurchaseOrderSendingService.WriteToEdiOutbox(settings, document);

                    result.SentTo = $"GLN {supplier.Gln}";
                    result.Files = [document.FileName];
                    result.Message = $"Файл {document.FileName} передан в каталог ЭДО";
                    HttpContext.Audit().Details = path;
                    break;
                }

                default:
                    result.SentTo = string.IsNullOrWhiteSpace(request.To) ? details.SupplierName : request.To.Trim();
                    result.Message = "Заказ отмечен как отправленный";
                    break;
            }

            var tracked = await _orders.FindAsync(id, cancellationToken);
            await _orders.MarkSentAsync(
                tracked,
                request.Channel,
                result.SentTo,
                settings.MarkInTransitOnSend,
                $"{PurchaseOrderChannels.Title(request.Channel)}: {result.SentTo}" + (result.Files.Count > 0 ? $" ({string.Join(", ", result.Files)})" : string.Empty),
                cancellationToken);

            HttpContext.Audit().Message = $"Заказ {order.DisplayNumber} отправлен поставщику «{details.SupplierName}»: {PurchaseOrderChannels.Title(request.Channel)}, {result.SentTo}";
            return Ok(result);
        });

    private async Task<OrderDocument?> BuildDocumentAsync(PurchaseOrderDetails details, string format, CancellationToken cancellationToken)
    {
        var settings = (await _settings.LoadAsync(cancellationToken)).Orders;
        var buyer = await _documents.GetBuyerAsync(settings, cancellationToken);
        var supplier = await _db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == details.Order.SupplierId, cancellationToken);

        return format.ToLowerInvariant() switch
        {
            "pdf" => _documents.BuildPdf(details, buyer, supplier),
            "xlsx" or "excel" => _documents.BuildExcel(details, buyer, supplier),
            "xml" or "edi" => _documents.BuildEdiXml(details, buyer, supplier),
            _ => null
        };
    }

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PurchaseOrderNotFoundException)
        {
            return NotFound("Заказ не найден.");
        }
        catch (PurchaseOrderException ex)
        {
            HttpContext.Audit().Level = AuditLevel.Warning;
            HttpContext.Audit().Details = ex.Message;
            return BadRequest(ex.Message);
        }
    }
}

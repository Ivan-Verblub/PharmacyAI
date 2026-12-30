using System.Globalization;
using System.Xml.Linq;
using ClosedXML.Excel;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DataAPI.Services;

public record OrderDocument(string FileName, string ContentType, byte[] Content);

/// <summary>Реквизиты покупателя для печатных форм и ЭДО.</summary>
public record OrderBuyer(string Name, string Inn, string Kpp, string Gln, string Phone, string Email, string Address);

/// <summary>
/// Печатные формы и файлы обмена заказа поставщику: PDF (QuestPDF), Excel (ClosedXML)
/// и XML ORDERS для операторов ЭДО (структура eDIMessage/order по образцу формата
/// Контур.EDI; перед подключением сверьте её со спецификацией своего оператора).
/// </summary>
public class PurchaseOrderDocumentService
{
    public const string PdfContentType = "application/pdf";
    public const string ExcelContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string XmlContentType = "application/xml";

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly PharmacyDbContext _db;
    private readonly ITenantContext _tenant;

    static PurchaseOrderDocumentService()
    {
        // Community-лицензия QuestPDF: бесплатна для организаций с годовым доходом до 1 млн USD.
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public PurchaseOrderDocumentService(PharmacyDbContext db, ITenantContext tenant)
    {
        _db = db;
        _tenant = tenant;
    }

    public async Task<OrderBuyer> GetBuyerAsync(PurchaseOrderSettings settings, CancellationToken cancellationToken)
    {
        var organizationId = _tenant.RequireOrganizationId();
        var organization = await _db.Organizations.AsNoTracking()
            .Include(x => x.Contacts)
            .FirstOrDefaultAsync(x => x.Id == organizationId, cancellationToken);

        string Contact(params ContactKind[] kinds) =>
            organization?.Contacts
                .Where(x => kinds.Contains(x.Kind))
                .OrderBy(x => Array.IndexOf(kinds, x.Kind))
                .ThenBy(x => x.SortOrder)
                .Select(x => x.Value)
                .FirstOrDefault() ?? string.Empty;

        return new OrderBuyer(
            organization?.Name ?? string.Empty,
            organization?.Inn ?? string.Empty,
            organization?.Kpp ?? string.Empty,
            settings.BuyerGln?.Trim() ?? string.Empty,
            Contact(ContactKind.Phone),
            Contact(ContactKind.Email),
            Contact(ContactKind.ActualAddress, ContactKind.LegalAddress));
    }

    public static string BaseFileName(PurchaseOrder order) =>
        $"Заказ_{order.DisplayNumber}_{order.Date:yyyy-MM-dd}";

    // ---------- PDF ----------

    public OrderDocument BuildPdf(PurchaseOrderDetails details, OrderBuyer buyer, Supplier? supplier)
    {
        var order = details.Order;

        var bytes = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.DefaultTextStyle(x => x.FontSize(9).FontColor(Colors.Black));

                page.Header().Column(column =>
                {
                    column.Item().Text($"Заказ поставщику № {order.DisplayNumber} от {order.Date:dd.MM.yyyy}")
                        .FontSize(15).Bold();

                    if (order.ExpectedDate.HasValue)
                    {
                        column.Item().PaddingTop(2).Text(text =>
                        {
                            text.Span("Ожидаемая дата поставки: ").SemiBold();
                            text.Span($"{order.ExpectedDate:dd.MM.yyyy}");
                        });
                    }

                    column.Item().PaddingTop(8).Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            c.ConstantColumn(90);
                            c.RelativeColumn();
                        });

                        void Row(string title, string value)
                        {
                            table.Cell().PaddingVertical(2).Text(title).SemiBold();
                            table.Cell().PaddingVertical(2).Text(string.IsNullOrWhiteSpace(value) ? "—" : value);
                        }

                        Row("Покупатель", JoinParts(buyer.Name, Prefixed("ИНН", buyer.Inn), Prefixed("КПП", buyer.Kpp), Prefixed("GLN", buyer.Gln)));
                        Row("Контакты", JoinParts(buyer.Phone, buyer.Email));
                        Row("Поставщик", JoinParts(details.SupplierName, Prefixed("ИНН", supplier?.Inn), Prefixed("КПП", supplier?.Kpp), Prefixed("GLN", supplier?.Gln)));
                        Row("Адрес поставщика", supplier?.Address ?? string.Empty);
                        Row("Доставка", JoinParts(details.BranchName, details.BranchAddress));

                        if (!string.IsNullOrWhiteSpace(order.Comment))
                        {
                            Row("Комментарий", order.Comment);
                        }
                    });
                });

                page.Content().PaddingTop(10).Column(column =>
                {
                    column.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            c.ConstantColumn(22);
                            c.ConstantColumn(62);
                            c.RelativeColumn(4);
                            c.ConstantColumn(40);
                            c.ConstantColumn(48);
                            c.ConstantColumn(58);
                            c.ConstantColumn(68);
                        });

                        table.Header(header =>
                        {
                            foreach (var title in new[] { "№", "Код пост.", "Товар", "Ед.", "Кол-во", "Цена, руб.", "Сумма, руб." })
                            {
                                header.Cell().Background(Colors.Grey.Lighten3).Border(0.5f).BorderColor(Colors.Grey.Medium)
                                    .Padding(3).Text(title).SemiBold();
                            }
                        });

                        foreach (var line in details.Lines)
                        {
                            IContainer Cell() => table.Cell().Border(0.5f).BorderColor(Colors.Grey.Lighten1).Padding(3);

                            Cell().AlignRight().Text(line.LineNumber.ToString(Ru));
                            Cell().Text(line.SupplierProductCode);
                            Cell().Text(line.ProductName);
                            Cell().Text(line.UnitName);
                            Cell().AlignRight().Text(line.Quantity.ToString("N0", Ru));
                            Cell().AlignRight().Text(line.Price.ToString("N2", Ru));
                            Cell().AlignRight().Text(line.Amount.ToString("N2", Ru));
                        }
                    });

                    column.Item().PaddingTop(6).AlignRight().Text(text =>
                    {
                        text.Span($"Позиций: {details.Lines.Count}, количество: {details.Lines.Sum(x => x.Quantity).ToString("N0", Ru)}.   ");
                        text.Span($"Итого: {order.Amount.ToString("N2", Ru)} руб.").Bold().FontSize(11);
                    });

                    if (details.SupplierMinOrderAmount > 0 && order.Amount < details.SupplierMinOrderAmount)
                    {
                        column.Item().PaddingTop(4).Text(
                                $"Сумма заказа меньше минимальной суммы поставщика ({details.SupplierMinOrderAmount.ToString("N2", Ru)} руб.).")
                            .FontColor(Colors.Red.Darken2);
                    }

                    column.Item().PaddingTop(28).Row(row =>
                    {
                        row.RelativeItem().Text($"Заказ сформировал: {order.CreatedBy}   ____________________");
                        row.RelativeItem().AlignRight().Text("Подтверждение поставщика: ____________________");
                    });
                });

                page.Footer().AlignCenter().Text(text =>
                {
                    text.Span($"{order.DisplayNumber} · PharmacyAI · стр. ").FontSize(7).FontColor(Colors.Grey.Darken1);
                    text.CurrentPageNumber().FontSize(7).FontColor(Colors.Grey.Darken1);
                    text.Span(" из ").FontSize(7).FontColor(Colors.Grey.Darken1);
                    text.TotalPages().FontSize(7).FontColor(Colors.Grey.Darken1);
                });
            });
        }).GeneratePdf();

        return new OrderDocument(BaseFileName(order) + ".pdf", PdfContentType, bytes);
    }

    // ---------- Excel ----------

    public OrderDocument BuildExcel(PurchaseOrderDetails details, OrderBuyer buyer, Supplier? supplier)
    {
        var order = details.Order;

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Заказ");

        sheet.Cell(1, 1).Value = $"Заказ поставщику № {order.DisplayNumber} от {order.Date:dd.MM.yyyy}";
        sheet.Range(1, 1, 1, 8).Merge().Style.Font.SetBold().Font.SetFontSize(14);

        var header = new (string Title, string Value)[]
        {
            ("Покупатель", JoinParts(buyer.Name, Prefixed("ИНН", buyer.Inn), Prefixed("КПП", buyer.Kpp), Prefixed("GLN", buyer.Gln))),
            ("Контакты", JoinParts(buyer.Phone, buyer.Email)),
            ("Поставщик", JoinParts(details.SupplierName, Prefixed("ИНН", supplier?.Inn), Prefixed("КПП", supplier?.Kpp), Prefixed("GLN", supplier?.Gln))),
            ("Доставка", JoinParts(details.BranchName, details.BranchAddress)),
            ("Ожидаемая дата поставки", order.ExpectedDate?.ToString("dd.MM.yyyy") ?? string.Empty),
            ("Комментарий", order.Comment)
        };

        var row = 3;

        foreach (var (title, value) in header)
        {
            sheet.Cell(row, 1).Value = title;
            sheet.Cell(row, 1).Style.Font.SetBold();
            sheet.Cell(row, 3).Value = value;
            sheet.Range(row, 1, row, 2).Merge();
            sheet.Range(row, 3, row, 8).Merge();
            row++;
        }

        row++;
        var titles = new[] { "№", "Код поставщика", "Код товара", "Товар", "Ед.", "Количество", "Цена, руб.", "Сумма, руб." };

        for (var i = 0; i < titles.Length; i++)
        {
            sheet.Cell(row, i + 1).Value = titles[i];
        }

        var headerRange = sheet.Range(row, 1, row, titles.Length);
        headerRange.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#E9ECEF"));
        var firstLineRow = row + 1;

        foreach (var line in details.Lines)
        {
            row++;
            sheet.Cell(row, 1).Value = line.LineNumber;
            sheet.Cell(row, 2).Value = line.SupplierProductCode;
            sheet.Cell(row, 3).Value = line.ProductId;
            sheet.Cell(row, 4).Value = line.ProductName;
            sheet.Cell(row, 5).Value = line.UnitName;
            sheet.Cell(row, 6).Value = line.Quantity;
            sheet.Cell(row, 7).Value = line.Price;
            sheet.Cell(row, 8).FormulaA1 = $"F{row}*G{row}";
        }

        var lastLineRow = row;
        row++;
        sheet.Cell(row, 5).Value = "Итого";
        sheet.Cell(row, 5).Style.Font.SetBold();

        if (details.Lines.Count > 0)
        {
            sheet.Cell(row, 6).FormulaA1 = $"SUM(F{firstLineRow}:F{lastLineRow})";
            sheet.Cell(row, 8).FormulaA1 = $"SUM(H{firstLineRow}:H{lastLineRow})";
        }

        sheet.Cell(row, 8).Style.Font.SetBold();

        var table = sheet.Range(firstLineRow - 1, 1, row, titles.Length);
        table.Style.Border.SetInsideBorder(XLBorderStyleValues.Thin).Border.SetOutsideBorder(XLBorderStyleValues.Thin);
        sheet.Range(firstLineRow, 6, row, 6).Style.NumberFormat.Format = "#,##0";
        sheet.Range(firstLineRow, 7, row, 8).Style.NumberFormat.Format = "#,##0.00";

        sheet.Column(1).Width = 5;
        sheet.Column(2).Width = 16;
        sheet.Column(3).Width = 14;
        sheet.Column(4).Width = 48;
        sheet.Column(5).Width = 8;
        sheet.Column(6).Width = 12;
        sheet.Column(7).Width = 12;
        sheet.Column(8).Width = 14;
        sheet.Column(4).Style.Alignment.WrapText = true;
        sheet.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        sheet.PageSetup.FitToPages(1, 0);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        return new OrderDocument(BaseFileName(order) + ".xlsx", ExcelContentType, stream.ToArray());
    }

    // ---------- ЭДО (XML ORDERS) ----------

    public OrderDocument BuildEdiXml(PurchaseOrderDetails details, OrderBuyer buyer, Supplier? supplier)
    {
        var order = details.Order;
        var now = DateTime.UtcNow;

        static XElement Organization(string name, string inn, string kpp) =>
            new("organization",
                new XElement("name", name),
                new XElement("inn", inn),
                string.IsNullOrWhiteSpace(kpp) ? null : new XElement("kpp", kpp));

        var lineItems = new XElement("lineItems", new XElement("currencyISOCode", "RUB"));

        foreach (var line in details.Lines)
        {
            lineItems.Add(new XElement("lineItem",
                new XElement("orderLineNumber", line.LineNumber),
                new XElement("internalBuyerCode", line.ProductId),
                string.IsNullOrWhiteSpace(line.SupplierProductCode) ? null : new XElement("internalSupplierCode", line.SupplierProductCode),
                new XElement("description", line.ProductName),
                new XElement("requestedQuantity", new XAttribute("unitOfMeasure", UnitCode(line.UnitName)), line.Quantity),
                new XElement("netPrice", line.Price.ToString("0.00", CultureInfo.InvariantCulture)),
                new XElement("netAmount", line.Amount.ToString("0.00", CultureInfo.InvariantCulture)),
                string.IsNullOrWhiteSpace(line.Comment) ? null : new XElement("comment", line.Comment)));
        }

        lineItems.Add(new XElement("totalSumExcludingTaxes", order.Amount.ToString("0.00", CultureInfo.InvariantCulture)));

        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("eDIMessage",
                new XAttribute("id", order.Id),
                new XAttribute("creationDateTime", now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                new XElement("interchangeHeader",
                    new XElement("sender", buyer.Gln),
                    new XElement("recipient", supplier?.Gln ?? string.Empty),
                    new XElement("documentType", "ORDERS"),
                    new XElement("creationDateTime", now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))),
                new XElement("order",
                    new XAttribute("number", order.DisplayNumber),
                    new XAttribute("date", order.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    new XAttribute("status", "Original"),
                    new XElement("seller",
                        new XElement("gln", supplier?.Gln ?? string.Empty),
                        Organization(details.SupplierName, supplier?.Inn ?? string.Empty, supplier?.Kpp ?? string.Empty)),
                    new XElement("buyer",
                        new XElement("gln", buyer.Gln),
                        Organization(buyer.Name, buyer.Inn, buyer.Kpp)),
                    new XElement("deliveryInfo",
                        order.ExpectedDate.HasValue
                            ? new XElement("requestedDeliveryDateTime", order.ExpectedDate.Value.ToString("yyyy-MM-ddT00:00:00", CultureInfo.InvariantCulture))
                            : null,
                        new XElement("shipTo",
                            new XElement("gln", string.IsNullOrWhiteSpace(details.BranchGln) ? buyer.Gln : details.BranchGln),
                            new XElement("name", details.BranchName),
                            new XElement("address", details.BranchAddress))),
                    string.IsNullOrWhiteSpace(order.Comment) ? null : new XElement("comment", order.Comment),
                    lineItems)));

        using var stream = new MemoryStream();
        document.Save(stream);

        var supplierPart = string.IsNullOrWhiteSpace(supplier?.Gln) ? order.SupplierId : supplier!.Gln;
        var fileName = $"ORDERS_{Sanitize(supplierPart)}_{order.Number:000000}_{now:yyyyMMddHHmmss}.xml";

        return new OrderDocument(fileName, XmlContentType, stream.ToArray());
    }

    private static string UnitCode(string unitName) => unitName.Trim().ToLowerInvariant() switch
    {
        "уп." or "уп" or "упак." or "упаковка" => "NMP",
        "кг" or "кг." => "KGM",
        "л" or "л." => "LTR",
        _ => "PCE"
    };

    private static string Sanitize(string value) =>
        new(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    private static string Prefixed(string prefix, string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : $"{prefix} {value.Trim()}";

    private static string JoinParts(params string?[] parts) =>
        string.Join(", ", parts.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()));
}

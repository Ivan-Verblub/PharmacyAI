namespace DataAPI.Models
{
    /// <summary>
    /// Документ «Заказ поставщику». Формируется из рекомендаций (по поставщику и филиалу)
    /// или вручную. Открытые заказы (отправлен, в пути) учитываются в расчёте потребности
    /// как товар в пути, см. <see cref="DataAPI.Services.AnalysisSettings.TransitSource"/>.
    /// </summary>
    public class PurchaseOrder : ITenantEntity
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;

        /// <summary>Номер заказа, сквозной в пределах организации.</summary>
        public int Number { get; set; }

        public DateTime Date { get; set; } = DateTime.UtcNow.Date;
        public string SupplierId { get; set; } = string.Empty;
        public string BranchId { get; set; } = Branch.DefaultId;

        /// <summary>Draft | Sent | InTransit | Received | Cancelled — см. <see cref="PurchaseOrderStatuses"/>.</summary>
        public string Status { get; set; } = PurchaseOrderStatuses.Draft;

        /// <summary>Ожидаемая дата поступления.</summary>
        public DateTime? ExpectedDate { get; set; }

        public DateTime? SentAt { get; set; }

        /// <summary>Email | Edi | Manual — см. <see cref="PurchaseOrderChannels"/>.</summary>
        public string SentVia { get; set; } = string.Empty;

        /// <summary>Адреса или идентификатор получателя при отправке.</summary>
        public string SentTo { get; set; } = string.Empty;

        public DateTime? ReceivedAt { get; set; }
        public string Comment { get; set; } = string.Empty;

        /// <summary>Сумма заказа по строкам, руб.</summary>
        public decimal Amount { get; set; }

        public int LinesCount { get; set; }

        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>История статусов и отправок (jsonb).</summary>
        public List<PurchaseOrderEvent> History { get; set; } = [];

        public string DisplayNumber => FormatNumber(Number);

        public bool IsOpen => PurchaseOrderStatuses.IsOpen(Status);

        public static string FormatNumber(int number) => $"ЗП-{number:000000}";
    }

    public class PurchaseOrderLine : ITenantEntity
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string OrderId { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public string ProductId { get; set; } = string.Empty;

        /// <summary>Код товара у поставщика на момент заказа.</summary>
        public string SupplierProductCode { get; set; } = string.Empty;

        /// <summary>Количество в базовых единицах товара.</summary>
        public int Quantity { get; set; }

        /// <summary>Фактически принято, в базовых единицах.</summary>
        public int ReceivedQuantity { get; set; }

        /// <summary>Цена за базовую единицу, руб.</summary>
        public decimal Price { get; set; }

        public decimal Amount { get; set; }

        /// <summary>Рекомендация, из которой создана строка.</summary>
        public string? RecommendationId { get; set; }

        public string Comment { get; set; } = string.Empty;
    }

    public class PurchaseOrderEvent
    {
        public DateTime Date { get; set; } = DateTime.UtcNow;
        public string Status { get; set; } = string.Empty;
        public string User { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
    }

    public static class PurchaseOrderStatuses
    {
        public const string Draft = "Draft";
        public const string Sent = "Sent";
        public const string InTransit = "InTransit";
        public const string Received = "Received";
        public const string Cancelled = "Cancelled";

        public static readonly string[] All = [Draft, Sent, InTransit, Received, Cancelled];

        public static bool IsValid(string? status) => status is not null && All.Contains(status);

        /// <summary>Заказ размещён у поставщика и ещё не принят — товар считается «в пути».</summary>
        public static bool IsOpen(string? status) => status is Sent or InTransit;

        public static string Title(string? status) => status switch
        {
            Draft => "Черновик",
            Sent => "Отправлен",
            InTransit => "В пути",
            Received => "Получен",
            Cancelled => "Отменён",
            _ => status ?? string.Empty
        };

        /// <summary>Допустимые переходы статусов.</summary>
        public static bool CanChange(string from, string to) => (from, to) switch
        {
            (Draft, Sent) => true,
            (Draft, Cancelled) => true,
            (Sent, Draft) => true,
            (Sent, InTransit) => true,
            (Sent, Received) => true,
            (Sent, Cancelled) => true,
            (InTransit, Sent) => true,
            (InTransit, Received) => true,
            (InTransit, Cancelled) => true,
            (Cancelled, Draft) => true,
            _ => false
        };
    }

    public static class PurchaseOrderChannels
    {
        public const string Email = "Email";
        public const string Edi = "Edi";
        public const string Manual = "Manual";

        public static bool IsValid(string? value) => value is Email or Edi or Manual;

        public static string Title(string? value) => value switch
        {
            Email => "Эл. почта",
            Edi => "ЭДО",
            Manual => "Вручную",
            _ => value ?? string.Empty
        };
    }

    /// <summary>Строка заказа для отображения (с наименованием товара).</summary>
    public class PurchaseOrderLineView
    {
        public string Id { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public string ProductId { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string UnitName { get; set; } = string.Empty;
        public string PurchaseUnitName { get; set; } = string.Empty;
        public int PurchaseUnitRatio { get; set; } = 1;
        public string SupplierProductCode { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public int ReceivedQuantity { get; set; }
        public decimal Price { get; set; }
        public decimal Amount { get; set; }
        public string? RecommendationId { get; set; }
        public string Comment { get; set; } = string.Empty;

        /// <summary>Минимальная партия и кратность поставщика (для подсказок при редактировании).</summary>
        public int SupplierMinQuantity { get; set; }
        public int SupplierMultiplicity { get; set; } = 1;
    }

    /// <summary>Заказ с реквизитами сторон и строками.</summary>
    public class PurchaseOrderDetails
    {
        public PurchaseOrder Order { get; set; } = new();
        public string SupplierName { get; set; } = string.Empty;
        public string SupplierEmail { get; set; } = string.Empty;
        public string SupplierGln { get; set; } = string.Empty;
        public string SupplierChannel { get; set; } = PurchaseOrderChannels.Email;
        public decimal SupplierMinOrderAmount { get; set; }
        public string BranchName { get; set; } = string.Empty;
        public string BranchAddress { get; set; } = string.Empty;
        public string BranchGln { get; set; } = string.Empty;
        public List<PurchaseOrderLineView> Lines { get; set; } = [];
    }

    /// <summary>Строка списка заказов.</summary>
    public class PurchaseOrderListItem
    {
        public string Id { get; set; } = string.Empty;
        public int Number { get; set; }
        public string DisplayNumber { get; set; } = string.Empty;
        public DateTime Date { get; set; }
        public string SupplierId { get; set; } = string.Empty;
        public string SupplierName { get; set; } = string.Empty;
        public string BranchId { get; set; } = string.Empty;
        public string BranchName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime? ExpectedDate { get; set; }
        public DateTime? SentAt { get; set; }
        public string SentVia { get; set; } = string.Empty;
        public DateTime? ReceivedAt { get; set; }
        public decimal Amount { get; set; }
        public int LinesCount { get; set; }
        public string Comment { get; set; } = string.Empty;
        public bool Overdue { get; set; }
    }

    public class PurchaseOrderStatusSummary
    {
        public string Status { get; set; } = string.Empty;
        public int Count { get; set; }
        public decimal Amount { get; set; }
    }

    public class CreateOrdersFromRecommendationsRequest
    {
        public string? BranchId { get; set; }
        public string? SupplierId { get; set; }
        public string? GroupId { get; set; }

        /// <summary>Конкретные рекомендации. Пусто — все подходящие под отбор.</summary>
        public List<string> RecommendationIds { get; set; } = [];

        /// <summary>Пропускать рекомендации, уже включённые в заказы.</summary>
        public bool OnlyNotOrdered { get; set; } = true;

        public string Comment { get; set; } = string.Empty;
    }

    public class CreateOrdersResult
    {
        public List<PurchaseOrderListItem> Orders { get; set; } = [];
        public int Lines { get; set; }
        public int SkippedWithoutSupplier { get; set; }
        public int SkippedAlreadyOrdered { get; set; }
    }

    public class CreatePurchaseOrderRequest
    {
        public string SupplierId { get; set; } = string.Empty;
        public string BranchId { get; set; } = Branch.DefaultId;
        public DateTime? ExpectedDate { get; set; }
        public string Comment { get; set; } = string.Empty;
    }

    public class UpdatePurchaseOrderRequest
    {
        public DateTime? ExpectedDate { get; set; }
        public string Comment { get; set; } = string.Empty;

        /// <summary>Строки заказа (только для черновика). Null — строки не меняются.</summary>
        public List<PurchaseOrderLineInput>? Lines { get; set; }
    }

    public class PurchaseOrderLineInput
    {
        /// <summary>Пусто — новая строка.</summary>
        public string? Id { get; set; }
        public string ProductId { get; set; } = string.Empty;
        public int Quantity { get; set; }

        /// <summary>Null — цена из прайса поставщика.</summary>
        public decimal? Price { get; set; }

        public string Comment { get; set; } = string.Empty;
    }

    public class ChangeOrderStatusRequest
    {
        public string Status { get; set; } = string.Empty;
        public DateTime? ExpectedDate { get; set; }
        public string Comment { get; set; } = string.Empty;
    }

    public class ReceiveOrderRequest
    {
        /// <summary>Принятое количество по строкам. Пусто — принять всё полностью.</summary>
        public List<ReceiveOrderLine> Lines { get; set; } = [];

        /// <summary>Добавить принятое количество к остатку филиала.</summary>
        public bool AddToStock { get; set; }

        public DateTime? ReceivedAt { get; set; }
        public string Comment { get; set; } = string.Empty;
    }

    public class ReceiveOrderLine
    {
        public string LineId { get; set; } = string.Empty;
        public int ReceivedQuantity { get; set; }
    }

    public class SendOrderRequest
    {
        /// <summary>Email | Edi | Manual.</summary>
        public string Channel { get; set; } = PurchaseOrderChannels.Email;

        /// <summary>Адреса получателей через запятую или точку с запятой. Пусто — email поставщика.</summary>
        public string To { get; set; } = string.Empty;

        public string Cc { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public bool AttachPdf { get; set; } = true;
        public bool AttachExcel { get; set; } = true;
        public bool AttachXml { get; set; }
    }

    public class SendOrderResult
    {
        public string Channel { get; set; } = string.Empty;
        public string SentTo { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<string> Files { get; set; } = [];
    }

    /// <summary>Черновик письма для окна отправки.</summary>
    public class OrderEmailDraft
    {
        public string To { get; set; } = string.Empty;
        public string Cc { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public bool AttachPdf { get; set; } = true;
        public bool AttachExcel { get; set; } = true;
        public string Channel { get; set; } = PurchaseOrderChannels.Email;
        public bool SmtpConfigured { get; set; }
        public bool EdiConfigured { get; set; }
    }
}

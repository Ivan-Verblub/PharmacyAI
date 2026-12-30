namespace DataAPI.Models
{
    /// <summary>
    /// Поставщик организации. Приоритет: 0 — обычный поставщик, 1 и больше —
    /// приоритетный (чем меньше число, тем выше приоритет).
    /// </summary>
    public class Supplier : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Inn { get; set; } = string.Empty;
        public string Kpp { get; set; } = string.Empty;

        /// <summary>0 — не приоритетный; 1 — высший приоритет, 2 — следующий и т. д.</summary>
        public int Priority { get; set; }

        /// <summary>Срок поставки по умолчанию, дней (если в прайсе не указан свой).</summary>
        public int DeliveryDays { get; set; }

        /// <summary>Минимальная сумма заказа, руб. (0 — без ограничения).</summary>
        public decimal MinOrderAmount { get; set; }

        public string Phone { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;

        /// <summary>GLN поставщика — идентификатор участника ЭДО.</summary>
        public string Gln { get; set; } = string.Empty;

        /// <summary>Способ отправки заказов по умолчанию: Email | Edi | Manual.</summary>
        public string OrderChannel { get; set; } = PurchaseOrderChannels.Email;

        public bool IsPriority => Priority > 0;
    }

    /// <summary>
    /// Цена поставщика на товар. Цена указывается за базовую единицу товара.
    /// Id формируется как «поставщик|товар».
    /// </summary>
    public class SupplierPrice : ITenantEntity
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string SupplierId { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;

        /// <summary>Код (артикул) товара у поставщика — печатается в заказе.</summary>
        public string SupplierProductCode { get; set; } = string.Empty;

        /// <summary>Цена за базовую единицу товара, руб.</summary>
        public decimal Price { get; set; }

        /// <summary>Минимальная партия у поставщика, в базовых единицах (0 — без ограничения).</summary>
        public int MinQuantity { get; set; }

        /// <summary>Кратность отгрузки, в базовых единицах (1 — штучно).</summary>
        public int Multiplicity { get; set; } = 1;

        /// <summary>Доступный остаток у поставщика. Null — не ограничен (не передан).</summary>
        public int? Available { get; set; }

        /// <summary>Срок поставки по этой позиции, дней. Null — срок из карточки поставщика.</summary>
        public int? DeliveryDays { get; set; }

        public DateTime? ValidFrom { get; set; }
        public DateTime? ValidTo { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        public static string BuildId(string supplierId, string productId) => $"{supplierId}|{productId}";
    }

    /// <summary>
    /// Закреплённый (приоритетный) поставщик товара. Действует для конкретного филиала
    /// или для всех филиалов (BranchId пустой) и имеет приоритет над алгоритмом подбора.
    /// Id формируется как «товар|филиал» (для всех филиалов — «товар|*»).
    /// </summary>
    public class ProductSupplier : ITenantEntity
    {
        public const string AllBranches = "*";

        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;

        /// <summary>Филиал; «*» — для всех филиалов.</summary>
        public string BranchId { get; set; } = AllBranches;

        public string SupplierId { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public static string BuildId(string productId, string? branchId) =>
            $"{productId}|{(string.IsNullOrWhiteSpace(branchId) ? AllBranches : branchId)}";
    }

    /// <summary>Способ выбора поставщика в рекомендации.</summary>
    public static class SupplierSelectionModes
    {
        /// <summary>Поставщик не найден (нет действующих цен).</summary>
        public const string None = "None";

        /// <summary>Выбран алгоритмом подбора.</summary>
        public const string Auto = "Auto";

        /// <summary>Закреплённый за товаром поставщик.</summary>
        public const string Pinned = "Pinned";

        /// <summary>Выбран пользователем вручную в рекомендации.</summary>
        public const string Manual = "Manual";

        public static string Title(string? mode) => mode switch
        {
            Auto => "Автоподбор",
            Pinned => "Закреплён",
            Manual => "Вручную",
            _ => "Не выбран"
        };
    }

    /// <summary>Алгоритмы подбора приоритетного поставщика.</summary>
    public static class SupplierAlgorithms
    {
        /// <summary>Приоритетный поставщик (по рангу), при равенстве — минимальная цена.</summary>
        public const string Priority = "Priority";

        /// <summary>Минимальная цена, при равенстве — приоритет и срок поставки.</summary>
        public const string MinPrice = "MinPrice";

        /// <summary>Приоритетный поставщик, если его цена не выше минимальной более чем на допуск.</summary>
        public const string PriorityWithTolerance = "PriorityWithTolerance";

        /// <summary>Минимальный срок поставки, при равенстве — минимальная цена.</summary>
        public const string FastestDelivery = "FastestDelivery";

        /// <summary>Взвешенная оценка цены, срока поставки и приоритета.</summary>
        public const string Weighted = "Weighted";

        public static readonly string[] All = [Priority, MinPrice, PriorityWithTolerance, FastestDelivery, Weighted];

        public static bool IsValid(string? value) => value is not null && All.Contains(value);

        public static string Title(string? value) => value switch
        {
            Priority => "По приоритету поставщика",
            MinPrice => "По минимальной цене",
            PriorityWithTolerance => "Приоритет с допуском по цене",
            FastestDelivery => "По сроку поставки",
            Weighted => "Взвешенная оценка",
            _ => value ?? string.Empty
        };
    }

    /// <summary>Предложение поставщика по позиции рекомендации (для ручного выбора и анализа).</summary>
    public class SupplierOffer
    {
        public string SupplierId { get; set; } = string.Empty;
        public string SupplierName { get; set; } = string.Empty;
        public int Priority { get; set; }
        public string SupplierProductCode { get; set; } = string.Empty;
        public decimal Price { get; set; }
        public int MinQuantity { get; set; }
        public int Multiplicity { get; set; } = 1;
        public int? Available { get; set; }
        public int DeliveryDays { get; set; }

        /// <summary>Количество к заказу у поставщика с учётом минимальной партии и кратности.</summary>
        public int OrderQuantity { get; set; }

        public decimal Amount { get; set; }

        /// <summary>Поставщик может быть выбран алгоритмом.</summary>
        public bool Eligible { get; set; } = true;

        /// <summary>Причина, по которой предложение не подходит.</summary>
        public string Restriction { get; set; } = string.Empty;

        /// <summary>Оценка взвешенного алгоритма (меньше — лучше).</summary>
        public double? Score { get; set; }

        public bool IsPinned { get; set; }
        public bool IsBest { get; set; }
        public bool IsSelected { get; set; }
        public DateTime? ValidTo { get; set; }
    }

    public class SupplierOffersResponse
    {
        public string ProductId { get; set; } = string.Empty;
        public string BranchId { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public string Algorithm { get; set; } = string.Empty;
        public string AlgorithmTitle { get; set; } = string.Empty;
        public string? PinnedSupplierId { get; set; }
        public string? RecommendedSupplierId { get; set; }
        public string RecommendedReason { get; set; } = string.Empty;
        public List<SupplierOffer> Offers { get; set; } = [];
    }

    /// <summary>Ручной выбор поставщика для одной или нескольких рекомендаций.</summary>
    public class SupplierAssignRequest
    {
        public List<string> RecommendationIds { get; set; } = [];

        /// <summary>Поставщик. Null или пусто — вернуть автоматический подбор.</summary>
        public string? SupplierId { get; set; }

        /// <summary>Закрепить поставщика за товаром (для филиала рекомендации).</summary>
        public bool Pin { get; set; }

        /// <summary>Закрепить для всех филиалов, а не только для филиала рекомендации.</summary>
        public bool PinAllBranches { get; set; }
    }

    public class SupplierAssignResult
    {
        public int Updated { get; set; }
        public int WithoutPrice { get; set; }
        public int Pinned { get; set; }
    }

    public class SupplierReselectRequest
    {
        public string? BranchId { get; set; }

        /// <summary>Перевыбрать и строки, выбранные вручную.</summary>
        public bool IncludeManual { get; set; }
    }

    // ---------- Печатные формы и анализ закупок ----------

    public class PurchaseReportRequest
    {
        public string? BranchId { get; set; }
        public string? SupplierId { get; set; }
        public string? GroupId { get; set; }

        /// <summary>Включать позиции без поставщика.</summary>
        public bool IncludeUnassigned { get; set; } = true;
    }

    public class PurchaseReportLine
    {
        public string RecommendationId { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string GroupPath { get; set; } = string.Empty;
        public string UnitName { get; set; } = string.Empty;
        public string BranchId { get; set; } = string.Empty;
        public string BranchName { get; set; } = string.Empty;
        public string? SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string SupplierProductCode { get; set; } = string.Empty;

        /// <summary>Потребность по рекомендации.</summary>
        public int Quantity { get; set; }

        /// <summary>Количество к заказу у поставщика.</summary>
        public int OrderQuantity { get; set; }

        public decimal? Price { get; set; }
        public decimal Amount { get; set; }

        /// <summary>Лучшая (минимальная) цена среди действующих предложений.</summary>
        public decimal? BestPrice { get; set; }
        public string BestSupplierName { get; set; } = string.Empty;

        /// <summary>Переплата относительно лучшей цены: (цена − лучшая) × количество.</summary>
        public decimal Overpay { get; set; }

        public int OffersCount { get; set; }
        public int? DeliveryDays { get; set; }
        public string Selection { get; set; } = SupplierSelectionModes.None;
        public string SelectionReason { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public class PurchaseReportSupplier
    {
        public string? SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string Inn { get; set; } = string.Empty;
        public string Kpp { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public int Priority { get; set; }
        public decimal MinOrderAmount { get; set; }
        public int Positions { get; set; }
        public decimal Amount { get; set; }
        public decimal Overpay { get; set; }
        public bool BelowMinOrder => MinOrderAmount > 0 && Amount < MinOrderAmount;
    }

    public class PurchaseReportBranch
    {
        public string BranchId { get; set; } = string.Empty;
        public string BranchName { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public int Positions { get; set; }
        public decimal Amount { get; set; }
    }

    public class PurchaseReport
    {
        public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;
        public string OrganizationName { get; set; } = string.Empty;
        public string OrganizationInn { get; set; } = string.Empty;
        public string OrganizationKpp { get; set; } = string.Empty;
        public DateTime? PurchaseFrom { get; set; }
        public DateTime? PurchaseTo { get; set; }
        public string Algorithm { get; set; } = string.Empty;
        public string AlgorithmTitle { get; set; } = string.Empty;
        public List<PurchaseReportLine> Lines { get; set; } = [];
        public List<PurchaseReportSupplier> Suppliers { get; set; } = [];
        public List<PurchaseReportBranch> Branches { get; set; } = [];
        public decimal TotalAmount { get; set; }
        public decimal TotalOverpay { get; set; }
        public int Unassigned { get; set; }

        /// <summary>Возможная экономия, если все позиции заказать по лучшей цене.</summary>
        public decimal PotentialSaving => TotalOverpay;
    }

    /// <summary>Сводка по поставщику: цены, закрепления и позиции в рекомендациях.</summary>
    public class SupplierSummary
    {
        public string SupplierId { get; set; } = string.Empty;
        public int Prices { get; set; }
        public int ActivePrices { get; set; }
        public DateTime? PricesUpdatedAt { get; set; }
        public int PinnedProducts { get; set; }
        public int Positions { get; set; }
        public decimal Amount { get; set; }
    }
}

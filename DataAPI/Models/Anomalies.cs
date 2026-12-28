namespace DataAPI.Models
{
    /// <summary>
    /// Ручное решение пользователя по дню продаж товара в филиале:
    /// исключить продажи как аномальные или оставить их, даже если система считает их аномалией.
    /// Решение пользователя имеет приоритет над автоматическим выявлением.
    /// </summary>
    public class SalesAnomalyMark : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        /// <summary>Ключ «товар|филиал|дата».</summary>
        public string Id { get; set; } = string.Empty;

        public string ProductId { get; set; } = string.Empty;
        public string BranchId { get; set; } = Branch.DefaultId;
        public DateTime Date { get; set; }

        /// <summary><see cref="AnomalyDecisions"/>.</summary>
        public string Decision { get; set; } = AnomalyDecisions.Exclude;

        public string Comment { get; set; } = string.Empty;
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }

        public static string BuildId(string productId, string branchId, DateTime date) =>
            $"{productId}|{branchId}|{date:yyyy-MM-dd}";
    }

    public static class AnomalyDecisions
    {
        /// <summary>Исключить (заменить) продажи дня при расчётах.</summary>
        public const string Exclude = "Exclude";

        /// <summary>Учитывать продажи дня как обычные.</summary>
        public const string Keep = "Keep";

        public static bool IsValid(string? value) => value is Exclude or Keep;
    }

    /// <summary>Способ замены аномального значения.</summary>
    public static class AnomalyTreatments
    {
        /// <summary>Срезать до верхней границы нормы.</summary>
        public const string Cap = "Cap";

        /// <summary>Заменить медианой дневных продаж.</summary>
        public const string Median = "Median";
    }

    /// <summary>День продаж, признанный аномальным (автоматически или пользователем).</summary>
    public class SalesAnomaly
    {
        public string ProductId { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string GroupPath { get; set; } = string.Empty;
        public string BranchId { get; set; } = string.Empty;
        public string BranchName { get; set; } = string.Empty;
        public DateTime Date { get; set; }

        /// <summary>Фактические продажи за день.</summary>
        public int Quantity { get; set; }

        /// <summary>Медиана продаж в дни с продажами.</summary>
        public double Median { get; set; }

        /// <summary>Верхняя граница нормы.</summary>
        public double UpperBound { get; set; }

        /// <summary>Значение, которое используется в расчётах вместо фактического.</summary>
        public int Replacement { get; set; }

        /// <summary>Робастная оценка отклонения: (продажи − медиана) / (1,4826 × MAD).</summary>
        public double Score { get; set; }

        /// <summary>Признано аномальным автоматически.</summary>
        public bool IsDetected { get; set; }

        /// <summary>Решение пользователя (Exclude/Keep) или null.</summary>
        public string? Decision { get; set; }

        /// <summary>Значение заменяется в расчётах.</summary>
        public bool IsApplied { get; set; }

        public string Comment { get; set; } = string.Empty;
        public string? MarkedBy { get; set; }
        public DateTime? MarkedAt { get; set; }
    }

    public class SalesAnomalyList
    {
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public int TotalCount { get; set; }
        public int AppliedCount { get; set; }
        public int ExcludedQuantity { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public List<SalesAnomaly> Items { get; set; } = [];
    }

    public class SalesAnomalyMarkRequest
    {
        public string ProductId { get; set; } = string.Empty;
        public string BranchId { get; set; } = Branch.DefaultId;
        public DateTime Date { get; set; }

        /// <summary>Exclude | Keep. Пусто — удалить ручное решение.</summary>
        public string? Decision { get; set; }

        public string Comment { get; set; } = string.Empty;
    }

    /// <summary>Дневной ряд продаж товара в филиале с отметкой аномалий.</summary>
    public class SalesSeriesPoint
    {
        public DateTime Date { get; set; }
        public int Quantity { get; set; }
        public int Corrected { get; set; }
        public bool IsAnomaly { get; set; }
    }

    public class SalesSeries
    {
        public string ProductId { get; set; } = string.Empty;
        public string BranchId { get; set; } = string.Empty;
        public double Median { get; set; }
        public double UpperBound { get; set; }
        public List<SalesSeriesPoint> Points { get; set; } = [];
    }
}

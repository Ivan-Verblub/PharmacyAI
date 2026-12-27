namespace DataAPI.Models
{
    /// <summary>Параметры ABC/XYZ-анализа. Незаданные значения берутся из настроек организации.</summary>
    public class AbcXyzRequest
    {
        public DateTime? From { get; set; }
        public DateTime? To { get; set; }

        /// <summary>Филиалы. Пусто — все филиалы.</summary>
        public List<string> BranchIds { get; set; } = [];

        /// <summary>Группа товаров (с подгруппами).</summary>
        public string? GroupId { get; set; }

        public string? CategoryId { get; set; }

        /// <summary>Quantity | Amount | SalesDays.</summary>
        public string? Criterion { get; set; }

        /// <summary>Week | Month.</summary>
        public string? Periodicity { get; set; }

        public double? AThreshold { get; set; }
        public double? BThreshold { get; set; }
        public double? XThreshold { get; set; }
        public double? YThreshold { get; set; }

        /// <summary>Исключать аномальные продажи. Null — по настройке организации.</summary>
        public bool? ExcludeAnomalies { get; set; }
    }

    public class AbcXyzReport
    {
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public string Criterion { get; set; } = string.Empty;
        public string CriterionTitle { get; set; } = string.Empty;
        public string Periodicity { get; set; } = string.Empty;
        public double AThreshold { get; set; }
        public double BThreshold { get; set; }
        public double XThreshold { get; set; }
        public double YThreshold { get; set; }
        public bool ExcludeAnomalies { get; set; }

        /// <summary>Подписи периодов XYZ (например, «янв 2026» или «нед. 05.01»).</summary>
        public List<string> Periods { get; set; } = [];

        public double TotalValue { get; set; }
        public int ProductCount { get; set; }

        /// <summary>Товары без продаж за период (в матрицу не входят).</summary>
        public int NoSalesCount { get; set; }

        public int AnomalyDays { get; set; }
        public int AnomalyExcludedQuantity { get; set; }

        /// <summary>Девять ячеек матрицы AX…CZ.</summary>
        public List<AbcXyzCell> Matrix { get; set; } = [];

        public List<AbcXyzRow> Rows { get; set; } = [];

        /// <summary>Формулы и правила классификации — для отображения пользователю.</summary>
        public List<CalculationStep> Method { get; set; } = [];
    }

    public class AbcXyzCell
    {
        public string Abc { get; set; } = string.Empty;
        public string Xyz { get; set; } = string.Empty;
        public int Count { get; set; }

        /// <summary>Доля в итоговом значении критерия, %.</summary>
        public double ValueShare { get; set; }

        public string Recommendation { get; set; } = string.Empty;
    }

    public class AbcXyzRow
    {
        public int Rank { get; set; }
        public string ProductId { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string GroupPath { get; set; } = string.Empty;
        public string CategoryName { get; set; } = string.Empty;
        public string UnitName { get; set; } = string.Empty;

        public int Quantity { get; set; }
        public decimal Amount { get; set; }
        public int SalesDays { get; set; }

        /// <summary>Значение критерия ABC.</summary>
        public double Value { get; set; }

        /// <summary>Доля, %.</summary>
        public double Share { get; set; }

        /// <summary>Накопленная доля, %.</summary>
        public double CumulativeShare { get; set; }

        /// <summary>Коэффициент вариации по периодам, %. Null — недостаточно периодов.</summary>
        public double? Variation { get; set; }

        public string AbcClass { get; set; } = string.Empty;
        public string XyzClass { get; set; } = string.Empty;

        public int AnomalyDays { get; set; }
        public int AnomalyExcludedQuantity { get; set; }

        /// <summary>Продажи по периодам XYZ (в базовых единицах, после исключения аномалий).</summary>
        public List<double> PeriodValues { get; set; } = [];
    }
}

namespace DataAPI.Models
{
    /// <summary>
    /// Пошаговый расчёт рекомендации: исходные данные, формулы, подстановка значений и результаты.
    /// Сохраняется вместе с рекомендацией (колонка recommendations.calculation, jsonb)
    /// и показывается пользователю в окне «Как рассчитано».
    /// </summary>
    public class RecommendationCalculation
    {
        public int Version { get; set; } = 1;
        public string ProductName { get; set; } = string.Empty;
        public string BranchName { get; set; } = string.Empty;
        public string UnitName { get; set; } = string.Empty;
        public string GroupPath { get; set; } = string.Empty;
        public string CategoryName { get; set; } = string.Empty;
        public DateTime AnalysisFrom { get; set; }
        public DateTime AnalysisTo { get; set; }
        public DateTime PurchaseFrom { get; set; }
        public DateTime PurchaseTo { get; set; }

        public List<CalculationInput> Inputs { get; set; } = [];
        public List<CalculationStep> Steps { get; set; } = [];

        /// <summary>Дни, продажи которых признаны аномальными и заменены.</summary>
        public List<CalculationAnomaly> Anomalies { get; set; } = [];

        public List<string> Notes { get; set; } = [];

        /// <summary>Годовой профиль сезонности (индексы января–декабря), если применялся.</summary>
        public List<double>? SeasonalProfile { get; set; }

        /// <summary>Источник профиля: «товар» или «группа …».</summary>
        public string? SeasonalSource { get; set; }

        /// <summary>Итог расчёта (до корректировки ИИ-моделью).</summary>
        public int CalculatedTotal { get; set; }

        /// <summary>Итог рекомендации.</summary>
        public int FinalQuantity { get; set; }
    }

    public class CalculationInput
    {
        public string Title { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    public class CalculationStep
    {
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;

        /// <summary>Формула в общем виде.</summary>
        public string Formula { get; set; } = string.Empty;

        /// <summary>Формула с подставленными значениями.</summary>
        public string Substitution { get; set; } = string.Empty;

        public string Result { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;

        /// <summary>Шаг повлиял на итог (например, ограничение сроком годности сработало).</summary>
        public bool Applied { get; set; } = true;
    }

    public class CalculationAnomaly
    {
        public DateTime Date { get; set; }
        public int Quantity { get; set; }
        public int Replacement { get; set; }
        public bool Manual { get; set; }
    }

    /// <summary>Ответ API на запрос расчёта рекомендации.</summary>
    public class RecommendationCalculationResponse
    {
        public string RecommendationId { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public string Reason { get; set; } = string.Empty;
        public RecommendationCalculation? Calculation { get; set; }
    }
}

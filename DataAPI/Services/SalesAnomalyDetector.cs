using DataAPI.Models;

namespace DataAPI.Services;

/// <summary>Результат проверки одного дня.</summary>
public sealed record AnomalyPoint(
    DateTime Date,
    int Quantity,
    int Replacement,
    double Score,
    bool IsDetected,
    string? Decision,
    bool IsApplied);

/// <summary>Результат обработки дневного ряда продаж товара в филиале.</summary>
public sealed record AnomalyAnalysis(
    SortedDictionary<DateTime, int> Corrected,
    IReadOnlyList<AnomalyPoint> Points,
    double Median,
    double Scale,
    double UpperBound,
    bool StatisticsAvailable)
{
    /// <summary>Дни, продажи которых заменены в расчётах.</summary>
    public IEnumerable<AnomalyPoint> Applied => Points.Where(x => x.IsApplied);

    public int AppliedDays => Points.Count(x => x.IsApplied);

    /// <summary>Сколько единиц продаж исключено из ряда.</summary>
    public int ExcludedQuantity => Points.Where(x => x.IsApplied).Sum(x => x.Quantity - x.Replacement);
}

/// <summary>
/// Выявление аномальных продаж робастным методом (медиана и MAD), устойчивым к самим выбросам:
/// <list type="number">
/// <item>Статистика считается по дням с продажами (нулевые дни не влияют на норму).</item>
/// <item>Масштаб σ̂ = 1,4826 × MAD (MAD — медиана абсолютных отклонений от медианы);
/// если MAD = 0, используется 1,2533 × среднее абсолютное отклонение.</item>
/// <item>Верхняя граница нормы U = max(медиана + порог × σ̂; медиана × минимальная кратность).</item>
/// <item>День аномален, если продажи &gt; U. Решение пользователя (исключить/оставить) имеет приоритет.</item>
/// <item>Аномальное значение заменяется на ⌊U⌋ (Cap) или на медиану (Median).</item>
/// </list>
/// Выявляются только всплески вверх: провалы продаж обычно вызваны отсутствием товара
/// и обрабатываются расчётом страхового запаса.
/// </summary>
public static class SalesAnomalyDetector
{
    public const double MadScale = 1.4826;
    public const double MeanDeviationScale = 1.2533;

    public static AnomalyAnalysis Analyze(
        IReadOnlyDictionary<DateTime, int> daily,
        AnomalySettings settings,
        IReadOnlyDictionary<DateTime, string>? decisions = null)
    {
        var corrected = new SortedDictionary<DateTime, int>(daily.ToDictionary(x => x.Key, x => x.Value));
        var points = new List<AnomalyPoint>();

        var nonZero = daily.Values.Where(x => x > 0).Select(x => (double)x).ToList();

        var median = Median(nonZero);
        var scale = 0.0;

        if (nonZero.Count >= 2)
        {
            scale = MadScale * Median(nonZero.Select(x => Math.Abs(x - median)).ToList());

            if (scale <= 0)
            {
                scale = MeanDeviationScale * nonZero.Average(x => Math.Abs(x - median));
            }
        }

        var threshold = settings.Threshold > 0 ? settings.Threshold : 3.5;
        var minRatio = settings.MinRatio > 1 ? settings.MinRatio : 1.0;

        var statisticsAvailable = nonZero.Count >= Math.Max(2, settings.MinSalesDays) && scale > 0;
        var upperBound = statisticsAvailable
            ? Math.Max(median + threshold * scale, median * minRatio)
            : double.PositiveInfinity;

        foreach (var (date, quantity) in daily)
        {
            var decision = decisions is not null && decisions.TryGetValue(date.Date, out var value) ? value : null;
            var detected = settings.Enabled && statisticsAvailable && quantity > upperBound;

            if (!detected && decision is null)
            {
                continue;
            }

            var applied = decision switch
            {
                AnomalyDecisions.Exclude => true,
                AnomalyDecisions.Keep => false,
                _ => detected
            };

            var replacement = quantity;

            if (applied)
            {
                replacement = settings.Treatment == AnomalyTreatments.Median || double.IsInfinity(upperBound)
                    ? (int)Math.Round(median, MidpointRounding.AwayFromZero)
                    : (int)Math.Floor(upperBound);

                replacement = Math.Clamp(replacement, 0, quantity);
                corrected[date] = replacement;
            }

            var score = scale > 0 ? (quantity - median) / scale : 0;

            points.Add(new AnomalyPoint(date, quantity, replacement, Math.Round(score, 2), detected, decision, applied));
        }

        return new AnomalyAnalysis(
            corrected,
            points,
            median,
            scale,
            statisticsAvailable ? upperBound : 0,
            statisticsAvailable);
    }

    public static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(x => x).ToList();
        var middle = sorted.Count / 2;

        return sorted.Count % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2.0;
    }
}

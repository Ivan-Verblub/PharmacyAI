using System.Globalization;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

/// <summary>
/// Аналитические отчёты по продажам: ABC/XYZ-анализ и аномальные продажи.
/// Продажи — расход (QuantityOutcome) движений, агрегированный по дням в PostgreSQL.
/// </summary>
public class SalesReportService
{
    private const int MaxDays = 3 * 366;

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private static readonly Dictionary<string, string> CellRecommendations = new()
    {
        ["AX"] = "Ключевой стабильный спрос: постоянное наличие, автоматический заказ, небольшой страховой запас.",
        ["AY"] = "Ключевой спрос с колебаниями: повышенный страховой запас, регулярный контроль прогноза.",
        ["AZ"] = "Ключевой нерегулярный спрос: индивидуальное планирование, анализ причин всплесков.",
        ["BX"] = "Средний стабильный спрос: автоматическое пополнение по точке заказа.",
        ["BY"] = "Средний спрос с колебаниями: стандартный страховой запас, периодический пересмотр.",
        ["BZ"] = "Средний нерегулярный спрос: заказ под потребность, ограничение запаса.",
        ["CX"] = "Малый стабильный спрос: редкие заказы, минимальный контроль.",
        ["CY"] = "Малый спрос с колебаниями: сокращение запасов, увеличение интервала заказа.",
        ["CZ"] = "Малый нерегулярный спрос: работа под заказ или вывод из ассортимента."
    };

    private readonly PharmacyDbContext _db;
    private readonly OrganizationSettingsStore _settingsStore;

    public SalesReportService(PharmacyDbContext db, OrganizationSettingsStore settingsStore)
    {
        _db = db;
        _settingsStore = settingsStore;
    }

    public async Task<AbcXyzReport> BuildAbcXyzAsync(AbcXyzRequest request, CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var defaults = settings.AbcXyz;

        var (from, to) = NormalizePeriod(request.From, request.To, defaults.HistoryDays);

        var criterion = AbcCriteria.IsValid(request.Criterion) ? request.Criterion! : defaults.Criterion;
        var periodicity = XyzPeriodicities.IsValid(request.Periodicity) ? request.Periodicity! : defaults.Periodicity;
        var aThreshold = request.AThreshold ?? defaults.AThreshold;
        var bThreshold = request.BThreshold ?? defaults.BThreshold;
        var xThreshold = request.XThreshold ?? defaults.XThreshold;
        var yThreshold = request.YThreshold ?? defaults.YThreshold;

        if (aThreshold <= 0 || aThreshold >= bThreshold || bThreshold >= 100)
        {
            throw new ArgumentException("Границы ABC: 0 < A < B < 100 %.");
        }

        if (xThreshold <= 0 || xThreshold >= yThreshold)
        {
            throw new ArgumentException("Границы XYZ: 0 < X < Y.");
        }

        var excludeAnomalies = request.ExcludeAnomalies ?? settings.Anomalies.ApplyToAbcXyz;

        var catalog = await LoadCatalogAsync(request.GroupId, request.CategoryId, cancellationToken);
        var productIds = catalog.Products.Select(x => x.Id).ToHashSet();

        var branchIds = request.BranchIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();

        var daily = await LoadDailySalesAsync(from, to, branchIds, cancellationToken);
        var marks = excludeAnomalies
            ? await LoadMarksAsync(from, to, branchIds, cancellationToken)
            : new Dictionary<(string, string), IReadOnlyDictionary<DateTime, string>>();

        // Продажи товара по дням (сумма по филиалам) после исключения аномалий.
        // Аномалии выявляются в разрезе товар × филиал: всплеск в одной аптеке не размывается остальными.
        var productDaily = new Dictionary<string, Dictionary<DateTime, int>>();
        var productAnomalies = new Dictionary<string, (int Days, int Quantity)>();

        foreach (var ((productId, branchId), series) in daily)
        {
            if (!productIds.Contains(productId))
            {
                continue;
            }

            var values = (IReadOnlyDictionary<DateTime, int>)series;

            if (excludeAnomalies)
            {
                var analysis = SalesAnomalyDetector.Analyze(series, settings.Anomalies, marks.GetValueOrDefault((productId, branchId)));
                values = analysis.Corrected;

                if (analysis.AppliedDays > 0)
                {
                    var current = productAnomalies.GetValueOrDefault(productId);
                    productAnomalies[productId] = (current.Days + analysis.AppliedDays, current.Quantity + analysis.ExcludedQuantity);
                }
            }

            if (!productDaily.TryGetValue(productId, out var target))
            {
                target = new Dictionary<DateTime, int>();
                productDaily[productId] = target;
            }

            foreach (var (date, quantity) in values)
            {
                target[date] = target.GetValueOrDefault(date) + quantity;
            }
        }

        var periods = BuildPeriods(from, to, periodicity);

        var rows = new List<AbcXyzRow>();

        foreach (var product in catalog.Products)
        {
            var series = productDaily.GetValueOrDefault(product.Id) ?? new Dictionary<DateTime, int>();
            var quantity = series.Values.Sum();
            var salesDays = series.Count(x => x.Value > 0);
            var amount = quantity * product.Price;
            var anomaly = productAnomalies.GetValueOrDefault(product.Id);

            var periodValues = periods
                .Select(p => (double)series.Where(x => x.Key >= p.Start && x.Key < p.End).Sum(x => x.Value))
                .ToList();

            rows.Add(new AbcXyzRow
            {
                ProductId = product.Id,
                ProductName = product.Name,
                GroupPath = product.GroupId is not null ? catalog.GroupPaths.GetValueOrDefault(product.GroupId, string.Empty) : string.Empty,
                CategoryName = product.CategoryId is not null ? catalog.Categories.GetValueOrDefault(product.CategoryId, string.Empty) : string.Empty,
                UnitName = catalog.Units.GetValueOrDefault(product.UnitId, "шт."),
                Quantity = quantity,
                Amount = Math.Round(amount, 2),
                SalesDays = salesDays,
                Value = criterion switch
                {
                    AbcCriteria.Amount => (double)amount,
                    AbcCriteria.SalesDays => salesDays,
                    _ => quantity
                },
                Variation = CalculateVariation(periodValues, periods, FirstSaleDate(series)),
                AnomalyDays = anomaly.Days,
                AnomalyExcludedQuantity = anomaly.Quantity,
                PeriodValues = periodValues
            });
        }

        // ABC: сортировка по убыванию критерия и накопленная доля.
        var total = rows.Sum(x => x.Value);
        var cumulative = 0.0;
        var rank = 0;

        var ordered = rows
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.ProductName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        foreach (var row in ordered)
        {
            if (row.Value <= 0 || total <= 0)
            {
                row.Share = 0;
                row.CumulativeShare = cumulative;
                continue;
            }

            var previous = cumulative;
            row.Rank = ++rank;
            row.Share = Math.Round(row.Value / total * 100, 2);
            cumulative += row.Value / total * 100;
            row.CumulativeShare = Math.Round(cumulative, 2);

            // Позиция, на которой накопленная доля пересекает границу, остаётся в старшем классе.
            row.AbcClass = previous < aThreshold ? "A" : previous < bThreshold ? "B" : "C";

            row.XyzClass = row.Variation is null
                ? "Z"
                : row.Variation <= xThreshold ? "X" : row.Variation <= yThreshold ? "Y" : "Z";
        }

        var classified = ordered.Where(x => x.AbcClass.Length > 0).ToList();

        var matrix = (from abc in new[] { "A", "B", "C" }
                      from xyz in new[] { "X", "Y", "Z" }
                      let cell = classified.Where(x => x.AbcClass == abc && x.XyzClass == xyz).ToList()
                      select new AbcXyzCell
                      {
                          Abc = abc,
                          Xyz = xyz,
                          Count = cell.Count,
                          ValueShare = total > 0 ? Math.Round(cell.Sum(x => x.Value) / total * 100, 2) : 0,
                          Recommendation = CellRecommendations[abc + xyz]
                      }).ToList();

        return new AbcXyzReport
        {
            From = from,
            To = to,
            Criterion = criterion,
            CriterionTitle = AbcCriteria.GetTitle(criterion),
            Periodicity = periodicity,
            AThreshold = aThreshold,
            BThreshold = bThreshold,
            XThreshold = xThreshold,
            YThreshold = yThreshold,
            ExcludeAnomalies = excludeAnomalies,
            Periods = periods.Select(p => p.Title).ToList(),
            TotalValue = Math.Round(total, 2),
            ProductCount = classified.Count,
            NoSalesCount = ordered.Count - classified.Count,
            AnomalyDays = productAnomalies.Values.Sum(x => x.Days),
            AnomalyExcludedQuantity = productAnomalies.Values.Sum(x => x.Quantity),
            Matrix = matrix,
            Rows = ordered,
            Method = BuildMethod(criterion, periodicity, aThreshold, bThreshold, xThreshold, yThreshold, excludeAnomalies, settings.Anomalies)
        };
    }

    /// <summary>
    /// Аномальные продажи за период: выявленные автоматически и отмеченные пользователями.
    /// </summary>
    public async Task<SalesAnomalyList> GetAnomaliesAsync(
        DateTime? fromValue,
        DateTime? toValue,
        string? branchId,
        string? productId,
        string? groupId,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var (from, to) = NormalizePeriod(fromValue, toValue, settings.Analysis.HistoryDays);

        var catalog = await LoadCatalogAsync(groupId, null, cancellationToken);
        var products = catalog.Products.ToDictionary(x => x.Id);

        var branchIds = string.IsNullOrWhiteSpace(branchId) ? [] : new List<string> { branchId };
        var branches = await _db.Branches.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);

        var daily = await LoadDailySalesAsync(from, to, branchIds, cancellationToken, productId);

        var markEntities = await MarksQuery(from, to, branchIds)
            .Where(x => productId == null || x.ProductId == productId)
            .ToListAsync(cancellationToken);

        var markByKey = markEntities.ToDictionary(x => (x.ProductId, x.BranchId, x.Date.Date));
        var marks = markEntities
            .GroupBy(x => (x.ProductId, x.BranchId))
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<DateTime, string>)g.ToDictionary(x => x.Date.Date, x => x.Decision));

        // Ручная отметка дня без продаж в выбранных данных тоже должна попасть в список.
        foreach (var mark in markEntities.Where(m => !daily.ContainsKey((m.ProductId, m.BranchId))))
        {
            daily[(mark.ProductId, mark.BranchId)] = new SortedDictionary<DateTime, int>();
        }

        var items = new List<SalesAnomaly>();

        foreach (var ((product, branch), series) in daily)
        {
            if (!products.TryGetValue(product, out var productInfo))
            {
                continue;
            }

            var analysis = SalesAnomalyDetector.Analyze(series, settings.Anomalies, marks.GetValueOrDefault((product, branch)));

            foreach (var point in analysis.Points)
            {
                var mark = markByKey.GetValueOrDefault((product, branch, point.Date.Date));

                items.Add(new SalesAnomaly
                {
                    ProductId = product,
                    ProductName = productInfo.Name,
                    GroupPath = productInfo.GroupId is not null ? catalog.GroupPaths.GetValueOrDefault(productInfo.GroupId, string.Empty) : string.Empty,
                    BranchId = branch,
                    BranchName = branches.GetValueOrDefault(branch, branch),
                    Date = point.Date,
                    Quantity = point.Quantity,
                    Median = Math.Round(analysis.Median, 2),
                    UpperBound = Math.Round(analysis.UpperBound, 2),
                    Replacement = point.Replacement,
                    Score = point.Score,
                    IsDetected = point.IsDetected,
                    Decision = point.Decision,
                    IsApplied = point.IsApplied,
                    Comment = mark?.Comment ?? string.Empty,
                    MarkedBy = mark?.CreatedBy,
                    MarkedAt = mark?.CreatedAt
                });
            }
        }

        var filtered = status switch
        {
            "Applied" => items.Where(x => x.IsApplied),
            "Detected" => items.Where(x => x.IsDetected),
            "Manual" => items.Where(x => x.Decision is not null),
            "Pending" => items.Where(x => x.IsDetected && x.Decision is null),
            _ => items
        };

        var list = filtered
            .OrderByDescending(x => x.Date)
            .ThenByDescending(x => x.Score)
            .ToList();

        (page, pageSize) = Common.QueryHelpers.NormalizePaging(page, pageSize);

        return new SalesAnomalyList
        {
            From = from,
            To = to,
            TotalCount = list.Count,
            AppliedCount = list.Count(x => x.IsApplied),
            ExcludedQuantity = list.Where(x => x.IsApplied).Sum(x => x.Quantity - x.Replacement),
            Page = page,
            PageSize = pageSize,
            Items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList()
        };
    }

    /// <summary>Дневной ряд продаж товара в филиале с отметкой аномалий (для графика).</summary>
    public async Task<SalesSeries> GetSeriesAsync(
        string productId,
        string branchId,
        DateTime? fromValue,
        DateTime? toValue,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        var (from, to) = NormalizePeriod(fromValue, toValue, settings.Analysis.HistoryDays);

        var daily = await LoadDailySalesAsync(from, to, [branchId], cancellationToken, productId);
        var series = daily.GetValueOrDefault((productId, branchId)) ?? new SortedDictionary<DateTime, int>();

        var marks = await LoadMarksAsync(from, to, [branchId], cancellationToken);
        var analysis = SalesAnomalyDetector.Analyze(series, settings.Anomalies, marks.GetValueOrDefault((productId, branchId)));
        var applied = analysis.Applied.Select(x => x.Date).ToHashSet();

        var points = new List<SalesSeriesPoint>();

        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var quantity = series.GetValueOrDefault(day);

            points.Add(new SalesSeriesPoint
            {
                Date = day,
                Quantity = quantity,
                Corrected = analysis.Corrected.GetValueOrDefault(day, quantity),
                IsAnomaly = applied.Contains(day)
            });
        }

        return new SalesSeries
        {
            ProductId = productId,
            BranchId = branchId,
            Median = Math.Round(analysis.Median, 2),
            UpperBound = Math.Round(analysis.UpperBound, 2),
            Points = points
        };
    }

    private static (DateTime From, DateTime To) NormalizePeriod(DateTime? from, DateTime? to, int defaultDays)
    {
        var end = (to ?? DateTime.UtcNow).Date;
        var start = (from ?? end.AddDays(-Math.Clamp(defaultDays, 7, MaxDays) + 1)).Date;

        if (start > end)
        {
            throw new ArgumentException("Дата начала периода позже даты окончания.");
        }

        if ((end - start).Days + 1 > MaxDays)
        {
            start = end.AddDays(-MaxDays + 1);
        }

        return (start, end);
    }

    private sealed record Catalog(
        List<Product> Products,
        Dictionary<string, string> GroupPaths,
        Dictionary<string, string> Categories,
        Dictionary<string, string> Units);

    private async Task<Catalog> LoadCatalogAsync(string? groupId, string? categoryId, CancellationToken cancellationToken)
    {
        var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);
        var groupPaths = ProductGroupTree.Flatten(groups).ToDictionary(x => x.Id, x => x.Path);

        var categories = await _db.ProductCategories.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);

        var units = await _db.Units.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => string.IsNullOrWhiteSpace(x.ShortName) ? x.Name : x.ShortName, cancellationToken);

        var query = _db.Products.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(groupId))
        {
            var ids = ProductGroupTree.WithDescendants(groups, groupId).ToList();
            query = query.Where(x => x.GroupId != null && ids.Contains(x.GroupId));
        }

        if (!string.IsNullOrWhiteSpace(categoryId))
        {
            query = query.Where(x => x.CategoryId == categoryId);
        }

        var products = await query.OrderBy(x => x.Name).ToListAsync(cancellationToken);

        return new Catalog(products, groupPaths, categories, units);
    }

    /// <summary>Продажи по дням в разрезе товар × филиал (только дни с продажами).</summary>
    private async Task<Dictionary<(string ProductId, string BranchId), SortedDictionary<DateTime, int>>> LoadDailySalesAsync(
        DateTime from,
        DateTime to,
        IReadOnlyCollection<string> branchIds,
        CancellationToken cancellationToken,
        string? productId = null)
    {
        var toExclusive = to.AddDays(1);

        var query = _db.Flows
            .AsNoTracking()
            .Where(x => x.Date >= from && x.Date < toExclusive && x.QuantityOutcome > 0);

        if (branchIds.Count > 0)
        {
            var ids = branchIds.ToList();
            query = query.Where(x => ids.Contains(x.BranchId));
        }

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query = query.Where(x => x.ProductId == productId);
        }

        var rows = await query
            .GroupBy(x => new { x.ProductId, x.BranchId, Day = x.Date.Date })
            .Select(g => new { g.Key.ProductId, g.Key.BranchId, g.Key.Day, Quantity = g.Sum(x => x.QuantityOutcome) })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(x => (x.ProductId, BranchId: string.IsNullOrWhiteSpace(x.BranchId) ? Branch.DefaultId : x.BranchId))
            .ToDictionary(
                g => g.Key,
                g => new SortedDictionary<DateTime, int>(
                    g.GroupBy(x => x.Day.Date).ToDictionary(d => d.Key, d => d.Sum(x => x.Quantity))));
    }

    private IQueryable<SalesAnomalyMark> MarksQuery(DateTime from, DateTime to, IReadOnlyCollection<string> branchIds)
    {
        var toExclusive = to.AddDays(1);
        var query = _db.SalesAnomalyMarks.AsNoTracking().Where(x => x.Date >= from && x.Date < toExclusive);

        if (branchIds.Count > 0)
        {
            var ids = branchIds.ToList();
            query = query.Where(x => ids.Contains(x.BranchId));
        }

        return query;
    }

    private async Task<Dictionary<(string, string), IReadOnlyDictionary<DateTime, string>>> LoadMarksAsync(
        DateTime from,
        DateTime to,
        IReadOnlyCollection<string> branchIds,
        CancellationToken cancellationToken)
    {
        var marks = await MarksQuery(from, to, branchIds).ToListAsync(cancellationToken);

        return marks
            .GroupBy(x => (x.ProductId, x.BranchId))
            .ToDictionary(
                g => ((string, string))g.Key,
                g => (IReadOnlyDictionary<DateTime, string>)g.ToDictionary(x => x.Date.Date, x => x.Decision));
    }

    private sealed record Period(DateTime Start, DateTime End, string Title)
    {
        public int Days => (End - Start).Days;
    }

    /// <summary>Календарные недели (с понедельника) или месяцы, обрезанные границами периода.</summary>
    private static List<Period> BuildPeriods(DateTime from, DateTime to, string periodicity)
    {
        var result = new List<Period>();
        var end = to.AddDays(1);
        var start = from;

        while (start < end)
        {
            DateTime next;
            string title;

            if (periodicity == XyzPeriodicities.Week)
            {
                var offset = ((int)start.DayOfWeek + 6) % 7;
                next = start.AddDays(7 - offset);
                title = $"нед. {start:dd.MM}";
            }
            else
            {
                next = new DateTime(start.Year, start.Month, 1).AddMonths(1);
                title = start.ToString("MMM yyyy", Ru);
            }

            if (next > end)
            {
                next = end;
            }

            result.Add(new Period(start, next, title));
            start = next;
        }

        return result;
    }

    private static DateTime? FirstSaleDate(IReadOnlyDictionary<DateTime, int> series)
    {
        DateTime? first = null;

        foreach (var (date, quantity) in series)
        {
            if (quantity > 0 && (first is null || date < first))
            {
                first = date;
            }
        }

        return first;
    }

    /// <summary>
    /// Коэффициент вариации, %: σ / x̄ × 100 по среднедневным продажам периодов
    /// (неполные первый и последний периоды приводятся к дневной интенсивности).
    /// Периоды до первой продажи товара не учитываются: новый товар или период
    /// отчёта, начинающийся раньше истории, не делает спрос «нерегулярным».
    /// Null — меньше трёх периодов или нет продаж.
    /// </summary>
    private static double? CalculateVariation(IReadOnlyList<double> values, IReadOnlyList<Period> periods, DateTime? firstSale)
    {
        if (firstSale is null)
        {
            return null;
        }

        var rates = new List<double>();

        for (var i = 0; i < periods.Count; i++)
        {
            var period = periods[i];

            if (period.End <= firstSale.Value)
            {
                continue;
            }

            var start = period.Start < firstSale.Value ? firstSale.Value : period.Start;
            var days = (period.End - start).Days;

            if (days > 0)
            {
                rates.Add(values[i] / days);
            }
        }

        if (rates.Count < 3)
        {
            return null;
        }

        var mean = rates.Average();

        if (mean <= 0)
        {
            return null;
        }

        var deviation = Math.Sqrt(rates.Sum(x => Math.Pow(x - mean, 2)) / rates.Count);

        return Math.Round(deviation / mean * 100, 2);
    }

    private static string F(double value) => Math.Round(value, 2).ToString("0.##", Ru);

    private static List<CalculationStep> BuildMethod(
        string criterion,
        string periodicity,
        double a,
        double b,
        double x,
        double y,
        bool excludeAnomalies,
        AnomalySettings anomaly)
    {
        var steps = new List<CalculationStep>
        {
            new()
            {
                Code = "abcValue",
                Title = "Значение критерия ABC",
                Formula = criterion switch
                {
                    AbcCriteria.Amount => "Vᵢ = ΣQᵢ × Цᵢ (выручка = продажи × цена за базовую единицу)",
                    AbcCriteria.SalesDays => "Vᵢ = число дней, в которые товар продавался",
                    _ => "Vᵢ = ΣQᵢ (продажи в базовых единицах)"
                },
                Substitution = $"критерий: {AbcCriteria.GetTitle(criterion).ToLowerInvariant()}",
                Result = "товары сортируются по убыванию Vᵢ"
            },
            new()
            {
                Code = "abcShare",
                Title = "Доля и накопленная доля",
                Formula = "dᵢ = Vᵢ / ΣV × 100 %; Dᵢ = d₁ + … + dᵢ",
                Substitution = "суммирование по отсортированному списку",
                Result = "накопленная доля последнего товара = 100 %"
            },
            new()
            {
                Code = "abcClass",
                Title = "Класс ABC",
                Formula = "A: Dᵢ₋₁ < A%; B: A% ≤ Dᵢ₋₁ < B%; C: остальные",
                Substitution = $"A = {F(a)} %, B = {F(b)} %",
                Result = "товар, на котором накопленная доля пересекает границу, остаётся в старшем классе",
                Note = "Товары без продаж за период в классификацию не входят."
            },
            new()
            {
                Code = "xyzVariation",
                Title = "Коэффициент вариации",
                Formula = "v = σ / x̄ × 100 %, где xₖ = продажи периода k / дней в периоде k; σ = √(Σ(xₖ − x̄)² / n)",
                Substitution = $"периоды: {(periodicity == XyzPeriodicities.Week ? "недели" : "месяцы")}, с первой продажи товара; неполные периоды приводятся к дневной интенсивности",
                Result = "нужно не меньше трёх периодов; иначе товар относится к классу Z"
            },
            new()
            {
                Code = "xyzClass",
                Title = "Класс XYZ",
                Formula = "X: v ≤ X%; Y: X% < v ≤ Y%; Z: v > Y%",
                Substitution = $"X = {F(x)} %, Y = {F(y)} %",
                Result = "X — стабильный спрос, Y — колеблющийся, Z — нерегулярный"
            }
        };

        steps.Insert(0, new CalculationStep
        {
            Code = "anomalies",
            Title = "Аномальные продажи",
            Formula = "U = max(Me + p × 1,4826 × MAD; Me × m); продажи дня D > U заменяются на " +
                      (anomaly.Treatment == AnomalyTreatments.Median ? "Me" : "⌊U⌋"),
            Substitution = $"p = {F(anomaly.Threshold)}, m = {F(anomaly.MinRatio)}, не менее {anomaly.MinSalesDays} дней с продажами; по каждому товару в каждом филиале",
            Result = excludeAnomalies ? "аномалии исключены из отчёта" : "аномалии не исключались (учтены фактические продажи)",
            Applied = excludeAnomalies
        });

        return steps;
    }
}

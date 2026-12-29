using System.Globalization;
using System.Text.Json.Serialization;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

public record ProductForecastContext(
    string ProductId,
    string Name,
    string BranchId,
    string BranchName,
    string UnitName,
    string PurchaseUnitName,
    int PurchaseUnitRatio,
    DateTime TargetDate,
    DateTime PurchaseFrom,
    DateTime PurchaseTo,
    int HorizonDays,
    int DeliveryDays,
    int StorageLife,
    int AvailableStock,
    int Reserve,
    int Transit,
    int HistoryDays,
    int TotalDemand,
    int ActiveDemandDays,
    double AverageDailyDemand,
    int MaxDailyDemand,
    double DemandStdDev,
    double TrendPerDay,

    double WeekdaySeasonalIndex,
    double MonthSeasonalIndex,
    bool HasSeasonality,
    double PeakDemandThreshold,
    int RecentPeakDays,
    double PeakUpliftFactor,

    int ForecastDemandUntilStart,
    int ForecastDemandToTargetDate,
    double ForecastDailyDemand,
    int SafetyStock,
    int ReorderPoint,
    int ProjectedStockAtTargetDate,
    bool NeedPurchase,
    int CalculatedQuantity,
    int MinPurchaseQuantity,
    bool MinPurchaseApplied,
    int PrecalculatedQuantity,
    string Reason,
    string GroupPath = "",
    string CategoryName = "",
    int AnomalyDays = 0,
    int AnomalyExcludedQuantity = 0,
    [property: JsonIgnore] RecommendationCalculation? Calculation = null);

public record RecommendationPrompt(
    DateTime GeneratedAt,
    DateTime TargetDate,
    DateTime AnalysisFrom,
    DateTime AnalysisTo,
    DateTime PurchaseFrom,
    DateTime PurchaseTo,
    string PurchasePeriod,
    double ServiceLevelZ,
    IReadOnlyList<string> BranchIds,
    IReadOnlyList<ProductForecastContext> Products,
    IReadOnlyList<string>? ProductScope = null);

public class RecommendationPreparationService
{
    private const int MaxHistoryDays = 3 * 366;

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly PharmacyDbContext _db;

    private readonly SupplierSelectionService? _suppliers;

    public RecommendationPreparationService(PharmacyDbContext db, SupplierSelectionService? suppliers = null)
    {
        _db = db;
        _suppliers = suppliers;
    }

    public Task<RecommendationPrompt> BuildPromptAsync(
        RecommendationAnalysisRequest request,
        AnalysisSettings settings,
        CancellationToken cancellationToken = default) =>
        BuildPromptAsync(request, settings, new AnomalySettings(), cancellationToken);

    /// <summary>Прежний вариант: сезонность только по периоду анализа, товар в пути — из остатков.</summary>
    public Task<RecommendationPrompt> BuildPromptAsync(
        RecommendationAnalysisRequest request,
        AnalysisSettings settings,
        AnomalySettings anomalySettings,
        CancellationToken cancellationToken = default)
    {
        var analysis = SettingsJson.Clone(settings);
        analysis.TransitSource = TransitSources.Stocks;

        return BuildPromptAsync(
            request,
            analysis,
            anomalySettings,
            new SeasonalitySettings { Mode = SeasonalityModes.Window },
            cancellationToken);
    }

    public Task<RecommendationPrompt> BuildPromptAsync(
        RecommendationAnalysisRequest request,
        IntegrationSettings settings,
        CancellationToken cancellationToken = default) =>
        BuildPromptAsync(request, settings.Analysis, settings.Anomalies, settings.Seasonality, cancellationToken);

    public async Task<RecommendationPrompt> BuildPromptAsync(
        RecommendationAnalysisRequest request,
        AnalysisSettings settings,
        AnomalySettings anomalySettings,
        SeasonalitySettings seasonality,
        CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;

        // Период анализа истории: произвольный диапазон или N дней до сегодняшнего дня.
        DateTime analysisFrom;
        DateTime analysisTo;

        if (request.AnalysisFrom.HasValue && request.AnalysisTo.HasValue
            && request.AnalysisFrom.Value.Date <= request.AnalysisTo.Value.Date)
        {
            analysisFrom = request.AnalysisFrom.Value.Date;
            analysisTo = request.AnalysisTo.Value.Date;
        }
        else
        {
            var historyDays = Math.Clamp(
                request.HistoryDays ?? settings.HistoryDays,
                7,
                MaxHistoryDays);

            analysisTo = today;
            analysisFrom = today.AddDays(-historyDays + 1);
        }

        // Период закупки: календарный горизонт, на который рассчитывается потребность.
        var purchaseFrom = (request.TargetDate == default ? today : request.TargetDate).Date;

        if (purchaseFrom < today)
        {
            purchaseFrom = today;
        }

        var purchaseEnd = PurchasePeriods.GetEnd(
            purchaseFrom,
            request.PurchasePeriod,
            request.PurchaseTo);

        var horizonDays = (purchaseEnd - purchaseFrom).Days;
        var daysUntilStart = Math.Max(0, (purchaseFrom - today).Days);
        var serviceLevelZ = settings.ServiceLevelZ > 0 ? settings.ServiceLevelZ : 1.65;

        var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);
        var groupPaths = ProductGroupTree.Flatten(groups).ToDictionary(x => x.Id, x => x.Path);

        var categories = await _db.ProductCategories.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);

        var productQuery = _db.Products.AsNoTracking();
        List<string>? productScope = null;

        // Отбор по группам (вместе с подгруппами) и категориям.
        if (request.GroupIds.Count > 0)
        {
            var groupIds = request.GroupIds
                .SelectMany(id => ProductGroupTree.WithDescendants(groups, id))
                .ToHashSet()
                .ToList();

            productQuery = productQuery.Where(x => x.GroupId != null && groupIds.Contains(x.GroupId));
        }

        if (request.CategoryIds.Count > 0)
        {
            var categoryIds = request.CategoryIds.ToList();
            productQuery = productQuery.Where(x => x.CategoryId != null && categoryIds.Contains(x.CategoryId));
        }

        var products = await productQuery
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);

        if (request.GroupIds.Count > 0 || request.CategoryIds.Count > 0)
        {
            productScope = products.Select(x => x.Id).ToList();
        }

        var units = await _db.Units
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var allBranches = await _db.Branches
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);

        var branches = request.BranchIds.Count > 0
            ? allBranches.Where(x => request.BranchIds.Contains(x.Id)).ToList()
            : allBranches.Where(x => x.IsActive).ToList();

        if (branches.Count == 0 && request.BranchIds.Count == 0)
        {
            branches.Add(new Branch { Id = Branch.DefaultId, Name = "Основной" });
        }

        var branchIds = branches.Select(x => x.Id).ToList();
        var analysisToExclusive = analysisTo.AddDays(1);

        // Фильтры по периоду и филиалам выполняются в PostgreSQL
        // (индексы ix_flows_branch_date, ix_stocks_branch_id).
        var flows = await _db.Flows
            .AsNoTracking()
            .Where(x => x.Date >= analysisFrom && x.Date < analysisToExclusive)
            .Where(x => branchIds.Contains(x.BranchId))
            .ToListAsync(cancellationToken);

        var stocks = await _db.Stocks
            .AsNoTracking()
            .Where(x => branchIds.Contains(x.BranchId))
            .ToListAsync(cancellationToken);

        // Ручные решения по аномальным продажам за период анализа.
        var marks = await _db.SalesAnomalyMarks
            .AsNoTracking()
            .Where(x => x.Date >= analysisFrom && x.Date < analysisToExclusive)
            .Where(x => branchIds.Contains(x.BranchId))
            .ToListAsync(cancellationToken);

        var marksByKey = marks
            .GroupBy(x => (x.ProductId, x.BranchId))
            .ToDictionary(
                x => x.Key,
                x => (IReadOnlyDictionary<DateTime, string>)x.ToDictionary(y => y.Date.Date, y => y.Decision));

        var flowsByKey = flows
            .Where(x => branchIds.Contains(NormalizeBranch(x.BranchId)))
            .GroupBy(x => (x.ProductId, BranchId: NormalizeBranch(x.BranchId)))
            .ToDictionary(x => x.Key, x => x.ToList());

        var stocksByKey = stocks
            .GroupBy(x => (x.ProductId, BranchId: NormalizeBranch(x.BranchId)))
            .ToDictionary(x => x.Key, x => x.ToList());

        // Годовые профили сезонности (по всем филиалам организации).
        var profiles = await new SeasonalityService(_db)
            .BuildProfilesAsync(products, groups, seasonality, today, cancellationToken);

        // Открытые заказы поставщикам (отправлен, в пути), которые поступят до конца периода закупки.
        var transitSource = TransitSources.IsValid(settings.TransitSource) ? settings.TransitSource : TransitSources.Max;
        var orderTransit = new Dictionary<(string ProductId, string BranchId), OrderTransit>();

        if (transitSource != TransitSources.Stocks)
        {
            var openOrders = await (
                    from line in _db.PurchaseOrderLines.AsNoTracking()
                    join order in _db.PurchaseOrders.AsNoTracking() on line.OrderId equals order.Id
                    where (order.Status == PurchaseOrderStatuses.Sent || order.Status == PurchaseOrderStatuses.InTransit)
                          && branchIds.Contains(order.BranchId)
                          && (order.ExpectedDate == null || order.ExpectedDate < purchaseEnd)
                          && line.Quantity > line.ReceivedQuantity
                    select new { line.ProductId, order.BranchId, order.Number, Quantity = line.Quantity - line.ReceivedQuantity })
                .ToListAsync(cancellationToken);

            foreach (var group in openOrders.GroupBy(x => (x.ProductId, NormalizeBranch(x.BranchId))))
            {
                orderTransit[group.Key] = new OrderTransit(
                    group.Sum(x => x.Quantity),
                    group.Select(x => x.Number).Distinct().OrderBy(x => x).ToList());
            }
        }

        var contexts = new List<ProductForecastContext>();

        foreach (var branch in branches)
        {
            foreach (var product in products)
            {
                var context = BuildContext(
                    product,
                    branch,
                    units,
                    flowsByKey.GetValueOrDefault((product.Id, branch.Id)) ?? [],
                    stocksByKey.GetValueOrDefault((product.Id, branch.Id)) ?? [],
                    marksByKey.GetValueOrDefault((product.Id, branch.Id)),
                    anomalySettings,
                    seasonality,
                    profiles.GetValueOrDefault(product.Id) ?? SeasonalProfile.Flat,
                    transitSource,
                    orderTransit.GetValueOrDefault((product.Id, branch.Id)),
                    product.GroupId is not null ? groupPaths.GetValueOrDefault(product.GroupId, string.Empty) : string.Empty,
                    product.CategoryId is not null ? categories.GetValueOrDefault(product.CategoryId, string.Empty) : string.Empty,
                    today,
                    analysisFrom,
                    analysisTo,
                    purchaseFrom,
                    purchaseEnd,
                    horizonDays,
                    daysUntilStart,
                    serviceLevelZ);

                if (context is not null)
                {
                    contexts.Add(context);
                }
            }
        }

        return new RecommendationPrompt(
            DateTime.UtcNow,
            purchaseFrom,
            analysisFrom,
            analysisTo,
            purchaseFrom,
            purchaseEnd.AddDays(-1),
            string.IsNullOrWhiteSpace(request.PurchasePeriod)
                ? PurchasePeriods.Month
                : request.PurchasePeriod,
            serviceLevelZ,
            branchIds,
            contexts,
            productScope);
    }

    private static ProductForecastContext? BuildContext(
        Product product,
        Branch branch,
        IReadOnlyDictionary<string, Unit> units,
        IReadOnlyList<Flow> productFlows,
        IReadOnlyList<Stock> productStocks,
        IReadOnlyDictionary<DateTime, string>? anomalyDecisions,
        AnomalySettings anomalySettings,
        SeasonalitySettings seasonality,
        SeasonalProfile profile,
        string transitSource,
        OrderTransit? orderTransit,
        string groupPath,
        string categoryName,
        DateTime today,
        DateTime analysisFrom,
        DateTime analysisTo,
        DateTime purchaseFrom,
        DateTime purchaseEnd,
        int horizonDays,
        int daysUntilStart,
        double serviceLevelZ)
    {
        // Дневной спрос с нулями в днях без продаж: иначе среднее и разброс завышаются.
        var effectiveFrom = productFlows.Count == 0
            ? analysisFrom
            : Max(analysisFrom, productFlows.Min(x => x.Date.Date));

        var rawDemand = new SortedDictionary<DateTime, int>();

        for (var day = effectiveFrom; day <= analysisTo; day = day.AddDays(1))
        {
            rawDemand[day] = 0;
        }

        foreach (var flow in productFlows)
        {
            var day = flow.Date.Date;

            if (rawDemand.ContainsKey(day))
            {
                rawDemand[day] += Math.Max(0, flow.QuantityOutcome);
            }
        }

        // Аномальные продажи заменяются до расчёта статистики,
        // чтобы разовый всплеск не переносился в прогноз и страховой запас.
        var anomalies = SalesAnomalyDetector.Analyze(rawDemand, anomalySettings, anomalyDecisions);
        var dailyDemand = anomalies.Corrected;

        var historyDays = dailyDemand.Count;
        var rawTotalDemand = rawDemand.Values.Sum();
        var totalDemand = dailyDemand.Values.Sum();
        var activeDemandDays = dailyDemand.Values.Count(x => x > 0);

        var averageDailyDemand = historyDays == 0
            ? 0
            : (double)totalDemand / historyDays;

        var maxDailyDemand = dailyDemand.Count == 0 ? 0 : dailyDemand.Values.Max();
        var demandStdDev = CalculateStdDev(dailyDemand.Values);

        // Сезонность месяцев: годовой профиль (многолетняя история), по периоду анализа или нет.
        var useYearly = seasonality.Mode == SeasonalityModes.Yearly && profile.HasData;
        var useWindowMonths = seasonality.Mode == SeasonalityModes.Window;
        var useWeekday = seasonality.Mode != SeasonalityModes.Off && seasonality.UseWeekday;

        // Средний индекс месяцев периода анализа: продажи этого периода уже содержат сезонность,
        // поэтому базовый спрос очищается от неё: d̄₀ = d̄ / K̄анализ.
        var analysisSeasonalIndex = useYearly ? profile.Average(effectiveFrom, analysisTo.AddDays(1)) : 1.0;

        if (analysisSeasonalIndex <= 0)
        {
            analysisSeasonalIndex = 1;
        }

        var baseDailyDemand = averageDailyDemand / analysisSeasonalIndex;

        // Тренд по очищенному от сезонности ряду, чтобы сезонный подъём не принимался за тренд.
        var trendPerDay = useYearly
            ? CalculateTrend(dailyDemand.ToDictionary(x => x.Key, x => x.Value / profile[x.Key.Month]))
            : CalculateTrend(dailyDemand);

        var averageByWeekday = dailyDemand
            .GroupBy(x => x.Key.DayOfWeek)
            .ToDictionary(x => x.Key, x => x.Average(y => y.Value));

        var averageByMonth = dailyDemand
            .GroupBy(x => x.Key.Month)
            .ToDictionary(x => x.Key, x => x.Average(y => y.Value));

        double WeekdayIndex(DateTime day) =>
            useWeekday ? CalculateSeasonalIndex(averageByWeekday, day.DayOfWeek) : 1.0;

        double MonthIndex(DateTime day) =>
            useYearly ? profile[day.Month]
            : useWindowMonths ? CalculateSeasonalIndex(averageByMonth, day.Month)
            : 1.0;

        var (hasSeasonality, peakThreshold, recentPeakDays, peakUplift) =
            DetectPeaks(dailyDemand, averageDailyDemand);

        // Прогноз по дням: тренд (с ограничением), сезонность по дню недели и месяцу.
        // Пиковый коэффициент применяется только к коротким горизонтам, на длинных
        // периодах пики уже отражены в среднем спросе.
        var applyPeakUplift = hasSeasonality && horizonDays <= 14;
        var maxTrendShift = baseDailyDemand;

        double ForecastForDay(DateTime day)
        {
            var daysAhead = (day - today).Days;
            var trendShift = Math.Clamp(trendPerDay * daysAhead, -maxTrendShift, maxTrendShift);
            var baseDemand = Math.Max(0, baseDailyDemand + trendShift);

            var factor = WeekdayIndex(day) * MonthIndex(day);

            if (applyPeakUplift)
            {
                factor *= Math.Max(1.0, peakUplift);
            }

            return baseDemand * factor;
        }

        double demandUntilStartRaw = 0;

        for (var day = today; day < purchaseFrom; day = day.AddDays(1))
        {
            demandUntilStartRaw += ForecastForDay(day);
        }

        double demandHorizonRaw = 0;

        for (var day = purchaseFrom; day < purchaseEnd; day = day.AddDays(1))
        {
            demandHorizonRaw += ForecastForDay(day);
        }

        var forecastDemandUntilStart = (int)Math.Ceiling(demandUntilStartRaw);
        var forecastDemandOnHorizon = (int)Math.Ceiling(demandHorizonRaw);
        var forecastDailyDemand = horizonDays == 0 ? 0 : demandHorizonRaw / horizonDays;

        var weekdaySeasonalIndex = AverageIndex(purchaseFrom, purchaseEnd, WeekdayIndex);
        var monthSeasonalIndex = AverageIndex(purchaseFrom, purchaseEnd, MonthIndex);

        var quantity = productStocks.Sum(x => x.Quantity);
        var reserve = productStocks.Sum(x => x.Reserve);
        var stockTransit = productStocks.Sum(x => x.Transit);
        var ordersTransit = orderTransit?.Quantity ?? 0;

        var transit = transitSource switch
        {
            TransitSources.Orders => ordersTransit,
            TransitSources.Sum => stockTransit + ordersTransit,
            TransitSources.Max => Math.Max(stockTransit, ordersTransit),
            _ => stockTransit
        };

        var availableStock = quantity - reserve + transit;

        var seasonalStdDev = hasSeasonality
            ? Math.Max(demandStdDev, demandStdDev * peakUplift)
            : demandStdDev;

        var deliveryDaysForSafety = Math.Max(1, product.DeliveryDays);

        var safetyStock = (int)Math.Ceiling(
            serviceLevelZ * seasonalStdDev * Math.Sqrt(deliveryDaysForSafety));

        var leadTimeDemand = (int)Math.Ceiling(forecastDailyDemand * product.DeliveryDays);
        var reorderPoint = leadTimeDemand + safetyStock;

        // Остаток к началу периода закупки. Отрицательный остаток означает дефицит
        // до начала периода — упущенный спрос не восполняется, поэтому берём не ниже нуля.
        var projectedStock = availableStock - forecastDemandUntilStart;
        var stockAtStart = Math.Max(0, projectedStock);

        var targetStock = forecastDemandOnHorizon + safetyStock;
        var needQuantity = Math.Max(0, targetStock - stockAtStart);
        var calculatedQuantity = needQuantity;

        // Ограничение по сроку годности: не закупать больше, чем успеем продать.
        var storageLimitApplicable = product.StorageLife > 0 && forecastDailyDemand > 0;
        var maxStockByStorageLife = 0;
        var storageLimit = 0;

        if (storageLimitApplicable)
        {
            maxStockByStorageLife = (int)Math.Ceiling(
                forecastDailyDemand * product.StorageLife);

            storageLimit = Math.Max(0, maxStockByStorageLife - stockAtStart);

            calculatedQuantity = Math.Min(calculatedQuantity, storageLimit);
        }

        var needPurchase = calculatedQuantity > 0;

        // Безусловный минимум закупки.
        var minPurchase = Math.Max(0, product.MinPurchaseQuantity);
        var minApplied = minPurchase > calculatedQuantity;
        var withMinimum = Math.Max(calculatedQuantity, minPurchase);

        var ratio = Math.Max(1, product.PurchaseUnitRatio);
        var finalQuantity = RoundUpToRatio(withMinimum, ratio);

        if (finalQuantity <= 0)
        {
            return null;
        }

        var unitName = GetUnitName(units, product.UnitId, "шт.");
        var purchaseUnitName = string.IsNullOrWhiteSpace(product.PurchaseUnitId)
            ? unitName
            : GetUnitName(units, product.PurchaseUnitId, unitName);

        // Пошаговая запись расчёта для пользователя.
        var u = unitName;
        var calculation = new RecommendationCalculation
        {
            ProductName = product.Name,
            BranchName = string.IsNullOrWhiteSpace(branch.Name) ? branch.Id : branch.Name,
            UnitName = unitName,
            GroupPath = groupPath,
            CategoryName = categoryName,
            AnalysisFrom = effectiveFrom,
            AnalysisTo = analysisTo,
            PurchaseFrom = purchaseFrom,
            PurchaseTo = purchaseEnd.AddDays(-1),
            CalculatedTotal = finalQuantity,
            FinalQuantity = finalQuantity,
            Anomalies = anomalies.Applied
                .Select(x => new CalculationAnomaly
                {
                    Date = x.Date,
                    Quantity = x.Quantity,
                    Replacement = x.Replacement,
                    Manual = x.Decision is not null
                })
                .ToList(),
            Inputs =
            [
                new() { Title = "Период анализа истории", Symbol = "N", Value = $"{effectiveFrom:dd.MM.yyyy}–{analysisTo:dd.MM.yyyy}, {historyDays} дн." },
                new() { Title = "Период закупки", Symbol = "H", Value = $"{purchaseFrom:dd.MM.yyyy}–{purchaseEnd.AddDays(-1):dd.MM.yyyy}, {horizonDays} дн." },
                new() { Title = "Дней до начала периода закупки", Symbol = "t₀", Value = $"{daysUntilStart}" },
                new() { Title = "Продажи за период анализа (факт)", Symbol = "ΣDфакт", Value = $"{rawTotalDemand} {u}" },
                new() { Title = "Дней с продажами", Symbol = "Nпрод", Value = $"{activeDemandDays} дн." },
                new() { Title = "Остаток / резерв / в пути (1С)", Symbol = "Q / R / Tост", Value = $"{quantity} / {reserve} / {stockTransit} {u}" },
                new()
                {
                    Title = "В пути по заказам поставщикам",
                    Symbol = "Tзак",
                    Value = transitSource == TransitSources.Stocks
                        ? "не учитывается (настройка)"
                        : ordersTransit > 0
                            ? $"{ordersTransit} {u} (заказы {string.Join(", ", orderTransit!.Numbers.Select(PurchaseOrder.FormatNumber))})"
                            : $"0 {u}"
                },
                new() { Title = "Срок поставки", Symbol = "L", Value = $"{product.DeliveryDays} дн." },
                new() { Title = "Срок годности", Symbol = "Tг", Value = product.StorageLife > 0 ? $"{product.StorageLife} дн." : "не задан" },
                new() { Title = "Коэффициент уровня сервиса", Symbol = "Z", Value = F(serviceLevelZ) },
                new() { Title = "Обязательный минимум закупки", Symbol = "Qmin", Value = minPurchase > 0 ? $"{minPurchase} {u}" : "нет" },
                new() { Title = "Кратность единицы закупки", Symbol = "k", Value = ratio > 1 ? $"{ratio} {u} в 1 {purchaseUnitName}" : "1" }
            ]
        };

        var steps = calculation.Steps;
        var baseSymbolTrend = useYearly ? "d̄₀" : "d̄";

        if (anomalies.AppliedDays > 0)
        {
            steps.Add(new CalculationStep
            {
                Code = "anomalies",
                Title = "Исключение аномальных продаж",
                Formula = anomalies.StatisticsAvailable
                    ? "U = max(Me + p × 1,4826 × MAD; Me × m); D′ = " +
                      (anomalySettings.Treatment == AnomalyTreatments.Median ? "Me" : "⌊U⌋") + ", если D > U или день отмечен вручную"
                    : "D′ = Me для дней, отмеченных вручную",
                Substitution = anomalies.StatisticsAvailable
                    ? $"Me = {F(anomalies.Median)}; 1,4826 × MAD = {F(anomalies.Scale)}; p = {F(anomalySettings.Threshold)}; m = {F(anomalySettings.MinRatio)} → U = {F(anomalies.UpperBound)}"
                    : $"Me = {F(anomalies.Median)}",
                Result = $"заменено дней: {anomalies.AppliedDays}, исключено {anomalies.ExcludedQuantity} {u}; ΣD = {rawTotalDemand} − {anomalies.ExcludedQuantity} = {totalDemand} {u}",
                Note = "Me — медиана продаж в дни с продажами, MAD — медиана абсолютных отклонений от неё."
            });
        }

        steps.Add(new CalculationStep
        {
            Code = "average",
            Title = "Средний дневной спрос",
            Formula = "d̄ = ΣD / N",
            Substitution = $"{totalDemand} / {historyDays}",
            Result = $"{F(averageDailyDemand)} {u}/день",
            Note = "Дни без продаж учитываются как нулевые."
        });

        steps.Add(new CalculationStep
        {
            Code = "stddev",
            Title = "Разброс дневного спроса",
            Formula = "σ = √(Σ(Dᵢ − d̄)² / (N − 1))",
            Substitution = $"по {historyDays} дням, d̄ = {F(averageDailyDemand)}",
            Result = $"{F(demandStdDev)} {u}"
        });

        steps.Add(new CalculationStep
        {
            Code = "trend",
            Title = "Тренд спроса",
            Formula = "b = Σ(xᵢ − x̄)(Dᵢ − d̄) / Σ(xᵢ − x̄)²",
            Substitution = useYearly
                ? "линейная регрессия по дням периода анализа, продажи очищены от сезонности: Dᵢ / Kмес(i)"
                : "линейная регрессия по дням периода анализа",
            Result = $"{F(trendPerDay, 4)} {u}/день за день",
            Note = $"Смещение прогноза ограничено ±{baseSymbolTrend} = ±{F(baseDailyDemand)}."
        });

        steps.Add(BuildSeasonalityStep(
            seasonality,
            profile,
            useYearly,
            useWindowMonths,
            useWeekday,
            analysisSeasonalIndex,
            averageDailyDemand,
            baseDailyDemand,
            weekdaySeasonalIndex,
            monthSeasonalIndex,
            purchaseFrom,
            purchaseEnd,
            applyPeakUplift,
            hasSeasonality,
            peakUplift,
            recentPeakDays,
            peakThreshold,
            u));

        if (useYearly)
        {
            calculation.SeasonalProfile = profile.Index.Select(x => Math.Round(x, 3)).ToList();
            calculation.SeasonalSource = profile.Source == SeasonalProfileSources.Group
                ? $"группа «{profile.SourceName}»"
                : "товар";
        }

        var baseSymbol = useYearly ? "d̄₀" : "d̄";
        var forecastFormula = $"F = Σₜ max(0; {baseSymbol} + огр(b × t)) × Kдн(t) × Kмес(t)" + (applyPeakUplift ? " × Kпик" : string.Empty);

        if (daysUntilStart > 0)
        {
            steps.Add(new CalculationStep
            {
                Code = "untilStart",
                Title = "Прогноз продаж до начала периода закупки",
                Formula = forecastFormula.Replace("F =", "F₀ =") + ", t — дни от сегодня до начала закупки",
                Substitution = $"сумма по {daysUntilStart} дн.",
                Result = $"⌈{F(demandUntilStartRaw)}⌉ = {forecastDemandUntilStart} {u}"
            });
        }

        steps.Add(new CalculationStep
        {
            Code = "forecast",
            Title = "Прогноз спроса на период закупки",
            Formula = forecastFormula + ", t — дни периода закупки",
            Substitution = $"сумма по {horizonDays} дн.: {baseSymbol} = {F(baseDailyDemand)}, b = {F(trendPerDay, 4)}, Kдн ≈ {F(weekdaySeasonalIndex)}, Kмес ≈ {F(monthSeasonalIndex)}",
            Result = $"⌈{F(demandHorizonRaw)}⌉ = {forecastDemandOnHorizon} {u}; в среднем f = F / H = {F(forecastDailyDemand)} {u}/день"
        });

        steps.Add(new CalculationStep
        {
            Code = "available",
            Title = "Доступный запас",
            Formula = transitSource switch
            {
                TransitSources.Orders => "S = Q − R + Tзак",
                TransitSources.Sum => "S = Q − R + Tост + Tзак",
                TransitSources.Max => "S = Q − R + max(Tост; Tзак)",
                _ => "S = Q − R + Tост"
            },
            Substitution = transitSource switch
            {
                TransitSources.Orders => $"{quantity} − {reserve} + {ordersTransit}",
                TransitSources.Sum => $"{quantity} − {reserve} + {stockTransit} + {ordersTransit}",
                TransitSources.Max => $"{quantity} − {reserve} + max({stockTransit}; {ordersTransit})",
                _ => $"{quantity} − {reserve} + {stockTransit}"
            },
            Result = $"{availableStock} {u}",
            Note = transitSource == TransitSources.Stocks
                ? string.Empty
                : "Tзак — непринятый остаток заказов в статусах «Отправлен» и «В пути», поступающих до конца периода закупки."
        });

        steps.Add(new CalculationStep
        {
            Code = "stockAtStart",
            Title = "Ожидаемый запас к началу периода закупки",
            Formula = "S₀ = max(0; S − F₀)",
            Substitution = $"max(0; {availableStock} − {forecastDemandUntilStart})",
            Result = $"{stockAtStart} {u}",
            Note = projectedStock < 0 ? $"До начала периода ожидается дефицит {-projectedStock} {u}; упущенный спрос не восполняется." : string.Empty
        });

        steps.Add(new CalculationStep
        {
            Code = "safety",
            Title = "Страховой запас",
            Formula = hasSeasonality ? "SS = ⌈Z × σ × Kпик × √max(1; L)⌉" : "SS = ⌈Z × σ × √max(1; L)⌉",
            Substitution = hasSeasonality
                ? $"⌈{F(serviceLevelZ)} × {F(demandStdDev)} × {F(Math.Max(1, peakUplift))} × √{deliveryDaysForSafety}⌉"
                : $"⌈{F(serviceLevelZ)} × {F(demandStdDev)} × √{deliveryDaysForSafety}⌉",
            Result = $"{safetyStock} {u}"
        });

        steps.Add(new CalculationStep
        {
            Code = "reorderPoint",
            Title = "Точка заказа (справочно)",
            Formula = "ROP = ⌈f × L⌉ + SS",
            Substitution = $"⌈{F(forecastDailyDemand)} × {product.DeliveryDays}⌉ + {safetyStock}",
            Result = $"{reorderPoint} {u}",
            Note = "Уровень запаса, при котором нужно размещать заказ с учётом срока поставки.",
            Applied = false
        });

        steps.Add(new CalculationStep
        {
            Code = "need",
            Title = "Потребность к закупке",
            Formula = "Qп = max(0; F + SS − S₀)",
            Substitution = $"max(0; {forecastDemandOnHorizon} + {safetyStock} − {stockAtStart})",
            Result = $"{needQuantity} {u}"
        });

        if (storageLimitApplicable)
        {
            steps.Add(new CalculationStep
            {
                Code = "storageLife",
                Title = "Ограничение сроком годности",
                Formula = "Qг = max(0; ⌈f × Tг⌉ − S₀); Qр = min(Qп; Qг)",
                Substitution = $"max(0; ⌈{F(forecastDailyDemand)} × {product.StorageLife}⌉ − {stockAtStart}) = {storageLimit}; min({needQuantity}; {storageLimit})",
                Result = $"{calculatedQuantity} {u}",
                Applied = storageLimit < needQuantity,
                Note = storageLimit < needQuantity ? "Ограничение сработало: больше товара не успеет продаться до окончания срока годности." : "Ограничение не повлияло на результат."
            });
        }

        if (minPurchase > 0)
        {
            steps.Add(new CalculationStep
            {
                Code = "minimum",
                Title = "Обязательный минимум закупки",
                Formula = "Qм = max(Qр; Qmin)",
                Substitution = $"max({calculatedQuantity}; {minPurchase})",
                Result = $"{withMinimum} {u}",
                Applied = minApplied
            });
        }

        if (ratio > 1)
        {
            steps.Add(new CalculationStep
            {
                Code = "rounding",
                Title = "Округление до единицы закупки",
                Formula = "Q = ⌈Qм / k⌉ × k",
                Substitution = $"⌈{withMinimum} / {ratio}⌉ × {ratio}",
                Result = $"{finalQuantity} {u} = {finalQuantity / ratio} {purchaseUnitName}",
                Applied = finalQuantity != withMinimum
            });
        }

        if (anomalies.AppliedDays > 0)
        {
            calculation.Notes.Add(
                $"Из истории исключены аномальные продажи: {anomalies.AppliedDays} дн., {anomalies.ExcludedQuantity} {u}");
        }

        return new ProductForecastContext(
            product.Id,
            product.Name,
            branch.Id,
            string.IsNullOrWhiteSpace(branch.Name) ? branch.Id : branch.Name,
            unitName,
            purchaseUnitName,
            ratio,
            purchaseFrom,
            purchaseFrom,
            purchaseEnd.AddDays(-1),
            horizonDays,
            product.DeliveryDays,
            product.StorageLife,
            availableStock,
            reserve,
            transit,
            historyDays,
            totalDemand,
            activeDemandDays,
            Math.Round(averageDailyDemand, 2),
            maxDailyDemand,
            Math.Round(demandStdDev, 2),
            Math.Round(trendPerDay, 4),

            Math.Round(weekdaySeasonalIndex, 2),
            Math.Round(monthSeasonalIndex, 2),
            hasSeasonality,
            Math.Round(peakThreshold, 2),
            recentPeakDays,
            Math.Round(peakUplift, 2),

            forecastDemandUntilStart,
            forecastDemandOnHorizon,
            Math.Round(forecastDailyDemand, 2),
            safetyStock,
            reorderPoint,
            projectedStock,
            needPurchase,
            calculatedQuantity,
            minPurchase,
            minApplied,
            finalQuantity,
            string.Empty,
            groupPath,
            categoryName,
            anomalies.AppliedDays,
            anomalies.ExcludedQuantity,
            calculation);
    }

    private sealed record OrderTransit(int Quantity, List<int> Numbers);

    private static CalculationStep BuildSeasonalityStep(
        SeasonalitySettings settings,
        SeasonalProfile profile,
        bool useYearly,
        bool useWindowMonths,
        bool useWeekday,
        double analysisIndex,
        double average,
        double baseAverage,
        double weekdayIndex,
        double monthIndex,
        DateTime purchaseFrom,
        DateTime purchaseEnd,
        bool applyPeakUplift,
        bool hasPeaks,
        double peakUplift,
        int peakDays,
        double peakThreshold,
        string unit)
    {
        var peaks = applyPeakUplift
            ? $"пиковый коэффициент Kпик = {F(peakUplift)} (дней пиков: {peakDays}, порог 1,5 × d̄ = {F(peakThreshold)})"
            : hasPeaks
                ? $"пики спроса есть (дней: {peakDays}), Kпик = {F(peakUplift)} учитывается только в страховом запасе"
                : "выраженных пиков спроса нет";

        var weekday = useWeekday ? $"Kдн ≈ {F(weekdayIndex)}" : "Kдн = 1 (не учитывается)";

        if (useYearly)
        {
            var months = new List<string>();

            for (var m = new DateTime(purchaseFrom.Year, purchaseFrom.Month, 1); m < purchaseEnd; m = m.AddMonths(1))
            {
                months.Add($"{Ru.DateTimeFormat.GetAbbreviatedMonthName(m.Month).TrimEnd('.')} {F(profile[m.Month])}");
            }

            var source = profile.Source == SeasonalProfileSources.Group
                ? $"профиль группы «{profile.SourceName}»"
                : "профиль товара";

            return new CalculationStep
            {
                Code = "seasonality",
                Title = "Сезонность (годовой профиль)",
                Formula = "Kмес(m) = огр(1 + α × (Kсыр(m) − 1)); Kсыр(m) — медиана отношений продаж месяца m к скользящей средней по годам; d̄₀ = d̄ / K̄анализ",
                Substitution =
                    $"{source}, {profile.Months} мес. истории ({profile.Method}), α = {F(settings.Strength)}, границы {F(settings.MinIndex)}–{F(settings.MaxIndex)}; " +
                    $"K̄анализ = {F(analysisIndex)}; d̄₀ = {F(average)} / {F(analysisIndex)} = {F(baseAverage)} {unit}/день; " +
                    $"Kмес периода закупки: {string.Join(", ", months)} (в среднем {F(monthIndex)}); {weekday}",
                Result = peaks,
                Note = "Продажи периода анализа очищаются от сезонности его месяцев и переносятся на месяцы закупки. Пиковый коэффициент применяется к прогнозу только при горизонте до 14 дней."
            };
        }

        if (useWindowMonths)
        {
            return new CalculationStep
            {
                Code = "seasonality",
                Title = "Сезонность",
                Formula = "Kдн = d̄(день недели) / d̄(все дни недели); Kмес = d̄(месяц) / d̄(все месяцы периода анализа); 0,25 ≤ K ≤ 3",
                Substitution = $"средние за период закупки: {weekday}, Kмес = {F(monthIndex)}",
                Result = peaks,
                Note = "Индекс месяца считается только по периоду анализа; месяцы вне этого периода получают K = 1."
            };
        }

        var reason = settings.Mode == SeasonalityModes.Yearly
            ? $"годовой профиль не построен: меньше {Math.Max(12, settings.MinMonths)} мес. истории у товара и его группы"
            : "сезонность месяцев выключена в настройках";

        return new CalculationStep
        {
            Code = "seasonality",
            Title = "Сезонность",
            Formula = "Kмес = 1",
            Substitution = $"{reason}; {weekday}",
            Result = peaks,
            Note = "Пиковый коэффициент применяется к прогнозу только при горизонте до 14 дней.",
            Applied = useWeekday || applyPeakUplift
        };
    }

    private static string F(double value, int digits = 2) =>
        Math.Round(value, digits).ToString("0.####", Ru);

    public static int RoundUpToRatio(int quantity, int ratio)
    {
        if (quantity <= 0 || ratio <= 1)
        {
            return Math.Max(0, quantity);
        }

        return (int)Math.Ceiling(quantity / (double)ratio) * ratio;
    }

    /// <summary>
    /// Детерминированное пояснение на русском — используется, если ИИ-модель
    /// недоступна или не вернула позицию.
    /// </summary>
    public static string BuildFallbackReason(ProductForecastContext context)
    {
        var unit = context.UnitName;
        var parts = new List<string>();

        if (context.CalculatedQuantity > 0)
        {
            parts.Add(
                $"Прогноз спроса на период {context.PurchaseFrom:dd.MM.yyyy}–{context.PurchaseTo:dd.MM.yyyy} " +
                $"— {context.ForecastDemandToTargetDate} {unit}, страховой запас {context.SafetyStock} {unit}, " +
                $"ожидаемый остаток к началу периода {Math.Max(0, context.ProjectedStockAtTargetDate)} {unit}.");
        }
        else
        {
            parts.Add("Расчётной потребности на выбранный период нет.");
        }

        if (context.AnomalyDays > 0)
        {
            parts.Add(
                $"Из истории исключены аномальные продажи ({context.AnomalyDays} дн., {context.AnomalyExcludedQuantity} {unit}).");
        }

        if (context.MinPurchaseApplied)
        {
            parts.Add($"Применён обязательный минимум закупки {context.MinPurchaseQuantity} {unit}.");
        }

        if (context.PurchaseUnitRatio > 1)
        {
            parts.Add(
                $"Количество округлено до {context.PrecalculatedQuantity / context.PurchaseUnitRatio} " +
                $"{context.PurchaseUnitName} по {context.PurchaseUnitRatio} {unit}.");
        }

        return string.Join(" ", parts).Replace("..", ".");
    }

    public async Task SaveRecommendationsAsync(
        RecommendationPrompt prompt,
        IReadOnlyList<ProductForecastContext> contexts,
        CancellationToken cancellationToken = default) =>
        await SaveRecommendationsAsync(prompt, contexts, null, cancellationToken);

    /// <summary>
    /// Сохраняет рекомендации и подбирает поставщиков. Ручной выбор поставщика
    /// из заменяемых рекомендаций переносится в новые, если у поставщика есть действующая цена.
    /// </summary>
    public async Task SaveRecommendationsAsync(
        RecommendationPrompt prompt,
        IReadOnlyList<ProductForecastContext> contexts,
        SupplierSelectionSettings? supplierSettings,
        CancellationToken cancellationToken = default)
    {
        var branchIds = prompt.BranchIds.ToList();

        var recommendations = contexts.Select(context =>
        {
            var ratio = Math.Max(1, context.PurchaseUnitRatio);
            var calculation = context.Calculation;

            if (calculation is not null)
            {
                calculation.FinalQuantity = context.PrecalculatedQuantity;

                if (calculation.CalculatedTotal != context.PrecalculatedQuantity)
                {
                    calculation.Steps.Add(new CalculationStep
                    {
                        Code = "ai",
                        Title = "Корректировка ИИ-моделью",
                        Formula = "Q = кратно k, Qmin ≤ Q ≤ Qрасч",
                        Substitution = $"модель предложила {context.PrecalculatedQuantity}; допустимо {Math.Min(context.MinPurchaseQuantity, calculation.CalculatedTotal)}–{calculation.CalculatedTotal}",
                        Result = $"{context.PrecalculatedQuantity} {context.UnitName}",
                        Note = "ИИ-модель может только уменьшить расчётное количество, но не ниже обязательного минимума."
                    });
                }
            }

            return new Recommendation
            {
                Id = Guid.NewGuid().ToString(),
                Date = prompt.TargetDate,
                ProductId = context.ProductId,
                BranchId = context.BranchId,
                Quantity = context.PrecalculatedQuantity,
                CalculatedQuantity = context.CalculatedQuantity,
                MinPurchaseQuantity = context.MinPurchaseQuantity,
                PurchaseUnitQuantity = context.PrecalculatedQuantity / ratio,
                Reason = context.Reason,
                AnalysisFrom = prompt.AnalysisFrom,
                AnalysisTo = prompt.AnalysisTo,
                PurchaseFrom = prompt.PurchaseFrom,
                PurchaseTo = prompt.PurchaseTo,
                PurchasePeriod = prompt.PurchasePeriod,
                Calculation = calculation
            };
        }).ToList();

        // Замена рекомендаций пересчитываемых филиалов выполняется атомарно:
        // при ошибке остаются прежние рекомендации.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        var replaced = _db.Recommendations.Where(x => branchIds.Contains(x.BranchId));

        // При отборе по группам или категориям заменяются только рекомендации отобранных товаров.
        if (prompt.ProductScope is not null)
        {
            var productIds = prompt.ProductScope.ToList();
            replaced = replaced.Where(x => productIds.Contains(x.ProductId));
        }

        if (_suppliers is not null && supplierSettings is not null)
        {
            await AssignSuppliersAsync(prompt, recommendations, replaced, supplierSettings, cancellationToken);
        }

        // Связь с черновиками заказов переносится на новые рекомендации того же товара и филиала,
        // чтобы после пересчёта позиции не попали в заказы повторно (отправленные заказы
        // учитываются в расчёте как товар в пути).
        var draftLinks = await (
                from old in replaced.AsNoTracking()
                join order in _db.PurchaseOrders.AsNoTracking() on old.PurchaseOrderId equals order.Id
                where order.Status == PurchaseOrderStatuses.Draft
                select new { old.ProductId, old.BranchId, order.Id, order.Number })
            .ToListAsync(cancellationToken);

        foreach (var link in draftLinks)
        {
            var target = recommendations.FirstOrDefault(x => x.ProductId == link.ProductId && x.BranchId == link.BranchId);

            if (target is not null)
            {
                target.PurchaseOrderId = link.Id;
                target.PurchaseOrderNumber = link.Number;
            }
        }

        await replaced.ExecuteDeleteAsync(cancellationToken);

        _db.Recommendations.AddRange(recommendations);
        await _db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        _db.ChangeTracker.Clear();
    }

    private async Task AssignSuppliersAsync(
        RecommendationPrompt prompt,
        List<Recommendation> recommendations,
        IQueryable<Recommendation> replaced,
        SupplierSelectionSettings settings,
        CancellationToken cancellationToken)
    {
        var manual = (await replaced
                .AsNoTracking()
                .Where(x => x.SupplierSelection == SupplierSelectionModes.Manual && x.SupplierId != null)
                .Select(x => new { x.ProductId, x.BranchId, x.SupplierId })
                .ToListAsync(cancellationToken))
            .GroupBy(x => (x.ProductId, x.BranchId))
            .ToDictionary(g => g.Key, g => g.First().SupplierId!);

        if (!settings.AutoSelect && manual.Count == 0)
        {
            return;
        }

        var catalog = await _suppliers!.LoadCatalogAsync(
            settings,
            prompt.TargetDate,
            recommendations.Select(x => x.ProductId).ToList(),
            cancellationToken);

        if (catalog.IsEmpty)
        {
            return;
        }

        foreach (var recommendation in recommendations)
        {
            SupplierChoice? choice = null;

            if (manual.TryGetValue((recommendation.ProductId, recommendation.BranchId), out var supplierId))
            {
                choice = _suppliers.ChooseManual(catalog, recommendation.ProductId, recommendation.BranchId,
                    recommendation.Quantity, supplierId, "ранее");
            }

            if (choice is null && settings.AutoSelect)
            {
                choice = _suppliers.Choose(catalog, recommendation.ProductId, recommendation.BranchId, recommendation.Quantity);
            }

            if (choice is not null)
            {
                SupplierSelectionService.Apply(recommendation, choice);
            }
        }
    }

    private static string NormalizeBranch(string? branchId) =>
        string.IsNullOrWhiteSpace(branchId) ? Branch.DefaultId : branchId;

    private static string GetUnitName(
        IReadOnlyDictionary<string, Unit> units,
        string? unitId,
        string fallback)
    {
        if (unitId is not null && units.TryGetValue(unitId, out var unit))
        {
            return string.IsNullOrWhiteSpace(unit.ShortName) ? unit.Name : unit.ShortName;
        }

        return fallback;
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static double AverageIndex(DateTime from, DateTime to, Func<DateTime, double> index)
    {
        double sum = 0;
        var count = 0;

        for (var day = from; day < to; day = day.AddDays(1))
        {
            sum += index(day);
            count++;
        }

        return count == 0 ? 1.0 : sum / count;
    }

    private static double CalculateStdDev(IEnumerable<int> values)
    {
        var list = values.ToList();

        if (list.Count < 2)
        {
            return 0;
        }

        var average = list.Average();
        var variance = list.Sum(x => Math.Pow(x - average, 2)) / (list.Count - 1);

        return Math.Sqrt(variance);
    }

    private static double CalculateTrend(IReadOnlyDictionary<DateTime, int> dailyDemand) =>
        CalculateTrend(dailyDemand.ToDictionary(x => x.Key, x => (double)x.Value));

    private static double CalculateTrend(
        IReadOnlyDictionary<DateTime, double> dailyDemand)
    {
        if (dailyDemand.Count < 2)
        {
            return 0;
        }

        var points = dailyDemand
            .OrderBy(x => x.Key)
            .Select((x, i) => (X: (double)i, Y: x.Value))
            .ToList();

        var averageX = points.Average(x => x.X);
        var averageY = points.Average(x => x.Y);

        var numerator = points.Sum(x => (x.X - averageX) * (x.Y - averageY));
        var denominator = points.Sum(x => Math.Pow(x.X - averageX, 2));

        return denominator == 0 ? 0 : numerator / denominator;
    }

    private static double CalculateSeasonalIndex<TKey>(
        IReadOnlyDictionary<TKey, double> averageByKey,
        TKey key)
        where TKey : notnull
    {
        if (averageByKey.Count == 0)
        {
            return 1.0;
        }

        var overallAverage = averageByKey.Values.Average();

        if (overallAverage <= 0)
        {
            return 1.0;
        }

        var targetAverage = averageByKey.GetValueOrDefault(key, overallAverage);

        return Math.Clamp(targetAverage / overallAverage, 0.25, 3.0);
    }

    private static (bool HasSeasonality, double PeakThreshold, int PeakDays, double PeakUplift)
        DetectPeaks(
            IReadOnlyDictionary<DateTime, int> dailyDemand,
            double averageDailyDemand)
    {
        if (averageDailyDemand <= 0 || dailyDemand.Count < 14)
        {
            return (false, averageDailyDemand, 0, 1.0);
        }

        var threshold = averageDailyDemand * 1.5;

        var peakDays = dailyDemand
            .Where(x => x.Value >= threshold)
            .ToList();

        if (peakDays.Count == 0)
        {
            return (false, threshold, 0, 1.0);
        }

        var peakAverage = peakDays.Average(x => x.Value);
        var peakUplift = Math.Clamp(peakAverage / averageDailyDemand, 1.0, 3.0);

        var hasSeasonality = peakDays.Count >= 3;

        return (hasSeasonality, threshold, peakDays.Count, peakUplift);
    }
}

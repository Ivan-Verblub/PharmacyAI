using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

/// <summary>Годовой профиль сезонности: индексы 12 месяцев (январь — индекс 0).</summary>
public class SeasonalProfile
{
    public static readonly SeasonalProfile Flat = new() { Source = SeasonalProfileSources.None };

    /// <summary>Итоговые индексы месяцев (после силы учёта и границ).</summary>
    public double[] Index { get; set; } = Enumerable.Repeat(1.0, 12).ToArray();

    /// <summary>Индексы до применения силы учёта и границ.</summary>
    public double[] RawIndex { get; set; } = Enumerable.Repeat(1.0, 12).ToArray();

    /// <summary>Product | Group | None.</summary>
    public string Source { get; set; } = SeasonalProfileSources.None;

    /// <summary>Наименование группы, по которой построен профиль.</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>Полных месяцев истории в профиле.</summary>
    public int Months { get; set; }

    /// <summary>Метод: «скользящая средняя 2×12» или «отношение к среднему».</summary>
    public string Method { get; set; } = string.Empty;

    public bool HasData => Source != SeasonalProfileSources.None;

    public double this[int month] => Index[(month - 1) % 12];

    /// <summary>Средний индекс по дням диапазона [from; to).</summary>
    public double Average(DateTime from, DateTime to)
    {
        if (to <= from)
        {
            return 1;
        }

        double sum = 0;
        var days = 0;

        for (var day = from; day < to; day = day.AddDays(1))
        {
            sum += this[day.Month];
            days++;
        }

        return days == 0 ? 1 : sum / days;
    }

    /// <summary>Размах сезонности: max − min индексов.</summary>
    public double Amplitude => Index.Max() - Index.Min();
}

public static class SeasonalProfileSources
{
    public const string Product = "Product";
    public const string Group = "Group";
    public const string None = "None";
}

/// <summary>Строка отчёта «Сезонность».</summary>
public class SeasonalityReportRow
{
    public string ProductId { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string GroupPath { get; set; } = string.Empty;
    public string Source { get; set; } = SeasonalProfileSources.None;
    public string SourceName { get; set; } = string.Empty;
    public int Months { get; set; }
    public string Method { get; set; } = string.Empty;
    public double[] Index { get; set; } = [];
    public double[] RawIndex { get; set; } = [];

    /// <summary>Продажи по месяцам года (сумма за все годы истории).</summary>
    public int[] MonthlySales { get; set; } = [];

    public int PeakMonth { get; set; }
    public int LowMonth { get; set; }
    public double Amplitude { get; set; }
}

public class SeasonalityReport
{
    public DateTime HistoryFrom { get; set; }
    public DateTime HistoryTo { get; set; }
    public SeasonalitySettings Settings { get; set; } = new();
    public List<SeasonalityReportRow> Rows { get; set; } = [];
}

/// <summary>
/// Расчёт сезонных индексов месяцев по многолетней истории продаж.
/// <para>
/// Ряд — средние дневные продажи по полным месяцам (сумма продаж месяца / число дней),
/// все филиалы организации вместе. При истории от 24 месяцев индекс месяца —
/// отношение к центрированной скользящей средней 2×12 (убирает тренд), при меньшей —
/// отношение к среднему за всю историю. Индексы усредняются по одноимённым месяцам
/// разных лет, нормируются к среднему 1, затем ослабляются силой учёта α
/// и ограничиваются границами: K = огр(1 + α × (Kсыр − 1)).
/// </para>
/// </summary>
public class SeasonalityService
{
    /// <summary>Минимум средних продаж в месяц для собственного профиля товара.</summary>
    private const double MinMonthlySalesForProduct = 3;

    private readonly PharmacyDbContext _db;

    public SeasonalityService(PharmacyDbContext db)
    {
        _db = db;
    }

    /// <summary>Границы истории: полные месяцы до начала текущего месяца.</summary>
    public static (DateTime From, DateTime To) GetHistoryRange(DateTime today, SeasonalitySettings settings)
    {
        var to = new DateTime(today.Year, today.Month, 1);
        var years = Math.Clamp(settings.HistoryYears, 1, 5);
        return (to.AddYears(-years), to);
    }

    /// <summary>Профили для товаров (ключ — товар).</summary>
    public async Task<Dictionary<string, SeasonalProfile>> BuildProfilesAsync(
        IReadOnlyCollection<Product> products,
        IReadOnlyList<ProductGroup> groups,
        SeasonalitySettings settings,
        DateTime today,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, SeasonalProfile>();

        if (settings.Mode != SeasonalityModes.Yearly || products.Count == 0)
        {
            return result;
        }

        var (from, to) = GetHistoryRange(today, settings);
        var series = await LoadMonthlySeriesAsync(from, to, cancellationToken);
        var groupById = groups.ToDictionary(x => x.Id);
        var groupNames = ProductGroupTree.Flatten(groups).ToDictionary(x => x.Id, x => x.Path);
        var groupCache = new Dictionary<string, SeasonalProfile?>();

        // Товары каждой группы (с подгруппами) — для профиля группы.
        var allProducts = await _db.Products.AsNoTracking()
            .Select(x => new { x.Id, x.GroupId })
            .ToListAsync(cancellationToken);

        SeasonalProfile? GroupProfile(string groupId)
        {
            if (groupCache.TryGetValue(groupId, out var cached))
            {
                return cached;
            }

            var ids = ProductGroupTree.WithDescendants(groups, groupId).ToHashSet();
            var members = allProducts.Where(x => x.GroupId != null && ids.Contains(x.GroupId)).Select(x => x.Id).ToList();
            var sum = SumSeries(members.Select(id => series.GetValueOrDefault(id)).Where(x => x is not null)!, from, to);
            var profile = sum is null ? null : Build(sum, from, settings, requireVolume: false);

            if (profile is not null)
            {
                profile.Source = SeasonalProfileSources.Group;
                profile.SourceName = groupNames.GetValueOrDefault(groupId, groupId);
            }

            groupCache[groupId] = profile;
            return profile;
        }

        foreach (var product in products)
        {
            SeasonalProfile? profile = null;

            if (settings.Level != SeasonalityLevels.Group
                && series.TryGetValue(product.Id, out var own))
            {
                profile = Build(own, from, settings, requireVolume: true);

                if (profile is not null)
                {
                    profile.Source = SeasonalProfileSources.Product;
                }
            }

            if (profile is null && settings.Level != SeasonalityLevels.Product && product.GroupId is not null)
            {
                // Группа товара, при нехватке данных — родительские группы.
                var groupId = product.GroupId;
                var guard = 0;

                while (groupId is not null && profile is null && guard++ < 32)
                {
                    profile = GroupProfile(groupId);
                    groupId = groupById.TryGetValue(groupId, out var g) ? g.ParentId : null;
                }
            }

            result[product.Id] = profile ?? SeasonalProfile.Flat;
        }

        return result;
    }

    /// <summary>Отчёт по сезонности товаров.</summary>
    public async Task<SeasonalityReport> BuildReportAsync(
        SeasonalitySettings settings,
        string? groupId,
        string? search,
        CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;
        var groups = await _db.ProductGroups.AsNoTracking().ToListAsync(cancellationToken);
        var groupPaths = ProductGroupTree.Flatten(groups).ToDictionary(x => x.Id, x => x.Path);

        var query = _db.Products.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(groupId))
        {
            var ids = ProductGroupTree.WithDescendants(groups, groupId).ToList();
            query = query.Where(x => x.GroupId != null && ids.Contains(x.GroupId));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern) || EF.Functions.ILike(x.Id, pattern));
        }

        var products = await query.OrderBy(x => x.Name).ToListAsync(cancellationToken);

        // Для отчёта профиль строится всегда, даже если в настройках учёт выключен.
        var reportSettings = SettingsJson.Clone(settings);
        reportSettings.Mode = SeasonalityModes.Yearly;

        var profiles = await BuildProfilesAsync(products, groups, reportSettings, today, cancellationToken);
        var (from, to) = GetHistoryRange(today, reportSettings);
        var series = await LoadMonthlySeriesAsync(from, to, cancellationToken);

        var report = new SeasonalityReport
        {
            HistoryFrom = from,
            HistoryTo = to.AddDays(-1),
            Settings = reportSettings
        };

        foreach (var product in products)
        {
            var profile = profiles.GetValueOrDefault(product.Id) ?? SeasonalProfile.Flat;
            var sales = new int[12];

            if (series.TryGetValue(product.Id, out var own))
            {
                foreach (var (month, quantity) in own)
                {
                    sales[month.Month - 1] += quantity;
                }
            }

            var index = profile.Index;

            report.Rows.Add(new SeasonalityReportRow
            {
                ProductId = product.Id,
                ProductName = product.Name,
                GroupPath = product.GroupId is not null ? groupPaths.GetValueOrDefault(product.GroupId, string.Empty) : string.Empty,
                Source = profile.Source,
                SourceName = profile.SourceName,
                Months = profile.Months,
                Method = profile.Method,
                Index = index.Select(x => Math.Round(x, 3)).ToArray(),
                RawIndex = profile.RawIndex.Select(x => Math.Round(x, 3)).ToArray(),
                MonthlySales = sales,
                PeakMonth = profile.HasData ? Array.IndexOf(index, index.Max()) + 1 : 0,
                LowMonth = profile.HasData ? Array.IndexOf(index, index.Min()) + 1 : 0,
                Amplitude = Math.Round(profile.Amplitude, 3)
            });
        }

        return report;
    }

    /// <summary>Продажи по месяцам: товар → (первое число месяца → количество).</summary>
    private async Task<Dictionary<string, SortedDictionary<DateTime, int>>> LoadMonthlySeriesAsync(
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken)
    {
        var rows = await _db.Flows.AsNoTracking()
            .Where(x => x.Date >= from && x.Date < to)
            .GroupBy(x => new { x.ProductId, x.Date.Year, x.Date.Month })
            .Select(g => new
            {
                g.Key.ProductId,
                g.Key.Year,
                g.Key.Month,
                Quantity = g.Sum(y => y.QuantityOutcome > 0 ? y.QuantityOutcome : 0)
            })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(x => x.ProductId)
            .ToDictionary(
                x => x.Key,
                x => new SortedDictionary<DateTime, int>(
                    x.ToDictionary(y => new DateTime(y.Year, y.Month, 1), y => y.Quantity)));
    }

    private static SortedDictionary<DateTime, int>? SumSeries(
        IEnumerable<SortedDictionary<DateTime, int>> items,
        DateTime from,
        DateTime to)
    {
        var sum = new SortedDictionary<DateTime, int>();

        foreach (var item in items)
        {
            foreach (var (month, quantity) in item)
            {
                sum[month] = sum.GetValueOrDefault(month) + quantity;
            }
        }

        return sum.Count == 0 ? null : sum;
    }

    /// <summary>Строит профиль по ряду месячных продаж или возвращает null при нехватке данных.</summary>
    internal static SeasonalProfile? Build(
        SortedDictionary<DateTime, int> monthly,
        DateTime historyFrom,
        SeasonalitySettings settings,
        bool requireVolume)
    {
        if (monthly.Count == 0 || monthly.Values.Sum() <= 0)
        {
            return null;
        }

        // Ряд начинается с первого месяца с продажами; месяцы без продаж — нули.
        var first = monthly.First(x => x.Value > 0).Key;

        if (first < historyFrom)
        {
            first = historyFrom;
        }

        var last = monthly.Keys.Max();
        var months = new List<DateTime>();

        for (var m = first; m <= last; m = m.AddMonths(1))
        {
            months.Add(m);
        }

        var minMonths = Math.Clamp(settings.MinMonths, 12, 60);

        if (months.Count < minMonths)
        {
            return null;
        }

        if (requireVolume && months.Sum(m => monthly.GetValueOrDefault(m)) / (double)months.Count < MinMonthlySalesForProduct)
        {
            return null;
        }

        // Средние дневные продажи месяца — устраняют разную длину месяцев.
        var values = months
            .Select(m => monthly.GetValueOrDefault(m) / (double)DateTime.DaysInMonth(m.Year, m.Month))
            .ToArray();

        var ratios = Enumerable.Range(0, 12).Select(_ => new List<double>()).ToArray();
        string method;

        if (values.Length >= 24)
        {
            method = "скользящая средняя 2×12";

            for (var t = 6; t < values.Length - 6; t++)
            {
                // Центрированная скользящая средняя 2×12.
                var cma = (0.5 * values[t - 6] + values.Skip(t - 5).Take(11).Sum() + 0.5 * values[t + 6]) / 12.0;

                if (cma > 0)
                {
                    ratios[months[t].Month - 1].Add(values[t] / cma);
                }
            }
        }
        else
        {
            method = "отношение к среднему";
            var mean = values.Average();

            if (mean <= 0)
            {
                return null;
            }

            for (var t = 0; t < values.Length; t++)
            {
                ratios[months[t].Month - 1].Add(values[t] / mean);
            }
        }

        var raw = ratios
            .Select(x => x.Count == 0 ? 1.0 : Median(x))
            .ToArray();

        var average = raw.Average();

        if (average <= 0)
        {
            return null;
        }

        raw = raw.Select(x => x / average).ToArray();

        var strength = Math.Clamp(settings.Strength, 0, 1);
        var minIndex = Math.Clamp(settings.MinIndex, 0.05, 1);
        var maxIndex = Math.Clamp(settings.MaxIndex, 1, 10);

        var index = raw
            .Select(k => Math.Clamp(1 + strength * (k - 1), minIndex, maxIndex))
            .ToArray();

        return new SeasonalProfile
        {
            Index = index,
            RawIndex = raw,
            Months = months.Count,
            Method = method
        };
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

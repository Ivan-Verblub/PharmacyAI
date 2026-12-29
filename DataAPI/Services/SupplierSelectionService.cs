using System.Globalization;
using DataAPI.Infrastructure;
using DataAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAPI.Services;

/// <summary>
/// Справочные данные для подбора поставщиков: активные поставщики, действующие цены
/// и закрепления. Загружается один раз на расчёт или операцию.
/// </summary>
public sealed class SupplierCatalog
{
    public required SupplierSelectionSettings Settings { get; init; }
    public required DateTime Date { get; init; }
    public required IReadOnlyDictionary<string, Supplier> Suppliers { get; init; }
    public required ILookup<string, SupplierPrice> PricesByProduct { get; init; }
    public required IReadOnlyDictionary<string, ProductSupplier> Pins { get; init; }

    public bool IsEmpty => Suppliers.Count == 0;

    public ProductSupplier? FindPin(string productId, string branchId)
    {
        if (Pins.TryGetValue(ProductSupplier.BuildId(productId, branchId), out var pin))
        {
            return pin;
        }

        return Pins.TryGetValue(ProductSupplier.BuildId(productId, ProductSupplier.AllBranches), out pin)
            ? pin
            : null;
    }
}

/// <summary>Результат подбора поставщика по одной позиции.</summary>
public sealed class SupplierChoice
{
    public SupplierOffer? Selected { get; init; }
    public required string Mode { get; init; }
    public required string Reason { get; init; }
    public decimal? BestPrice { get; init; }
    public required IReadOnlyList<SupplierOffer> Offers { get; init; }

    /// <summary>Шаг пошагового расчёта, описывающий выбор.</summary>
    public CalculationStep? Step { get; init; }
}

/// <summary>
/// Подбор приоритетного поставщика. Порядок: ручной выбор в рекомендации →
/// закреплённый за товаром поставщик → алгоритм из настроек организации.
/// Неактивные поставщики и цены вне периода действия не рассматриваются.
/// </summary>
public class SupplierSelectionService
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly PharmacyDbContext _db;

    public SupplierSelectionService(PharmacyDbContext db)
    {
        _db = db;
    }

    public async Task<SupplierCatalog> LoadCatalogAsync(
        SupplierSelectionSettings settings,
        DateTime? date = null,
        IReadOnlyCollection<string>? productIds = null,
        CancellationToken cancellationToken = default)
    {
        var day = (date ?? DateTime.UtcNow).Date;

        var suppliers = await _db.Suppliers
            .AsNoTracking()
            .Where(x => x.IsActive)
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var pricesQuery = _db.SupplierPrices
            .AsNoTracking()
            .Where(x => (x.ValidFrom == null || x.ValidFrom <= day)
                        && (x.ValidTo == null || x.ValidTo >= day));

        if (productIds is not null)
        {
            var ids = productIds.Distinct().ToList();
            pricesQuery = pricesQuery.Where(x => ids.Contains(x.ProductId));
        }

        if (settings.PriceMaxAgeDays > 0)
        {
            var minUpdated = day.AddDays(-settings.PriceMaxAgeDays);
            pricesQuery = pricesQuery.Where(x => x.UpdatedAt >= minUpdated);
        }

        var prices = await pricesQuery.ToListAsync(cancellationToken);

        var pins = await _db.ProductSuppliers
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        return new SupplierCatalog
        {
            Settings = settings,
            Date = day,
            Suppliers = suppliers,
            PricesByProduct = prices
                .Where(x => suppliers.ContainsKey(x.SupplierId))
                .ToLookup(x => x.ProductId),
            Pins = pins
        };
    }

    /// <summary>Все действующие предложения по товару с оценкой допустимости.</summary>
    public IReadOnlyList<SupplierOffer> BuildOffers(SupplierCatalog catalog, string productId, string branchId, int quantity)
    {
        var settings = catalog.Settings;
        var pin = catalog.FindPin(productId, branchId);
        var offers = new List<SupplierOffer>();

        foreach (var price in catalog.PricesByProduct[productId])
        {
            var supplier = catalog.Suppliers[price.SupplierId];
            var multiplicity = Math.Max(1, price.Multiplicity);
            var orderQuantity = Math.Max(0, quantity);

            if (settings.RespectSupplierLimits && orderQuantity > 0)
            {
                orderQuantity = Math.Max(orderQuantity, price.MinQuantity);
                orderQuantity = RoundUp(orderQuantity, multiplicity);
            }

            var offer = new SupplierOffer
            {
                SupplierId = supplier.Id,
                SupplierName = supplier.Name,
                Priority = supplier.Priority,
                SupplierProductCode = price.SupplierProductCode,
                Price = price.Price,
                MinQuantity = price.MinQuantity,
                Multiplicity = multiplicity,
                Available = price.Available,
                DeliveryDays = price.DeliveryDays ?? supplier.DeliveryDays,
                OrderQuantity = orderQuantity,
                Amount = Math.Round(orderQuantity * price.Price, 2),
                IsPinned = pin?.SupplierId == supplier.Id,
                ValidTo = price.ValidTo
            };

            if (price.Price <= 0)
            {
                offer.Eligible = false;
                offer.Restriction = "цена не указана";
            }
            else if (settings.RequireAvailability && price.Available is { } available && available < orderQuantity)
            {
                offer.Eligible = false;
                offer.Restriction = $"доступно {available}, нужно {orderQuantity}";
            }
            else if (price.Available is 0)
            {
                offer.Eligible = false;
                offer.Restriction = "нет в наличии";
            }

            offers.Add(offer);
        }

        if (settings.OnlyPrioritySuppliers && offers.Any(x => x.Eligible && x.Priority > 0))
        {
            foreach (var offer in offers.Where(x => x.Eligible && x.Priority == 0))
            {
                offer.Eligible = false;
                offer.Restriction = "не приоритетный поставщик";
            }
        }

        var eligible = offers.Where(x => x.Eligible).ToList();

        if (eligible.Count > 0)
        {
            var best = eligible.Min(x => x.Price);
            eligible.Where(x => x.Price == best).ToList().ForEach(x => x.IsBest = true);

            if (settings.Algorithm == SupplierAlgorithms.Weighted)
            {
                ApplyScores(eligible, settings);
            }
        }

        return offers
            .OrderByDescending(x => x.Eligible)
            .ThenBy(x => x.Price)
            .ThenBy(x => x.Priority == 0 ? int.MaxValue : x.Priority)
            .ToList();
    }

    /// <summary>
    /// Подбирает поставщика: закреплённый за товаром, иначе по алгоритму.
    /// Ручной выбор обрабатывается вызывающим кодом (<see cref="ChooseManual"/>).
    /// </summary>
    public SupplierChoice Choose(SupplierCatalog catalog, string productId, string branchId, int quantity)
    {
        var settings = catalog.Settings;
        var offers = BuildOffers(catalog, productId, branchId, quantity);
        var eligible = offers.Where(x => x.Eligible).ToList();
        var bestPrice = eligible.Count > 0 ? eligible.Min(x => x.Price) : (decimal?)null;

        if (offers.Count == 0)
        {
            return new SupplierChoice
            {
                Mode = SupplierSelectionModes.None,
                Reason = "Нет действующих цен активных поставщиков.",
                Offers = offers,
                Step = BuildStep(null, "нет действующих цен", "Поставщик не выбран: загрузите цены поставщиков.", settings)
            };
        }

        var pinned = offers.FirstOrDefault(x => x.IsPinned);

        if (pinned is not null)
        {
            pinned.IsSelected = true;

            var reason = $"Закреплённый за товаром поставщик «{pinned.SupplierName}», цена {Money(pinned.Price)}.";

            if (bestPrice is { } bp && pinned.Price > bp)
            {
                reason += $" Минимальная цена {Money(bp)} — переплата {Money((pinned.Price - bp) * pinned.OrderQuantity)}.";
            }

            if (!pinned.Eligible)
            {
                reason += $" Ограничение: {pinned.Restriction}.";
            }

            return new SupplierChoice
            {
                Selected = pinned,
                Mode = SupplierSelectionModes.Pinned,
                Reason = reason,
                BestPrice = bestPrice,
                Offers = offers,
                Step = BuildStep(pinned, "закреплённый поставщик имеет приоритет над алгоритмом", reason, settings)
            };
        }

        var pin = catalog.FindPin(productId, branchId);
        var pinNote = pin is not null && catalog.Suppliers.TryGetValue(pin.SupplierId, out var pinSupplier)
            ? $" Закреплённый поставщик «{pinSupplier.Name}» не имеет действующей цены."
            : string.Empty;

        if (eligible.Count == 0)
        {
            return new SupplierChoice
            {
                Mode = SupplierSelectionModes.None,
                Reason = "Ни одно предложение не подходит: " +
                         string.Join("; ", offers.Select(x => $"{x.SupplierName} — {x.Restriction}")) + "." + pinNote,
                Offers = offers,
                Step = BuildStep(null, "нет подходящих предложений", "Поставщик не выбран.", settings)
            };
        }

        var (selected, explanation, substitution) = settings.Algorithm switch
        {
            SupplierAlgorithms.MinPrice => ByMinPrice(eligible),
            SupplierAlgorithms.Priority => ByPriority(eligible),
            SupplierAlgorithms.FastestDelivery => ByDelivery(eligible),
            SupplierAlgorithms.Weighted => ByWeight(eligible, settings),
            _ => ByPriorityWithTolerance(eligible, settings)
        };

        selected.IsSelected = true;

        return new SupplierChoice
        {
            Selected = selected,
            Mode = SupplierSelectionModes.Auto,
            Reason = explanation + pinNote,
            BestPrice = bestPrice,
            Offers = offers,
            Step = BuildStep(selected, substitution, explanation + pinNote, settings)
        };
    }

    /// <summary>Ручной выбор: поставщик назначается, даже если не подходит по ограничениям.</summary>
    public SupplierChoice? ChooseManual(SupplierCatalog catalog, string productId, string branchId, int quantity, string supplierId, string userName)
    {
        var offers = BuildOffers(catalog, productId, branchId, quantity);
        var selected = offers.FirstOrDefault(x => x.SupplierId == supplierId);

        if (selected is null)
        {
            return null;
        }

        selected.IsSelected = true;

        var eligible = offers.Where(x => x.Eligible).ToList();
        var bestPrice = eligible.Count > 0 ? eligible.Min(x => x.Price) : (decimal?)null;
        var reason = $"Выбран вручную ({userName}): «{selected.SupplierName}», цена {Money(selected.Price)}.";

        if (bestPrice is { } bp && selected.Price > bp)
        {
            reason += $" Минимальная цена {Money(bp)}.";
        }

        if (!selected.Eligible)
        {
            reason += $" Ограничение: {selected.Restriction}.";
        }

        return new SupplierChoice
        {
            Selected = selected,
            Mode = SupplierSelectionModes.Manual,
            Reason = reason,
            BestPrice = bestPrice,
            Offers = offers,
            Step = BuildStep(selected, "ручной выбор пользователя", reason, catalog.Settings)
        };
    }

    /// <summary>Записывает выбор в рекомендацию и обновляет шаг «Поставщик» в расчёте.</summary>
    public static void Apply(Recommendation recommendation, SupplierChoice choice)
    {
        var selected = choice.Selected;

        recommendation.SupplierId = selected?.SupplierId;
        recommendation.SupplierPrice = selected?.Price;
        recommendation.SupplierQuantity = selected?.OrderQuantity ?? 0;
        recommendation.SupplierAmount = selected?.Amount;
        recommendation.BestPrice = choice.BestPrice;
        recommendation.SupplierSelection = choice.Mode;
        recommendation.SupplierReason = choice.Reason;

        if (recommendation.Calculation is { } calculation && choice.Step is not null)
        {
            calculation.Steps.RemoveAll(x => x.Code == "supplier");
            calculation.Steps.Add(choice.Step);
        }
    }

    public static void Clear(Recommendation recommendation, string reason)
    {
        recommendation.SupplierId = null;
        recommendation.SupplierPrice = null;
        recommendation.SupplierQuantity = 0;
        recommendation.SupplierAmount = null;
        recommendation.BestPrice = null;
        recommendation.SupplierSelection = SupplierSelectionModes.None;
        recommendation.SupplierReason = reason;
        recommendation.Calculation?.Steps.RemoveAll(x => x.Code == "supplier");
    }

    // ---------- Алгоритмы ----------

    private static (SupplierOffer, string, string) ByMinPrice(List<SupplierOffer> offers)
    {
        var selected = offers
            .OrderBy(x => x.Price)
            .ThenBy(PriorityRank)
            .ThenBy(x => x.DeliveryDays)
            .First();

        return (selected,
            $"Минимальная цена {Money(selected.Price)} у «{selected.SupplierName}» среди {Count(offers.Count)}.",
            "Ц = min(" + string.Join("; ", offers.Select(x => Money(x.Price))) + ")");
    }

    private static (SupplierOffer, string, string) ByPriority(List<SupplierOffer> offers)
    {
        var selected = offers
            .OrderBy(PriorityRank)
            .ThenBy(x => x.Price)
            .ThenBy(x => x.DeliveryDays)
            .First();

        var text = selected.Priority > 0
            ? $"Приоритетный поставщик «{selected.SupplierName}» (приоритет {selected.Priority}), цена {Money(selected.Price)}."
            : $"Приоритетных поставщиков нет — выбрана минимальная цена {Money(selected.Price)} у «{selected.SupplierName}».";

        return (selected, text,
            "приоритеты: " + string.Join("; ", offers.Select(x => $"{x.SupplierName} — {PriorityText(x.Priority)}")));
    }

    private static (SupplierOffer, string, string) ByDelivery(List<SupplierOffer> offers)
    {
        var selected = offers
            .OrderBy(x => x.DeliveryDays)
            .ThenBy(x => x.Price)
            .ThenBy(PriorityRank)
            .First();

        return (selected,
            $"Минимальный срок поставки {selected.DeliveryDays} дн. у «{selected.SupplierName}», цена {Money(selected.Price)}.",
            "С = min(" + string.Join("; ", offers.Select(x => $"{x.DeliveryDays} дн.")) + ")");
    }

    private static (SupplierOffer, string, string) ByPriorityWithTolerance(List<SupplierOffer> offers, SupplierSelectionSettings settings)
    {
        var cheapest = offers.OrderBy(x => x.Price).ThenBy(PriorityRank).ThenBy(x => x.DeliveryDays).First();
        var priority = offers.Where(x => x.Priority > 0).OrderBy(x => x.Priority).ThenBy(x => x.Price).FirstOrDefault();
        var tolerance = (decimal)settings.PriceTolerancePercent;
        var limit = Math.Round(cheapest.Price * (1 + tolerance / 100m), 2);

        if (priority is null)
        {
            return (cheapest,
                $"Приоритетных поставщиков с ценой нет — выбрана минимальная цена {Money(cheapest.Price)} у «{cheapest.SupplierName}».",
                $"Цmin = {Money(cheapest.Price)}");
        }

        var substitution = $"Цприор = {Money(priority.Price)}; Цmin × (1 + {Num(settings.PriceTolerancePercent)}%) = " +
                           $"{Money(cheapest.Price)} × {Num(1 + settings.PriceTolerancePercent / 100)} = {Money(limit)}";

        if (priority.Price <= limit)
        {
            var text = $"Приоритетный поставщик «{priority.SupplierName}» (приоритет {priority.Priority}): цена {Money(priority.Price)} " +
                       (priority.Price > cheapest.Price
                           ? $"в пределах допуска {Num(settings.PriceTolerancePercent)}% от минимальной {Money(cheapest.Price)}."
                           : "не выше минимальной.");

            return (priority, text, substitution + " → приоритетный");
        }

        return (cheapest,
            $"Цена приоритетного поставщика «{priority.SupplierName}» {Money(priority.Price)} выше минимальной {Money(cheapest.Price)} " +
            $"более чем на {Num(settings.PriceTolerancePercent)}% — выбран «{cheapest.SupplierName}».",
            substitution + " → минимальная цена");
    }

    private static (SupplierOffer, string, string) ByWeight(List<SupplierOffer> offers, SupplierSelectionSettings settings)
    {
        var selected = offers
            .OrderBy(x => x.Score ?? double.MaxValue)
            .ThenBy(x => x.Price)
            .First();

        return (selected,
            $"Лучшая взвешенная оценка {Num(selected.Score ?? 0)} у «{selected.SupplierName}»: цена {Money(selected.Price)}, " +
            $"срок {selected.DeliveryDays} дн., {PriorityText(selected.Priority)}.",
            string.Join("; ", offers.Select(x => $"{x.SupplierName}: S = {Num(x.Score ?? 0)}")));
    }

    /// <summary>
    /// S = wц·Ц/Цmin + wс·(С+1)/(Сmin+1) + wп·Р/Рmin, где Р — ранг приоритета
    /// (для неприоритетных — максимальный приоритет + 1). Меньшее значение лучше.
    /// </summary>
    private static void ApplyScores(List<SupplierOffer> offers, SupplierSelectionSettings settings)
    {
        var weightSum = settings.PriceWeight + settings.DeliveryWeight + settings.PriorityWeight;

        if (weightSum <= 0)
        {
            weightSum = 1;
        }

        var minPrice = (double)offers.Min(x => x.Price);
        var minDelivery = offers.Min(x => x.DeliveryDays);
        var maxPriority = offers.Max(x => x.Priority);
        double Rank(SupplierOffer x) => x.Priority > 0 ? x.Priority : maxPriority + 1;
        var minRank = offers.Min(Rank);

        foreach (var offer in offers)
        {
            var score = settings.PriceWeight * (minPrice > 0 ? (double)offer.Price / minPrice : 1)
                        + settings.DeliveryWeight * (offer.DeliveryDays + 1.0) / (minDelivery + 1.0)
                        + settings.PriorityWeight * Rank(offer) / minRank;

            offer.Score = Math.Round(score / weightSum, 4);
        }
    }

    private static CalculationStep BuildStep(SupplierOffer? selected, string substitution, string note, SupplierSelectionSettings settings)
    {
        var formula = settings.Algorithm switch
        {
            SupplierAlgorithms.MinPrice => "П = argmin Ц",
            SupplierAlgorithms.Priority => "П = argmin (Р, Ц)",
            SupplierAlgorithms.FastestDelivery => "П = argmin (С, Ц)",
            SupplierAlgorithms.Weighted => "S = wц·Ц/Цmin + wс·(С+1)/(Сmin+1) + wп·Р/Рmin; П = argmin S",
            _ => "П = приоритетный, если Цприор ≤ Цmin × (1 + допуск), иначе argmin Ц"
        };

        return new CalculationStep
        {
            Code = "supplier",
            Title = $"Поставщик ({SupplierAlgorithms.Title(settings.Algorithm).ToLower(Ru)})",
            Formula = formula,
            Substitution = substitution,
            Result = selected is null
                ? "не выбран"
                : $"{selected.SupplierName}: {selected.OrderQuantity} × {Money(selected.Price)} = {Money(selected.Amount)}",
            Note = note +
                   (selected is not null && settings.RespectSupplierLimits && (selected.MinQuantity > 0 || selected.Multiplicity > 1)
                       ? $" Количество к заказу учитывает минимальную партию {selected.MinQuantity} и кратность {selected.Multiplicity}."
                       : string.Empty),
            Applied = selected is not null
        };
    }

    private static int PriorityRank(SupplierOffer x) => x.Priority > 0 ? x.Priority : int.MaxValue;

    private static string PriorityText(int priority) => priority > 0 ? $"приоритет {priority}" : "без приоритета";

    private static int RoundUp(int value, int multiplicity) =>
        multiplicity <= 1 ? value : (int)Math.Ceiling(value / (double)multiplicity) * multiplicity;

    private static string Count(int count) => count switch
    {
        1 => "1 предложения",
        _ => $"{count} предложений"
    };

    public static string Money(decimal value) => value.ToString("#,##0.00", Ru) + " ₽";

    private static string Num(double value) => value.ToString("0.####", Ru);
}

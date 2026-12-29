using System.Globalization;
using DataAPI.Models;

namespace DataAPI.Services.Import;

/// <summary>
/// Преобразование записей пакета в сущности. Ошибки значений собираются с номерами записей:
/// некорректное число или дата не превращаются молча в ноль, а останавливают загрузку пакета.
/// </summary>
public sealed class ImportMapper
{
    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm",
        "dd.MM.yyyy", "dd.MM.yyyy H:mm:ss", "dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy H:mm", "dd.MM.yyyy HH:mm",
        "yyyyMMdd", "yyyyMMddHHmmss"
    ];

    private readonly List<string> _errors = [];
    private ImportSection _section = default!;
    private ImportRow _row = default!;

    public IReadOnlyList<string> Errors => _errors;

    public List<Unit> Units(ImportSection section) => Map(section, () => new Unit
    {
        Id = Text("Id"),
        Code = Text("Code"),
        Name = Text("Name"),
        ShortName = Text("ShortName")
    });

    public List<Branch> Branches(ImportSection section) => Map(section, () => new Branch
    {
        Id = Text("Id"),
        Code = Text("Code"),
        Name = Text("Name"),
        Address = Text("Address"),
        IsActive = Bool("IsActive", true),
        Gln = Text("Gln")
    });

    public List<ProductGroup> ProductGroups(ImportSection section) => Map(section, () => new ProductGroup
    {
        Id = Text("Id"),
        Code = Text("Code"),
        Name = Text("Name"),
        ParentId = Optional("ParentId"),
        SortOrder = Int("SortOrder")
    });

    public List<ProductCategory> ProductCategories(ImportSection section) => Map(section, () => new ProductCategory
    {
        Id = Text("Id"),
        Code = Text("Code"),
        Name = Text("Name"),
        Description = Text("Description")
    });

    public List<Product> Products(ImportSection section) => Map(section, () => new Product
    {
        Id = Text("Id"),
        Name = Text("Name"),
        DeliveryDays = Math.Max(0, Int("DeliveryDays")),
        StorageLife = Math.Max(0, Int("StorageLife")),
        UnitId = Text("UnitId", Unit.DefaultId),
        PurchaseUnitId = Optional("PurchaseUnitId"),
        PurchaseUnitRatio = Math.Max(1, Int("PurchaseUnitRatio", 1)),
        MinPurchaseQuantity = Math.Max(0, Int("MinPurchaseQuantity")),
        GroupId = Optional("GroupId"),
        CategoryId = Optional("CategoryId"),
        Price = Math.Max(0, Decimal("Price"))
    });

    public List<Supplier> Suppliers(ImportSection section) => Map(section, () => new Supplier
    {
        Id = Text("Id"),
        Code = Text("Code"),
        Name = Required("Name"),
        Inn = Text("Inn"),
        Kpp = Text("Kpp"),
        Priority = Math.Max(0, Int("Priority")),
        DeliveryDays = Math.Max(0, Int("DeliveryDays")),
        MinOrderAmount = Math.Max(0, Decimal("MinOrderAmount")),
        Phone = Text("Phone"),
        Email = Text("Email"),
        Address = Text("Address"),
        Comment = Text("Comment"),
        IsActive = Bool("IsActive", true),
        Gln = Text("Gln"),
        OrderChannel = PurchaseOrderChannels.IsValid(Text("OrderChannel")) ? Text("OrderChannel") : PurchaseOrderChannels.Email
    });

    /// <summary>Id цены всегда «поставщик|товар»: одна цена поставщика на товар.</summary>
    public List<SupplierPrice> SupplierPrices(ImportSection section) => Map(section, () =>
    {
        var supplierId = Required("SupplierId");
        var productId = Required("ProductId");
        var price = Decimal("Price");

        if (price < 0)
        {
            Error("Price", "цена не может быть отрицательной");
        }

        var item = new SupplierPrice
        {
            Id = SupplierPrice.BuildId(supplierId, productId),
            SupplierId = supplierId,
            ProductId = productId,
            SupplierProductCode = Text("SupplierProductCode"),
            Price = Math.Max(0, price),
            MinQuantity = Math.Max(0, Int("MinQuantity")),
            Multiplicity = Math.Max(1, Int("Multiplicity", 1)),
            Available = OptionalInt("Available"),
            DeliveryDays = OptionalInt("DeliveryDays"),
            ValidFrom = OptionalDate("ValidFrom"),
            ValidTo = OptionalDate("ValidTo"),
            UpdatedAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)
        };

        if (item.ValidFrom is { } from && item.ValidTo is { } to && from > to)
        {
            Error("ValidTo", "дата окончания действия раньше даты начала");
        }

        return item;
    });

    public List<Stock> Stocks(ImportSection section) => Map(section, () => new Stock
    {
        Id = Text("Id"),
        ProductId = Required("ProductId"),
        BranchId = Text("BranchId", Branch.DefaultId),
        Quantity = Int("Quantity"),
        Reserve = Int("Reserve"),
        Transit = Int("Transit")
    });

    public List<Flow> Flows(ImportSection section) => Map(section, () => new Flow
    {
        Id = Text("Id"),
        Date = Date("Date"),
        ProductId = Required("ProductId"),
        BranchId = Text("BranchId", Branch.DefaultId),
        QuantityIncome = Int("QuantityIncome"),
        QuantityOutcome = Int("QuantityOutcome"),
        ReserveIncome = Int("ReserveIncome"),
        ReserveOutcome = Int("ReserveOutcome")
    });

    /// <summary>Дата границы периода раздела (from/to).</summary>
    public DateTime? PeriodDate(ImportSection section, string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (TryParseDate(value, out var date))
        {
            return date;
        }

        _errors.Add($"{ImportSections.Title(section.Name)}: некорректная дата {name} «{value}».");
        return null;
    }

    private List<T> Map<T>(ImportSection section, Func<T> factory)
    {
        _section = section;
        var result = new List<T>(section.Rows.Count);

        foreach (var row in section.Rows)
        {
            _row = row;
            result.Add(factory());
        }

        return result;
    }

    private void Error(string field, string message)
    {
        if (_errors.Count < 50)
        {
            _errors.Add($"{ImportSections.Title(_section.Name)} ({_section.SourceFile}), запись {_row.Number}, поле {field}: {message}");
        }
        else if (_errors.Count == 50)
        {
            _errors.Add("… и другие ошибки.");
        }
    }

    private string Text(string field, string fallback = "")
    {
        var value = _row.Get(field)?.Trim();
        return string.IsNullOrEmpty(value) ? fallback : value;
    }

    private string? Optional(string field)
    {
        var value = _row.Get(field)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private string Required(string field)
    {
        var value = Text(field);

        if (value.Length == 0)
        {
            Error(field, "обязательное поле не заполнено");
        }

        return value;
    }

    private int Int(string field, int fallback = 0)
    {
        var text = Normalize(_row.Get(field));

        if (text.Length == 0)
        {
            return fallback;
        }

        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            && value == decimal.Truncate(value)
            && value is >= int.MinValue and <= int.MaxValue)
        {
            return (int)value;
        }

        Error(field, $"ожидается целое число, получено «{_row.Get(field)}»");
        return fallback;
    }

    private int? OptionalInt(string field)
    {
        if (Normalize(_row.Get(field)).Length == 0)
        {
            return null;
        }

        return Math.Max(0, Int(field));
    }

    private DateTime? OptionalDate(string field)
    {
        var text = _row.Get(field)?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (TryParseDate(text, out var date))
        {
            return date;
        }

        Error(field, $"ожидается дата (ГГГГ-ММ-ДД или ДД.ММ.ГГГГ), получено «{text}»");
        return null;
    }

    private decimal Decimal(string field)
    {
        var text = Normalize(_row.Get(field));

        if (text.Length == 0)
        {
            return 0;
        }

        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        Error(field, $"ожидается число, получено «{_row.Get(field)}»");
        return 0;
    }

    private bool Bool(string field, bool fallback)
    {
        var text = _row.Get(field)?.Trim().ToLowerInvariant();

        switch (text)
        {
            case null or "":
                return fallback;
            case "true" or "1" or "yes" or "да" or "истина" or "y":
                return true;
            case "false" or "0" or "no" or "нет" or "ложь" or "n":
                return false;
            default:
                Error(field, $"ожидается true/false, получено «{_row.Get(field)}»");
                return fallback;
        }
    }

    private DateTime Date(string field)
    {
        var text = _row.Get(field)?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            Error(field, "обязательное поле не заполнено");
            return DateTime.MinValue;
        }

        if (TryParseDate(text, out var date))
        {
            return date;
        }

        Error(field, $"ожидается дата (ГГГГ-ММ-ДД или ДД.ММ.ГГГГ), получено «{text}»");
        return DateTime.MinValue;
    }

    /// <summary>
    /// Дата как записана в источнике (местное время учётной системы).
    /// Смещение часового пояса, если указано, отбрасывается.
    /// </summary>
    public static bool TryParseDate(string text, out DateTime date)
    {
        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
            return true;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset))
        {
            date = DateTime.SpecifyKind(offset.DateTime, DateTimeKind.Unspecified);
            return true;
        }

        date = default;
        return false;
    }

    /// <summary>Число с точкой или запятой; пробелы (в т.ч. неразрывные) — разделители разрядов.</summary>
    private static string Normalize(string? value) =>
        (value ?? string.Empty).Trim()
        .Replace(" ", string.Empty)
        .Replace("\u00A0", string.Empty)
        .Replace("\u202F", string.Empty)
        .Replace(',', '.');
}

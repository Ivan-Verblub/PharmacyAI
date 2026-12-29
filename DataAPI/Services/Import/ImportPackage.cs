using DataAPI.Common;

namespace DataAPI.Services.Import;

/// <summary>
/// Разделы пакета обмена в порядке загрузки (сначала справочники, на которые ссылаются остальные).
/// </summary>
public static class ImportSections
{
    public const string Units = "units";
    public const string Branches = "branches";
    public const string ProductGroups = "productGroups";
    public const string ProductCategories = "productCategories";
    public const string Products = "products";
    public const string Suppliers = "suppliers";
    public const string SupplierPrices = "supplierPrices";
    public const string Stocks = "stocks";
    public const string Flows = "flows";

    public const string PackageFormat = "PharmacyAI.Exchange";
    public const int PackageVersion = 1;

    public static readonly IReadOnlyList<string> All =
        [Units, Branches, ProductGroups, ProductCategories, Products, Suppliers, SupplierPrices, Stocks, Flows];

    private static readonly Dictionary<string, string> Aliases = BuildAliases();

    public static string Title(string section) => section switch
    {
        Units => "Единицы измерения",
        Branches => "Филиалы",
        ProductGroups => "Группы товаров",
        ProductCategories => "Категории товаров",
        Products => "Товары",
        Suppliers => "Поставщики",
        SupplierPrices => "Цены поставщиков",
        Stocks => "Остатки",
        Flows => "Движения",
        _ => section
    };

    public static string CacheKey(string section) => section switch
    {
        Units => CacheKeys.Units,
        Branches => CacheKeys.Branches,
        ProductGroups => CacheKeys.ProductGroups,
        ProductCategories => CacheKeys.ProductCategories,
        Products => CacheKeys.Products,
        Suppliers => CacheKeys.Suppliers,
        SupplierPrices => CacheKeys.SupplierPrices,
        Stocks => CacheKeys.Stocks,
        Flows => CacheKeys.Flows,
        _ => throw new NotSupportedException(section)
    };

    /// <summary>
    /// Имя раздела по имени файла, элемента XML или ключа JSON. Регистр, «_», «-» и пробелы не учитываются;
    /// понимаются единственное и множественное число, прежние имена (Product, Flow…) и русские названия.
    /// </summary>
    public static string? Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return Aliases.TryGetValue(Normalize(name), out var section) ? section : null;
    }

    public static string Normalize(string name) =>
        new string(name.Where(c => c is not ('_' or '-' or ' ' or '.')).ToArray()).ToLowerInvariant();

    private static Dictionary<string, string> BuildAliases()
    {
        var map = new Dictionary<string, string[]>
        {
            [Units] = ["units", "unit", "единицы", "единицыизмерения", "единица"],
            [Branches] = ["branches", "branch", "филиалы", "филиал", "склады", "склад", "аптеки"],
            [ProductGroups] = ["productgroups", "productgroup", "groups", "group", "группы", "группытоваров"],
            [ProductCategories] = ["productcategories", "productcategory", "categories", "category", "категории", "категориитоваров"],
            [Products] = ["products", "product", "товары", "товар", "номенклатура"],
            [Suppliers] = ["suppliers", "supplier", "vendors", "vendor", "поставщики", "поставщик", "контрагенты"],
            [SupplierPrices] = ["supplierprices", "supplierprice", "prices", "price", "pricelist", "pricelists",
                "ценыпоставщиков", "ценапоставщика", "цены", "прайс", "прайслист", "прайсы"],
            [Stocks] = ["stocks", "stock", "остатки", "остаток"],
            [Flows] = ["flows", "flow", "движения", "движение", "продажи"]
        };

        var result = new Dictionary<string, string>();

        foreach (var (section, aliases) in map)
        {
            foreach (var alias in aliases)
            {
                result[alias] = section;
            }
        }

        return result;
    }
}

/// <summary>Пакет обмена: заголовок и разделы с записями.</summary>
public sealed class ImportPackage
{
    public string? Format { get; set; }
    public int? Version { get; set; }
    public string? Source { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>
    /// Самостоятельный пакет (ZIP или JSON/XML с разделами), а не отдельный файл раздела.
    /// В каталоге каждый пакет загружается отдельно, файлы разделов — вместе одной загрузкой.
    /// </summary>
    public bool IsPackage { get; set; }

    /// <summary>Режим по умолчанию для разделов пакета.</summary>
    public string? Mode { get; set; }

    public Dictionary<string, ImportSection> Sections { get; } = new();

    /// <summary>Файлы, из которых собран пакет.</summary>
    public List<string> Files { get; } = [];

    /// <summary>Добавляет раздел; один раздел не может прийти из двух файлов с записями.</summary>
    public void Add(ImportSection section)
    {
        if (!Sections.TryGetValue(section.Name, out var existing))
        {
            Sections[section.Name] = section;
            return;
        }

        if (existing.HasItems && section.HasItems)
        {
            throw new ImportFormatException(
                $"Раздел «{ImportSections.Title(section.Name)}» встречается в нескольких файлах: {existing.SourceFile} и {section.SourceFile}.");
        }

        // Параметры (режим, период) из одного файла, записи — из другого (например, manifest.json и flows.csv).
        var target = existing.HasItems ? existing : section;
        var other = existing.HasItems ? section : existing;

        target.Mode ??= other.Mode;
        target.From ??= other.From;
        target.To ??= other.To;

        if (target.BranchIds.Count == 0)
        {
            target.BranchIds.AddRange(other.BranchIds);
        }

        target.Delete.AddRange(other.Delete);
        target.HasItems = existing.HasItems || section.HasItems;
        Sections[section.Name] = target;
    }

    public void Merge(ImportPackage other)
    {
        Format ??= other.Format;
        Version ??= other.Version;
        Source ??= other.Source;
        CreatedAt ??= other.CreatedAt;
        Mode ??= other.Mode;

        foreach (var section in other.Sections.Values)
        {
            Add(section);
        }

        Files.AddRange(other.Files);
    }
}

/// <summary>Раздел пакета. Значения полей хранятся строками и приводятся к типам при загрузке.</summary>
public sealed class ImportSection
{
    public ImportSection(string name, string sourceFile)
    {
        Name = name;
        SourceFile = sourceFile;
    }

    public string Name { get; }
    public string SourceFile { get; }

    public string? Mode { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }

    /// <summary>Для режима Period: филиалы, движения которых заменяются (пусто — все).</summary>
    public List<string> BranchIds { get; } = [];

    /// <summary>Записи раздела; ключи полей без учёта регистра.</summary>
    public List<ImportRow> Rows { get; } = [];

    /// <summary>Id записей для удаления (режим Merge).</summary>
    public List<string> Delete { get; } = [];

    /// <summary>Раздел содержит записи (а не только параметры).</summary>
    public bool HasItems { get; set; }
}

/// <summary>Запись раздела: поле → значение. Имена полей сравниваются без учёта регистра, «_», «-» и пробелов.</summary>
public sealed class ImportRow
{
    private readonly Dictionary<string, string?> _values = new();

    public ImportRow(int number)
    {
        Number = number;
    }

    /// <summary>Номер записи в файле (с единицы) для сообщений об ошибках.</summary>
    public int Number { get; }

    public void Set(string field, string? value) => _values[ImportSections.Normalize(field)] = value;

    public string? Get(string field) =>
        _values.TryGetValue(ImportSections.Normalize(field), out var value) ? value : null;

    public bool Has(string field) => _values.ContainsKey(ImportSections.Normalize(field));
}

public sealed class ImportFormatException : Exception
{
    public ImportFormatException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

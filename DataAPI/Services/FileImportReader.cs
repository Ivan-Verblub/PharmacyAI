using DataAPI.Models;
using System.Globalization;
using System.Text.Json;
using System.Xml.Serialization;

namespace DataAPI.Services;

public class FileImportReader
{
    public async Task<List<Product>> ReadProductsAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        return rows.Select(x => new Product
        {
            Id = GetValue(x, "Id"),
            Name = GetValue(x, "Name"),
            DeliveryDays = GetInt(x, "DeliveryDays"),
            StorageLife = GetInt(x, "StorageLife"),
            UnitId = GetValue(x, "UnitId", Unit.DefaultId),
            PurchaseUnitId = string.IsNullOrWhiteSpace(GetValue(x, "PurchaseUnitId"))
                ? null
                : GetValue(x, "PurchaseUnitId"),
            PurchaseUnitRatio = Math.Max(1, GetInt(x, "PurchaseUnitRatio")),
            MinPurchaseQuantity = Math.Max(0, GetInt(x, "MinPurchaseQuantity")),
            GroupId = GetOptional(x, "GroupId"),
            CategoryId = GetOptional(x, "CategoryId"),
            Price = Math.Max(0, GetDecimal(x, "Price"))
        }).ToList();
    }

    /// <summary>Группы товаров: Id, Code, Name, ParentId, SortOrder.</summary>
    public async Task<List<ProductGroup>> ReadProductGroupsAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        var groups = rows.Select(x => new ProductGroup
        {
            Id = GetValue(x, "Id"),
            Code = GetValue(x, "Code"),
            Name = GetValue(x, "Name"),
            ParentId = GetOptional(x, "ParentId"),
            SortOrder = GetInt(x, "SortOrder")
        }).ToList();

        var ids = groups.Select(x => x.Id).ToHashSet();

        // Ссылка на отсутствующую в файле или на саму себя группу — группа верхнего уровня.
        foreach (var group in groups.Where(g => g.ParentId is not null && (g.ParentId == g.Id || !ids.Contains(g.ParentId))))
        {
            group.ParentId = null;
        }

        return groups;
    }

    /// <summary>Категории товаров: Id, Code, Name, Description.</summary>
    public async Task<List<ProductCategory>> ReadProductCategoriesAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        return rows.Select(x => new ProductCategory
        {
            Id = GetValue(x, "Id"),
            Code = GetValue(x, "Code"),
            Name = GetValue(x, "Name"),
            Description = GetValue(x, "Description")
        }).ToList();
    }

    public async Task<List<Flow>> ReadFlowsAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        return rows.Select(x => new Flow
        {
            Id = GetValue(x, "Id"),
            Date = GetDate(x, "Date"),
            ProductId = GetValue(x, "ProductId"),
            BranchId = GetValue(x, "BranchId", Branch.DefaultId),
            QuantityIncome = GetInt(x, "QuantityIncome"),
            QuantityOutcome = GetInt(x, "QuantityOutcome"),
            ReserveIncome = GetInt(x, "ReserveIncome"),
            ReserveOutcome = GetInt(x, "ReserveOutcome")
        }).ToList();
    }

    public async Task<List<Stock>> ReadStocksAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        return rows.Select(x => new Stock
        {
            Id = GetValue(x, "Id"),
            ProductId = GetValue(x, "ProductId"),
            BranchId = GetValue(x, "BranchId", Branch.DefaultId),
            Quantity = GetInt(x, "Quantity"),
            Reserve = GetInt(x, "Reserve"),
            Transit = GetInt(x, "Transit")
        }).ToList();
    }

    public async Task<List<Branch>> ReadBranchesAsync(
    ImportSettings settings,
    CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        return rows.Select(x => new Branch
        {
            Id = GetValue(x, "Id"),
            Code = GetValue(x, "Code"),
            Name = GetValue(x, "Name"),
            Address = GetValue(x, "Address"),
            IsActive = ReadIsActive(x)
        }).ToList();
    }

    public async Task<List<Unit>> ReadUnitsAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(settings, cancellationToken);

        return rows.Select(x => new Unit
        {
            Id = GetValue(x, "Id"),
            Code = GetValue(x, "Code"),
            Name = GetValue(x, "Name"),
            ShortName = GetValue(x, "ShortName")
        }).ToList();
    }

    private static bool ReadIsActive(
        Dictionary<string, string> row)
    {
        var value = GetValue(row, "IsActive");

        if (string.IsNullOrWhiteSpace(value))
            return true;

        return value.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw new InvalidOperationException(
                $"Некорректное значение IsActive: '{value}'.")
        };
    }

    private static async Task<List<Dictionary<string, string>>> ReadRowsAsync(
        ImportSettings settings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.FilePath))
        {
            throw new InvalidOperationException("Не указан путь к файлу импорта.");
        }

        if (!File.Exists(settings.FilePath))
        {
            throw new FileNotFoundException(
                "Файл импорта не найден.",
                settings.FilePath);
        }

        await using var stream = File.OpenRead(settings.FilePath);

        return settings.FileType.ToLowerInvariant() switch
        {
            "csv" => await ReadCsvAsync(stream, cancellationToken),
            "json" => await ReadJsonAsync(stream, cancellationToken),
            "xml" => await ReadXmlAsync(stream, cancellationToken),
            _ => throw new NotSupportedException(
                $"Тип файла '{settings.FileType}' не поддерживается.")
        };
    }

    private static async Task<List<Dictionary<string, string>>> ReadCsvAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var rows = new List<Dictionary<string, string>>();

        using var reader = new StreamReader(stream);

        var headerLine = await reader.ReadLineAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(headerLine))
        {
            return rows;
        }

        var headers = headerLine.Split(',');

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var values = line.Split(',');

            var row = new Dictionary<string, string>();

            for (var i = 0; i < headers.Length; i++)
            {
                row[headers[i].Trim()] =
                    i < values.Length ? values[i].Trim() : string.Empty;
            }

            rows.Add(row);
        }

        return rows;
    }

    private static async Task<List<Dictionary<string, string>>> ReadJsonAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var result = await JsonSerializer.DeserializeAsync<List<Dictionary<string, string>>>(
            stream,
            cancellationToken: cancellationToken);

        return result ?? [];
    }

    private static async Task<List<Dictionary<string, string>>> ReadXmlAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var serializer = new XmlSerializer(typeof(XmlImportFile));

        var file = (XmlImportFile?)serializer.Deserialize(stream);

        return file?.Rows ?? [];
    }

    private static string GetValue(
        Dictionary<string, string> row,
        string key)
    {
        return row.TryGetValue(key, out var value)
            ? value
            : string.Empty;
    }

    private static string GetValue(
        Dictionary<string, string> row,
        string key,
        string defaultValue)
    {
        var value = GetValue(row, key);

        return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
    }

    private static int GetInt(
        Dictionary<string, string> row,
        string key)
    {
        return int.TryParse(GetValue(row, key), out var value)
            ? value
            : 0;
    }

    private static string? GetOptional(
        Dictionary<string, string> row,
        string key)
    {
        var value = GetValue(row, key).Trim();

        return value.Length == 0 ? null : value;
    }

    /// <summary>Число с точкой или запятой в качестве десятичного разделителя.</summary>
    private static decimal GetDecimal(
        Dictionary<string, string> row,
        string key)
    {
        var value = GetValue(row, key).Trim().Replace(" ", string.Empty).Replace(',', '.');

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;
    }

    private static DateTime GetDate(
        Dictionary<string, string> row,
        string key)
    {
        return DateTime.TryParse(
            GetValue(row, key),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal,
            out var value)
            ? value
            : DateTime.UtcNow;
    }
}

public class XmlImportFile
{
    [XmlArray("Rows")]
    [XmlArrayItem("Row")]
    public List<Dictionary<string, string>> Rows { get; set; } = [];
}
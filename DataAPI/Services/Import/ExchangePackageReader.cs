using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace DataAPI.Services.Import;

/// <summary>
/// Чтение пакета обмена PharmacyAI.Exchange из JSON, XML, CSV и ZIP.
/// <para>JSON и XML содержат заголовок и любые разделы в одном файле.
/// CSV — один раздел на файл, раздел определяется по имени файла (products.csv, flows.csv…).
/// ZIP — набор файлов любого из этих форматов, загружаемый как один пакет.</para>
/// <para>Поддерживаются и файлы прежнего формата: JSON-массив записей и CSV одного справочника.</para>
/// </summary>
public class ExchangePackageReader
{
    private static readonly string[] HeaderKeys = ["format", "version", "source", "createdat", "mode", "sections"];
    private static readonly string[] PackageRoots = ["exchange", "package", "pharmacyaiexchange", "обмен", "пакет"];

    static ExchangePackageReader()
    {
        // Windows-1251 для CSV из 1С и Excel.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static readonly string[] SupportedExtensions = [".json", ".xml", ".csv", ".txt", ".zip"];

    /// <summary>Читает один файл (по расширению) в пакет.</summary>
    public ImportPackage Read(string fileName, byte[] content, ImportSettings settings)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        try
        {
            var package = extension switch
            {
                ".json" => ReadJson(fileName, content, settings),
                ".xml" => ReadXml(fileName, content, settings),
                ".csv" or ".txt" => ReadCsv(fileName, content, settings),
                ".zip" => ReadZip(fileName, content, settings),
                _ => throw new ImportFormatException(
                    $"Формат файла «{fileName}» не поддерживается. Допустимо: JSON, XML, CSV, ZIP.")
            };

            package.Files.Add(fileName);
            Validate(package, fileName);
            return package;
        }
        catch (ImportFormatException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or XmlException or InvalidDataException or FormatException or DecoderFallbackException)
        {
            throw new ImportFormatException($"Файл «{fileName}»: {ex.Message}", ex);
        }
    }

    private static void Validate(ImportPackage package, string fileName)
    {
        if (package.Format is not null
            && !string.Equals(package.Format, ImportSections.PackageFormat, StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportFormatException(
                $"Файл «{fileName}»: формат «{package.Format}» не поддерживается, ожидается «{ImportSections.PackageFormat}».");
        }

        if (package.Version > ImportSections.PackageVersion)
        {
            throw new ImportFormatException(
                $"Файл «{fileName}»: версия пакета {package.Version} новее поддерживаемой ({ImportSections.PackageVersion}).");
        }

        _ = ImportModes.Normalize(package.Mode);

        foreach (var section in package.Sections.Values)
        {
            _ = ImportModes.Normalize(section.Mode);
        }
    }

    // ---------------------------------------------------------------- JSON

    private static ImportPackage ReadJson(string fileName, byte[] content, ImportSettings settings)
    {
        var text = Decode(content, settings.Encoding);
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        var root = document.RootElement;
        var package = new ImportPackage();

        if (root.ValueKind == JsonValueKind.Array)
        {
            // Прежний формат: массив записей одного раздела, раздел — по имени файла.
            var section = new ImportSection(SectionByFileName(fileName, settings), fileName) { HasItems = true };
            ReadJsonItems(root, section);
            package.Add(section);
            return package;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ImportFormatException($"Файл «{fileName}»: ожидается объект пакета или массив записей.");
        }

        JsonElement? sectionsElement = null;

        foreach (var property in root.EnumerateObject())
        {
            var key = ImportSections.Normalize(property.Name);

            switch (key)
            {
                case "format":
                    package.Format = AsString(property.Value);
                    break;
                case "version":
                    package.Version = int.TryParse(AsString(property.Value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
                        ? version
                        : throw new ImportFormatException($"Файл «{fileName}»: некорректная версия «{AsString(property.Value)}».");
                    break;
                case "source":
                    package.Source = AsString(property.Value);
                    break;
                case "createdat":
                    package.CreatedAt = DateTimeOffset.TryParse(AsString(property.Value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var created)
                        ? created
                        : null;
                    break;
                case "mode":
                    package.Mode = AsString(property.Value);
                    break;
                case "sections":
                    sectionsElement = property.Value;
                    break;
            }
        }

        var sectionProperties = sectionsElement is { ValueKind: JsonValueKind.Object } sections
            ? sections.EnumerateObject()
            : root.EnumerateObject();

        foreach (var property in sectionProperties)
        {
            if (sectionsElement is null && HeaderKeys.Contains(ImportSections.Normalize(property.Name)))
            {
                continue;
            }

            var name = ImportSections.Resolve(property.Name)
                       ?? throw new ImportFormatException($"Файл «{fileName}»: неизвестный раздел «{property.Name}».");

            package.Add(ReadJsonSection(name, fileName, property.Value));
        }

        package.IsPackage = package.Sections.Values.Any(s => s.HasItems || s.Delete.Count > 0);
        return package;
    }

    private static ImportSection ReadJsonSection(string name, string fileName, JsonElement value)
    {
        var section = new ImportSection(name, fileName);

        if (value.ValueKind == JsonValueKind.Array)
        {
            section.HasItems = true;
            ReadJsonItems(value, section);
            return section;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ImportFormatException(
                $"Файл «{fileName}»: раздел «{name}» должен быть массивом записей или объектом.");
        }

        foreach (var property in value.EnumerateObject())
        {
            switch (ImportSections.Normalize(property.Name))
            {
                case "mode":
                    section.Mode = AsString(property.Value);
                    break;
                case "from":
                    section.From = AsString(property.Value);
                    break;
                case "to":
                    section.To = AsString(property.Value);
                    break;
                case "branches" or "branchids":
                    section.BranchIds.AddRange(AsList(property.Value));
                    break;
                case "delete" or "deleted":
                    section.Delete.AddRange(AsList(property.Value));
                    break;
                case "items" or "rows" or "data":
                    section.HasItems = true;
                    ReadJsonItems(property.Value, section);
                    break;
            }
        }

        return section;
    }

    private static void ReadJsonItems(JsonElement array, ImportSection section)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            throw new ImportFormatException($"Раздел «{section.Name}»: записи должны быть массивом.");
        }

        var number = 0;

        foreach (var item in array.EnumerateArray())
        {
            number++;

            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new ImportFormatException($"Раздел «{section.Name}», запись {number}: ожидается объект.");
            }

            var row = new ImportRow(number);

            foreach (var field in item.EnumerateObject())
            {
                row.Set(field.Name, AsString(field.Value));
            }

            section.Rows.Add(row);
        }
    }

    private static string? AsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    private static IEnumerable<string> AsList(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().Select(AsString).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()),
        JsonValueKind.String => SplitList(value.GetString()),
        _ => []
    };

    // ---------------------------------------------------------------- XML

    private static ImportPackage ReadXml(string fileName, byte[] content, ImportSettings settings)
    {
        var document = LoadXml(content, settings.Encoding);
        var root = document.Root ?? throw new ImportFormatException($"Файл «{fileName}»: пустой XML.");
        var rootName = ImportSections.Normalize(root.Name.LocalName);
        var package = new ImportPackage();

        if (PackageRoots.Contains(rootName))
        {
            package.Format = Attribute(root, "format");
            package.Source = Attribute(root, "source");
            package.Mode = Attribute(root, "mode");

            if (Attribute(root, "version") is { } version)
            {
                package.Version = int.TryParse(version, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                    ? v
                    : throw new ImportFormatException($"Файл «{fileName}»: некорректная версия «{version}».");
            }

            if (Attribute(root, "createdAt") is { } created
                && DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var createdAt))
            {
                package.CreatedAt = createdAt;
            }

            var container = root.Elements().FirstOrDefault(e => ImportSections.Normalize(e.Name.LocalName) == "sections") ?? root;

            foreach (var element in container.Elements())
            {
                var local = ImportSections.Normalize(element.Name.LocalName);

                if (local is "sections" or "header")
                {
                    continue;
                }

                var name = ImportSections.Resolve(element.Name.LocalName)
                           ?? throw new ImportFormatException($"Файл «{fileName}»: неизвестный раздел <{element.Name.LocalName}>.");

                package.Add(ReadXmlSection(name, fileName, element));
            }

            package.IsPackage = package.Sections.Values.Any(s => s.HasItems || s.Delete.Count > 0);
            return package;
        }

        // Файл одного раздела: <Products><Product …/></Products> или прежний <Rows><Row …/></Rows>.
        var sectionName = ImportSections.Resolve(root.Name.LocalName) ?? SectionByFileName(fileName, settings);
        var source = rootName is "xmlimportfile" && root.Element("Rows") is { } rows ? rows : root;

        package.Add(ReadXmlSection(sectionName, fileName, source));
        return package;
    }

    private static XDocument LoadXml(byte[] content, string encoding)
    {
        try
        {
            using var stream = new MemoryStream(content);
            return XDocument.Load(stream);
        }
        catch (XmlException) when (encoding.Equals("Auto", StringComparison.OrdinalIgnoreCase) || !IsUtf8(encoding))
        {
            // Файл без объявления кодировки, сохранённый в Windows-1251, либо явно заданная кодировка.
            var text = Decode(content, encoding.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? "windows-1251" : encoding);
            return XDocument.Parse(StripDeclaration(text));
        }
    }

    private static ImportSection ReadXmlSection(string name, string fileName, XElement element)
    {
        var section = new ImportSection(name, fileName)
        {
            Mode = Attribute(element, "mode"),
            From = Attribute(element, "from"),
            To = Attribute(element, "to")
        };

        section.BranchIds.AddRange(SplitList(Attribute(element, "branches") ?? Attribute(element, "branchIds")));

        var number = 0;

        foreach (var child in element.Elements())
        {
            var local = ImportSections.Normalize(child.Name.LocalName);

            if (local is "delete" or "deleted")
            {
                var id = Attribute(child, "id") ?? child.Value;

                if (!string.IsNullOrWhiteSpace(id))
                {
                    section.Delete.Add(id.Trim());
                }

                continue;
            }

            if (local is "items" or "rows")
            {
                foreach (var item in child.Elements())
                {
                    section.Rows.Add(ReadXmlRow(item, ++number));
                }

                section.HasItems = true;
                continue;
            }

            section.Rows.Add(ReadXmlRow(child, ++number));
            section.HasItems = true;
        }

        // Пустой раздел <Products mode="Full"/> в пакете означает «очистить».
        if (!section.HasItems && element.Parent is not null && Attribute(element, "empty") is "true" or "1")
        {
            section.HasItems = true;
        }

        return section;
    }

    private static ImportRow ReadXmlRow(XElement element, int number)
    {
        var row = new ImportRow(number);

        foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
        {
            row.Set(attribute.Name.LocalName, attribute.Value);
        }

        foreach (var field in element.Elements())
        {
            // Прежний формат <Row><Item Key="…" Value="…"/></Row> и обычные элементы-поля.
            if (field.Attribute("Key") is { } key)
            {
                row.Set(key.Value, field.Attribute("Value")?.Value ?? field.Value);
            }
            else
            {
                row.Set(field.Name.LocalName, field.Value);
            }
        }

        return row;
    }

    private static string? Attribute(XElement element, string name) =>
        element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static string StripDeclaration(string text)
    {
        var trimmed = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');

        if (!trimmed.StartsWith("<?xml", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var end = trimmed.IndexOf("?>", StringComparison.Ordinal);
        return end < 0 ? trimmed : trimmed[(end + 2)..];
    }

    // ---------------------------------------------------------------- CSV

    private static ImportPackage ReadCsv(string fileName, byte[] content, ImportSettings settings)
    {
        var text = Decode(content, settings.Encoding);
        var section = new ImportSection(SectionByFileName(fileName, settings), fileName) { HasItems = true };
        var records = CsvParser.Parse(text, ResolveDelimiter(text, settings.CsvDelimiter));

        if (records.Count > 0)
        {
            var headers = records[0].Select(h => h.Trim()).ToArray();

            if (headers.All(string.IsNullOrWhiteSpace))
            {
                throw new ImportFormatException($"Файл «{fileName}»: первая строка должна содержать имена полей.");
            }

            for (var i = 1; i < records.Count; i++)
            {
                var values = records[i];

                if (values.All(string.IsNullOrWhiteSpace))
                {
                    continue;
                }

                var row = new ImportRow(i);

                for (var c = 0; c < headers.Length; c++)
                {
                    if (headers[c].Length > 0)
                    {
                        row.Set(headers[c], c < values.Count ? values[c].Trim() : null);
                    }
                }

                section.Rows.Add(row);
            }
        }

        var package = new ImportPackage();
        package.Add(section);
        return package;
    }

    private static char ResolveDelimiter(string text, string setting)
    {
        switch (setting)
        {
            case ";": return ';';
            case ",": return ',';
            case "|": return '|';
            case "\\t" or "\t" or "Tab": return '\t';
        }

        // Auto — по первой строке: самый частый из «;», «,», табуляции, «|» вне кавычек.
        var header = text.TrimStart('\uFEFF').Split('\n', 2)[0];
        char[] candidates = [';', ',', '\t', '|'];
        var inQuotes = false;
        var counts = new int[candidates.Length];

        foreach (var c in header)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && Array.IndexOf(candidates, c) is var index and >= 0)
            {
                counts[index]++;
            }
        }

        var best = Array.IndexOf(counts, counts.Max());
        return counts[best] == 0 ? ',' : candidates[best];
    }

    // ---------------------------------------------------------------- ZIP

    private ImportPackage ReadZip(string fileName, byte[] content, ImportSettings settings)
    {
        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        var package = new ImportPackage { IsPackage = true };

        foreach (var entry in archive.Entries
                     .Where(e => !string.IsNullOrEmpty(e.Name))
                     .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            var extension = Path.GetExtension(entry.Name).ToLowerInvariant();

            if (extension is ".zip" || !SupportedExtensions.Contains(extension))
            {
                continue;
            }

            if (entry.Length > 200L * 1024 * 1024)
            {
                throw new ImportFormatException($"Архив «{fileName}»: файл {entry.FullName} больше 200 МБ.");
            }

            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);

            var part = Read(entry.Name, buffer.ToArray(), settings);
            part.Files.Clear();
            package.Merge(part);
        }

        if (package.Sections.Count == 0)
        {
            throw new ImportFormatException($"Архив «{fileName}» не содержит файлов разделов.");
        }

        return package;
    }

    // ---------------------------------------------------------------- Общее

    /// <summary>Раздел по имени файла: сначала имена из настроек, затем стандартные и прежние имена.</summary>
    public static string SectionByFileName(string fileName, ImportSettings settings)
    {
        var name = Path.GetFileName(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);

        foreach (var (key, configured) in settings.FileNames)
        {
            if (string.IsNullOrWhiteSpace(configured))
            {
                continue;
            }

            var configuredName = Path.GetFileName(configured.Trim());

            if (string.Equals(configuredName, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileNameWithoutExtension(configuredName), stem, StringComparison.OrdinalIgnoreCase))
            {
                return ImportSections.Resolve(key)
                       ?? throw new ImportFormatException($"В настройке имён файлов указан неизвестный раздел «{key}».");
            }
        }

        return ImportSections.Resolve(stem)
               ?? throw new ImportFormatException(
                   $"По имени файла «{name}» не удалось определить раздел. Назовите файл по разделу "
                   + "(units, branches, productGroups, productCategories, products, suppliers, supplierPrices, stocks, flows) или задайте имя в настройках импорта.");
    }

    public static IEnumerable<string> SplitList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsUtf8(string encoding) =>
        encoding.Replace("-", string.Empty).Equals("utf8", StringComparison.OrdinalIgnoreCase);

    /// <summary>Текст файла: BOM определяет кодировку; Auto — строгий UTF-8, при ошибке Windows-1251.</summary>
    public static string Decode(byte[] content, string? encoding)
    {
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(content, 3, content.Length - 3);
        }

        if (content.Length >= 2 && content[0] == 0xFF && content[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(content, 2, content.Length - 2);
        }

        if (content.Length >= 2 && content[0] == 0xFE && content[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(content, 2, content.Length - 2);
        }

        if (string.IsNullOrWhiteSpace(encoding) || encoding.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(content);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(1251).GetString(content);
            }
        }

        try
        {
            return Encoding.GetEncoding(encoding).GetString(content);
        }
        catch (ArgumentException)
        {
            throw new ImportFormatException($"Неизвестная кодировка «{encoding}».");
        }
    }
}

/// <summary>Разбор CSV по RFC 4180: кавычки, удвоенные кавычки, переводы строк внутри значений.</summary>
public static class CsvParser
{
    public static List<List<string>> Parse(string text, char delimiter)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var start = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;

        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            if (c == '"' && field.ToString().Trim().Length == 0)
            {
                field.Clear();
                inQuotes = true;
            }
            else if (c == delimiter)
            {
                record.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                record.Add(field.ToString());
                field.Clear();
                records.Add(record);
                record = [];
            }
            else
            {
                field.Append(c);
            }
        }

        if (inQuotes)
        {
            throw new ImportFormatException("CSV: не закрыта кавычка.");
        }

        if (field.Length > 0 || record.Count > 0)
        {
            record.Add(field.ToString());
            records.Add(record);
        }

        return records;
    }
}

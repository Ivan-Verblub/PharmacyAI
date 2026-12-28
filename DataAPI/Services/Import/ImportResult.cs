namespace DataAPI.Services.Import;

/// <summary>Результат загрузки пакета обмена.</summary>
public class ImportResult
{
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }

    /// <summary>Manual — «Загрузить сейчас», Upload — файл из браузера, Schedule — по расписанию.</summary>
    public string Trigger { get; set; } = string.Empty;

    public string? Actor { get; set; }

    /// <summary>Проверка без записи в базу.</summary>
    public bool DryRun { get; set; }

    public bool Success { get; set; }

    /// <summary>Источник пакета из заголовка (например, «1С:Розница»).</summary>
    public string? Source { get; set; }

    public List<string> Files { get; set; } = [];
    public List<ImportSectionResult> Sections { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> Errors { get; set; } = [];

    /// <summary>Пакет пропущен: файлы не изменились с прошлой загрузки или их нет.</summary>
    public bool Skipped { get; set; }

    public string Summary() =>
        Sections.Count == 0
            ? "разделов для загрузки нет"
            : string.Join("; ", Sections.Select(s =>
                $"{s.Title} ({ModeTitle(s.Mode)}): записано {s.Written}" + (s.Deleted > 0 ? $", удалено {s.Deleted}" : string.Empty)));

    public static string ModeTitle(string mode) => mode switch
    {
        ImportModes.Merge => "обновление",
        ImportModes.Period => "за период",
        _ => "замена"
    };
}

public class ImportSectionResult
{
    public string Section { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string? Period { get; set; }

    /// <summary>Записей в файле.</summary>
    public int Received { get; set; }

    /// <summary>Записано (после удаления повторов Id).</summary>
    public int Written { get; set; }

    /// <summary>Удалено прежних записей.</summary>
    public int Deleted { get; set; }
}

using Microsoft.AspNetCore.Components;

namespace UI.Components.Shared
{

    public enum CellWrapMode { Ellipsis, Wrap, Clamp }
    public class EntityColumn<TItem>
    {
        public required string Name { get; init; }
        public required string Header { get; init; }
        public int Width { get; init; } = 1;
        public string CssClass { get; init; } = string.Empty;

        public required Func<TItem, object?> ValueSelector { get; init; }
        public RenderFragment<TItem>? CellTemplate { get; init; }
        public CellWrapMode WrapMode { get; init; } = CellWrapMode.Ellipsis;
        public int MaxLines { get; init; } = 3;      // для Clamp
        public bool PreserveNewLines { get; init; }
    }
}

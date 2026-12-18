using Autodesk.Revit.DB;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Ámbito de búsqueda para la herramienta "Seleccionar por parámetro".
/// </summary>
public enum SelectionScope
{
    ActiveView = 0,
    EntireDocument = 1,
    CurrentSelection = 2
}

/// <summary>
/// Modo de combinación respecto a la selección activa de Revit.
/// </summary>
public enum SelectionCombineMode
{
    Replace = 0,
    Add = 1,
    Subtract = 2
}

/// <summary>
/// Preferencias persistentes para "Seleccionar por parámetro".
/// </summary>
public class SelectByParameterSettings
{
    public SelectionScope Scope { get; set; } = SelectionScope.ActiveView;
    public SelectionCombineMode CombineMode { get; set; } = SelectionCombineMode.Replace;
    public bool CloseOnSelect { get; set; } = false;
    public string? LastParameterName { get; set; }
}

/// <summary>
/// Categoría descubierta dentro del ámbito elegido, con conteo de elementos.
/// </summary>
public class ScopeCategoryCandidate
{
    public ElementId CategoryId { get; set; } = ElementId.InvalidElementId;
    public string Name { get; set; } = string.Empty;
    public int ElementCount { get; set; }
    public bool IsFromSelection { get; set; }
    public bool IsChecked { get; set; }

    public string DisplayCount => IsFromSelection
        ? $"{ElementCount} elem. • en selección"
        : $"{ElementCount} elem.";
}

/// <summary>
/// Valor único de un parámetro junto con los ElementId exactos que lo cumplen en el ámbito actual.
/// </summary>
public class SelectableValueBucket
{
    public DistinctValueItem Value { get; set; } = null!;
    public List<ElementId> MatchingElementIds { get; set; } = new();
    public bool IsChecked { get; set; }
}

using Autodesk.Revit.DB;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Modo de representación gráfica para los filtros rápidos por selección.
/// </summary>
public enum SelectionFilterMode
{
    /// <summary>
    /// Asigna un color distinto en superficie/corte a cada valor marcado;
    /// los elementos con valor vacío reciben transparencia sin color.
    /// </summary>
    ColorizeByValue = 0,

    /// <summary>
    /// Mantiene resaltados los valores marcados y aplica entramado (Halftone) al resto;
    /// los elementos con valor vacío reciben transparencia sin color.
    /// </summary>
    HighlightHalftone = 1
}

/// <summary>
/// Preferencias persistentes del usuario para Filtro por selección.
/// </summary>
public class SelectionFilterSettings
{
    public SelectionFilterMode Mode { get; set; } = SelectionFilterMode.ColorizeByValue;
    public int EmptyTransparencyPercent { get; set; } = 80;
    public bool ColorizeHighlightedInHalftoneMode { get; set; } = false;
    public int HalftoneTransparencyPercent { get; set; } = 0;
    public bool IncludeAllModelCategories { get; set; } = false;
    public string? LastParameterName { get; set; }
}

/// <summary>
/// Parámetro filtrable detectado a partir de los elementos seleccionados.
/// </summary>
public class ParameterCandidate
{
    public ElementId ParamId { get; set; } = ElementId.InvalidElementId;
    public string Name { get; set; } = string.Empty;
    public StorageType StorageType { get; set; }
    public bool IsTypeParameter { get; set; }
    public bool IsBuiltIn { get; set; }
    public Guid? SharedGuid { get; set; }
    public string SampleValue { get; set; } = string.Empty;
    public int SelectedElementsWithParamCount { get; set; }
    public int TotalSelectedElementsCount { get; set; }
    public HashSet<long> SupportedSelectedCategoryIds { get; set; } = new();

    public string ScopeLabel => IsTypeParameter ? "Tipo" : "Ejemplar";

    public string DisplayLine => string.IsNullOrWhiteSpace(SampleValue)
        ? $"{Name} [{ScopeLabel}]"
        : $"{Name} [{ScopeLabel}] — Ej: {SampleValue}";
}

/// <summary>
/// Categoría compatible con el parámetro elegido.
/// </summary>
public class CategoryCandidate
{
    public ElementId CategoryId { get; set; } = ElementId.InvalidElementId;
    public string Name { get; set; } = string.Empty;
    public int ElementsInViewCount { get; set; }
    public bool IsFromSelection { get; set; }
    public bool IsChecked { get; set; }

    public string DisplayCount => IsFromSelection
        ? $"{ElementsInViewCount} en vista • en selección"
        : $"{ElementsInViewCount} en vista";
}

/// <summary>
/// Valor único encontrado en la vista activa para el parámetro y categorías elegidas.
/// </summary>
public class DistinctValueItem
{
    public string Key { get; set; } = string.Empty;
    public string DisplayText { get; set; } = string.Empty;
    public bool IsEmpty { get; set; }
    public bool IsInInitialSelection { get; set; }
    public int ElementCount { get; set; }
    public bool IsChecked { get; set; } = true;

    public StorageType StorageType { get; set; }
    public string? StringValue { get; set; }
    public int IntValue { get; set; }
    public double DoubleValue { get; set; }
    public ElementId ElementIdValue { get; set; } = ElementId.InvalidElementId;

    public byte ColorR { get; set; }
    public byte ColorG { get; set; }
    public byte ColorB { get; set; }

    public Color RevitColor => new(ColorR, ColorG, ColorB);
}

/// <summary>
/// Solicitud completa para generar y aplicar los filtros rápidos en la vista activa.
/// </summary>
public class SelectionFilterRequest
{
    public ParameterCandidate Parameter { get; set; } = null!;
    public List<ElementId> CategoryIds { get; set; } = new();
    public List<DistinctValueItem> AllValues { get; set; } = new();
    public SelectionFilterMode Mode { get; set; } = SelectionFilterMode.ColorizeByValue;
    public int EmptyTransparencyPercent { get; set; } = 80;
    public bool ColorizeHighlightedInHalftoneMode { get; set; }
    public int HalftoneTransparencyPercent { get; set; }
    public bool EnableTemporaryViewProperties { get; set; }
}

/// <summary>
/// Resultado de aplicar o limpiar filtros rápidos.
/// </summary>
public record SelectionFilterResult(
    bool Success,
    int FiltersAppliedOrRemoved,
    int DefinitionsDeletedFromProject,
    string Message);

using System.Text.Json.Serialization;

namespace RevitMcp.Core.Models;

/// <summary>
/// Solicitud de auditoría de parámetros para una categoría, selección actual o lista de ElementId de Revit.
/// </summary>
public class AuditParametersRequest
{
    [JsonPropertyName("categoryName")]
    public string CategoryName { get; set; } = string.Empty;

    [JsonPropertyName("parameterNames")]
    public List<string> ParameterNames { get; set; } = new();

    [JsonPropertyName("selectedOnly")]
    public bool SelectedOnly { get; set; }

    [JsonPropertyName("elementIds")]
    public List<long>? ElementIds { get; set; }

    [JsonPropertyName("maxElements")]
    public int? MaxElements { get; set; }
}

/// <summary>
/// Representación de un elemento auditado y sus valores de parámetros.
/// </summary>
public class ElementAuditDto
{
    [JsonPropertyName("elementId")]
    public long ElementId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("parameters")]
    public Dictionary<string, object?> Parameters { get; set; } = new();
}

/// <summary>
/// Resultado estructurado devuelto al LLM tras auditar parámetros.
/// </summary>
public class AuditParametersResponse
{
    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("totalMatched")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalMatched { get; set; }

    [JsonPropertyName("truncated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; set; }

    [JsonPropertyName("elements")]
    public List<ElementAuditDto> Elements { get; set; } = new();
}

/// <summary>
/// Solicitud para inspeccionar los elementos seleccionados actualmente en Revit (anfitrión, vínculos o familia).
/// </summary>
public class GetSelectedElementsRequest
{
    [JsonPropertyName("parameterNames")]
    public List<string>? ParameterNames { get; set; }

    [JsonPropertyName("includeGeometry")]
    public bool IncludeGeometry { get; set; } = true;

    [JsonPropertyName("maxElements")]
    public int? MaxElements { get; set; } = 100;
}

/// <summary>
/// Información detallada de un elemento seleccionado en pantalla.
/// </summary>
public class SelectedElementDto
{
    [JsonPropertyName("elementId")]
    public long ElementId { get; set; }

    [JsonPropertyName("isLinked")]
    public bool IsLinked { get; set; }

    [JsonPropertyName("linkInfo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkInfo { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("familyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FamilyName { get; set; }

    [JsonPropertyName("typeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypeName { get; set; }

    [JsonPropertyName("worldBoundingBox")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorldBoundingBox { get; set; }

    [JsonPropertyName("location")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Location { get; set; }

    [JsonPropertyName("topFaces")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TopFaces { get; set; }

    [JsonPropertyName("parameters")]
    public Dictionary<string, object?> Parameters { get; set; } = new();
}

/// <summary>
/// Respuesta de inspección de la selección actual de Revit.
/// </summary>
public class GetSelectedElementsResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("activeDocument")]
    public string ActiveDocument { get; set; } = string.Empty;

    [JsonPropertyName("isFamilyDocument")]
    public bool IsFamilyDocument { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("totalSelected")]
    public int TotalSelected { get; set; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    [JsonPropertyName("elements")]
    public List<SelectedElementDto> Elements { get; set; } = new();
}

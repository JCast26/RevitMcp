using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Manejador de la herramienta GetSelectedElements:
/// Inspecciona los elementos actualmente seleccionados en la interfaz de Revit (tanto del proyecto anfitrión,
/// como elementos dentro de vínculos Revit seleccionados con Tab o elementos de familia), devolviendo geometría y parámetros en metros.
/// </summary>
public static class GetSelectedElementsHandler
{
    private static readonly string[] DefaultDiagnosticParameters =
    {
        "Width",
        "Length",
        "Unconnected Height",
        "Base Constraint",
        "Top Constraint",
        "Base Offset",
        "Top Offset",
        "Base Level",
        "Top Level",
        "b",
        "h",
        "Comments",
        "Mark"
    };

    public static GetSelectedElementsResponse Execute(UIDocument uidoc, GetSelectedElementsRequest request)
    {
        if (uidoc?.Document == null)
            throw new InvalidOperationException("No hay ningún documento activo en Autodesk Revit.");

        var doc = uidoc.Document;
        var entries = AuditParametersHandler.CollectSelectionTargets(uidoc);

        int max = request.MaxElements.HasValue && request.MaxElements.Value > 0
            ? request.MaxElements.Value
            : 100;

        IReadOnlyList<string> paramNames = request.ParameterNames is { Count: > 0 }
            ? request.ParameterNames
            : DefaultDiagnosticParameters;

        var response = new GetSelectedElementsResponse
        {
            Success = true,
            ActiveDocument = doc.Title,
            IsFamilyDocument = doc.IsFamilyDocument,
            TotalSelected = entries.Count,
            Truncated = entries.Count > max
        };

        foreach (var entry in entries.Take(max))
        {
            var elem = entry.Element;
            ElementType? elementType = null;
            var typeId = elem.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
                elementType = entry.Doc.GetElement(typeId) as ElementType;

            string famName = elementType?.FamilyName ?? (elem as FamilyInstance)?.Symbol?.FamilyName ?? string.Empty;

            var dto = new SelectedElementDto
            {
                ElementId = elem.Id.Value,
                IsLinked = entry.LinkLabel != null,
                LinkInfo = entry.LinkLabel,
                Name = elem.Name,
                Category = elem.Category?.Name ?? string.Empty,
                FamilyName = string.IsNullOrEmpty(famName) ? null : famName,
                TypeName = elementType?.Name
            };

            if (request.IncludeGeometry)
            {
                var solids = AuditParametersHandler.CollectElementSolids(elem, entry.Transform);
                dto.WorldBoundingBox = AuditParametersHandler.FormatWorldBBoxSummary(elem, entry.Transform, solids);
                dto.Location = AuditParametersHandler.FormatLocationSummary(elem, entry.Transform);
                string top = AuditParametersHandler.FormatWallTopExtremesSummary(elem, entry.Transform, solids);
                if (!string.IsNullOrEmpty(top))
                    dto.TopFaces = top;
            }

            foreach (var pName in paramNames)
            {
                var param = elem.LookupParameter(pName) ?? elementType?.LookupParameter(pName);
                if (param != null && param.HasValue)
                {
                    dto.Parameters[pName] = AuditParametersHandler.ExtractParameterValue(param);
                }
            }

            response.Elements.Add(dto);
        }

        response.Count = response.Elements.Count;
        return response;
    }
}

using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Manejador de la herramienta AuditParameters:
/// Filtra elementos por categoría, selección actual o ElementIds y extrae los parámetros solicitados,
/// convirtiendo rigurosamente todas las longitudes/coordenadas de pies decimales a metros.
/// </summary>
public static class AuditParametersHandler
{
    public static AuditParametersResponse Execute(Document doc, AuditParametersRequest request) =>
        ExecuteCore(uidoc: null, doc, request);

    public static AuditParametersResponse Execute(UIDocument uidoc, AuditParametersRequest request)
    {
        if (uidoc?.Document == null)
            throw new InvalidOperationException("No hay ningún documento activo en Autodesk Revit.");

        return ExecuteCore(uidoc, uidoc.Document, request);
    }

    private static AuditParametersResponse ExecuteCore(UIDocument? uidoc, Document doc, AuditParametersRequest request)
    {
        if (doc == null)
            throw new InvalidOperationException("No hay ningún documento activo en Autodesk Revit.");

        bool hasExplicitIds = request.ElementIds is { Count: > 0 };
        if (!request.SelectedOnly && !hasExplicitIds && string.IsNullOrWhiteSpace(request.CategoryName))
            throw new ArgumentException("El nombre de la categoría es obligatorio salvo que se indique 'selectedOnly: true' o 'elementIds'.", nameof(request.CategoryName));

        var rawCategory = (request.CategoryName ?? string.Empty).Trim();
        string? nameFilter = null;
        int pipeIdx = rawCategory.IndexOf('|');
        if (pipeIdx >= 0)
        {
            nameFilter = rawCategory[(pipeIdx + 1)..].Trim();
            rawCategory = rawCategory[..pipeIdx].Trim();
        }

        bool queryLinks = rawCategory.StartsWith("Link:", StringComparison.OrdinalIgnoreCase);
        string resolvedCatName = queryLinks ? rawCategory[5..].Trim() : rawCategory;

        var response = new AuditParametersResponse
        {
            Category = request.SelectedOnly && string.IsNullOrWhiteSpace(request.CategoryName)
                ? "Selection"
                : (request.CategoryName ?? string.Empty)
        };

        int maxElements = request.MaxElements.HasValue && request.MaxElements.Value > 0
            ? request.MaxElements.Value
            : int.MaxValue;
        int totalMatched = 0;

        if (request.SelectedOnly)
        {
            if (uidoc == null)
                throw new InvalidOperationException("Se requiere un UIDocument activo para auditar la selección.");

            var selectedEntries = CollectSelectionTargets(uidoc);
            var idFilter = hasExplicitIds ? request.ElementIds!.ToHashSet() : null;
            BuiltInCategory? hostBic = string.IsNullOrWhiteSpace(resolvedCatName) || resolvedCatName == "*"
                ? null
                : ResolveOptionalCategory(doc, resolvedCatName);

            foreach (var entry in selectedEntries)
            {
                if (idFilter != null && !idFilter.Contains(entry.Element.Id.Value))
                    continue;

                var targetBic = entry.LinkLabel == null
                    ? hostBic
                    : (string.IsNullOrWhiteSpace(resolvedCatName) || resolvedCatName == "*"
                        ? null
                        : ResolveOptionalCategory(entry.Doc, resolvedCatName));

                var dto = TryBuildAuditDto(entry.Element, entry.Doc, entry.Transform, entry.LinkLabel, targetBic, nameFilter, request.ParameterNames);
                if (dto == null)
                    continue;

                totalMatched++;
                if (response.Elements.Count < maxElements)
                    response.Elements.Add(dto);
            }
        }
        else if (!queryLinks)
        {
            BuiltInCategory? bic = string.IsNullOrWhiteSpace(resolvedCatName) && hasExplicitIds
                ? null
                : ResolveCategoryOrWildcard(doc, resolvedCatName, nameFilter, allowWildcardWithoutFilter: hasExplicitIds);
            totalMatched += AuditDocumentElements(doc, Transform.Identity, null, bic, nameFilter, request.ElementIds, request.ParameterNames, maxElements, response.Elements);
        }
        else
        {
            var links = new FilteredElementCollector(doc)
                .OfClass(typeof(RevitLinkInstance))
                .Cast<RevitLinkInstance>()
                .ToList();

            foreach (var linkInst in links)
            {
                var linkDoc = linkInst.GetLinkDocument();
                if (linkDoc == null)
                    continue;

                var bic = ResolveCategoryOrWildcard(linkDoc, resolvedCatName, nameFilter, allowWildcardWithoutFilter: hasExplicitIds);
                string linkLabel = $"{linkInst.Id.Value}:{linkDoc.Title}";
                totalMatched += AuditDocumentElements(linkDoc, linkInst.GetTotalTransform(), linkLabel, bic, nameFilter, request.ElementIds, request.ParameterNames, maxElements, response.Elements);
            }
        }

        response.Count = response.Elements.Count;
        if (request.MaxElements.HasValue && request.MaxElements.Value > 0)
        {
            response.TotalMatched = totalMatched;
            response.Truncated = totalMatched > response.Elements.Count;
        }
        return response;
    }

    internal sealed record TargetElementEntry(Document Doc, Element Element, Transform Transform, string? LinkLabel);

    /// <summary>
    /// Recolecta todos los elementos seleccionados actualmente en Revit, soportando tanto elementos del anfitrión
    /// como elementos dentro de vínculos Revit (Tab-select vía GetReferences).
    /// </summary>
    internal static List<TargetElementEntry> CollectSelectionTargets(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var results = new List<TargetElementEntry>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var linkIdsWithLinkedRefs = new HashSet<long>();

        IList<Reference> refs = Array.Empty<Reference>();
        try
        {
            refs = uidoc.Selection.GetReferences();
        }
        catch
        {
            // Algunas vistas o versiones pueden no exponer referencias de subelementos
        }

        foreach (var r in refs)
        {
            if (r.LinkedElementId == ElementId.InvalidElementId)
                continue;

            linkIdsWithLinkedRefs.Add(r.ElementId.Value);
            if (doc.GetElement(r.ElementId) is not RevitLinkInstance linkInst)
                continue;

            var linkDoc = linkInst.GetLinkDocument();
            if (linkDoc == null)
                continue;

            var linkedElem = linkDoc.GetElement(r.LinkedElementId);
            if (linkedElem == null)
                continue;

            string linkLabel = $"{linkInst.Id.Value}:{linkDoc.Title}";
            string key = $"L:{linkInst.Id.Value}:{linkedElem.Id.Value}";
            if (seenKeys.Add(key))
            {
                results.Add(new TargetElementEntry(linkDoc, linkedElem, linkInst.GetTotalTransform(), linkLabel));
            }
        }

        foreach (var id in uidoc.Selection.GetElementIds())
        {
            if (linkIdsWithLinkedRefs.Contains(id.Value))
                continue;

            var elem = doc.GetElement(id);
            if (elem == null)
                continue;

            string key = $"H:{elem.Id.Value}";
            if (seenKeys.Add(key))
            {
                results.Add(new TargetElementEntry(doc, elem, Transform.Identity, null));
            }
        }

        return results;
    }

    private static BuiltInCategory? ResolveOptionalCategory(Document targetDoc, string resolvedCatName)
    {
        if (!CategoryResolver.TryResolve(targetDoc, resolvedCatName, out var bic))
            throw new InvalidOperationException($"No se pudo resolver la categoría '{resolvedCatName}' en '{targetDoc.Title}'.");
        return bic;
    }

    private static BuiltInCategory? ResolveCategoryOrWildcard(
        Document targetDoc,
        string resolvedCatName,
        string? nameFilter,
        bool allowWildcardWithoutFilter = false)
    {
        if (resolvedCatName == "*")
        {
            if (string.IsNullOrEmpty(nameFilter) && !allowWildcardWithoutFilter)
                throw new ArgumentException("El comodín '*' requiere un filtro por nombre tras '|', por ejemplo 'Link:*|Soporte'.");
            return null;
        }

        if (!CategoryResolver.TryResolve(targetDoc, resolvedCatName, out var bic))
            throw new InvalidOperationException($"No se pudo resolver la categoría '{resolvedCatName}' en '{targetDoc.Title}'.");
        return bic;
    }

    /// <summary>
    /// Recorre una categoría (o lista de ElementIds) de un documento y extrae los parámetros solicitados en coordenadas del anfitrión.
    /// </summary>
    private static int AuditDocumentElements(
        Document targetDoc,
        Transform worldTransform,
        string? linkLabel,
        BuiltInCategory? bic,
        string? nameFilter,
        IList<long>? elementIds,
        IList<string> parameterNames,
        int maxElements,
        List<ElementAuditDto> results)
    {
        IEnumerable<Element> candidates;
        if (elementIds is { Count: > 0 })
        {
            candidates = elementIds
                .Distinct()
                .Select(id => targetDoc.GetElement(new ElementId(id)))
                .Where(e => e != null)!;
        }
        else
        {
            var collector = new FilteredElementCollector(targetDoc).WhereElementIsNotElementType();
            if (bic.HasValue)
                collector = collector.OfCategory(bic.Value);
            candidates = collector;
        }

        int matched = 0;
        foreach (var element in candidates)
        {
            var auditDto = TryBuildAuditDto(element, targetDoc, worldTransform, linkLabel, bic, nameFilter, parameterNames);
            if (auditDto == null)
                continue;

            matched++;
            if (results.Count < maxElements)
                results.Add(auditDto);
        }

        return matched;
    }

    private static ElementAuditDto? TryBuildAuditDto(
        Element element,
        Document targetDoc,
        Transform worldTransform,
        string? linkLabel,
        BuiltInCategory? bicFilter,
        string? nameFilter,
        IList<string> parameterNames)
    {
        if (bicFilter.HasValue)
        {
            long? catVal = element.Category?.Id?.Value;
            if (catVal != (long)bicFilter.Value)
                return null;
        }

        ElementType? elementType = null;
        var typeId = element.GetTypeId();
        if (typeId != null && typeId != ElementId.InvalidElementId)
            elementType = targetDoc.GetElement(typeId) as ElementType;

        string famName = elementType?.FamilyName ?? (element as FamilyInstance)?.Symbol?.FamilyName ?? string.Empty;
        if (!string.IsNullOrEmpty(nameFilter))
        {
            bool match = element.Name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase)
                         || famName.Contains(nameFilter, StringComparison.OrdinalIgnoreCase);
            if (!match)
                return null;
        }

        var auditDto = new ElementAuditDto
        {
            ElementId = element.Id.Value,
            Name = element.Name,
            Category = element.Category?.Name ?? (bicFilter?.ToString() ?? string.Empty)
        };

        List<Solid>? cachedSolids = null;
        foreach (var paramName in parameterNames)
        {
            if (paramName == "__LINK_INFO__")
            {
                auditDto.Parameters[paramName] = linkLabel ?? "HOST";
                continue;
            }

            if (paramName == "__LOCATION__")
            {
                auditDto.Parameters[paramName] = FormatLocationSummary(element, worldTransform);
                continue;
            }

            if (paramName == "__DEBUG_SOLID_EDGES__" || paramName == "__WORLD_BBOX__" || paramName == "__WALL_TOP_EXTREMES__")
            {
                cachedSolids ??= CollectElementSolids(element, worldTransform);
                auditDto.Parameters[paramName] = paramName switch
                {
                    "__DEBUG_SOLID_EDGES__" => FormatSolidEdgesSummary(cachedSolids),
                    "__WORLD_BBOX__" => FormatWorldBBoxSummary(element, worldTransform, cachedSolids),
                    _ => FormatWallTopExtremesSummary(element, worldTransform, cachedSolids)
                };
                continue;
            }

            var param = element.LookupParameter(paramName) ?? elementType?.LookupParameter(paramName);
            if (param != null && param.HasValue)
            {
                auditDto.Parameters[paramName] = ExtractParameterValue(param);
                continue;
            }

            if (paramName.Equals("Family Name", StringComparison.OrdinalIgnoreCase))
                auditDto.Parameters[paramName] = string.IsNullOrEmpty(famName) ? null : famName;
            else if (paramName.Equals("Type Name", StringComparison.OrdinalIgnoreCase))
                auditDto.Parameters[paramName] = elementType?.Name;
            else
                auditDto.Parameters[paramName] = null;
        }

        return auditDto;
    }

    internal static string FormatLocationSummary(Element element, Transform worldTransform)
    {
        switch (element.Location)
        {
            case LocationCurve lc when lc.Curve != null:
            {
                var p0 = worldTransform.OfPoint(lc.Curve.GetEndPoint(0));
                var p1 = worldTransform.OfPoint(lc.Curve.GetEndPoint(1));
                double lenM = UnitConverter.FeetToMeters(lc.Curve.Length);
                string summary = $"curve=({UnitConverter.FeetToMeters(p0.X):F4},{UnitConverter.FeetToMeters(p0.Y):F4},{UnitConverter.FeetToMeters(p0.Z):F4})->({UnitConverter.FeetToMeters(p1.X):F4},{UnitConverter.FeetToMeters(p1.Y):F4},{UnitConverter.FeetToMeters(p1.Z):F4}) len={lenM:F4}m";
                if (element is Wall w)
                {
                    summary += $" width={UnitConverter.FeetToMeters(w.Width):F4}m";
                }
                return summary;
            }

            case LocationPoint lp:
            {
                var pt = worldTransform.OfPoint(lp.Point);
                double rotDeg = UnitConverter.RadiansToDegrees(lp.Rotation);
                string summary = $"point=({UnitConverter.FeetToMeters(pt.X):F4},{UnitConverter.FeetToMeters(pt.Y):F4},{UnitConverter.FeetToMeters(pt.Z):F4}) rot={rotDeg:F2}deg";
                if (element is FamilyInstance fi)
                {
                    var tr = worldTransform.Multiply(fi.GetTotalTransform());
                    summary += $" bx=({tr.BasisX.X:F4},{tr.BasisX.Y:F4},{tr.BasisX.Z:F4}) by=({tr.BasisY.X:F4},{tr.BasisY.Y:F4},{tr.BasisY.Z:F4})";
                }
                return summary;
            }

            default:
                return "none";
        }
    }

    /// <summary>
    /// Extrae todos los sólidos no vacíos de un elemento ya transformados al sistema mundial del anfitrión.
    /// </summary>
    internal static List<Solid> CollectElementSolids(Element element, Transform worldTransform)
    {
        var opts = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            IncludeNonVisibleObjects = false,
            ComputeReferences = false
        };
        var solids = new List<Solid>();
        void Collect(GeometryElement? g)
        {
            if (g == null) return;
            foreach (GeometryObject obj in g)
            {
                if (obj is Solid s && s.Volume > 1e-6)
                {
                    solids.Add(worldTransform.IsIdentity ? s : SolidUtils.CreateTransformed(s, worldTransform));
                }
                else if (obj is GeometryInstance gi)
                {
                    Collect(gi.GetInstanceGeometry());
                }
            }
        }
        Collect(element.get_Geometry(opts));
        return solids;
    }

    internal static string FormatSolidEdgesSummary(List<Solid> solids)
    {
        var parts = new List<string> { $"solids={solids.Count}" };
        for (int i = 0; i < solids.Count; i++)
        {
            var s = solids[i];
            var bb = s.GetBoundingBox();
            parts.Add($"S{i}:vol={UnitConverter.CubicFeetToCubicMeters(s.Volume):F3}m3,faces={s.Faces.Size},edges={s.Edges.Size},bbZ=[{UnitConverter.FeetToMeters(bb.Min.Z):F3},{UnitConverter.FeetToMeters(bb.Max.Z):F3}]");
        }
        return string.Join(" | ", parts);
    }

    /// <summary>
    /// Calcula la caja envolvente mundial exacta (en metros) y la orientación de FamilyInstance en el anfitrión.
    /// </summary>
    internal static string FormatWorldBBoxSummary(Element element, Transform worldTransform, List<Solid> solids)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        int ptCount = 0;
        foreach (var s in solids)
        {
            foreach (Edge e in s.Edges)
            {
                foreach (XYZ p in e.Tessellate())
                {
                    ptCount++;
                    if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                    if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                    if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
                }
            }
        }

        string bboxStr = ptCount > 0
            ? $"bbox=[({UnitConverter.FeetToMeters(minX):F4},{UnitConverter.FeetToMeters(minY):F4},{UnitConverter.FeetToMeters(minZ):F4})..({UnitConverter.FeetToMeters(maxX):F4},{UnitConverter.FeetToMeters(maxY):F4},{UnitConverter.FeetToMeters(maxZ):F4})]"
            : "bbox=empty";

        if (element is FamilyInstance fi)
        {
            var tr = worldTransform.Multiply(fi.GetTotalTransform());
            var o = tr.Origin;
            var bx = tr.BasisX;
            var by = tr.BasisY;
            bboxStr += $" | origin=({UnitConverter.FeetToMeters(o.X):F4},{UnitConverter.FeetToMeters(o.Y):F4},{UnitConverter.FeetToMeters(o.Z):F4}) bx=({bx.X:F4},{bx.Y:F4},{bx.Z:F4}) by=({by.X:F4},{by.Y:F4},{by.Z:F4}) mir={fi.Mirrored} hFlip={fi.HandFlipped} fFlip={fi.FacingFlipped}";
        }
        return bboxStr;
    }

    /// <summary>
    /// Extrae las caras superiores horizontales/inclinadas (Normal.Z > 0.7) con sus vértices en coordenadas mundiales (metros) y locales del ejemplar.
    /// </summary>
    internal static string FormatWallTopExtremesSummary(Element element, Transform worldTransform, List<Solid> solids)
    {
        Transform invLocal = Transform.Identity;
        bool hasLocal = false;
        if (element is FamilyInstance fi)
        {
            var tr = worldTransform.Multiply(fi.GetTotalTransform());
            invLocal = tr.Inverse;
            hasLocal = true;
        }

        var topFaces = new List<(double AvgZ, double AreaSqM, string Summary)>();
        foreach (var s in solids)
        {
            foreach (Face f in s.Faces)
            {
                if (f is not PlanarFace pf || pf.FaceNormal.Z <= 0.7)
                    continue;
                double areaSqM = UnitConverter.SquareFeetToSquareMeters(pf.Area);
                if (areaSqM < 0.02)
                    continue;

                var pts = new List<XYZ>();
                foreach (CurveLoop loop in pf.GetEdgesAsCurveLoops())
                {
                    foreach (Curve c in loop)
                    {
                        var p = c.GetEndPoint(0);
                        if (!pts.Any(q => q.DistanceTo(p) < 1e-4))
                            pts.Add(p);
                    }
                }
                if (pts.Count == 0)
                    continue;

                double avgZ = pts.Average(p => p.Z);
                var ptStrings = pts.Select(p =>
                {
                    double wx = UnitConverter.FeetToMeters(p.X);
                    double wy = UnitConverter.FeetToMeters(p.Y);
                    double wz = UnitConverter.FeetToMeters(p.Z);
                    if (!hasLocal)
                        return $"({wx:F4},{wy:F4},{wz:F4})";
                    var lp = invLocal.OfPoint(p);
                    return $"({wx:F4},{wy:F4},{wz:F4})[u={UnitConverter.FeetToMeters(lp.X):F4},v={UnitConverter.FeetToMeters(lp.Y):F4},w={UnitConverter.FeetToMeters(lp.Z):F4}]";
                });
                topFaces.Add((avgZ, areaSqM, $"area={areaSqM:F3}m2,zAvg={UnitConverter.FeetToMeters(avgZ):F4}m,pts=[{string.Join(";", ptStrings)}]"));
            }
        }

        return string.Join(" || ", topFaces.OrderByDescending(x => x.AvgZ).Select((x, idx) => $"F{idx}:{x.Summary}"));
    }

    /// <summary>
    /// Extrae el valor de un parámetro asegurando conversión automática a METROS para tipos de longitud/área.
    /// </summary>
    internal static object? ExtractParameterValue(Parameter param)
    {
        switch (param.StorageType)
        {
            case StorageType.Double:
                double rawValue = param.AsDouble();
                ForgeTypeId specType = param.Definition.GetDataType();

                if (specType == SpecTypeId.Length)
                    return Math.Round(UnitConverter.FeetToMeters(rawValue), 4);
                if (specType == SpecTypeId.Area)
                    return Math.Round(UnitConverter.SquareFeetToSquareMeters(rawValue), 4);
                if (specType == SpecTypeId.Volume)
                    return Math.Round(UnitConverter.CubicFeetToCubicMeters(rawValue), 4);
                if (specType == SpecTypeId.Angle)
                    return Math.Round(UnitConverter.RadiansToDegrees(rawValue), 4);

                var valueString = param.AsValueString();
                return !string.IsNullOrEmpty(valueString) ? valueString : rawValue;

            case StorageType.Integer:
                return param.AsInteger();

            case StorageType.String:
                return param.AsString();

            case StorageType.ElementId:
                var elemId = param.AsElementId();
                return elemId != null && elemId != ElementId.InvalidElementId ? elemId.Value : null;

            default:
                return param.AsValueString();
        }
    }
}

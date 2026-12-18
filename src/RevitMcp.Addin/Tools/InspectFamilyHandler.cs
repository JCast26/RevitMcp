using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Manejador de la herramienta InspectFamily:
/// Inspecciona el documento de familia (.rfa) activo en el Editor de Familias de Revit,
/// devolviendo parámetros del FamilyManager, formas 3D (Extrusion, Blend, Revolution, Sweep, etc.),
/// planos de referencia, cotas, familias anidadas y la selección actual del usuario.
/// Todas las dimensiones y coordenadas se devuelven en METROS y ángulos en GRADOS.
/// </summary>
public static class InspectFamilyHandler
{
    public static InspectFamilyResponse Execute(UIDocument uidoc, InspectFamilyRequest request)
    {
        var doc = EnsureFamilyDocument(uidoc?.Document);

        var selectedIds = uidoc!.Selection.GetElementIds().Select(id => id.Value).ToList();
        HashSet<long>? filterIds = null;

        if (request.SelectedOnly)
        {
            filterIds = selectedIds.ToHashSet();
        }
        else if (request.ElementIds is { Count: > 0 })
        {
            filterIds = request.ElementIds.ToHashSet();
        }

        var response = new InspectFamilyResponse
        {
            Success = true,
            FamilyTitle = doc.Title,
            FamilyCategory = doc.OwnerFamily?.FamilyCategory?.Name ?? "Unknown",
            SelectedElementIds = selectedIds
        };

        // 1. Parámetros y tipos del FamilyManager
        var famMgr = doc.FamilyManager;
        if (famMgr != null)
        {
            response.CurrentTypeName = famMgr.CurrentType?.Name;

            foreach (FamilyType fType in famMgr.Types)
            {
                if (!string.IsNullOrWhiteSpace(fType.Name))
                    response.Types.Add(fType.Name);
            }

            if (request.IncludeParameters)
            {
                foreach (FamilyParameter fp in famMgr.Parameters)
                {
                    response.Parameters.Add(BuildFamilyParameterDto(fp, famMgr.CurrentType));
                }
            }
        }

        // 2. Formas 3D (Extrusion, Blend, Revolution, Sweep, SweptBlend, Form)
        var formsCollector = new FilteredElementCollector(doc)
            .OfClass(typeof(GenericForm))
            .Cast<GenericForm>();

        foreach (var form in formsCollector)
        {
            if (filterIds != null && !filterIds.Contains(form.Id.Value))
                continue;

            response.Forms.Add(BuildFormDto(doc, form, request.IncludeProfileCurves));
        }

        // 3. Planos de referencia
        if (request.IncludeReferencePlanes)
        {
            var refPlanes = new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>();

            foreach (var rp in refPlanes)
            {
                if (filterIds != null && !filterIds.Contains(rp.Id.Value))
                    continue;

                response.ReferencePlanes.Add(new ReferencePlaneDto
                {
                    ElementId = rp.Id.Value,
                    Name = rp.Name,
                    ReferenceType = rp.get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME)?.AsValueString(),
                    BubbleEnd = ToPoint3DMeters(rp.BubbleEnd),
                    FreeEnd = ToPoint3DMeters(rp.FreeEnd),
                    Normal = RoundVector(rp.Normal),
                    IsPinned = rp.Pinned
                });
            }
        }

        // 4. Cotas / Dimensiones
        if (request.IncludeDimensions)
        {
            var dims = new FilteredElementCollector(doc)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>();

            foreach (var dim in dims)
            {
                if (dim is SpotDimension)
                    continue;

                if (filterIds != null && !filterIds.Contains(dim.Id.Value))
                    continue;

                response.Dimensions.Add(BuildDimensionDto(doc, dim));
            }
        }

        // 5. Vistas y niveles de la familia
        var activeViewId = uidoc.ActiveView?.Id;
        var views = new FilteredElementCollector(doc)
            .OfClass(typeof(View))
            .Cast<View>()
            .Where(v => !v.IsTemplate &&
                        v.ViewType != ViewType.ProjectBrowser &&
                        v.ViewType != ViewType.SystemBrowser &&
                        v.ViewType != ViewType.Internal &&
                        v.ViewType != ViewType.Schedule)
            .OrderBy(v => v.ViewType.ToString())
            .ThenBy(v => v.Name);

        foreach (var v in views)
        {
            response.Views.Add(new FamilyViewDto
            {
                ElementId = v.Id.Value,
                Name = v.Name,
                ViewType = v.ViewType.ToString(),
                GenLevelName = (v as ViewPlan)?.GenLevel?.Name,
                IsActive = activeViewId != null && v.Id == activeViewId
            });
        }

        var levels = new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(l => l.Elevation);

        foreach (var lvl in levels)
        {
            response.Levels.Add(new FamilyLevelDto
            {
                ElementId = lvl.Id.Value,
                Name = lvl.Name,
                ElevationMeters = Math.Round(UnitConverter.FeetToMeters(lvl.Elevation), 4)
            });
        }

        // 6. Familias anidadas
        var nested = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilyInstance))
            .Cast<FamilyInstance>();

        foreach (var fi in nested)
        {
            if (filterIds != null && !filterIds.Contains(fi.Id.Value))
                continue;

            Point3D? loc = (fi.Location as LocationPoint) is LocationPoint lp
                ? ToPoint3DMeters(lp.Point)
                : null;

            response.NestedInstances.Add(new NestedInstanceDto
            {
                ElementId = fi.Id.Value,
                FamilyName = fi.Symbol?.FamilyName ?? string.Empty,
                TypeName = fi.Symbol?.Name ?? fi.Name,
                Location = loc,
                BoundingBox = BuildBoundingBoxMeters(fi),
                IsPinned = fi.Pinned
            });
        }

        return response;
    }

    internal static Document EnsureFamilyDocument(Document? doc)
    {
        if (doc == null)
            throw new InvalidOperationException("No hay ningún documento activo en Autodesk Revit.");

        if (!doc.IsFamilyDocument)
            throw new InvalidOperationException(
                $"El documento activo '{doc.Title}' es un proyecto (.rvt), no una familia (.rfa). " +
                "Abre la familia en el Editor de Familias (Edit Family) para inspeccionarla o modificarla.");

        return doc;
    }

    internal static BoundingBoxMetersDto? BuildBoundingBoxMeters(Element element)
    {
        var bb = element.get_BoundingBox(null);
        if (bb == null)
            return null;

        var min = ToPoint3DMeters(bb.Min);
        var max = ToPoint3DMeters(bb.Max);
        var size = new Point3D(
            Math.Round(max.X - min.X, 4),
            Math.Round(max.Y - min.Y, 4),
            Math.Round(max.Z - min.Z, 4));
        var center = new Point3D(
            Math.Round((min.X + max.X) * 0.5, 4),
            Math.Round((min.Y + max.Y) * 0.5, 4),
            Math.Round((min.Z + max.Z) * 0.5, 4));

        return new BoundingBoxMetersDto
        {
            Min = min,
            Max = max,
            Size = size,
            Center = center
        };
    }

    internal static Point3D ToPoint3DMeters(XYZ pt) => new(
        Math.Round(UnitConverter.FeetToMeters(pt.X), 4),
        Math.Round(UnitConverter.FeetToMeters(pt.Y), 4),
        Math.Round(UnitConverter.FeetToMeters(pt.Z), 4));

    internal static XYZ ToXyzFeet(Point3D pt) => new(
        UnitConverter.MetersToFeet(pt.X),
        UnitConverter.MetersToFeet(pt.Y),
        UnitConverter.MetersToFeet(pt.Z));

    private static Point3D RoundVector(XYZ v) => new(
        Math.Round(v.X, 6),
        Math.Round(v.Y, 6),
        Math.Round(v.Z, 6));

    private static FamilyParameterDto BuildFamilyParameterDto(FamilyParameter fp, FamilyType? currentType)
    {
        ForgeTypeId dataType = fp.Definition.GetDataType();
        object? val = null;

        if (currentType != null && currentType.HasValue(fp))
        {
            switch (fp.StorageType)
            {
                case StorageType.Double:
                    double? raw = currentType.AsDouble(fp);
                    if (raw.HasValue)
                    {
                        if (dataType == SpecTypeId.Length)
                            val = Math.Round(UnitConverter.FeetToMeters(raw.Value), 4);
                        else if (dataType == SpecTypeId.Area)
                            val = Math.Round(UnitConverter.SquareFeetToSquareMeters(raw.Value), 4);
                        else if (dataType == SpecTypeId.Volume)
                            val = Math.Round(UnitConverter.CubicFeetToCubicMeters(raw.Value), 4);
                        else if (dataType == SpecTypeId.Angle)
                            val = Math.Round(UnitConverter.RadiansToDegrees(raw.Value), 4);
                        else
                            val = currentType.AsValueString(fp) ?? (object)Math.Round(raw.Value, 6);
                    }
                    break;

                case StorageType.Integer:
                    val = currentType.AsInteger(fp);
                    break;

                case StorageType.String:
                    val = currentType.AsString(fp);
                    break;

                case StorageType.ElementId:
                    val = currentType.AsElementId(fp)?.Value;
                    break;
            }
        }

        return new FamilyParameterDto
        {
            Id = fp.Id.Value,
            Name = fp.Definition.Name,
            Group = fp.Definition.GetGroupTypeId().TypeId,
            DataType = dataType.TypeId,
            StorageType = fp.StorageType.ToString(),
            IsInstance = fp.IsInstance,
            IsReporting = fp.IsReporting,
            Formula = string.IsNullOrEmpty(fp.Formula) ? null : fp.Formula,
            Value = val
        };
    }

    private static FamilyFormDto BuildFormDto(Document doc, GenericForm form, bool includeProfileCurves)
    {
        var dto = new FamilyFormDto
        {
            ElementId = form.Id.Value,
            Kind = form.GetType().Name,
            Name = form.Name,
            IsSolid = form.IsSolid,
            IsPinned = form.Pinned,
            BoundingBox = BuildBoundingBoxMeters(form)
        };

        switch (form)
        {
            case Extrusion ext:
                dto.StartOffsetMeters = Math.Round(UnitConverter.FeetToMeters(ext.StartOffset), 4);
                dto.EndOffsetMeters = Math.Round(UnitConverter.FeetToMeters(ext.EndOffset), 4);
                PopulateSketchInfo(doc, ext.Sketch, dto, includeProfileCurves, isTopProfile: false);
                break;

            case Blend blend:
                dto.StartOffsetMeters = Math.Round(UnitConverter.FeetToMeters(blend.BottomOffset), 4);
                dto.EndOffsetMeters = Math.Round(UnitConverter.FeetToMeters(blend.TopOffset), 4);
                PopulateSketchInfo(doc, blend.BottomSketch, dto, includeProfileCurves, isTopProfile: false);
                if (includeProfileCurves && blend.TopSketch != null)
                {
                    dto.TopProfileLoops = ExtractProfileLoops(doc, blend.TopSketch, blend.TopSketch.Profile);
                }
                break;

            case Revolution rev:
                dto.StartAngleDegrees = Math.Round(UnitConverter.RadiansToDegrees(rev.StartAngle), 4);
                dto.EndAngleDegrees = Math.Round(UnitConverter.RadiansToDegrees(rev.EndAngle), 4);
                PopulateSketchInfo(doc, rev.Sketch, dto, includeProfileCurves, isTopProfile: false);
                break;

            case Sweep sweep:
                if (includeProfileCurves)
                {
                    if (sweep.PathSketch != null)
                        dto.ProfileLoops = ExtractProfileLoops(doc, sweep.PathSketch, sweep.PathSketch.Profile);
                    if (sweep.ProfileSketch != null)
                        dto.TopProfileLoops = ExtractProfileLoops(doc, sweep.ProfileSketch, sweep.ProfileSketch.Profile);
                }
                break;

            case SweptBlend sb:
                if (sb.BottomSketch != null && sb.BottomProfileSymbol == null)
                {
                    PopulateSketchInfo(doc, sb.BottomSketch, dto, includeProfileCurves, isTopProfile: false);
                }
                else if (sb.PathSketch != null)
                {
                    PopulateSketchInfo(doc, sb.PathSketch, dto, includeProfileCurves, isTopProfile: false);
                }
                else if (includeProfileCurves && sb.SelectedPath != null)
                {
                    var ca = new CurveArray();
                    ca.Append(sb.SelectedPath);
                    var caa = new CurveArrArray();
                    caa.Append(ca);
                    dto.ProfileLoops = ExtractProfileLoops(doc, null, caa);
                }

                if (includeProfileCurves && sb.TopSketch != null && sb.TopProfileSymbol == null)
                {
                    try { dto.TopProfileLoops = ExtractProfileLoops(doc, sb.TopSketch, sb.TopSketch.Profile); } catch { }
                }
                PopulateSweptBlendSymbolInfo(doc, sb, dto);
                break;
        }

        if (form.Combinations != null && !form.Combinations.IsEmpty)
        {
            var combIds = new List<long>();
            foreach (GeomCombination gc in form.Combinations)
            {
                foreach (CombinableElement ce in gc.AllMembers)
                {
                    if (ce.Id != form.Id)
                        combIds.Add(ce.Id.Value);
                }
            }
            if (combIds.Count > 0)
            {
                dto.AssociatedParameters["CombinedWithElementIds"] = string.Join(", ", combIds.Distinct());
            }
        }

        var famMgr = doc.FamilyManager;
        if (famMgr != null)
        {
            foreach (Parameter p in form.Parameters)
            {
                var assoc = famMgr.GetAssociatedFamilyParameter(p);
                if (assoc != null)
                {
                    string key = p.Definition.Name;
                    if (dto.AssociatedParameters.ContainsKey(key))
                        key = $"{key} ({p.Id.Value})";
                    dto.AssociatedParameters[key] = assoc.Definition.Name;
                }
            }
        }

        return dto;
    }

    private static void PopulateSweptBlendSymbolInfo(Document doc, SweptBlend sb, FamilyFormDto dto)
    {
        FamilySymbol? sym1 = sb.BottomProfileSymbol?.Profile;
        if (sym1 == null)
        {
            var p1Id = sb.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId();
            if (p1Id != null && p1Id != ElementId.InvalidElementId)
                sym1 = doc.GetElement(p1Id) as FamilySymbol;
        }

        FamilySymbol? sym2 = sb.TopProfileSymbol?.Profile;
        if (sym2 == null)
        {
            var p2Id = sb.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE)?.AsElementId();
            if (p2Id != null && p2Id != ElementId.InvalidElementId)
                sym2 = doc.GetElement(p2Id) as FamilySymbol;
        }

        var famMgr = doc.FamilyManager;

        if (sym1 != null)
        {
            dto.AssociatedParameters["Profile1Symbol"] = $"{sym1.FamilyName} : {sym1.Name} (Id: {sym1.Id.Value})";
            if (famMgr != null)
            {
                foreach (Parameter p in sym1.Parameters)
                {
                    var assoc = famMgr.GetAssociatedFamilyParameter(p);
                    if (assoc != null)
                    {
                        dto.AssociatedParameters[$"ProfileSymbol.{p.Definition.Name}"] = assoc.Definition.Name;
                    }
                }
            }
        }

        if (sym2 != null)
        {
            dto.AssociatedParameters["Profile2Symbol"] = $"{sym2.FamilyName} : {sym2.Name} (Id: {sym2.Id.Value})";
            if (famMgr != null)
            {
                foreach (Parameter p in sym2.Parameters)
                {
                    var assoc = famMgr.GetAssociatedFamilyParameter(p);
                    if (assoc != null)
                    {
                        dto.AssociatedParameters[$"Profile2Symbol.{p.Definition.Name}"] = assoc.Definition.Name;
                    }
                }
            }
        }

        void RecordSbParam(string key, BuiltInParameter bip, bool isLength = false, bool isAngle = false)
        {
            var p = sb.get_Parameter(bip);
            if (p == null) return;
            var assoc = famMgr?.GetAssociatedFamilyParameter(p);
            string valStr = p.StorageType switch
            {
                StorageType.Double when isLength => $"{Math.Round(UnitConverter.FeetToMeters(p.AsDouble()), 4)} m",
                StorageType.Double when isAngle => $"{Math.Round(UnitConverter.RadiansToDegrees(p.AsDouble()), 4)} deg",
                StorageType.Integer => p.AsInteger().ToString(),
                _ => p.AsValueString() ?? string.Empty
            };
            dto.AssociatedParameters[key] = assoc != null ? $"{valStr} -> {assoc.Definition.Name}" : valStr;
        }

        RecordSbParam("Profile1.OffsetY", BuiltInParameter.PROFILE1_OFFSET_Y, isLength: true);
        RecordSbParam("Profile2.OffsetY", BuiltInParameter.PROFILE2_OFFSET_Y, isLength: true);
        RecordSbParam("Profile1.OffsetX", BuiltInParameter.PROFILE1_OFFSET_X, isLength: true);
        RecordSbParam("Profile2.OffsetX", BuiltInParameter.PROFILE2_OFFSET_X, isLength: true);
        RecordSbParam("Profile1.Angle", BuiltInParameter.PROFILE1_ANGLE, isAngle: true);
        RecordSbParam("Profile2.Angle", BuiltInParameter.PROFILE2_ANGLE, isAngle: true);
        RecordSbParam("Profile1.Flipped", BuiltInParameter.PROFILE1_FLIPPED_HOR);
        RecordSbParam("Profile2.Flipped", BuiltInParameter.PROFILE2_FLIPPED_HOR);
        if (sb.SelectedPath != null)
            dto.AssociatedParameters["PathMode"] = $"SelectedPath (CurveId: {sb.SelectedPath.Id})";
        else if (sb.PathSketch != null)
            dto.AssociatedParameters["PathMode"] = $"PathSketch (Id: {sb.PathSketch.Id.Value})";
    }

    private static void PopulateSketchInfo(Document doc, Sketch? sketch, FamilyFormDto dto, bool includeProfileCurves, bool isTopProfile)
    {
        if (sketch == null)
            return;

        if (!isTopProfile && sketch.SketchPlane != null)
        {
            var plane = sketch.SketchPlane.GetPlane();
            dto.SketchPlaneOrigin = ToPoint3DMeters(plane.Origin);
            dto.SketchPlaneNormal = RoundVector(plane.Normal);
        }

        if (includeProfileCurves)
        {
            try
            {
                var loops = ExtractProfileLoops(doc, sketch, sketch.Profile);
                if (isTopProfile)
                    dto.TopProfileLoops = loops;
                else
                    dto.ProfileLoops = loops;
            }
            catch
            {
                // Algunos croquis internos de SweptBlend basados en FamilySymbolProfile no exponen Profile.
            }
        }
    }

    private static List<List<SketchSegmentDto>> ExtractProfileLoops(Document doc, Sketch? sketch, CurveArrArray? profile)
    {
        var result = new List<List<SketchSegmentDto>>();
        if (profile == null)
            return result;

        var sketchCurves = sketch != null
            ? sketch.GetAllElements()
                .Select(id => doc.GetElement(id))
                .OfType<CurveElement>()
                .Where(ce => ce.GeometryCurve != null && ce.GeometryCurve.IsBound)
                .ToList()
            : new List<CurveElement>();
        var usedCurveIds = new HashSet<long>();

        foreach (CurveArray curveArray in profile)
        {
            var loop = new List<SketchSegmentDto>();
            foreach (Curve curve in curveArray)
            {
                long? matchedCurveId = null;
                if (curve.IsBound && sketchCurves.Count > 0)
                {
                    XYZ mid = curve.Evaluate(0.5, true);
                    XYZ p0 = curve.GetEndPoint(0);
                    XYZ p1 = curve.GetEndPoint(1);
                    foreach (var ce in sketchCurves)
                    {
                        if (usedCurveIds.Contains(ce.Id.Value)) continue;
                        var gc = ce.GeometryCurve;
                        if (gc.Evaluate(0.5, true).DistanceTo(mid) < 1e-3 &&
                            ((gc.GetEndPoint(0).DistanceTo(p0) < 1e-3 && gc.GetEndPoint(1).DistanceTo(p1) < 1e-3) ||
                             (gc.GetEndPoint(0).DistanceTo(p1) < 1e-3 && gc.GetEndPoint(1).DistanceTo(p0) < 1e-3)))
                        {
                            matchedCurveId = ce.Id.Value;
                            usedCurveIds.Add(ce.Id.Value);
                            break;
                        }
                    }
                }

                var seg = new SketchSegmentDto
                {
                    ElementId = matchedCurveId,
                    CurveType = curve.GetType().Name,
                    Start = curve.IsBound ? ToPoint3DMeters(curve.GetEndPoint(0)) : new Point3D(),
                    End = curve.IsBound ? ToPoint3DMeters(curve.GetEndPoint(1)) : new Point3D(),
                    MidPoint = curve.IsBound ? ToPoint3DMeters(curve.Evaluate(0.5, true)) : null
                };

                if (curve is Arc arc)
                {
                    seg.Center = ToPoint3DMeters(arc.Center);
                    seg.RadiusMeters = Math.Round(UnitConverter.FeetToMeters(arc.Radius), 4);
                    if (!curve.IsBound)
                    {
                        seg.Start = ToPoint3DMeters(arc.Center + arc.XDirection * arc.Radius);
                        seg.End = seg.Start;
                    }
                }

                loop.Add(seg);
            }
            result.Add(loop);
        }

        return result;
    }

    private static FamilyDimensionDto BuildDimensionDto(Document doc, Dimension dim)
    {
        double? valMeters = null;
        if (dim.Value.HasValue)
        {
            valMeters = dim.DimensionShape == DimensionShape.Angular
                ? Math.Round(UnitConverter.RadiansToDegrees(dim.Value.Value), 4)
                : Math.Round(UnitConverter.FeetToMeters(dim.Value.Value), 4);
        }

        bool? isLocked = null;
        try
        {
            if (dim.IsLocked is bool locked)
                isLocked = locked;
        }
        catch
        {
            // Dimensiones multisegmento no exponen IsLocked único
        }

        bool? areEqual = null;
        try
        {
            if (dim.Segments != null && dim.Segments.Size > 1)
                areEqual = dim.AreSegmentsEqual;
        }
        catch
        {
        }

        string? labelName = null;
        try
        {
            labelName = dim.FamilyLabel?.Definition?.Name;
        }
        catch
        {
            // Algunas cotas del sistema no soportan FamilyLabel
        }

        string? viewName = null;
        try
        {
            if (dim.View != null)
                viewName = dim.View.Name;
        }
        catch
        {
        }

        var refLabels = new List<string>();
        int refCount = 0;
        try
        {
            if (dim.References != null)
            {
                refCount = dim.References.Size;
                foreach (Reference r in dim.References)
                {
                    var targetElem = doc.GetElement(r.ElementId);
                    string desc = targetElem switch
                    {
                        ReferencePlane rp => $"RP:{(string.IsNullOrWhiteSpace(rp.Name) ? "unnamed" : rp.Name)}({rp.Id.Value})",
                        Level lvl => $"Level:{lvl.Name}({lvl.Id.Value})",
                        CurveElement ce => $"Curve({ce.Id.Value})",
                        null => $"Elem({r.ElementId.Value})",
                        _ => $"{targetElem.GetType().Name}({targetElem.Id.Value})"
                    };
                    refLabels.Add(desc);
                }
            }
        }
        catch
        {
        }

        return new FamilyDimensionDto
        {
            ElementId = dim.Id.Value,
            ValueMeters = valMeters,
            IsLocked = isLocked,
            AreSegmentsEqual = areEqual,
            LabelParameterName = labelName,
            ViewName = viewName,
            ReferenceCount = refCount,
            ReferenceSummary = refLabels.Count > 0 ? string.Join(" | ", refLabels) : null
        };
    }
}

using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Manejador de la herramienta EditFamilyGeometry:
/// Permite modificar geométricamente y paramétricamente los elementos de una familia (.rfa)
/// abierta en el Editor de Familias de Autodesk Revit.
/// Todas las longitudes, desplazamientos y coordenadas se reciben en METROS; los ángulos en GRADOS.
/// </summary>
public static class EditFamilyGeometryHandler
{
    public static EditFamilyGeometryResponse Execute(UIDocument uidoc, EditFamilyGeometryRequest request)
    {
        var doc = InspectFamilyHandler.EnsureFamilyDocument(uidoc?.Document);

        if (doc.IsReadOnly)
            throw new InvalidOperationException("El documento de familia activo está en modo de sólo lectura.");

        if (string.IsNullOrWhiteSpace(request.Operation))
            throw new ArgumentException("El campo 'operation' es obligatorio.", nameof(request.Operation));

        string op = request.Operation.Trim();

        return op.ToLowerInvariant() switch
        {
            "move" => ExecuteMove(uidoc!, doc, request),
            "rotate" => ExecuteRotate(uidoc!, doc, request),
            "mirror" => ExecuteMirror(uidoc!, doc, request),
            "setextrusionbounds" => ExecuteSetBounds(uidoc!, doc, request),
            "scaleprofile" => ExecuteScaleProfile(uidoc!, doc, request),
            "offsetprofile" => ExecuteOffsetProfile(uidoc!, doc, request),
            "replaceextrusionprofile" => ExecuteReplaceProfile(uidoc!, doc, request),
            "createextrusion" => ExecuteCreateExtrusion(uidoc!, doc, request),
            "setfamilyparameter" => ExecuteSetParameter(uidoc!, doc, request),
            "deleteelements" => ExecuteDelete(uidoc!, doc, request),
            "combineelements" or "cutgeometry" => ExecuteCombineElements(uidoc!, doc, request),
            "createreferenceplane" => FamilyParametricTools.ExecuteCreateReferencePlane(uidoc!, doc, request),
            "createlineardimension" => FamilyParametricTools.ExecuteCreateLinearDimension(uidoc!, doc, request),
            "alignandlock" => FamilyParametricTools.ExecuteAlignAndLock(uidoc!, doc, request),
            "managefamilytypes" => FamilyParametricTools.ExecuteManageFamilyTypes(uidoc!, doc, request),
            "configuresweptblenddetour" => ExecuteConfigureSweptBlendDetour(uidoc!, doc, request),
            "configurefrontal125slanted" => ExecuteConfigureFrontal125Slanted(uidoc!, doc, request),
            "unifybarreramsr" or "unifysoportebaranda" => ExecuteUnifyBarreraMsr(uidoc!, doc, request),
            _ => throw new ArgumentException(
                $"Operación desconocida '{request.Operation}'. Operaciones soportadas: " +
                "Move, Rotate, Mirror, SetExtrusionBounds, ScaleProfile, OffsetProfile, " +
                "ReplaceExtrusionProfile, CreateExtrusion, SetFamilyParameter, DeleteElements, " +
                "CombineElements, CreateReferencePlane, CreateLinearDimension, AlignAndLock, ManageFamilyTypes, " +
                "ConfigureSweptBlendDetour, ConfigureFrontal125Slanted, UnifyBarreraMsr, UnifySoporteBaranda.")
        };
    }

    // =====================================================================
    // Transformaciones 3D: Move, Rotate, Mirror
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteMove(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        if (request.TranslationMeters == null)
            throw new ArgumentException("Para 'Move' se requiere 'translationMeters' ({x, y, z} en metros).");

        var ids = ResolveTargetIds(uidoc, doc, request);
        XYZ deltaFeet = InspectFamilyHandler.ToXyzFeet(request.TranslationMeters);

        using (var trans = new Transaction(doc, "MCP: Mover elementos de familia"))
        {
            trans.Start();
            PrepareElementsForModification(doc, ids, request.UnpinIfNeeded);
            ElementTransformUtils.MoveElements(doc, ids, deltaFeet);
            trans.Commit();
        }

        return BuildResponse("Move", doc, ids,
            $"Se desplazaron {ids.Count} elemento(s) por {request.TranslationMeters}.");
    }

    private static EditFamilyGeometryResponse ExecuteRotate(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        if (!request.AngleDegrees.HasValue)
            throw new ArgumentException("Para 'Rotate' se requiere 'angleDegrees' en grados.");

        var ids = ResolveTargetIds(uidoc, doc, request);
        double angleRad = UnitConverter.DegreesToRadians(request.AngleDegrees.Value);

        XYZ originFeet = request.AxisOriginMeters != null
            ? InspectFamilyHandler.ToXyzFeet(request.AxisOriginMeters)
            : ComputeCombinedCenterFeet(doc, ids);

        XYZ dir = request.AxisDirection != null
            ? new XYZ(request.AxisDirection.X, request.AxisDirection.Y, request.AxisDirection.Z)
            : XYZ.BasisZ;

        if (dir.GetLength() < 1e-9)
            throw new ArgumentException("El vector 'axisDirection' no puede ser nulo.");

        Line axis = Line.CreateUnbound(originFeet, dir.Normalize());

        using (var trans = new Transaction(doc, "MCP: Rotar elementos de familia"))
        {
            trans.Start();
            PrepareElementsForModification(doc, ids, request.UnpinIfNeeded);
            ElementTransformUtils.RotateElements(doc, ids, axis, angleRad);
            trans.Commit();
        }

        return BuildResponse("Rotate", doc, ids,
            $"Se rotaron {ids.Count} elemento(s) {request.AngleDegrees.Value:F2}°.");
    }

    private static EditFamilyGeometryResponse ExecuteMirror(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        if (request.PlaneNormal == null)
            throw new ArgumentException("Para 'Mirror' se requiere 'planeNormal' ({x, y, z}).");

        var ids = ResolveTargetIds(uidoc, doc, request);
        XYZ originFeet = request.PlaneOriginMeters != null
            ? InspectFamilyHandler.ToXyzFeet(request.PlaneOriginMeters)
            : XYZ.Zero;

        XYZ normal = new XYZ(request.PlaneNormal.X, request.PlaneNormal.Y, request.PlaneNormal.Z);
        if (normal.GetLength() < 1e-9)
            throw new ArgumentException("El vector 'planeNormal' no puede ser nulo.");

        Plane plane = Plane.CreateByNormalAndOrigin(normal.Normalize(), originFeet);

        IList<ElementId> resultIds;
        using (var trans = new Transaction(doc, "MCP: Simetría de elementos de familia"))
        {
            trans.Start();
            if (!request.Copy)
                PrepareElementsForModification(doc, ids, request.UnpinIfNeeded);

            resultIds = ElementTransformUtils.MirrorElements(doc, ids, plane, request.Copy);
            trans.Commit();
        }

        var affected = resultIds.Count > 0 ? resultIds : ids;
        return BuildResponse("Mirror", doc, affected,
            request.Copy
                ? $"Se crearon {affected.Count} copia(s) simétrica(s)."
                : $"Se reflejaron {ids.Count} elemento(s) en el plano indicado.");
    }

    // =====================================================================
    // Edición de cotas/profundidades: SetExtrusionBounds
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteSetBounds(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var ids = ResolveTargetIds(uidoc, doc, request);

        using (var trans = new Transaction(doc, "MCP: Modificar límites de forma"))
        {
            trans.Start();
            PrepareElementsForModification(doc, ids, request.UnpinIfNeeded);

            foreach (var id in ids)
            {
                var elem = doc.GetElement(id);
                switch (elem)
                {
                    case Extrusion ext:
                        if (request.StartOffsetMeters.HasValue)
                            ext.StartOffset = UnitConverter.MetersToFeet(request.StartOffsetMeters.Value);
                        if (request.EndOffsetMeters.HasValue)
                            ext.EndOffset = UnitConverter.MetersToFeet(request.EndOffsetMeters.Value);
                        if (request.IsSolid.HasValue)
                            SetFormIsSolid(ext, request.IsSolid.Value);
                        break;

                    case Blend blend:
                        if (request.StartOffsetMeters.HasValue)
                            blend.BottomOffset = UnitConverter.MetersToFeet(request.StartOffsetMeters.Value);
                        if (request.EndOffsetMeters.HasValue)
                            blend.TopOffset = UnitConverter.MetersToFeet(request.EndOffsetMeters.Value);
                        if (request.IsSolid.HasValue)
                            SetFormIsSolid(blend, request.IsSolid.Value);
                        break;

                    case Revolution rev:
                        if (request.StartAngleDegrees.HasValue)
                            rev.StartAngle = UnitConverter.DegreesToRadians(request.StartAngleDegrees.Value);
                        if (request.EndAngleDegrees.HasValue)
                            rev.EndAngle = UnitConverter.DegreesToRadians(request.EndAngleDegrees.Value);
                        if (request.IsSolid.HasValue)
                            SetFormIsSolid(rev, request.IsSolid.Value);
                        break;

                    default:
                        throw new InvalidOperationException(
                            $"El elemento {id.Value} ({elem?.GetType().Name}) no es Extrusion, Blend ni Revolution.");
                }
            }

            trans.Commit();
        }

        return BuildResponse("SetExtrusionBounds", doc, ids,
            $"Límites actualizados para {ids.Count} forma(s).");
    }

    // =====================================================================
    // Edición de croquis (SketchEditScope): ScaleProfile, OffsetProfile, ReplaceExtrusionProfile
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteScaleProfile(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        double sx = request.ScaleX ?? request.ScaleFactor ?? 1.0;
        double sy = request.ScaleY ?? request.ScaleFactor ?? 1.0;
        if (sx <= 0 || sy <= 0)
            throw new ArgumentException("Los factores de escala 'scaleX'/'scaleY'/'scaleFactor' deben ser mayores a cero.");

        var ids = ResolveTargetIds(uidoc, doc, request);
        var resultIds = new List<ElementId>(ids.Count);
        bool isUniform = Math.Abs(sx - sy) < 1e-6;

        foreach (var id in ids)
        {
            ElementId currentId = id;
            var sketches = GetEditableSketches(doc, currentId);
            foreach (var sketch in sketches)
            {
                Plane plane = sketch.SketchPlane.GetPlane();
                XYZ pivotFeet = request.PivotMeters != null
                    ? ProjectPointOntoPlane(InspectFamilyHandler.ToXyzFeet(request.PivotMeters), plane)
                    : ComputeProfileCentroidFeet(sketch.Profile);

                var newLoops = new List<List<Curve>>();
                foreach (CurveArray ca in sketch.Profile)
                {
                    var loop = new List<Curve>();
                    foreach (Curve curve in ca)
                    {
                        loop.AddRange(ScaleCurveInPlane(curve, plane, pivotFeet, sx, sy, isUniform));
                    }
                    newLoops.Add(loop);
                }

                currentId = ApplySketchLoops(doc, sketch, newLoops, request.UnpinIfNeeded, currentId, "MCP: Escalar perfil");
            }
            resultIds.Add(currentId);
        }

        return BuildResponse("ScaleProfile", doc, resultIds,
            $"Perfil escalado (scaleX={sx:F3}, scaleY={sy:F3}) en {resultIds.Count} elemento(s).");
    }

    private static EditFamilyGeometryResponse ExecuteOffsetProfile(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        if (!request.OffsetMeters.HasValue)
            throw new ArgumentException("Para 'OffsetProfile' se requiere 'offsetMeters' en metros.");

        double offsetFeet = UnitConverter.MetersToFeet(request.OffsetMeters.Value);
        if (Math.Abs(offsetFeet) < 1e-6)
            throw new ArgumentException("El valor de 'offsetMeters' es demasiado cercano a cero.");

        var ids = ResolveTargetIds(uidoc, doc, request);
        var resultIds = new List<ElementId>(ids.Count);

        foreach (var id in ids)
        {
            ElementId currentId = id;
            var sketches = GetEditableSketches(doc, currentId);
            foreach (var sketch in sketches)
            {
                Plane plane = sketch.SketchPlane.GetPlane();
                var newLoops = new List<List<Curve>>();

                foreach (CurveArray ca in sketch.Profile)
                {
                    var loop = new CurveLoop();
                    foreach (Curve c in ca)
                        loop.Append(c);

                    CurveLoop offsetLoop = OffsetCurveLoopDeterministic(loop, offsetFeet, plane);
                    newLoops.Add(offsetLoop.ToList());
                }

                currentId = ApplySketchLoops(doc, sketch, newLoops, request.UnpinIfNeeded, currentId, "MCP: Desfasar perfil");
            }
            resultIds.Add(currentId);
        }

        return BuildResponse("OffsetProfile", doc, resultIds,
            $"Perfil desfasado {request.OffsetMeters.Value:F4} m en {resultIds.Count} elemento(s).");
    }

    private static EditFamilyGeometryResponse ExecuteReplaceProfile(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var ids = ResolveTargetIds(uidoc, doc, request);
        var resultIds = new List<ElementId>(ids.Count);

        foreach (var id in ids)
        {
            var sketches = GetEditableSketches(doc, id);
            var targetSketch = sketches[0]; // Para Blend, BottomSketch; para Extrusion/Revolution, su Sketch
            Plane plane = targetSketch.SketchPlane.GetPlane();
            var newLoops = BuildLoopsFromRequest(request, plane);

            var updatedId = ApplySketchLoops(doc, targetSketch, newLoops, request.UnpinIfNeeded, id, "MCP: Reemplazar perfil");
            resultIds.Add(updatedId);
        }

        return BuildResponse("ReplaceExtrusionProfile", doc, resultIds,
            $"Perfil reemplazado exitosamente en {resultIds.Count} elemento(s).");
    }

    // =====================================================================
    // Creación de nueva Extrusión (sólido o vacío)
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteCreateExtrusion(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        XYZ originFeet = request.SketchPlaneOriginMeters != null
            ? InspectFamilyHandler.ToXyzFeet(request.SketchPlaneOriginMeters)
            : XYZ.Zero;

        XYZ normal = request.SketchPlaneNormal != null
            ? new XYZ(request.SketchPlaneNormal.X, request.SketchPlaneNormal.Y, request.SketchPlaneNormal.Z)
            : XYZ.BasisZ;

        if (normal.GetLength() < 1e-9)
            throw new ArgumentException("El vector 'sketchPlaneNormal' no puede ser nulo.");

        Plane plane = Plane.CreateByNormalAndOrigin(normal.Normalize(), originFeet);
        var loops = BuildLoopsFromRequest(request, plane);

        var profile = new CurveArrArray();
        foreach (var loop in loops)
        {
            var ca = new CurveArray();
            foreach (var c in loop)
                ca.Append(c);
            profile.Append(ca);
        }

        bool isSolid = request.IsSolid ?? true;
        double startFeet = UnitConverter.MetersToFeet(request.StartOffsetMeters ?? 0.0);
        double endFeet = UnitConverter.MetersToFeet(request.EndOffsetMeters ?? 1.0);

        if (Math.Abs(endFeet - startFeet) < 1e-5)
            throw new ArgumentException("La diferencia entre 'endOffsetMeters' y 'startOffsetMeters' no puede ser cero.");

        Extrusion created;
        var combinedIds = new List<ElementId>();
        using (var trans = new Transaction(doc, "MCP: Crear extrusión en familia"))
        {
            trans.Start();
            var sketchPlane = SketchPlane.Create(doc, plane);
            double initialEnd = Math.Abs(endFeet) > 1e-5 ? endFeet : (endFeet - startFeet);
            created = doc.FamilyCreate.NewExtrusion(isSolid, profile, sketchPlane, initialEnd);
            created.StartOffset = startFeet;
            created.EndOffset = endFeet;

            // Si es un vacío (isSolid == false) y se indicó elementId / elementIds, cortar automáticamente el sólido objetivo
            if (!isSolid && (request.ElementId.HasValue || request.ElementIds is { Count: > 0 } || request.UseSelection))
            {
                doc.Regenerate();
                var targetIds = ResolveTargetIds(uidoc, doc, request);
                var comb = new CombinableElementArray();
                foreach (var tid in targetIds)
                {
                    if (doc.GetElement(tid) is CombinableElement ce && tid != created.Id)
                    {
                        comb.Append(ce);
                        combinedIds.Add(tid);
                    }
                }
                if (comb.Size > 0)
                {
                    comb.Append(created);
                    doc.CombineElements(comb);
                }
            }

            trans.Commit();
        }

        var ids = new List<ElementId> { created.Id };
        ids.AddRange(combinedIds);
        return BuildResponse("CreateExtrusion", doc, ids,
            combinedIds.Count > 0
                ? $"Extrusión vacía creada (Id: {created.Id.Value}) y combinada en corte con {combinedIds.Count} sólido(s)."
                : $"Extrusión {(isSolid ? "sólida" : "vacía")} creada con éxito (Id: {created.Id.Value}).");
    }

    // =====================================================================
    // Combinación geométrica (Cut / Join) y Quiebre Paramétrico en SweptBlend
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteCombineElements(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var ids = ResolveTargetIds(uidoc, doc, request);
        if (ids.Count < 2)
            throw new ArgumentException("Para 'CombineElements' se requieren al menos 2 ElementId en 'elementIds' (sólido y vacío).");

        using (var trans = new Transaction(doc, "MCP: Combinar/Cortar elementos de familia"))
        {
            trans.Start();
            var comb = new CombinableElementArray();
            foreach (var id in ids)
            {
                if (doc.GetElement(id) is not CombinableElement ce)
                    throw new InvalidOperationException($"El elemento {id.Value} no es un CombinableElement.");
                comb.Append(ce);
            }
            doc.CombineElements(comb);
            trans.Commit();
        }

        return BuildResponse("CombineElements", doc, ids,
            $"Se combinaron geométricamente {ids.Count} elementos.");
    }

    private static EditFamilyGeometryResponse ExecuteConfigureSweptBlendDetour(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento no contiene un FamilyManager.");

        // 1. Resolver el SweptBlend objetivo (por defecto elementId, selección, visibilidad 'Exterior' o 5626051)
        ElementId targetId;
        if (request.ElementId.HasValue)
        {
            targetId = new ElementId(request.ElementId.Value);
        }
        else if (request.ElementIds is { Count: > 0 })
        {
            targetId = new ElementId(request.ElementIds[0]);
        }
        else if (uidoc.Selection.GetElementIds().Count > 0)
        {
            targetId = uidoc.Selection.GetElementIds().First();
        }
        else
        {
            var extVis = famMgr.get_Parameter("Exterior");
            var exteriorSb = new FilteredElementCollector(doc)
                .OfClass(typeof(SweptBlend))
                .Cast<SweptBlend>()
                .FirstOrDefault(s => extVis != null && famMgr.GetAssociatedFamilyParameter(s.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM))?.Id == extVis.Id);
            targetId = exteriorSb?.Id ?? new ElementId(5626051L);
        }

        if (doc.GetElement(targetId) is not SweptBlend sb)
            throw new InvalidOperationException($"El elemento {targetId.Value} no es un SweptBlend válido en la familia activa.");

        var existingOffsetParam = famMgr.get_Parameter("Offset Post");
        var existingWidthParam = famMgr.get_Parameter("Width Post");
        var existingShiftParam = famMgr.get_Parameter("Shift Post");
        var ySupParam = famMgr.get_Parameter("Y Sup");
        var heightPostParam = famMgr.get_Parameter("Height Post");
        var gapVParam = famMgr.get_Parameter("Gap V");
        var currentTypeSnapshot = famMgr.CurrentType;

        bool hasExplicitOffset = request.OffsetMeters.HasValue || request.Rectangle?.DepthMeters != null;
        bool hasExplicitWidth = request.NumericValue.HasValue || request.Rectangle?.WidthMeters != null;
        bool hasExplicitShift = request.TranslationMeters != null;

        double defaultOffsetMeters = existingOffsetParam != null && currentTypeSnapshot != null && currentTypeSnapshot.HasValue(existingOffsetParam)
            ? UnitConverter.FeetToMeters(currentTypeSnapshot.AsDouble(existingOffsetParam) ?? UnitConverter.MetersToFeet(0.200))
            : 0.200;
        double defaultWidthMeters = existingWidthParam != null && currentTypeSnapshot != null && currentTypeSnapshot.HasValue(existingWidthParam)
            ? UnitConverter.FeetToMeters(currentTypeSnapshot.AsDouble(existingWidthParam) ?? UnitConverter.MetersToFeet(0.200))
            : 0.200;
        double defaultShiftMeters = existingShiftParam != null && currentTypeSnapshot != null && currentTypeSnapshot.HasValue(existingShiftParam)
            ? UnitConverter.FeetToMeters(currentTypeSnapshot.AsDouble(existingShiftParam) ?? 0.0)
            : 0.0;

        double offsetMeters = request.OffsetMeters ?? request.Rectangle?.DepthMeters ?? defaultOffsetMeters;
        double widthMeters = request.NumericValue ?? request.Rectangle?.WidthMeters ?? defaultWidthMeters;
        double shiftMeters = request.TranslationMeters?.X ?? defaultShiftMeters;

        if (offsetMeters <= 0 || widthMeters <= 0)
            throw new ArgumentException("Los valores de 'Offset Post' y 'Width Post' deben ser mayores que cero.");

        double offsetFeet = UnitConverter.MetersToFeet(offsetMeters);
        double widthFeet = UnitConverter.MetersToFeet(widthMeters);
        double shiftFeet = UnitConverter.MetersToFeet(shiftMeters);

        double? ySupHostFeet = ySupParam != null && currentTypeSnapshot != null && currentTypeSnapshot.HasValue(ySupParam)
            ? currentTypeSnapshot.AsDouble(ySupParam)
            : null;
        double? heightPostFeet = heightPostParam != null && currentTypeSnapshot != null && currentTypeSnapshot.HasValue(heightPostParam)
            ? currentTypeSnapshot.AsDouble(heightPostParam)
            : null;
        double gapVHostFeet = gapVParam != null && currentTypeSnapshot != null && currentTypeSnapshot.HasValue(gapVParam)
            ? (currentTypeSnapshot.AsDouble(gapVParam) ?? 0.0)
            : 0.0;

        // 1B. Antes de abrir la Transaction en doc, intentar anclar la familia de perfil anidada a 'Y Sup' (crecimiento hacia abajo)
        bool nestedProfileAnchored = false;
        string verticalAnchorNote = "Sin parámetro 'Y Sup'";
        if (ySupHostFeet.HasValue)
        {
            FamilySymbol? preSymbol = ResolveSweptBlendProfileSymbol(doc, sb);
            if (preSymbol != null)
            {
                nestedProfileAnchored = TryAnchorProfileTopToYSup(doc, preSymbol.Family, ySupHostFeet.Value, out verticalAnchorNote);
                sb = doc.GetElement(targetId) as SweptBlend
                    ?? throw new InvalidOperationException($"No se pudo recuperar el SweptBlend {targetId.Value} tras recargar el perfil.");
            }
        }

        var affectedIds = new List<ElementId> { sb.Id };
        int createdDimsCount = 0;
        int alignedEdgesCount = 0;
        string alignmentStrategy = "None";
        ElementId voidExtrusionId = ElementId.InvalidElementId;
        var edgeTargetPlanes = new List<(XYZ MidPoint, bool IsVertical, double CoordFeet, ReferencePlane Plane)>();

        ViewPlan planView = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.GenLevel != null && Math.Abs(v.ViewDirection.Z) > 0.99)
            ?? new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate)
            ?? throw new InvalidOperationException("No se encontró una vista de planta (ViewPlan) en la familia.");

        using (var trans = new Transaction(doc, "MCP: Modelar quiebre paramétrico en tapajunta"))
        {
            trans.Start();

            if (famMgr.CurrentType == null)
                famMgr.NewType("Default");

            var origType = famMgr.CurrentType;

            var thicknessParam = famMgr.get_Parameter("Thickness")
                ?? throw new InvalidOperationException("No se encontró el parámetro 'Thickness' en la familia.");

            double thicknessFeet = origType?.AsDouble(thicknessParam) ?? UnitConverter.MetersToFeet(0.010);

            // 2. Crear o recuperar parámetros de ejemplar: Offset Post, Width Post, Shift Post, Total Depth Post y Axis Pos Post
            var offsetPostParam = famMgr.get_Parameter("Offset Post")
                ?? famMgr.AddParameter("Offset Post", GroupTypeId.Geometry, SpecTypeId.Length, true);

            var widthPostParam = famMgr.get_Parameter("Width Post")
                ?? famMgr.AddParameter("Width Post", GroupTypeId.Geometry, SpecTypeId.Length, true);

            var shiftPostParam = famMgr.get_Parameter("Shift Post")
                ?? famMgr.AddParameter("Shift Post", GroupTypeId.Geometry, SpecTypeId.Length, true);

            var totalDepthParam = famMgr.get_Parameter("Total Depth Post")
                ?? famMgr.AddParameter("Total Depth Post", GroupTypeId.Geometry, SpecTypeId.Length, true);

            var axisPosPostParam = famMgr.get_Parameter("Axis Pos Post")
                ?? famMgr.AddParameter("Axis Pos Post", GroupTypeId.Geometry, SpecTypeId.Length, true);

            // Garantizar valores iniciales válidos en todos los tipos sin sobrescribir ajustes previos del usuario
            foreach (FamilyType ft in famMgr.Types)
            {
                if (string.IsNullOrWhiteSpace(ft.Name)) continue;
                famMgr.CurrentType = ft;
                if (hasExplicitOffset || !ft.HasValue(offsetPostParam))
                    famMgr.Set(offsetPostParam, offsetFeet);
                if (hasExplicitWidth || !ft.HasValue(widthPostParam))
                    famMgr.Set(widthPostParam, widthFeet);
                if (hasExplicitShift || !ft.HasValue(shiftPostParam))
                    famMgr.Set(shiftPostParam, shiftFeet);
            }
            if (origType != null)
                famMgr.CurrentType = origType;

            famMgr.Set(offsetPostParam, offsetFeet);
            famMgr.Set(widthPostParam, widthFeet);
            famMgr.Set(shiftPostParam, shiftFeet);
            famMgr.SetFormula(totalDepthParam, "Offset Post + 2 * Thickness");
            famMgr.SetFormula(axisPosPostParam, "Length / 2 + Shift Post");

            // 3. Limpiar elementos auxiliares previos si la operación se re-ejecuta
            var oldVoidIds = new List<ElementId>();
            if (sb.Combinations != null && !sb.Combinations.IsEmpty)
            {
                foreach (GeomCombination gc in sb.Combinations)
                {
                    foreach (CombinableElement ce in gc.AllMembers)
                    {
                        if (ce.Id != sb.Id && ce is Extrusion oldExt && !oldExt.IsSolid)
                            oldVoidIds.Add(oldExt.Id);
                    }
                }
            }
            if (oldVoidIds.Count > 0)
                doc.Delete(oldVoidIds);

            string[] helperPlaneNames =
            {
                "Post_Center_X", "Post_Inner_Left", "Post_Inner_Right", "Post_Outer_Left", "Post_Outer_Right",
                "Post_Wing_Front", "Post_Detour_Inner", "Post_Detour_Outer"
            };
            var oldPlaneIds = new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .Where(rp => helperPlaneNames.Contains(rp.Name, StringComparer.OrdinalIgnoreCase))
                .Select(rp => rp.Id)
                .ToList();
            if (oldPlaneIds.Count > 0)
                doc.Delete(oldPlaneIds);

            // 4. Duplicar/actualizar el FamilySymbol del perfil, asociar espesor a 'Total Depth Post' y anclar tope a 'Y Sup'
            FamilySymbol? origSymbol = ResolveSweptBlendProfileSymbol(doc, sb);

            if (origSymbol == null)
                throw new InvalidOperationException($"No se pudo obtener el FamilySymbol de perfil del SweptBlend {sb.Id.Value}.");

            const string newSymbolName = "Perfil_Exterior_Poste";
            FamilySymbol newSymbol = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family.Id == origSymbol.Family.Id && s.Name.Equals(newSymbolName, StringComparison.OrdinalIgnoreCase))
                ?? (FamilySymbol)origSymbol.Duplicate(newSymbolName);

            foreach (Parameter origParam in origSymbol.Parameters)
            {
                var assoc = famMgr.GetAssociatedFamilyParameter(origParam);
                if (assoc == null) continue;

                var newParam = newSymbol.LookupParameter(origParam.Definition.Name);
                if (newParam == null || newParam.IsReadOnly || !famMgr.CanElementParameterBeAssociated(newParam))
                    continue;

                var targetFamParam = (assoc.Id == thicknessParam.Id || assoc.Definition.Name.Equals("Thickness", StringComparison.OrdinalIgnoreCase))
                    ? totalDepthParam
                    : assoc;

                if (famMgr.GetAssociatedFamilyParameter(newParam)?.Id != targetFamParam.Id)
                {
                    famMgr.AssociateElementParameterToFamilyParameter(newParam, targetFamParam);
                }
            }

            if (ySupParam != null)
            {
                var profileYSupParam = newSymbol.LookupParameter("Y Sup");
                if (profileYSupParam != null && !profileYSupParam.IsReadOnly && famMgr.CanElementParameterBeAssociated(profileYSupParam))
                {
                    if (famMgr.GetAssociatedFamilyParameter(profileYSupParam)?.Id != ySupParam.Id)
                        famMgr.AssociateElementParameterToFamilyParameter(profileYSupParam, ySupParam);
                }
            }

            if (heightPostParam != null)
            {
                var profileHeightParam = newSymbol.LookupParameter("Height");
                if (profileHeightParam != null && !profileHeightParam.IsReadOnly && famMgr.CanElementParameterBeAssociated(profileHeightParam))
                {
                    if (famMgr.GetAssociatedFamilyParameter(profileHeightParam)?.Id != heightPostParam.Id)
                        famMgr.AssociateElementParameterToFamilyParameter(profileHeightParam, heightPostParam);
                }
            }

            var prof1Param = sb.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE);
            if (prof1Param != null && !prof1Param.IsReadOnly)
                prof1Param.Set(newSymbol.Id);

            var prof2Param = sb.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE);
            if (prof2Param != null && !prof2Param.IsReadOnly)
                prof2Param.Set(newSymbol.Id);

            try
            {
                if (sb.BottomProfileSymbol != null && sb.BottomProfileSymbol.Profile?.Id != newSymbol.Id)
                    sb.BottomProfileSymbol.Profile = newSymbol;
                if (sb.TopProfileSymbol != null && sb.TopProfileSymbol.Profile?.Id != newSymbol.Id)
                    sb.TopProfileSymbol.Profile = newSymbol;
            }
            catch
            {
                // Ignorar si ya fue actualizado por BuiltInParameter
            }

            doc.Regenerate();

            // Verificar que el bounding box de sb se haya expandido en -Y
            var sbBox = sb.get_BoundingBox(null)
                ?? throw new InvalidOperationException("No se pudo obtener el BoundingBox del SweptBlend tras actualizar el perfil.");

            double expectedTotalDepthFeet = offsetFeet + 2.0 * thicknessFeet;
            if (Math.Abs((sbBox.Max.Y - sbBox.Min.Y) - expectedTotalDepthFeet) > 1e-3)
            {
                // Fallback seguro si origSymbol es exclusivo de este elemento
                foreach (Parameter origParam in origSymbol.Parameters)
                {
                    var assoc = famMgr.GetAssociatedFamilyParameter(origParam);
                    if (assoc != null && (assoc.Id == thicknessParam.Id || assoc.Definition.Name.Equals("Thickness", StringComparison.OrdinalIgnoreCase)))
                    {
                        famMgr.AssociateElementParameterToFamilyParameter(origParam, totalDepthParam);
                    }
                }
                doc.Regenerate();
                sbBox = sb.get_BoundingBox(null)!;
            }

            // Verificar anclaje vertical superior en 'Y Sup' (crecimiento de 'Height Post' hacia abajo)
            if (ySupParam != null && ySupHostFeet.HasValue && heightPostParam != null && heightPostFeet.HasValue)
            {
                double expMinZ = Math.Min(ySupHostFeet.Value - heightPostFeet.Value, ySupHostFeet.Value - heightPostFeet.Value + gapVHostFeet);
                double expMaxZ = Math.Max(ySupHostFeet.Value, ySupHostFeet.Value + gapVHostFeet);
                double zTolFeet = UnitConverter.MetersToFeet(0.005);

                bool zBoundsOk = nestedProfileAnchored &&
                                 Math.Abs(sbBox.Max.Z - expMaxZ) <= zTolFeet &&
                                 Math.Abs(sbBox.Min.Z - expMinZ) <= zTolFeet;

                if (zBoundsOk)
                {
                    verticalAnchorNote = "Borde superior anclado a 'Y Sup' en el perfil (crecimiento de 'Height Post' hacia abajo)";
                }
                else if (!nestedProfileAnchored)
                {
                    if (TryApplySweptBlendVerticalOffsetsFallback(famMgr, sb, ySupParam, heightPostParam, gapVParam, ref verticalAnchorNote))
                    {
                        doc.Regenerate();
                        sbBox = sb.get_BoundingBox(null)!;
                    }
                }
                else
                {
                    RevitExternalEventHandler.LogTrace(
                        $"ConfigureSweptBlendDetour warning: perfil anclado pero Z=[{UnitConverter.FeetToMeters(sbBox.Min.Z):F4},{UnitConverter.FeetToMeters(sbBox.Max.Z):F4}] != esperado [{UnitConverter.FeetToMeters(expMinZ):F4},{UnitConverter.FeetToMeters(expMaxZ):F4}].");
                }
            }

            // 5. Localizar planos de referencia existentes y crear los 8 planos de referencia del quiebre
            var allRefPlanes = new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .ToList();

            var rpCenterY = allRefPlanes.FirstOrDefault(r => r.Name.Equals("Center (Front/Back)", StringComparison.OrdinalIgnoreCase))
                ?? allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && Math.Abs(r.BubbleEnd.Y) < 1e-4)
                ?? throw new InvalidOperationException("No se encontró el plano de referencia central Y ('Center (Front/Back)').");

            double xLeftEnd = sbBox.Min.X;
            double xRightEnd = sbBox.Max.X;

            var rpLeftEnd = allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && Math.Abs(r.BubbleEnd.X - xLeftEnd) < 1e-3)
                ?? throw new InvalidOperationException("No se encontró el plano de referencia del extremo izquierdo de la tapajunta.");
            var rpRightEnd = allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && Math.Abs(r.BubbleEnd.X - xRightEnd) < 1e-3)
                ?? throw new InvalidOperationException("No se encontró el plano de referencia del extremo derecho de la tapajunta.");

            double halfWidth = widthFeet * 0.5;
            double xCenter = shiftFeet;
            double xInnerLeft = xCenter - halfWidth;
            double xInnerRight = xCenter + halfWidth;
            double xOuterLeft = xCenter - (halfWidth + thicknessFeet);
            double xOuterRight = xCenter + (halfWidth + thicknessFeet);

            double minMarginFeet = UnitConverter.MetersToFeet(0.001);
            if (xOuterLeft <= xLeftEnd + minMarginFeet || xOuterRight >= xRightEnd - minMarginFeet)
            {
                throw new InvalidOperationException(
                    "El quiebre excede los límites longitudinales de 'Length'. Reduce 'Shift Post' o 'Width Post' para conservar alas laterales.");
            }

            double yWingFront = -thicknessFeet;
            double yDetourInner = -(thicknessFeet + offsetFeet);
            double yDetourOuter = -(2.0 * thicknessFeet + offsetFeet);

            ReferencePlane CreateVerticalPlane(double xFeet, string name)
            {
                var rp = doc.FamilyCreate.NewReferencePlane(
                    new XYZ(xFeet, 4.0, 0.0),
                    new XYZ(xFeet, -6.0, 0.0),
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                affectedIds.Add(rp.Id);
                return rp;
            }

            ReferencePlane CreateHorizontalPlane(double yFeet, string name)
            {
                var rp = doc.FamilyCreate.NewReferencePlane(
                    new XYZ(10.0, yFeet, 0.0),
                    new XYZ(-10.0, yFeet, 0.0),
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                affectedIds.Add(rp.Id);
                return rp;
            }

            var rpPostCenterX = CreateVerticalPlane(xCenter, "Post_Center_X");
            var rpInnerLeft = CreateVerticalPlane(xInnerLeft, "Post_Inner_Left");
            var rpInnerRight = CreateVerticalPlane(xInnerRight, "Post_Inner_Right");
            var rpOuterLeft = CreateVerticalPlane(xOuterLeft, "Post_Outer_Left");
            var rpOuterRight = CreateVerticalPlane(xOuterRight, "Post_Outer_Right");

            var rpWingFront = CreateHorizontalPlane(yWingFront, "Post_Wing_Front");
            var rpDetourInner = CreateHorizontalPlane(yDetourInner, "Post_Detour_Inner");
            var rpDetourOuter = CreateHorizontalPlane(yDetourOuter, "Post_Detour_Outer");

            doc.Regenerate();

            // 6. Crear las cotas paramétricas en Ref. Level (Axis Pos Post, EQ, Width Post, Offset Post, Thickness)
            void TryCreateLabeledDimension(ReferencePlane rp1, ReferencePlane rp2, Line dimLine, FamilyParameter labelParam)
            {
                try
                {
                    var refs = new ReferenceArray();
                    refs.Append(rp1.GetReference());
                    refs.Append(rp2.GetReference());
                    var dim = doc.FamilyCreate.NewLinearDimension(planView, dimLine, refs);
                    if (dim != null)
                    {
                        dim.FamilyLabel = labelParam;
                        createdDimsCount++;
                        affectedIds.Add(dim.Id);
                    }
                }
                catch (Exception ex)
                {
                    RevitExternalEventHandler.LogTrace($"TryCreateLabeledDimension('{labelParam.Definition.Name}') warning: {ex.Message}");
                }
            }

            // 6.0 Posición longitudinal del eje móvil Post_Center_X desde el extremo izquierdo ('Length / 2 + Shift Post')
            TryCreateLabeledDimension(
                rpLeftEnd,
                rpPostCenterX,
                Line.CreateBound(new XYZ(xLeftEnd, -0.9, 0.0), new XYZ(xCenter, -0.9, 0.0)),
                axisPosPostParam);

            // 6.1 Simetría EQ respecto al eje móvil Post_Center_X
            try
            {
                var eqRefs = new ReferenceArray();
                eqRefs.Append(rpInnerLeft.GetReference());
                eqRefs.Append(rpPostCenterX.GetReference());
                eqRefs.Append(rpInnerRight.GetReference());
                var eqDim = doc.FamilyCreate.NewLinearDimension(
                    planView,
                    Line.CreateBound(new XYZ(xOuterLeft - 0.5, -1.2, 0.0), new XYZ(xOuterRight + 0.5, -1.2, 0.0)),
                    eqRefs);
                if (eqDim != null)
                {
                    eqDim.AreSegmentsEqual = true;
                    createdDimsCount++;
                    affectedIds.Add(eqDim.Id);
                }
            }
            catch (Exception ex)
            {
                RevitExternalEventHandler.LogTrace($"EQ Dimension warning: {ex.Message}");
            }

            // 6.2 Width Post (luz libre interior X)
            TryCreateLabeledDimension(
                rpInnerLeft,
                rpInnerRight,
                Line.CreateBound(new XYZ(xInnerLeft, -1.5, 0.0), new XYZ(xInnerRight, -1.5, 0.0)),
                widthPostParam);

            // 6.3 Espesor de patas laterales (Thickness)
            TryCreateLabeledDimension(
                rpOuterLeft,
                rpInnerLeft,
                Line.CreateBound(new XYZ(xOuterLeft, -1.8, 0.0), new XYZ(xInnerLeft, -1.8, 0.0)),
                thicknessParam);

            TryCreateLabeledDimension(
                rpInnerRight,
                rpOuterRight,
                Line.CreateBound(new XYZ(xInnerRight, -1.8, 0.0), new XYZ(xOuterRight, -1.8, 0.0)),
                thicknessParam);

            // 6.4 Espesor de alas en Y (Thickness), Offset Post (luz libre interior Y) y espesor frontal (Thickness)
            TryCreateLabeledDimension(
                rpWingFront,
                rpCenterY,
                Line.CreateBound(new XYZ(-1.2, yWingFront, 0.0), new XYZ(-1.2, 0.0, 0.0)),
                thicknessParam);

            TryCreateLabeledDimension(
                rpDetourInner,
                rpWingFront,
                Line.CreateBound(new XYZ(-1.5, yDetourInner, 0.0), new XYZ(-1.5, yWingFront, 0.0)),
                offsetPostParam);

            TryCreateLabeledDimension(
                rpDetourOuter,
                rpDetourInner,
                Line.CreateBound(new XYZ(-1.8, yDetourOuter, 0.0), new XYZ(-1.8, yDetourInner, 0.0)),
                thicknessParam);

            // 7. Crear la extrusión vacía (Void Extrusion) con los 3 bucles de recorte
            var profile = new CurveArrArray();

            void AddRectLoop(double minX, double maxX, double minY, double maxY,
                ReferencePlane? rpMinX, ReferencePlane? rpMaxX, ReferencePlane? rpMinY, ReferencePlane? rpMaxY)
            {
                var p0 = new XYZ(minX, minY, 0.0);
                var p1 = new XYZ(maxX, minY, 0.0);
                var p2 = new XYZ(maxX, maxY, 0.0);
                var p3 = new XYZ(minX, maxY, 0.0);

                var ca = new CurveArray();
                ca.Append(Line.CreateBound(p0, p1)); // Borde inferior (minY)
                ca.Append(Line.CreateBound(p1, p2)); // Borde derecho (maxX)
                ca.Append(Line.CreateBound(p2, p3)); // Borde superior (maxY)
                ca.Append(Line.CreateBound(p3, p0)); // Borde izquierdo (minX)
                profile.Append(ca);

                if (rpMinY != null) edgeTargetPlanes.Add(((p0 + p1) * 0.5, false, minY, rpMinY));
                if (rpMaxX != null) edgeTargetPlanes.Add(((p1 + p2) * 0.5, true, maxX, rpMaxX));
                if (rpMaxY != null) edgeTargetPlanes.Add(((p2 + p3) * 0.5, false, maxY, rpMaxY));
                if (rpMinX != null) edgeTargetPlanes.Add(((p3 + p0) * 0.5, true, minX, rpMinX));
            }

            // Bucle 1: Recorte exterior izquierdo
            AddRectLoop(xLeftEnd, xOuterLeft, yDetourOuter, yWingFront, rpLeftEnd, rpOuterLeft, rpDetourOuter, rpWingFront);
            // Bucle 2: Recorte exterior derecho
            AddRectLoop(xOuterRight, xRightEnd, yDetourOuter, yWingFront, rpOuterRight, rpRightEnd, rpDetourOuter, rpWingFront);
            // Bucle 3: Recorte interior central (alojamiento del poste)
            AddRectLoop(xInnerLeft, xInnerRight, yDetourInner, 0.0, rpInnerLeft, rpInnerRight, rpDetourInner, rpCenterY);

            var sketchPlane = planView.SketchPlane
                ?? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));

            double voidStartFeet = Math.Min(UnitConverter.MetersToFeet(-10.0), sbBox.Min.Z - UnitConverter.MetersToFeet(2.0));
            double voidEndFeet = Math.Max(UnitConverter.MetersToFeet(10.0), sbBox.Max.Z + UnitConverter.MetersToFeet(2.0));

            var voidExt = doc.FamilyCreate.NewExtrusion(false, profile, sketchPlane, voidEndFeet);
            voidExt.StartOffset = voidStartFeet;
            voidExt.EndOffset = voidEndFeet;
            voidExtrusionId = voidExt.Id;
            affectedIds.Add(voidExt.Id);

            // Asociar visibilidad del vacío a 'Exterior' si aplica
            var extVisParam = famMgr.get_Parameter("Exterior");
            var voidVisParam = voidExt.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
            if (extVisParam != null && voidVisParam != null && !voidVisParam.IsReadOnly && famMgr.CanElementParameterBeAssociated(voidVisParam))
            {
                try { famMgr.AssociateElementParameterToFamilyParameter(voidVisParam, extVisParam); } catch { }
            }

            doc.Regenerate();

            // 8. Intentar alinear bordes del croquis o caras 3D del vacío a los planos de referencia
            alignedEdgesCount = TryAlignExtrusionToPlanes(doc, planView, voidExt, edgeTargetPlanes, out alignmentStrategy);

            // 9. Combinar geométricamente (Cut Geometry) el SweptBlend 5626051 con el Void Extrusion
            bool alreadyCombined = false;
            if (sb.Combinations != null && !sb.Combinations.IsEmpty)
            {
                foreach (GeomCombination gc in sb.Combinations)
                {
                    foreach (CombinableElement ce in gc.AllMembers)
                    {
                        if (ce.Id == voidExt.Id)
                            alreadyCombined = true;
                    }
                }
            }

            if (!alreadyCombined)
            {
                var comb = new CombinableElementArray();
                comb.Append(sb);
                comb.Append(voidExt);
                doc.CombineElements(comb);
            }

            doc.Regenerate();
            trans.Commit();
        }

        // 10. Si el alineamiento directo fuera de SketchEditScope no bloqueó los 12 bordes, hacerlo dentro de SketchEditScope
        if (alignedEdgesCount < 10 && voidExtrusionId != ElementId.InvalidElementId)
        {
            if (doc.GetElement(voidExtrusionId) is Extrusion voidExt && voidExt.Sketch != null)
            {
                try
                {
                    using var sketchScope = new SketchEditScope(doc, "MCP: Restringir croquis del vacío a planos de referencia");
                    sketchScope.Start(voidExt.Sketch.Id);

                    using (var alignTrans = new Transaction(doc, "MCP: Alinear líneas de croquis a planos"))
                    {
                        alignTrans.Start();
                        int scopeAligned = AlignSketchModelCurvesToPlanes(doc, planView, voidExt.Sketch, edgeTargetPlanes);
                        if (scopeAligned > alignedEdgesCount)
                        {
                            alignedEdgesCount = scopeAligned;
                            alignmentStrategy = "SketchEditScope";
                        }
                        alignTrans.Commit();
                    }

                    sketchScope.Commit(new RebarFailuresPreprocessor());
                }
                catch (Exception ex)
                {
                    RevitExternalEventHandler.LogTrace($"SketchEditScope alignment warning: {ex.Message}");
                }
            }
        }

        return BuildResponse("ConfigureSweptBlendDetour", doc, new List<ElementId> { sb.Id },
            $"Quiebre paramétrico configurado exitosamente en elemento {sb.Id.Value}: " +
            $"Offset Post = {offsetMeters * 1000:F0} mm (Ejemplar), Width Post = {widthMeters * 1000:F0} mm (Ejemplar), " +
            $"Shift Post = {shiftMeters * 1000:F0} mm (Ejemplar), Axis Pos Post = 'Length / 2 + Shift Post', " +
            $"Total Depth Post = 'Offset Post + 2 * Thickness', perfil '{new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().FirstOrDefault(s => s.Name == "Perfil_Exterior_Poste")?.Name}', " +
            $"Anclaje vertical: {verticalAnchorNote}, " +
            $"{createdDimsCount} cotas paramétricas creadas, {alignedEdgesCount} bordes alineados ({alignmentStrategy}) y corte vacío aplicado (Void Id: {voidExtrusionId.Value}).");
    }

    private static int TryAlignExtrusionToPlanes(
        Document doc,
        ViewPlan planView,
        Extrusion voidExt,
        List<(XYZ MidPoint, bool IsVertical, double CoordFeet, ReferencePlane Plane)> edgeTargetPlanes,
        out string strategy)
    {
        // Intento 1: Alinear ModelCurves del Sketch directamente
        if (voidExt.Sketch != null)
        {
            int count = AlignSketchModelCurvesToPlanes(doc, planView, voidExt.Sketch, edgeTargetPlanes);
            if (count >= 10)
            {
                strategy = "SketchCurves";
                return count;
            }
        }

        // Intento 2: Alinear caras planas verticales 3D del Extrusion a los ReferencePlanes
        int faceAligned = 0;
        try
        {
            var geomElem = voidExt.get_Geometry(new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = true,
                View = planView
            });

            if (geomElem != null)
            {
                foreach (GeometryObject gObj in geomElem)
                {
                    if (gObj is not Solid solid) continue;
                    foreach (Face face in solid.Faces)
                    {
                        if (face is not PlanarFace pf || pf.Reference == null) continue;
                        if (Math.Abs(pf.FaceNormal.Z) > 0.1) continue; // Sólo caras verticales

                        bool isVertEdge = Math.Abs(pf.FaceNormal.X) > 0.9; // Normal en X => borde paralelo a Y
                        BoundingBoxUV uvBox = pf.GetBoundingBox();
                        XYZ faceCenter = pf.Evaluate((uvBox.Min + uvBox.Max) * 0.5);
                        XYZ faceCenterXY = new XYZ(faceCenter.X, faceCenter.Y, 0.0);

                        var match = edgeTargetPlanes
                            .Where(t => t.IsVertical == isVertEdge &&
                                        Math.Abs((isVertEdge ? faceCenter.X : faceCenter.Y) - t.CoordFeet) < 1e-3)
                            .OrderBy(t => faceCenterXY.DistanceTo(t.MidPoint))
                            .FirstOrDefault();

                        if (match.Plane != null && faceCenterXY.DistanceTo(match.MidPoint) < 0.5)
                        {
                            try
                            {
                                doc.FamilyCreate.NewAlignment(planView, match.Plane.GetReference(), pf.Reference);
                                faceAligned++;
                            }
                            catch (Exception ex)
                            {
                                RevitExternalEventHandler.LogTrace($"Face alignment warning: {ex.Message}");
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"TryAlignExtrusionToPlanes (3D faces) warning: {ex.Message}");
        }

        strategy = faceAligned > 0 ? "PlanarFaces3D" : "None";
        return faceAligned;
    }

    private static int AlignSketchModelCurvesToPlanes(
        Document doc,
        ViewPlan planView,
        Sketch sketch,
        List<(XYZ MidPoint, bool IsVertical, double CoordFeet, ReferencePlane Plane)> edgeTargetPlanes)
    {
        int aligned = 0;
        var modelCurves = sketch.GetAllElements()
            .Select(id => doc.GetElement(id))
            .OfType<ModelCurve>()
            .ToList();

        foreach (var mc in modelCurves)
        {
            var curve = mc.GeometryCurve;
            if (curve == null || !curve.IsBound) continue;

            var cRef = curve.Reference;
            if (cRef == null) continue;

            XYZ mid = curve.Evaluate(0.5, true);
            XYZ dir = (curve.GetEndPoint(1) - curve.GetEndPoint(0)).Normalize();
            bool isVert = Math.Abs(dir.Y) > 0.9; // Línea paralela al eje Y (X constante)

            var match = edgeTargetPlanes
                .Where(t => t.IsVertical == isVert &&
                            Math.Abs((isVert ? mid.X : mid.Y) - t.CoordFeet) < 1e-3)
                .OrderBy(t => mid.DistanceTo(t.MidPoint))
                .FirstOrDefault();

            if (match.Plane == null) continue;

            try
            {
                doc.FamilyCreate.NewAlignment(planView, match.Plane.GetReference(), cRef);
                aligned++;
            }
            catch
            {
                try
                {
                    doc.FamilyCreate.NewAlignment(null, match.Plane.GetReference(), cRef);
                    aligned++;
                }
                catch (Exception ex)
                {
                    RevitExternalEventHandler.LogTrace($"Sketch curve alignment warning: {ex.Message}");
                }
            }
        }

        return aligned;
    }

    // =====================================================================
    // Parámetros de familia / elemento y eliminación
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteSetParameter(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ParameterName))
            throw new ArgumentException("Para 'SetFamilyParameter' se requiere 'parameterName'.");

        // Atajos para configurar quiebre o perfil inclinado desde 'SetFamilyParameter'
        if (request.ParameterName.Equals("ConfigureSweptBlendDetour", StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteConfigureSweptBlendDetour(uidoc, doc, request);
        }
        if (request.ParameterName.Equals("ConfigureFrontal125Slanted", StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteConfigureFrontal125Slanted(uidoc, doc, request);
        }
        if (request.ParameterName.Equals("UnifyBarreraMsr", StringComparison.OrdinalIgnoreCase) ||
            request.ParameterName.Equals("UnifySoporteBaranda", StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteUnifyBarreraMsr(uidoc, doc, request);
        }

        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento no contiene un FamilyManager.");

        // Caso A: Si se indicó elementId / useSelection, intentar parámetro directo del elemento
        if (request.ElementId.HasValue || request.ElementIds is { Count: > 0 } || request.UseSelection)
        {
            var ids = ResolveTargetIds(uidoc, doc, request);
            using (var trans = new Transaction(doc, "MCP: Modificar parámetro de elemento"))
            {
                trans.Start();
                foreach (var id in ids)
                {
                    var elem = doc.GetElement(id);
                    Parameter? param = null;
                    if (elem != null && request.ParameterName.StartsWith("BuiltInParameter:", StringComparison.OrdinalIgnoreCase))
                    {
                        var bipName = request.ParameterName.Substring("BuiltInParameter:".Length).Trim();
                        if (Enum.TryParse<BuiltInParameter>(bipName, ignoreCase: true, out var bip))
                            param = elem.get_Parameter(bip);
                    }
                    param ??= elem?.LookupParameter(request.ParameterName);
                    if (param == null)
                        throw new InvalidOperationException(
                            $"No se encontró el parámetro '{request.ParameterName}' en el elemento {id.Value}.");

                    if (!string.IsNullOrWhiteSpace(request.Formula))
                    {
                        var targetFamParam = famMgr.get_Parameter(request.Formula)
                            ?? throw new InvalidOperationException($"No existe el parámetro de familia '{request.Formula}' para asociar.");
                        famMgr.AssociateElementParameterToFamilyParameter(param, targetFamParam);
                    }
                    else
                    {
                        if (param.IsReadOnly)
                            throw new InvalidOperationException(
                                $"El parámetro '{request.ParameterName}' en el elemento {id.Value} es de sólo lectura.");

                        AssignElementParameterValue(param, request);
                    }
                }
                trans.Commit();
            }

            return BuildResponse("SetFamilyParameter", doc, ids,
                $"Parámetro '{request.ParameterName}' actualizado en {ids.Count} elemento(s).");
        }

        // Caso B: Parámetro del FamilyManager (creándolo automáticamente si no existe, o eliminándolo si deleteParameter=true)
        FamilyParameter? famParam = famMgr.get_Parameter(request.ParameterName);

        if (request.DeleteParameter)
        {
            if (famParam == null)
                throw new InvalidOperationException($"No existe el parámetro de familia '{request.ParameterName}' para eliminar.");

            long deletedId = famParam.Id.Value;
            using (var trans = new Transaction(doc, "MCP: Eliminar parámetro de familia"))
            {
                trans.Start();
                famMgr.RemoveParameter(famParam);
                trans.Commit();
            }

            return new EditFamilyGeometryResponse
            {
                Success = true,
                Operation = "SetFamilyParameter",
                AffectedElementIds = new List<long> { deletedId },
                Message = $"Parámetro de familia '{request.ParameterName}' eliminado correctamente."
            };
        }

        using (var trans = new Transaction(doc, "MCP: Modificar parámetro de familia"))
        {
            trans.Start();

            if (!string.IsNullOrWhiteSpace(request.FamilyTypeName))
            {
                FamilyType? targetType = null;
                foreach (FamilyType ft in famMgr.Types)
                {
                    if (ft.Name.Equals(request.FamilyTypeName, StringComparison.OrdinalIgnoreCase))
                    {
                        targetType = ft;
                        break;
                    }
                }
                if (targetType == null)
                    throw new InvalidOperationException($"No se encontró el tipo de familia '{request.FamilyTypeName}'.");

                famMgr.CurrentType = targetType;
            }
            else if (famMgr.CurrentType == null)
            {
                famMgr.NewType("Default");
            }

            if (famParam == null)
            {
                bool isInstance = request.IsInstance
                    ?? !string.Equals(request.StringValue, "Type", StringComparison.OrdinalIgnoreCase);
                ForgeTypeId paramGroup = FamilyParametricTools.ResolveParameterGroup(request.ParameterGroup);
                ForgeTypeId dataType = FamilyParametricTools.ResolveParameterDataType(request.DataType, request);
                famParam = famMgr.AddParameter(request.ParameterName, paramGroup, dataType, isInstance);
            }
            else if (request.IsInstance.HasValue && famParam.IsInstance != request.IsInstance.Value)
            {
                if (request.IsInstance.Value)
                    famMgr.MakeInstance(famParam);
                else
                    famMgr.MakeType(famParam);
            }

            if (request.Formula != null)
            {
                famMgr.SetFormula(famParam, string.IsNullOrWhiteSpace(request.Formula) ? null : request.Formula);
            }
            else if (request.NumericValue.HasValue || request.IntegerValue.HasValue || request.BooleanValue.HasValue ||
                     (request.StringValue != null && !request.StringValue.Equals("Type", StringComparison.OrdinalIgnoreCase) && !request.StringValue.Equals("Instance", StringComparison.OrdinalIgnoreCase)))
            {
                AssignFamilyManagerValue(famMgr, famParam, request);
            }

            trans.Commit();
        }

        return new EditFamilyGeometryResponse
        {
            Success = true,
            Operation = "SetFamilyParameter",
            AffectedElementIds = new List<long> { famParam!.Id.Value },
            Message = $"Parámetro de familia '{request.ParameterName}' actualizado correctamente."
        };
    }

    private static EditFamilyGeometryResponse ExecuteDelete(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var ids = ResolveTargetIds(uidoc, doc, request);

        ICollection<ElementId> deleted;
        using (var trans = new Transaction(doc, "MCP: Eliminar elementos de familia"))
        {
            trans.Start();
            PrepareElementsForModification(doc, ids, request.UnpinIfNeeded);
            deleted = doc.Delete(ids);
            trans.Commit();
        }

        return new EditFamilyGeometryResponse
        {
            Success = true,
            Operation = "DeleteElements",
            AffectedElementIds = deleted.Select(x => x.Value).ToList(),
            Message = $"Se eliminaron {deleted.Count} elemento(s) de la familia."
        };
    }

    // =====================================================================
    // Helpers geométricos compartidos
    // =====================================================================

    private static List<ElementId> ResolveTargetIds(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var rawIds = new HashSet<long>();
        if (request.ElementId.HasValue)
            rawIds.Add(request.ElementId.Value);

        if (request.ElementIds != null)
        {
            foreach (var id in request.ElementIds)
                rawIds.Add(id);
        }

        if (rawIds.Count == 0 && request.UseSelection)
        {
            foreach (var id in uidoc.Selection.GetElementIds())
                rawIds.Add(id.Value);
        }

        if (rawIds.Count == 0)
            throw new ArgumentException("Debes especificar 'elementId', 'elementIds' o activar 'useSelection: true' con un elemento seleccionado en Revit.");

        var resolved = new List<ElementId>(rawIds.Count);
        foreach (var rawId in rawIds)
        {
            var eid = new ElementId(rawId);
            if (doc.GetElement(eid) == null)
                throw new InvalidOperationException($"No existe ningún elemento con ElementId {rawId} en la familia activa.");
            resolved.Add(eid);
        }

        return resolved;
    }

    private static void SetFormIsSolid(GenericForm form, bool isSolid)
    {
        var param = form.get_Parameter(BuiltInParameter.ELEMENT_IS_CUTTING);
        if (param == null || param.IsReadOnly)
            throw new InvalidOperationException($"No es posible cambiar Solid/Void en el elemento {form.Id.Value}.");

        // En Revit: 0 = Solid, 1 = Void
        param.Set(isSolid ? 0 : 1);
    }

    private static void PrepareElementsForModification(Document doc, IEnumerable<ElementId> ids, bool unpinIfNeeded)
    {
        foreach (var id in ids)
        {
            var elem = doc.GetElement(id);
            if (elem != null && elem.Pinned)
            {
                if (!unpinIfNeeded)
                    throw new InvalidOperationException(
                        $"El elemento {id.Value} está bloqueado (Pinned). Pasa 'unpinIfNeeded: true' si deseas desbloquearlo automáticamente.");

                elem.Pinned = false;
            }
        }
    }

    internal static List<Sketch> GetEditableSketches(Document doc, ElementId elementId)
    {
        var elem = doc.GetElement(elementId);
        return elem switch
        {
            Extrusion ext when ext.Sketch != null => new List<Sketch> { ext.Sketch },
            Blend blend => new[] { blend.BottomSketch, blend.TopSketch }.Where(s => s != null).ToList()!,
            SweptBlend sb => new[] { sb.BottomSketch, sb.TopSketch }.Where(s => s != null).ToList()!,
            Revolution rev when rev.Sketch != null => new List<Sketch> { rev.Sketch },
            _ => throw new InvalidOperationException(
                $"El elemento {elementId.Value} ({elem?.GetType().Name}) no tiene un croquis editable compatible.")
        };
    }

    private static ElementId ApplySketchLoops(
        Document doc,
        Sketch sketch,
        List<List<Curve>> newLoops,
        bool unpinIfNeeded,
        ElementId ownerId,
        string txName)
    {
        if (newLoops.Count == 0)
            throw new ArgumentException("El nuevo perfil debe contener al menos un bucle cerrado.");

        var owner = doc.GetElement(ownerId);
        if (owner != null && owner.Pinned)
        {
            if (!unpinIfNeeded)
                throw new InvalidOperationException(
                    $"El elemento {ownerId.Value} está bloqueado (Pinned). Pasa 'unpinIfNeeded: true' para editar su perfil.");

            using var unpinTx = new Transaction(doc, "MCP: Desbloquear elemento");
            unpinTx.Start();
            owner.Pinned = false;
            unpinTx.Commit();
        }

        // En documentos de familia (.rfa), SketchEditScope no está permitido por la API de Revit.
        // Para Extrusion, se recrea preservando sus propiedades, asociaciones de parámetros y bloqueos a niveles.
        if (doc.IsFamilyDocument && owner is Extrusion oldExt)
        {
            return ReplaceExtrusionInFamily(doc, oldExt, sketch, newLoops, txName);
        }

        using var sketchScope = new SketchEditScope(doc, txName);
        sketchScope.Start(sketch.Id);

        using (var trans = new Transaction(doc, txName))
        {
            trans.Start();

            var oldCurveIds = sketch.GetAllElements()
                .Where(eid => doc.GetElement(eid) is CurveElement)
                .ToList();

            if (oldCurveIds.Count > 0)
                doc.Delete(oldCurveIds);

            foreach (var loop in newLoops)
            {
                foreach (var curve in loop)
                    doc.FamilyCreate.NewModelCurve(curve, sketch.SketchPlane);
            }

            trans.Commit();
        }

        sketchScope.Commit(new RebarFailuresPreprocessor());
        return ownerId;
    }

    private static ElementId ReplaceExtrusionInFamily(
        Document doc,
        Extrusion oldExt,
        Sketch oldSketch,
        List<List<Curve>> newLoops,
        string txName)
    {
        var famMgr = doc.FamilyManager;
        bool isSolid = oldExt.IsSolid;
        double startFeet = oldExt.StartOffset;
        double endFeet = oldExt.EndOffset;
        Plane plane = oldSketch.SketchPlane.GetPlane();
        Category? subcat = oldExt.Subcategory;

        // Detectar niveles a los que estaba bloqueada la extrusión (ej. Lower Ref. Level / Upper Ref Level)
        var lockedLevelIds = new List<ElementId>();
        foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            if (d.References == null || d.References.Size < 2) continue;
            bool refsOldExt = false;
            ElementId? lvlId = null;
            foreach (Reference r in d.References)
            {
                if (r.ElementId == oldExt.Id) refsOldExt = true;
                else if (doc.GetElement(r.ElementId) is Level) lvlId = r.ElementId;
            }
            if (refsOldExt && lvlId != null && !lockedLevelIds.Contains(lvlId))
                lockedLevelIds.Add(lvlId);
        }

        // Capturar asociaciones de FamilyParameter y valores clave antes de eliminar
        var paramAssociations = new List<(BuiltInParameter Bip, FamilyParameter FamParam)>();
        BuiltInParameter[] copyBips =
        {
            BuiltInParameter.MATERIAL_ID_PARAM,
            BuiltInParameter.IS_VISIBLE_PARAM,
            BuiltInParameter.EXTRUSION_START_PARAM,
            BuiltInParameter.EXTRUSION_END_PARAM
        };

        ElementId? materialId = oldExt.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId();
        int? isVisibleVal = oldExt.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger();

        if (famMgr != null)
        {
            foreach (var bip in copyBips)
            {
                var p = oldExt.get_Parameter(bip);
                if (p == null) continue;
                var fp = famMgr.GetAssociatedFamilyParameter(p);
                if (fp != null)
                    paramAssociations.Add((bip, fp));
            }
        }

        var profile = new CurveArrArray();
        foreach (var loop in newLoops)
        {
            var ca = new CurveArray();
            foreach (var c in loop)
                ca.Append(c);
            profile.Append(ca);
        }

        Extrusion newExt;
        using (var trans = new Transaction(doc, txName))
        {
            trans.Start();

            var sp = SketchPlane.Create(doc, plane);
            double initialEnd = Math.Abs(endFeet) > 1e-5 ? endFeet : (endFeet - startFeet);
            newExt = doc.FamilyCreate.NewExtrusion(isSolid, profile, sp, initialEnd);
            newExt.StartOffset = startFeet;
            newExt.EndOffset = endFeet;

            if (subcat != null)
            {
                try { newExt.Subcategory = subcat; } catch { }
            }

            if (materialId != null && materialId != ElementId.InvalidElementId)
            {
                var mp = newExt.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                if (mp != null && !mp.IsReadOnly) mp.Set(materialId);
            }

            if (isVisibleVal.HasValue)
            {
                var vp = newExt.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                if (vp != null && !vp.IsReadOnly) vp.Set(isVisibleVal.Value);
            }

            if (famMgr != null)
            {
                foreach (var (bip, fp) in paramAssociations)
                {
                    var np = newExt.get_Parameter(bip);
                    if (np != null && famMgr.CanElementParameterBeAssociated(np))
                    {
                        try { famMgr.AssociateElementParameterToFamilyParameter(np, fp); } catch { }
                    }
                }
            }

            doc.Delete(oldExt.Id);
            doc.Regenerate();

            // Re-bloquear caras superior/inferior a niveles si la extrusión original estaba bloqueada a ellos
            if (lockedLevelIds.Count > 0 && Math.Abs(plane.Normal.Z) > 0.99)
            {
                var elevView = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.Elevation && Math.Abs(v.ViewDirection.Z) < 0.1);

                if (elevView != null)
                {
                    var geom = newExt.get_Geometry(new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = elevView });
                    PlanarFace? topFace = null, botFace = null;
                    double maxZ = double.MinValue, minZ = double.MaxValue;
                    if (geom != null)
                    {
                        foreach (GeometryObject gObj in geom)
                        {
                            if (gObj is not Solid s) continue;
                            foreach (Face f in s.Faces)
                            {
                                if (f is not PlanarFace pf || pf.Reference == null) continue;
                                if (pf.FaceNormal.Z > 0.99 && pf.Origin.Z > maxZ) { maxZ = pf.Origin.Z; topFace = pf; }
                                if (pf.FaceNormal.Z < -0.99 && pf.Origin.Z < minZ) { minZ = pf.Origin.Z; botFace = pf; }
                            }
                        }
                    }

                    foreach (var lid in lockedLevelIds)
                    {
                        if (doc.GetElement(lid) is not Level lvl) continue;
                        if (topFace != null && Math.Abs(lvl.Elevation - maxZ) < 1e-3)
                        {
                            try { doc.FamilyCreate.NewAlignment(elevView, lvl.GetPlaneReference(), topFace.Reference); } catch { }
                        }
                        if (botFace != null && Math.Abs(lvl.Elevation - minZ) < 1e-3)
                        {
                            try { doc.FamilyCreate.NewAlignment(elevView, lvl.GetPlaneReference(), botFace.Reference); } catch { }
                        }
                    }
                }
            }

            trans.Commit();
        }

        return newExt.Id;
    }

    private static List<List<Curve>> BuildLoopsFromRequest(EditFamilyGeometryRequest request, Plane plane)
    {
        if (request.ProfileLoops is { Count: > 0 })
        {
            var loops = new List<List<Curve>>();
            foreach (var rawPts in request.ProfileLoops)
            {
                if (rawPts.Count < 3)
                    throw new ArgumentException("Cada bucle en 'profileLoops' requiere al menos 3 puntos.");

                var pts = rawPts
                    .Select(p => ProjectPointOntoPlane(InspectFamilyHandler.ToXyzFeet(p), plane))
                    .ToList();

                // Si el último punto coincide con el primero, evitar segmento degenerado
                if (pts.Count > 3 && pts[0].DistanceTo(pts[^1]) < 1e-5)
                    pts.RemoveAt(pts.Count - 1);

                var loop = new List<Curve>(pts.Count);
                for (int i = 0; i < pts.Count; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Count];
                    if (a.DistanceTo(b) < 1e-5)
                        throw new ArgumentException("Dos vértices consecutivos en 'profileLoops' coinciden.");
                    loop.Add(Line.CreateBound(a, b));
                }
                loops.Add(loop);
            }
            return loops;
        }

        if (request.Rectangle != null)
        {
            var r = request.Rectangle;
            double minU, minV, maxU, maxV;

            if (r.WidthMeters.HasValue && r.DepthMeters.HasValue)
            {
                if (r.WidthMeters.Value <= 0 || r.DepthMeters.Value <= 0)
                    throw new ArgumentException("'widthMeters' y 'depthMeters' deben ser mayores que cero.");

                double cx = 0, cy = 0;
                if (r.CenterMeters != null)
                {
                    XYZ centerFeet = ProjectPointOntoPlane(InspectFamilyHandler.ToXyzFeet(r.CenterMeters), plane);
                    XYZ rel = centerFeet - plane.Origin;
                    cx = rel.DotProduct(plane.XVec);
                    cy = rel.DotProduct(plane.YVec);
                }

                double hw = UnitConverter.MetersToFeet(r.WidthMeters.Value) * 0.5;
                double hd = UnitConverter.MetersToFeet(r.DepthMeters.Value) * 0.5;
                minU = cx - hw;
                maxU = cx + hw;
                minV = cy - hd;
                maxV = cy + hd;
            }
            else if (r.MinX.HasValue && r.MinY.HasValue && r.MaxX.HasValue && r.MaxY.HasValue)
            {
                minU = UnitConverter.MetersToFeet(r.MinX.Value);
                minV = UnitConverter.MetersToFeet(r.MinY.Value);
                maxU = UnitConverter.MetersToFeet(r.MaxX.Value);
                maxV = UnitConverter.MetersToFeet(r.MaxY.Value);
                if (maxU <= minU || maxV <= minV)
                    throw new ArgumentException("En 'rectangle', maxX debe ser mayor que minX y maxY mayor que minY.");
            }
            else
            {
                throw new ArgumentException("En 'rectangle' especifica ('widthMeters' y 'depthMeters') o ('minX', 'minY', 'maxX', 'maxY').");
            }

            var p0 = plane.Origin + plane.XVec * minU + plane.YVec * minV;
            var p1 = plane.Origin + plane.XVec * maxU + plane.YVec * minV;
            var p2 = plane.Origin + plane.XVec * maxU + plane.YVec * maxV;
            var p3 = plane.Origin + plane.XVec * minU + plane.YVec * maxV;

            return new List<List<Curve>>
            {
                new()
                {
                    Line.CreateBound(p0, p1),
                    Line.CreateBound(p1, p2),
                    Line.CreateBound(p2, p3),
                    Line.CreateBound(p3, p0)
                }
            };
        }

        if (request.Circle != null)
        {
            if (request.Circle.RadiusMeters <= 0)
                throw new ArgumentException("El radio 'circle.radiusMeters' debe ser mayor que cero.");

            double radiusFeet = UnitConverter.MetersToFeet(request.Circle.RadiusMeters);
            XYZ centerFeet = request.Circle.CenterMeters != null
                ? ProjectPointOntoPlane(InspectFamilyHandler.ToXyzFeet(request.Circle.CenterMeters), plane)
                : plane.Origin;

            var arc1 = Arc.Create(centerFeet, radiusFeet, 0, Math.PI, plane.XVec, plane.YVec);
            var arc2 = Arc.Create(centerFeet, radiusFeet, Math.PI, 2 * Math.PI, plane.XVec, plane.YVec);

            return new List<List<Curve>> { new() { arc1, arc2 } };
        }

        throw new ArgumentException("Debes especificar 'profileLoops', 'rectangle' o 'circle' para definir la geometría 2D.");
    }

    internal static XYZ ProjectPointOntoPlane(XYZ point, Plane plane)
    {
        XYZ diff = point - plane.Origin;
        double dist = diff.DotProduct(plane.Normal);
        return point - plane.Normal * dist;
    }

    private static XYZ ComputeProfileCentroidFeet(CurveArrArray profile)
    {
        var pts = new List<XYZ>();
        foreach (CurveArray ca in profile)
        {
            foreach (Curve c in ca)
                pts.Add(c.GetEndPoint(0));
        }

        if (pts.Count == 0)
            return XYZ.Zero;

        XYZ sum = XYZ.Zero;
        foreach (var p in pts)
            sum += p;
        return sum / pts.Count;
    }

    private static IEnumerable<Curve> ScaleCurveInPlane(
        Curve curve,
        Plane plane,
        XYZ pivot,
        double sx,
        double sy,
        bool isUniform)
    {
        XYZ ScalePt(XYZ p)
        {
            XYZ d = p - pivot;
            double u = d.DotProduct(plane.XVec);
            double v = d.DotProduct(plane.YVec);
            return pivot + plane.XVec * (u * sx) + plane.YVec * (v * sy);
        }

        if (curve is Line line)
            return new Curve[] { Line.CreateBound(ScalePt(line.GetEndPoint(0)), ScalePt(line.GetEndPoint(1))) };

        if (curve is Arc arc)
        {
            if (!isUniform)
                throw new InvalidOperationException(
                    "El escalado no uniforme (scaleX != scaleY) no está soportado para arcos circulares; usa un 'scaleFactor' uniforme o 'ReplaceExtrusionProfile'.");

            if (!arc.IsBound || arc.GetEndPoint(0).DistanceTo(arc.GetEndPoint(1)) < 1e-5)
            {
                XYZ scaledCenter = ScalePt(arc.Center);
                double scaledRadius = arc.Radius * sx;
                return new Curve[]
                {
                    Arc.Create(scaledCenter, scaledRadius, 0, Math.PI, plane.XVec, plane.YVec),
                    Arc.Create(scaledCenter, scaledRadius, Math.PI, 2 * Math.PI, plane.XVec, plane.YVec)
                };
            }

            XYZ p0 = ScalePt(arc.GetEndPoint(0));
            XYZ p1 = ScalePt(arc.GetEndPoint(1));
            XYZ pMid = ScalePt(arc.Evaluate(0.5, true));
            return new Curve[] { Arc.Create(p0, p1, pMid) };
        }

        throw new InvalidOperationException($"Tipo de curva '{curve.GetType().Name}' no soportado para escalado automático.");
    }

    private static CurveLoop OffsetCurveLoopDeterministic(CurveLoop loop, double offsetFeet, Plane plane)
    {
        double origArea = ComputeSignedArea2D(loop, plane);
        var posLoop = CurveLoop.CreateViaOffset(loop, offsetFeet, plane.Normal);
        var negLoop = CurveLoop.CreateViaOffset(loop, -offsetFeet, plane.Normal);

        double posArea = Math.Abs(ComputeSignedArea2D(posLoop, plane));
        double negArea = Math.Abs(ComputeSignedArea2D(negLoop, plane));
        double origAbs = Math.Abs(origArea);

        // offsetFeet > 0 debe agrandar el área; offsetFeet < 0 debe reducirla
        if (offsetFeet > 0)
            return posArea >= negArea && posArea >= origAbs ? posLoop : negLoop;
        else
            return posArea <= negArea && posArea <= origAbs ? posLoop : negLoop;
    }

    private static double ComputeSignedArea2D(CurveLoop loop, Plane plane)
    {
        var pts = new List<XYZ>();
        foreach (Curve c in loop)
        {
            var tess = c.Tessellate();
            for (int i = 0; i < tess.Count - 1; i++)
                pts.Add(tess[i]);
        }

        if (pts.Count < 3)
            return 0;

        double area = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            XYZ a = pts[i] - plane.Origin;
            XYZ b = pts[(i + 1) % pts.Count] - plane.Origin;
            double ax = a.DotProduct(plane.XVec);
            double ay = a.DotProduct(plane.YVec);
            double bx = b.DotProduct(plane.XVec);
            double by = b.DotProduct(plane.YVec);
            area += (ax * by) - (bx * ay);
        }

        return area * 0.5;
    }

    private static XYZ ComputeCombinedCenterFeet(Document doc, IEnumerable<ElementId> ids)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        bool any = false;

        foreach (var id in ids)
        {
            var bb = doc.GetElement(id)?.get_BoundingBox(null);
            if (bb == null) continue;
            any = true;
            minX = Math.Min(minX, bb.Min.X);
            minY = Math.Min(minY, bb.Min.Y);
            minZ = Math.Min(minZ, bb.Min.Z);
            maxX = Math.Max(maxX, bb.Max.X);
            maxY = Math.Max(maxY, bb.Max.Y);
            maxZ = Math.Max(maxZ, bb.Max.Z);
        }

        return any
            ? new XYZ((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5)
            : XYZ.Zero;
    }

    private static void AssignElementParameterValue(Parameter param, EditFamilyGeometryRequest request)
    {
        ForgeTypeId dataType = param.Definition.GetDataType();

        switch (param.StorageType)
        {
            case StorageType.Double:
                if (!request.NumericValue.HasValue)
                    throw new ArgumentException($"El parámetro '{param.Definition.Name}' es numérico; proporciona 'numericValue'.");
                param.Set(ConvertInputDoubleToInternal(request.NumericValue.Value, dataType));
                break;

            case StorageType.Integer:
                if (request.BooleanValue.HasValue)
                    param.Set(request.BooleanValue.Value ? 1 : 0);
                else if (request.IntegerValue.HasValue)
                    param.Set(request.IntegerValue.Value);
                else
                    throw new ArgumentException($"El parámetro '{param.Definition.Name}' es entero/booleano; proporciona 'integerValue' o 'booleanValue'.");
                break;

            case StorageType.String:
                if (request.StringValue == null)
                    throw new ArgumentException($"El parámetro '{param.Definition.Name}' es texto; proporciona 'stringValue'.");
                param.Set(request.StringValue);
                break;

            case StorageType.ElementId:
                if (!request.IntegerValue.HasValue)
                    throw new ArgumentException($"El parámetro '{param.Definition.Name}' es ElementId; proporciona 'integerValue'.");
                param.Set(new ElementId((long)request.IntegerValue.Value));
                break;

            default:
                throw new InvalidOperationException($"Tipo de almacenamiento '{param.StorageType}' no soportado directamente.");
        }
    }

    internal static void AssignFamilyManagerValue(FamilyManager famMgr, FamilyParameter fp, EditFamilyGeometryRequest request)
    {
        ForgeTypeId dataType = fp.Definition.GetDataType();

        switch (fp.StorageType)
        {
            case StorageType.Double:
                if (!request.NumericValue.HasValue)
                    throw new ArgumentException($"El parámetro '{fp.Definition.Name}' es numérico; proporciona 'numericValue'.");
                famMgr.Set(fp, ConvertInputDoubleToInternal(request.NumericValue.Value, dataType));
                break;

            case StorageType.Integer:
                if (request.BooleanValue.HasValue)
                    famMgr.Set(fp, request.BooleanValue.Value ? 1 : 0);
                else if (request.IntegerValue.HasValue)
                    famMgr.Set(fp, request.IntegerValue.Value);
                else
                    throw new ArgumentException($"El parámetro '{fp.Definition.Name}' es entero/booleano; proporciona 'integerValue' o 'booleanValue'.");
                break;

            case StorageType.String:
                if (request.StringValue == null)
                    throw new ArgumentException($"El parámetro '{fp.Definition.Name}' es texto; proporciona 'stringValue'.");
                famMgr.Set(fp, request.StringValue);
                break;

            case StorageType.ElementId:
                if (!request.IntegerValue.HasValue)
                    throw new ArgumentException($"El parámetro '{fp.Definition.Name}' es ElementId; proporciona 'integerValue'.");
                famMgr.Set(fp, new ElementId((long)request.IntegerValue.Value));
                break;

            default:
                throw new InvalidOperationException($"Tipo de almacenamiento '{fp.StorageType}' no soportado directamente.");
        }
    }

    private static double ConvertInputDoubleToInternal(double value, ForgeTypeId dataType)
    {
        if (dataType == SpecTypeId.Length)
            return UnitConverter.MetersToFeet(value);
        if (dataType == SpecTypeId.Area)
            return UnitConverter.SquareMetersToSquareFeet(value);
        if (dataType == SpecTypeId.Volume)
            return UnitConverter.CubicMetersToCubicFeet(value);
        if (dataType == SpecTypeId.Angle)
            return UnitConverter.DegreesToRadians(value);

        return value;
    }

    internal static EditFamilyGeometryResponse BuildResponse(
        string operation,
        Document doc,
        IList<ElementId> affectedIds,
        string message)
    {
        BoundingBoxMetersDto? bb = affectedIds.Count == 1
            ? (doc.GetElement(affectedIds[0]) is Element el ? InspectFamilyHandler.BuildBoundingBoxMeters(el) : null)
            : null;

        return new EditFamilyGeometryResponse
        {
            Success = true,
            Operation = operation,
            AffectedElementIds = affectedIds.Select(id => id.Value).ToList(),
            Message = message,
            UpdatedBoundingBox = bb
        };
    }

    // =====================================================================
    // Anclaje vertical superior del perfil de quiebre a 'Y Sup'
    // =====================================================================

    private static FamilySymbol? ResolveSweptBlendProfileSymbol(Document doc, SweptBlend sb)
    {
        FamilySymbol? sym = sb.BottomProfileSymbol?.Profile;
        if (sym == null)
        {
            var p1Id = sb.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId();
            if (p1Id != null && p1Id != ElementId.InvalidElementId)
                sym = doc.GetElement(p1Id) as FamilySymbol;
        }
        return sym;
    }

    private static bool TryAnchorProfileTopToYSup(
        Document hostDoc,
        Family profileFamily,
        double ySupFeet,
        out string trace)
    {
        trace = "No iniciado";
        Document? profDoc = null;
        try
        {
            profDoc = hostDoc.EditFamily(profileFamily);
            if (profDoc == null)
            {
                trace = "EditFamily devolvió null";
                return false;
            }

            var profFamMgr = profDoc.FamilyManager;
            if (profFamMgr == null)
            {
                trace = "Perfil sin FamilyManager";
                return false;
            }

            var profPlanView = new FilteredElementCollector(profDoc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate);
            if (profPlanView == null)
            {
                trace = "Perfil sin ViewPlan";
                return false;
            }

            var profRefPlanes = new FilteredElementCollector(profDoc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .ToList();

            bool alreadyAnchored = profRefPlanes.Any(r => r.Name.Equals("Post_Top_Y", StringComparison.OrdinalIgnoreCase)) &&
                                   profRefPlanes.Any(r => r.Name.Equals("Post_Bottom_Y", StringComparison.OrdinalIgnoreCase)) &&
                                   profFamMgr.get_Parameter("Y Sup") != null;
            if (alreadyAnchored)
            {
                trace = "Perfil anidado ya anclado previamente a 'Y Sup'";
                return true;
            }

            var heightNestedParam = profFamMgr.get_Parameter("Height");
            if (heightNestedParam == null)
            {
                trace = "El perfil anidado no contiene parámetro 'Height'";
                return false;
            }

            var detailCurves = new FilteredElementCollector(profDoc)
                .OfClass(typeof(CurveElement))
                .Cast<CurveElement>()
                .Where(c => c is DetailCurve && c.GeometryCurve != null && c.GeometryCurve.IsBound)
                .ToList();

            if (detailCurves.Count < 4)
            {
                trace = $"Perfil con insuficientes curvas de detalle ({detailCurves.Count})";
                return false;
            }

            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            var horizCurveIds = new HashSet<ElementId>();
            var topCurves = new List<CurveElement>();
            var bottomCurves = new List<CurveElement>();

            foreach (var ce in detailCurves)
            {
                var p0 = ce.GeometryCurve.GetEndPoint(0);
                var p1 = ce.GeometryCurve.GetEndPoint(1);
                minX = Math.Min(minX, Math.Min(p0.X, p1.X));
                maxX = Math.Max(maxX, Math.Max(p0.X, p1.X));
                minY = Math.Min(minY, Math.Min(p0.Y, p1.Y));
                maxY = Math.Max(maxY, Math.Max(p0.Y, p1.Y));
            }

            double currentSpanY = maxY - minY;
            if (currentSpanY <= 1e-4 || Math.Abs(ySupFeet) <= 1e-4)
            {
                trace = "Altura de perfil o 'Y Sup' demasiado pequeña";
                return false;
            }

            foreach (var ce in detailCurves)
            {
                var p0 = ce.GeometryCurve.GetEndPoint(0);
                var p1 = ce.GeometryCurve.GetEndPoint(1);
                if (Math.Abs(p1.Y - p0.Y) < 1e-5 && Math.Abs(p1.X - p0.X) > 1e-5)
                {
                    horizCurveIds.Add(ce.Id);
                    if (Math.Abs(p0.Y - maxY) < 1e-4) topCurves.Add(ce);
                    if (Math.Abs(p0.Y - minY) < 1e-4) bottomCurves.Add(ce);
                }
            }

            if (topCurves.Count == 0 || bottomCurves.Count == 0)
            {
                trace = $"No se identificaron bordes horizontales superior/inferior ({topCurves.Count}/{bottomCurves.Count})";
                return false;
            }

            var rpCenterY = profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && r.Name.Equals("Center (Front/Back)", StringComparison.OrdinalIgnoreCase))
                ?? profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && Math.Abs(r.BubbleEnd.Y) < 1e-4);
            if (rpCenterY == null)
            {
                trace = "No se encontró plano horizontal central Y=0 en el perfil";
                return false;
            }

            var horizPlaneIds = profRefPlanes
                .Where(r => Math.Abs(r.Normal.Y) > 0.99)
                .Select(r => r.Id)
                .ToHashSet();

            using (var profTrans = new Transaction(profDoc, "MCP: Anclar borde superior del perfil a Y Sup"))
            {
                var fho = profTrans.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new RollbackOnErrorFailuresPreprocessor());
                fho.SetClearAfterRollback(true);
                profTrans.SetFailureHandlingOptions(fho);

                profTrans.Start();

                var origProfType = profFamMgr.CurrentType ?? profFamMgr.NewType("AVP-Perfil Tapajunta Posterior");
                var ySupNestedParam = profFamMgr.get_Parameter("Y Sup")
                    ?? profFamMgr.AddParameter("Y Sup", GroupTypeId.Geometry, SpecTypeId.Length, false);

                foreach (FamilyType ft in profFamMgr.Types)
                {
                    if (string.IsNullOrWhiteSpace(ft.Name)) continue;
                    profFamMgr.CurrentType = ft;
                    profFamMgr.Set(ySupNestedParam, ySupFeet);
                }
                profFamMgr.CurrentType = origProfType;
                profFamMgr.Set(ySupNestedParam, ySupFeet);

                double origHeightVal = origProfType.AsDouble(heightNestedParam) ?? currentSpanY;

                // Eliminar únicamente cotas/bloqueos verticales previos ligados a Height o a alineaciones en Y=0/Height
                var dimsToDelete = new List<ElementId>();
                var allDims = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .ToList();

                foreach (var d in allDims)
                {
                    if (ShouldDeleteVerticalProfileDimension(d, horizCurveIds, horizPlaneIds))
                        dimsToDelete.Add(d.Id);
                }

                if (dimsToDelete.Count > 0)
                    profDoc.Delete(dimsToDelete);

                foreach (var ce in detailCurves)
                {
                    if (ce.Pinned) ce.Pinned = false;
                }

                double deltaY = ySupFeet - maxY;
                if (Math.Abs(deltaY) > 1e-6)
                {
                    ElementTransformUtils.MoveElements(profDoc, detailCurves.Select(c => c.Id).ToList(), new XYZ(0.0, deltaY, 0.0));
                }

                double yBottomFeet = ySupFeet - currentSpanY;

                ReferencePlane CreateProfileHorizPlane(double yValFeet, string rpName)
                {
                    var rp = profDoc.FamilyCreate.NewReferencePlane(
                        new XYZ(maxX + 4.0, yValFeet, 0.0),
                        new XYZ(minX - 4.0, yValFeet, 0.0),
                        XYZ.BasisZ,
                        profPlanView);
                    rp.Name = rpName;
                    return rp;
                }

                var rpTop = CreateProfileHorizPlane(ySupFeet, "Post_Top_Y");
                var rpBottom = CreateProfileHorizPlane(yBottomFeet, "Post_Bottom_Y");

                profDoc.Regenerate();

                double dimX1 = maxX + 1.0;
                double dimX2 = maxX + 2.0;

                var refsYSup = new ReferenceArray();
                refsYSup.Append(rpCenterY.GetReference());
                refsYSup.Append(rpTop.GetReference());
                var dimYSup = profDoc.FamilyCreate.NewLinearDimension(
                    profPlanView,
                    Line.CreateBound(new XYZ(dimX1, 0.0, 0.0), new XYZ(dimX1, ySupFeet, 0.0)),
                    refsYSup);
                dimYSup.FamilyLabel = ySupNestedParam;

                var refsHeight = new ReferenceArray();
                refsHeight.Append(rpTop.GetReference());
                refsHeight.Append(rpBottom.GetReference());
                var dimHeight = profDoc.FamilyCreate.NewLinearDimension(
                    profPlanView,
                    Line.CreateBound(new XYZ(dimX2, ySupFeet, 0.0), new XYZ(dimX2, yBottomFeet, 0.0)),
                    refsHeight);
                dimHeight.FamilyLabel = heightNestedParam;

                foreach (var tc in topCurves)
                {
                    var cRef = tc.GeometryCurve.Reference ?? new Reference(tc);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpTop.GetReference(), cRef);
                }

                foreach (var bc in bottomCurves)
                {
                    var cRef = bc.GeometryCurve.Reference ?? new Reference(bc);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpBottom.GetReference(), cRef);
                }

                profDoc.Regenerate();

                // Auto-verificación interna en profDoc: variar Height y confirmar que Top queda fijo y Bottom baja
                if (!heightNestedParam.IsDeterminedByFormula)
                {
                    double deltaTest = UnitConverter.MetersToFeet(0.30);
                    profFamMgr.Set(heightNestedParam, origHeightVal + deltaTest);
                    profDoc.Regenerate();

                    double testTopY = topCurves[0].GeometryCurve.GetEndPoint(0).Y;
                    double testBottomY = bottomCurves[0].GeometryCurve.GetEndPoint(0).Y;
                    double expectedTestBottomY = ySupFeet - (origHeightVal + deltaTest);

                    profFamMgr.Set(heightNestedParam, origHeightVal);
                    profDoc.Regenerate();

                    if (Math.Abs(testTopY - ySupFeet) > 1e-3 || Math.Abs(testBottomY - expectedTestBottomY) > 1e-3)
                    {
                        profTrans.RollBack();
                        trace = $"Verificación de flexión en perfil falló (top={UnitConverter.FeetToMeters(testTopY):F3}, bottom={UnitConverter.FeetToMeters(testBottomY):F3})";
                        return false;
                    }
                }

                if (profTrans.Commit() != TransactionStatus.Committed)
                {
                    trace = "La transacción en la familia de perfil no se confirmó";
                    return false;
                }
            }

            profDoc.LoadFamily(hostDoc, new DetourFamilyLoadOptions());
            trace = "Perfil anidado actualizado y recargado con tope en 'Y Sup'";
            return true;
        }
        catch (Exception ex)
        {
            trace = $"Excepción al actualizar perfil anidado: {ex.Message}";
            RevitExternalEventHandler.LogTrace($"TryAnchorProfileTopToYSup warning: {ex}");
            return false;
        }
        finally
        {
            if (profDoc != null)
            {
                try { profDoc.Close(false); } catch { }
            }
        }
    }

    private static bool ShouldDeleteVerticalProfileDimension(
        Dimension d,
        HashSet<ElementId> horizCurveIds,
        HashSet<ElementId> horizPlaneIds)
    {
        string? label = null;
        try { label = d.FamilyLabel?.Definition?.Name; } catch { }

        if (!string.IsNullOrEmpty(label))
            return label.Equals("Height", StringComparison.OrdinalIgnoreCase);

        if (d.DimensionShape != DimensionShape.Linear || d.AreSegmentsEqual == true)
            return false;

        if (d.Value.HasValue && Math.Abs(d.Value.Value) > 1e-6)
            return false;

        try
        {
            if (d.Curve is Line dimLine && Math.Abs(dimLine.Direction.Y) > 0.9)
                return true;
        }
        catch { }

        if (d.References != null && d.References.Size >= 2)
        {
            bool allHorizontal = true;
            foreach (Reference r in d.References)
            {
                if (!horizCurveIds.Contains(r.ElementId) && !horizPlaneIds.Contains(r.ElementId))
                {
                    allHorizontal = false;
                    break;
                }
            }
            if (allHorizontal) return true;
        }

        return false;
    }

    private static bool TryApplySweptBlendVerticalOffsetsFallback(
        FamilyManager famMgr,
        SweptBlend sb,
        FamilyParameter ySupParam,
        FamilyParameter heightPostParam,
        FamilyParameter? gapVParam,
        ref string anchorNote)
    {
        var p1 = sb.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y);
        var p2 = sb.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y);
        if (p1 == null || p2 == null || !famMgr.CanElementParameterBeAssociated(p1) || !famMgr.CanElementParameterBeAssociated(p2))
            return false;

        var a1 = famMgr.GetAssociatedFamilyParameter(p1);
        var a2 = famMgr.GetAssociatedFamilyParameter(p2);
        bool gapOnFirst = gapVParam != null && a1?.Id == gapVParam.Id && a2?.Id != gapVParam.Id;

        var offBaseParam = famMgr.get_Parameter("Post Offset V Base")
            ?? famMgr.AddParameter("Post Offset V Base", GroupTypeId.Constraints, SpecTypeId.Length, true);
        var offSlopeParam = famMgr.get_Parameter("Post Offset V Slope")
            ?? famMgr.AddParameter("Post Offset V Slope", GroupTypeId.Constraints, SpecTypeId.Length, true);

        bool hasBarrera2 = famMgr.get_Parameter("Barrera 2.0") != null && famMgr.get_Parameter("Height") != null;
        string topExpr = hasBarrera2 ? "if(Barrera 2.0, Y Sup, Height)" : "Y Sup";

        famMgr.SetFormula(offBaseParam, $"{topExpr} - Height Post");
        famMgr.SetFormula(offSlopeParam, gapVParam != null ? $"{topExpr} - Height Post + Gap V" : $"{topExpr} - Height Post");

        famMgr.AssociateElementParameterToFamilyParameter(gapOnFirst ? p1 : p2, offSlopeParam);
        famMgr.AssociateElementParameterToFamilyParameter(gapOnFirst ? p2 : p1, offBaseParam);

        anchorNote = $"SweptBlend Vertical Profile Offset anclado a '{topExpr} - Height Post' (crecimiento hacia abajo)";
        return true;
    }

    // =====================================================================
    // Configuración de placa frontal 'Barrera 1.25' (únicamente inclinada,
    // altura compartida con 'Exterior' creciendo desde arriba hacia abajo)
    // =====================================================================

    private static EditFamilyGeometryResponse ExecuteConfigureFrontal125Slanted(
        UIDocument uidoc,
        Document doc,
        EditFamilyGeometryRequest request)
    {
        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento no contiene un FamilyManager.");

        var visBarrera125 = famMgr.get_Parameter("Barrera 1.25");
        SweptBlend? sb = null;
        if (request.ElementId.HasValue)
        {
            sb = doc.GetElement(new ElementId(request.ElementId.Value)) as SweptBlend;
        }
        else if (request.ElementIds is { Count: > 0 })
        {
            sb = doc.GetElement(new ElementId(request.ElementIds[0])) as SweptBlend;
        }
        else if (visBarrera125 != null)
        {
            sb = new FilteredElementCollector(doc)
                .OfClass(typeof(SweptBlend))
                .Cast<SweptBlend>()
                .FirstOrDefault(s => famMgr.GetAssociatedFamilyParameter(s.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM))?.Id == visBarrera125.Id);
        }

        if (sb == null)
            throw new InvalidOperationException("No se encontró el SweptBlend correspondiente a 'Barrera 1.25'.");

        var heightParam = famMgr.get_Parameter("Height")
            ?? throw new InvalidOperationException("No se encontró el parámetro de familia 'Height'.");
        var heightPostParam = famMgr.get_Parameter("Height Post")
            ?? throw new InvalidOperationException("No se encontró el parámetro de familia 'Height Post'.");
        var thicknessParam = famMgr.get_Parameter("Thickness")
            ?? throw new InvalidOperationException("No se encontró el parámetro de familia 'Thickness'.");
        var gapVParam = famMgr.get_Parameter("Gap V");

        var origType = famMgr.CurrentType
            ?? throw new InvalidOperationException("La familia activa no tiene un tipo actual.");

        double topHeightFeet = origType.AsDouble(heightParam) ?? UnitConverter.MetersToFeet(1.31);
        double heightPostFeet = origType.AsDouble(heightPostParam) ?? UnitConverter.MetersToFeet(1.30);
        double thicknessFeet = origType.AsDouble(thicknessParam) ?? UnitConverter.MetersToFeet(0.01);

        var origSymbol = ResolveSweptBlendProfileSymbol(doc, sb)
            ?? throw new InvalidOperationException($"No se pudo resolver el perfil del SweptBlend {sb.Id.Value}.");

        string symbolName = origSymbol.Name;
        var profileFamily = origSymbol.Family;
        string profileFamilyName = profileFamily.Name;

        // 1. Actualizar familia de perfil anidada fuera de la Transaction anfitriona
        var attempts = new (bool UseEndpointDims, bool AlignSlanted)[]
        {
            (false, false),
            (false, true),
            (true, false)
        };
        var failLogs = new List<string>();
        string profLog = "";
        foreach (var (useEndDims, alignSlant) in attempts)
        {
            string res = TryConfigureFrontal125Profile(
                doc, profileFamily, topHeightFeet, heightPostFeet, thicknessFeet, useEndDims, alignSlant);
            if (!res.StartsWith("FAIL:", StringComparison.Ordinal))
            {
                profLog = res;
                break;
            }
            failLogs.Add(res);
        }

        if (string.IsNullOrEmpty(profLog))
            throw new InvalidOperationException($"No se pudo actualizar el perfil '{profileFamilyName}': {string.Join(" || ", failLogs)}");

        BoundingBoxMetersDto? sbBb;
        using (var trans = new Transaction(doc, "MCP: Configurar placa inclinada continua Barrera 1.25"))
        {
            trans.Start();

            sb = doc.GetElement(sb.Id) as SweptBlend
                ?? throw new InvalidOperationException($"No se recuperó el SweptBlend {sb.Id.Value} tras recargar el perfil.");

            var updatedSymbol = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family.Name.Equals(profileFamilyName, StringComparison.OrdinalIgnoreCase) &&
                                     s.Name.Equals(symbolName, StringComparison.OrdinalIgnoreCase))
                ?? ResolveSweptBlendProfileSymbol(doc, sb)
                ?? throw new InvalidOperationException($"No se encontró el FamilySymbol '{symbolName}' tras recargar.");

            void EnsureAssoc(string paramNameOnSymbol, FamilyParameter hostFamParam)
            {
                var p = updatedSymbol.LookupParameter(paramNameOnSymbol);
                if (p == null || p.IsReadOnly || !famMgr.CanElementParameterBeAssociated(p))
                    return;
                if (famMgr.GetAssociatedFamilyParameter(p)?.Id != hostFamParam.Id)
                    famMgr.AssociateElementParameterToFamilyParameter(p, hostFamParam);
            }

            EnsureAssoc("Top Height", heightParam);
            EnsureAssoc("Height", heightPostParam);
            EnsureAssoc("Thickness", thicknessParam);

            if (gapVParam != null)
            {
                var p1 = sb.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y);
                var p2 = sb.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y);
                bool gapAssociated = (p1 != null && famMgr.GetAssociatedFamilyParameter(p1)?.Id == gapVParam.Id) ||
                                     (p2 != null && famMgr.GetAssociatedFamilyParameter(p2)?.Id == gapVParam.Id);
                if (!gapAssociated && p2 != null && famMgr.CanElementParameterBeAssociated(p2))
                    famMgr.AssociateElementParameterToFamilyParameter(p2, gapVParam);
            }

            doc.Regenerate();
            sbBb = InspectFamilyHandler.BuildBoundingBoxMeters(sb);
            trans.Commit();
        }

        return BuildResponse("ConfigureFrontal125Slanted", doc, new List<ElementId> { sb.Id },
            $"Perfil '{symbolName}' de Barrera 1.25 ({sb.Id.Value}) convertido en placa recta inclinada continua " +
            $"(sin tramo vertical inferior): {profLog}. Top Height -> 'Height', Height -> 'Height Post', Thickness -> 'Thickness'. " +
            $"Z actual = [{sbBb?.Min.Z:F4} m, {sbBb?.Max.Z:F4} m], Y actual = [{sbBb?.Min.Y:F4} m, {sbBb?.Max.Y:F4} m].");
    }

    private static string TryConfigureFrontal125Profile(
        Document hostDoc,
        Family profileFamily,
        double topHeightFeet,
        double heightPostFeet,
        double thicknessFeet,
        bool useEndpointDimensionsFallback,
        bool alignSlantedEndpoints = false)
    {
        Document? profDoc = null;
        try
        {
            profDoc = hostDoc.EditFamily(profileFamily);
            if (profDoc == null)
                return "FAIL: EditFamily devolvió null.";

            var profFamMgr = profDoc.FamilyManager;
            if (profFamMgr == null)
                return "FAIL: El perfil no contiene FamilyManager.";

            var profPlanView = new FilteredElementCollector(profDoc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate);
            if (profPlanView == null)
                return "FAIL: No se encontró vista de planta en el perfil.";

            var allDetailCurves = new FilteredElementCollector(profDoc)
                .OfClass(typeof(CurveElement))
                .Cast<CurveElement>()
                .Where(c => c is DetailCurve)
                .ToList();

            var detailCurves = allDetailCurves
                .Where(c => c.GeometryCurve is Line && c.GeometryCurve.IsBound)
                .ToList();

            RevitExternalEventHandler.LogTrace(
                $"Frontal125 inspect: types={profFamMgr.Types.Size}, params={profFamMgr.Parameters.Size}, allCurves={allDetailCurves.Count}, lines={detailCurves.Count}");

            var inclinedLines = detailCurves
                .Where(c =>
                {
                    var p0 = c.GeometryCurve.GetEndPoint(0);
                    var p1 = c.GeometryCurve.GetEndPoint(1);
                    return Math.Abs(p1.Y - p0.Y) > UnitConverter.MetersToFeet(0.20) &&
                           Math.Abs(p1.X - p0.X) > UnitConverter.MetersToFeet(0.01);
                })
                .OrderByDescending(c => c.GeometryCurve.Length)
                .Take(2)
                .ToList();

            if (inclinedLines.Count < 2)
                return $"FAIL: Se esperaban al menos 2 líneas inclinadas principales en el perfil (encontradas: {inclinedLines.Count}).";

            double yMaxAll = double.MinValue;
            double yMinAll = double.MaxValue;
            foreach (var ce in detailCurves)
            {
                var p0 = ce.GeometryCurve.GetEndPoint(0);
                var p1 = ce.GeometryCurve.GetEndPoint(1);
                yMaxAll = Math.Max(yMaxAll, Math.Max(p0.Y, p1.Y));
                yMinAll = Math.Min(yMinAll, Math.Min(p0.Y, p1.Y));
            }

            static (XYZ Top, XYZ Bot) OrientTopBottom(Curve c)
            {
                var p0 = c.GetEndPoint(0);
                var p1 = c.GetEndPoint(1);
                return p0.Y >= p1.Y ? (p0, p1) : (p1, p0);
            }

            static double EvalXAtY((XYZ Top, XYZ Bot) seg, double y) =>
                seg.Top.X + ((seg.Bot.X - seg.Top.X) / (seg.Bot.Y - seg.Top.Y)) * (y - seg.Top.Y);

            var segA = OrientTopBottom(inclinedLines[0].GeometryCurve);
            var segB = OrientTopBottom(inclinedLines[1].GeometryCurve);

            double xTopA = EvalXAtY(segA, yMaxAll);
            double xTopB = EvalXAtY(segB, yMaxAll);
            if (Math.Abs(xTopA) > Math.Abs(xTopB))
            {
                (segA, segB) = (segB, segA);
                (xTopA, xTopB) = (xTopB, xTopA);
            }

            double xBotA = EvalXAtY(segA, yMinAll);
            double spanYOld = yMaxAll - yMinAll;
            if (spanYOld <= 1e-4)
                return "FAIL: Altura geométrica inválida en el perfil existente.";

            double dirSign = xTopA >= 0 ? 1.0 : -1.0;
            double topOffsetAbs = Math.Abs(xTopA);
            double signedSlopeK = ((xBotA - xTopA) * dirSign) / spanYOld;
            double cosTheta = 1.0 / Math.Sqrt(1.0 + signedSlopeK * signedSlopeK);
            double horizWidthOld = Math.Abs(xTopB - xTopA);
            double perpThickMeasured = horizWidthOld * cosTheta;
            double baseThicknessFeet = Math.Abs(perpThickMeasured - thicknessFeet) < UnitConverter.MetersToFeet(0.002)
                ? thicknessFeet
                : perpThickMeasured;

            double slopeExact = Math.Round(signedSlopeK, 9);
            string slopeLiteral = slopeExact.ToString("F9", System.Globalization.CultureInfo.InvariantCulture);

            var profRefPlanes = new FilteredElementCollector(profDoc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .ToList();

            var rpCenterX = profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && r.Name.Equals("Center (Left/Right)", StringComparison.OrdinalIgnoreCase))
                ?? profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && Math.Abs(r.BubbleEnd.X) < 1e-4);
            var rpCenterY = profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && r.Name.Equals("Center (Front/Back)", StringComparison.OrdinalIgnoreCase))
                ?? profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && Math.Abs(r.BubbleEnd.Y) < 1e-4);

            if (rpCenterX == null || rpCenterY == null)
                return "FAIL: No se encontraron planos de referencia centrales en el perfil.";

            FamilyParameter pTopHeight, pHeight, pThick, pTopOffsetX, pBotOffsetX, pHorizThick;
            FamilyParameter? pTopOutOffsetX = null, pBotOutOffsetX = null;
            ElementId topLineId, rightLineId, botLineId, leftLineId;

            string modeTag = useEndpointDimensionsFallback ? "EndpointDims" : (alignSlantedEndpoints ? "EndpointAlign+Slanted" : "EndpointAlign");
            var createPreproc = new RollbackOnErrorFailuresPreprocessor();
            using (var profTrans = new Transaction(profDoc, "MCP: Perfil Frontal 1.25 inclinado continuo"))
            {
                var fho = profTrans.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(createPreproc);
                fho.SetClearAfterRollback(true);
                profTrans.SetFailureHandlingOptions(fho);

                profTrans.Start();

                var origProfType = profFamMgr.CurrentType ?? profFamMgr.NewType("FRONTAL 1.25");

                FamilyParameter GetOrCreateLengthParam(string name)
                {
                    var fp = profFamMgr.get_Parameter(name)
                        ?? profFamMgr.AddParameter(name, GroupTypeId.Geometry, SpecTypeId.Length, false);
                    if (!string.IsNullOrEmpty(fp.Formula))
                        profFamMgr.SetFormula(fp, null);
                    return fp;
                }

                pTopHeight = GetOrCreateLengthParam("Top Height");
                pHeight = GetOrCreateLengthParam("Height");
                pThick = GetOrCreateLengthParam("Thickness");
                pTopOffsetX = GetOrCreateLengthParam("Top Offset X");
                pBotOffsetX = GetOrCreateLengthParam("Bottom Offset X");
                pHorizThick = GetOrCreateLengthParam("Horiz Thickness");
                pTopOutOffsetX = useEndpointDimensionsFallback ? GetOrCreateLengthParam("Top Outer Offset X") : null;
                pBotOutOffsetX = useEndpointDimensionsFallback ? GetOrCreateLengthParam("Bottom Outer Offset X") : null;

                foreach (FamilyType ft in profFamMgr.Types)
                {
                    if (string.IsNullOrWhiteSpace(ft.Name)) continue;
                    profFamMgr.CurrentType = ft;
                    profFamMgr.Set(pTopHeight, topHeightFeet);
                    profFamMgr.Set(pHeight, heightPostFeet);
                    profFamMgr.Set(pThick, baseThicknessFeet);
                    profFamMgr.Set(pTopOffsetX, topOffsetAbs);
                }
                profFamMgr.CurrentType = origProfType;
                profFamMgr.Set(pTopHeight, topHeightFeet);
                profFamMgr.Set(pHeight, heightPostFeet);
                profFamMgr.Set(pThick, baseThicknessFeet);
                profFamMgr.Set(pTopOffsetX, topOffsetAbs);

                profFamMgr.SetFormula(pBotOffsetX, $"Top Offset X + ({slopeLiteral}) * Height");
                profFamMgr.SetFormula(pHorizThick, $"Thickness * sqrt(1 + ({slopeLiteral}) * ({slopeLiteral}))");
                if (useEndpointDimensionsFallback)
                {
                    profFamMgr.SetFormula(pTopOutOffsetX!, "Top Offset X + Horiz Thickness");
                    profFamMgr.SetFormula(pBotOutOffsetX!, "Bottom Offset X + Horiz Thickness");
                }

                profDoc.Regenerate();

                // Limpiar dimensiones, todas las curvas de detalle y planos auxiliares previos
                var oldDimIds = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(Dimension))
                    .Select(e => e.Id)
                    .ToList();
                if (oldDimIds.Count > 0) profDoc.Delete(oldDimIds);

                foreach (var ce in allDetailCurves)
                {
                    if (ce.Pinned) ce.Pinned = false;
                }
                if (allDetailCurves.Count > 0)
                    profDoc.Delete(allDetailCurves.Select(c => c.Id).ToList());

                var oldUnpinnedPlaneIds = profRefPlanes
                    .Where(r => r.Id != rpCenterX.Id && r.Id != rpCenterY.Id && !r.Pinned)
                    .Select(r => r.Id)
                    .ToList();
                if (oldUnpinnedPlaneIds.Count > 0)
                {
                    try { profDoc.Delete(oldUnpinnedPlaneIds); } catch { }
                }

                double botOffsetXAbs = profFamMgr.CurrentType?.AsDouble(pBotOffsetX) ?? (topOffsetAbs + slopeExact * heightPostFeet);
                double horizThickCur = profFamMgr.CurrentType?.AsDouble(pHorizThick) ?? (baseThicknessFeet * Math.Sqrt(1.0 + slopeExact * slopeExact));

                double yTopCur = topHeightFeet;
                double yBotCur = topHeightFeet - heightPostFeet;
                double xTopInCur = dirSign * topOffsetAbs;
                double xTopOutCur = dirSign * (topOffsetAbs + horizThickCur);
                double xBotInCur = dirSign * botOffsetXAbs;
                double xBotOutCur = dirSign * (botOffsetXAbs + horizThickCur);

                RevitExternalEventHandler.LogTrace(
                    $"Frontal125 coords ({modeTag}): slope={slopeLiteral}, rpCX=({rpCenterX.BubbleEnd.X:F6},{rpCenterX.FreeEnd.X:F6}), rpCY=({rpCenterY.BubbleEnd.Y:F6},{rpCenterY.FreeEnd.Y:F6}), topOffset={topOffsetAbs:F9}, botOffset={botOffsetXAbs:F9}, horizThick={horizThickCur:F9}");

                double maxAllX = Math.Max(Math.Max(xTopInCur, xTopOutCur), Math.Max(xBotInCur, xBotOutCur));
                double minAllX = Math.Min(Math.Min(xTopInCur, xTopOutCur), Math.Min(xBotInCur, xBotOutCur));

                ReferencePlane CreateHorizPlane(double yVal, string name)
                {
                    var rp = profDoc.FamilyCreate.NewReferencePlane(
                        new XYZ(maxAllX + 3.0, yVal, 0.0),
                        new XYZ(minAllX - 3.0, yVal, 0.0),
                        XYZ.BasisZ,
                        profPlanView);
                    rp.Name = name;
                    return rp;
                }

                var rpTopY = CreateHorizPlane(yTopCur, "Frontal_Top_Y");
                var rpBotY = CreateHorizPlane(yBotCur, "Frontal_Bottom_Y");

                ReferencePlane CreateVertPlane(double xVal, string name)
                {
                    var rp = profDoc.FamilyCreate.NewReferencePlane(
                        new XYZ(xVal, yTopCur + 3.0, 0.0),
                        new XYZ(xVal, yBotCur - 3.0, 0.0),
                        XYZ.BasisZ,
                        profPlanView);
                    rp.Name = name;
                    return rp;
                }

                ReferencePlane? rpTopInX = null, rpTopOutX = null, rpBotInX = null, rpBotOutX = null;
                if (!useEndpointDimensionsFallback)
                {
                    rpTopInX = CreateVertPlane(xTopInCur, "Frontal_Top_In_X");
                    rpTopOutX = CreateVertPlane(xTopOutCur, "Frontal_Top_Out_X");
                    rpBotInX = CreateVertPlane(xBotInCur, "Frontal_Bot_In_X");
                    rpBotOutX = CreateVertPlane(xBotOutCur, "Frontal_Bot_Out_X");
                }

                profDoc.Regenerate();

                void AddDim(Reference r1, Reference r2, Line line, FamilyParameter fp)
                {
                    var refs = new ReferenceArray();
                    refs.Append(r1);
                    refs.Append(r2);
                    var d = profDoc.FamilyCreate.NewLinearDimension(profPlanView, line, refs);
                    d.FamilyLabel = fp;
                }

                double dimRightX = Math.Max(Math.Abs(xTopOutCur), Math.Abs(xBotOutCur)) * dirSign + dirSign * 1.0;
                AddDim(rpCenterY.GetReference(), rpTopY.GetReference(),
                    Line.CreateBound(new XYZ(dimRightX, 0.0, 0.0), new XYZ(dimRightX, yTopCur, 0.0)), pTopHeight);
                AddDim(rpTopY.GetReference(), rpBotY.GetReference(),
                    Line.CreateBound(new XYZ(dimRightX + dirSign * 0.8, yTopCur, 0.0), new XYZ(dimRightX + dirSign * 0.8, yBotCur, 0.0)), pHeight);

                if (!useEndpointDimensionsFallback)
                {
                    AddDim(rpCenterX.GetReference(), rpTopInX!.GetReference(),
                        Line.CreateBound(new XYZ(0.0, yTopCur + 0.6, 0.0), new XYZ(xTopInCur, yTopCur + 0.6, 0.0)), pTopOffsetX);
                    AddDim(rpTopInX.GetReference(), rpTopOutX!.GetReference(),
                        Line.CreateBound(new XYZ(xTopInCur, yTopCur + 1.0, 0.0), new XYZ(xTopOutCur, yTopCur + 1.0, 0.0)), pHorizThick);

                    AddDim(rpCenterX.GetReference(), rpBotInX!.GetReference(),
                        Line.CreateBound(new XYZ(0.0, yBotCur - 0.6, 0.0), new XYZ(xBotInCur, yBotCur - 0.6, 0.0)), pBotOffsetX);
                    AddDim(rpBotInX.GetReference(), rpBotOutX!.GetReference(),
                        Line.CreateBound(new XYZ(xBotInCur, yBotCur - 1.0, 0.0), new XYZ(xBotOutCur, yBotCur - 1.0, 0.0)), pHorizThick);
                    profDoc.Regenerate();
                }

                var pTopIn = new XYZ(xTopInCur, yTopCur, 0.0);
                var pTopOut = new XYZ(xTopOutCur, yTopCur, 0.0);
                var pBotOut = new XYZ(xBotOutCur, yBotCur, 0.0);
                var pBotIn = new XYZ(xBotInCur, yBotCur, 0.0);

                var topLine = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pTopIn, pTopOut));
                var rightLine = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pTopOut, pBotOut));
                var botLine = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pBotOut, pBotIn));
                var leftLine = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pBotIn, pTopIn));

                topLineId = topLine.Id;
                rightLineId = rightLine.Id;
                botLineId = botLine.Id;
                leftLineId = leftLine.Id;

                profDoc.Regenerate();

                profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopY.GetReference(), topLine.GeometryCurve.Reference);
                profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotY.GetReference(), botLine.GeometryCurve.Reference);

                var epTopIn = topLine.GeometryCurve.GetEndPointReference(0);
                var epTopOut = topLine.GeometryCurve.GetEndPointReference(1);
                var epBotOut = botLine.GeometryCurve.GetEndPointReference(0);
                var epBotIn = botLine.GeometryCurve.GetEndPointReference(1);

                if (!useEndpointDimensionsFallback)
                {
                    if (epTopIn == null || epTopOut == null || epBotOut == null || epBotIn == null)
                    {
                        profTrans.RollBack();
                        return "FAIL: Referencias de extremo de curva nulas para NewAlignment.";
                    }

                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopInX!.GetReference(), epTopIn);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopOutX!.GetReference(), epTopOut);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotOutX!.GetReference(), epBotOut);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotInX!.GetReference(), epBotIn);

                    if (alignSlantedEndpoints)
                    {
                        var rEp0 = rightLine.GeometryCurve.GetEndPointReference(0);
                        var rEp1 = rightLine.GeometryCurve.GetEndPointReference(1);
                        var lEp0 = leftLine.GeometryCurve.GetEndPointReference(0);
                        var lEp1 = leftLine.GeometryCurve.GetEndPointReference(1);
                        if (rEp0 != null && rEp1 != null && lEp0 != null && lEp1 != null)
                        {
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopOutX!.GetReference(), rEp0);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopY.GetReference(), rEp0);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotOutX!.GetReference(), rEp1);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotY.GetReference(), rEp1);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotInX!.GetReference(), lEp0);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpBotY.GetReference(), lEp0);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopInX!.GetReference(), lEp1);
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpTopY.GetReference(), lEp1);
                        }
                    }
                }
                else
                {
                    if (epTopIn == null || epTopOut == null || epBotOut == null || epBotIn == null)
                    {
                        profTrans.RollBack();
                        return "FAIL: Referencias de extremo de curva nulas para cotas.";
                    }

                    AddDim(rpCenterX.GetReference(), epTopIn,
                        Line.CreateBound(new XYZ(0.0, yTopCur + 0.6, 0.0), new XYZ(xTopInCur, yTopCur + 0.6, 0.0)), pTopOffsetX);
                    AddDim(rpCenterX.GetReference(), epTopOut,
                        Line.CreateBound(new XYZ(0.0, yTopCur + 1.1, 0.0), new XYZ(xTopOutCur, yTopCur + 1.1, 0.0)), pTopOutOffsetX!);
                    AddDim(rpCenterX.GetReference(), epBotIn,
                        Line.CreateBound(new XYZ(0.0, yBotCur - 0.6, 0.0), new XYZ(xBotInCur, yBotCur - 0.6, 0.0)), pBotOffsetX);
                    AddDim(rpCenterX.GetReference(), epBotOut,
                        Line.CreateBound(new XYZ(0.0, yBotCur - 1.1, 0.0), new XYZ(xBotOutCur, yBotCur - 1.1, 0.0)), pBotOutOffsetX!);
                }

                profDoc.Regenerate();

                if (profTrans.Commit() != TransactionStatus.Committed)
                {
                    string errDetail = createPreproc.CapturedErrors.Count > 0
                        ? string.Join(" | ", createPreproc.CapturedErrors)
                        : "RolledBack sin mensaje de error capturado";
                    return $"FAIL: Commit creación falló ({modeTag}): {errDetail}";
                }
            }

            // Auto-verificación en transacción separada (se revierte tras validar)
            var flexPreproc = new RollbackOnErrorFailuresPreprocessor();
            using (var flexTrans = new Transaction(profDoc, "MCP: Validar flexión Frontal 1.25"))
            {
                var fhoFlex = flexTrans.GetFailureHandlingOptions();
                fhoFlex.SetFailuresPreprocessor(flexPreproc);
                fhoFlex.SetClearAfterRollback(true);
                flexTrans.SetFailureHandlingOptions(fhoFlex);

                flexTrans.Start();

                var topCurveElem = (CurveElement)profDoc.GetElement(topLineId);
                var rightCurveElem = (CurveElement)profDoc.GetElement(rightLineId);
                var botCurveElem = (CurveElement)profDoc.GetElement(botLineId);
                var leftCurveElem = (CurveElement)profDoc.GetElement(leftLineId);

                double testDeltaH = UnitConverter.MetersToFeet(0.50);
                double testDeltaTop = UnitConverter.MetersToFeet(-0.15);

                profFamMgr.Set(pHeight, heightPostFeet + testDeltaH);
                profDoc.Regenerate();

                double flexH = heightPostFeet + testDeltaH;
                double expYTop1 = topHeightFeet;
                double expYBot1 = topHeightFeet - flexH;
                double expXTopIn1 = dirSign * topOffsetAbs;
                double expXBotIn1 = dirSign * (topOffsetAbs + slopeExact * flexH);

                var actTopP0 = topCurveElem.GeometryCurve.GetEndPoint(0);
                var actTopP1 = topCurveElem.GeometryCurve.GetEndPoint(1);
                var actRightP0 = rightCurveElem.GeometryCurve.GetEndPoint(0);
                var actRightP1 = rightCurveElem.GeometryCurve.GetEndPoint(1);
                var actBotP0 = botCurveElem.GeometryCurve.GetEndPoint(0);
                var actBotP1 = botCurveElem.GeometryCurve.GetEndPoint(1);
                var actLeftP0 = leftCurveElem.GeometryCurve.GetEndPoint(0);
                var actLeftP1 = leftCurveElem.GeometryCurve.GetEndPoint(1);

                bool closed1 = actTopP1.DistanceTo(actRightP0) < 1e-4 &&
                               actRightP1.DistanceTo(actBotP0) < 1e-4 &&
                               actBotP1.DistanceTo(actLeftP0) < 1e-4 &&
                               actLeftP1.DistanceTo(actTopP0) < 1e-4;

                if (!closed1 ||
                    Math.Abs(actTopP0.Y - expYTop1) > 1e-3 || Math.Abs(actTopP0.X - expXTopIn1) > 1e-3 ||
                    Math.Abs(actBotP1.Y - expYBot1) > 1e-3 || Math.Abs(actBotP1.X - expXBotIn1) > 1e-3)
                {
                    flexTrans.RollBack();
                    return $"FAIL: Flex Height falló (closed={closed1}, top={UnitConverter.FeetToMeters(actTopP0.X):F3},{UnitConverter.FeetToMeters(actTopP0.Y):F3} bot={UnitConverter.FeetToMeters(actBotP1.X):F3},{UnitConverter.FeetToMeters(actBotP1.Y):F3} left0={UnitConverter.FeetToMeters(actLeftP0.X):F3},{UnitConverter.FeetToMeters(actLeftP0.Y):F3}).";
                }

                profFamMgr.Set(pTopHeight, topHeightFeet + testDeltaTop);
                profDoc.Regenerate();

                var actTopP0b = topCurveElem.GeometryCurve.GetEndPoint(0);
                var actBotP1b = botCurveElem.GeometryCurve.GetEndPoint(1);
                var actLeftP0b = leftCurveElem.GeometryCurve.GetEndPoint(0);
                var actLeftP1b = leftCurveElem.GeometryCurve.GetEndPoint(1);
                bool closed2 = actBotP1b.DistanceTo(actLeftP0b) < 1e-4 && actLeftP1b.DistanceTo(actTopP0b) < 1e-4;
                if (!closed2 ||
                    Math.Abs(actTopP0b.Y - (topHeightFeet + testDeltaTop)) > 1e-3 ||
                    Math.Abs(actBotP1b.Y - (topHeightFeet + testDeltaTop - flexH)) > 1e-3)
                {
                    flexTrans.RollBack();
                    return $"FAIL: Flex Top Height falló (closed={closed2}).";
                }

                flexTrans.RollBack();
            }

            profDoc.LoadFamily(hostDoc, new DetourFamilyLoadOptions());
            return $"pendiente={slopeLiteral} ({modeTag}), flex OK";
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"TryConfigureFrontal125Profile error: {ex}");
            return $"FAIL: {ex.Message}";
        }
        finally
        {
            if (profDoc != null)
            {
                try { profDoc.Close(false); } catch { }
            }
        }
    }

    private static EditFamilyGeometryResponse ExecuteUnifyBarreraMsr(
        UIDocument uidoc,
        Document doc,
        EditFamilyGeometryRequest request)
    {
        return BarreraMsrUnifier.Execute(uidoc, doc, request);
    }

    private sealed class DetourFamilyLoadOptions : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = false;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = false;
            return true;
        }
    }

    internal sealed class RollbackOnErrorFailuresPreprocessor : IFailuresPreprocessor
    {
        public List<string> CapturedErrors { get; } = new();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            bool hasError = false;
            foreach (var fmsg in failuresAccessor.GetFailureMessages())
            {
                var sev = fmsg.GetSeverity();
                if (sev == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(fmsg);
                }
                else if (sev == FailureSeverity.Error)
                {
                    string desc = fmsg.GetDescriptionText();
                    CapturedErrors.Add(desc);
                    RevitExternalEventHandler.LogTrace($"FailuresPreprocessor Error: {desc}");
                    hasError = true;
                }
            }
            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}

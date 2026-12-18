using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Herramientas paramétricas de propósito general para el Editor de Familias (.rfa):
/// creación de planos de referencia, cotas lineales etiquetadas, alineaciones/bloqueos (NewAlignment)
/// de croquis y caras 3D, y gestión/flexión de tipos de familia.
/// </summary>
public static class FamilyParametricTools
{
    public static EditFamilyGeometryResponse ExecuteCreateReferencePlane(
        UIDocument uidoc,
        Document doc,
        EditFamilyGeometryRequest request)
    {
        var specs = new List<ReferencePlaneSpecDto>();
        if (request.ReferencePlanes is { Count: > 0 })
        {
            specs.AddRange(request.ReferencePlanes);
        }
        else if (request.BubbleEndMeters != null && request.FreeEndMeters != null)
        {
            specs.Add(new ReferencePlaneSpecDto
            {
                PlaneName = request.PlaneName,
                BubbleEndMeters = request.BubbleEndMeters,
                FreeEndMeters = request.FreeEndMeters,
                CutVector = request.CutVector,
                ReferenceType = request.ReferenceType,
                IsPinned = request.IsPinned
            });
        }
        else
        {
            throw new ArgumentException(
                "Para 'CreateReferencePlane' especifica 'bubbleEndMeters' y 'freeEndMeters', o la lista 'referencePlanes'.");
        }

        var view = ResolveTargetView(doc, uidoc, request.ViewName, preferElevation: false);
        var createdIds = new List<ElementId>();
        var createdDetails = new List<string>();
        var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();

        using (var trans = new Transaction(doc, "MCP: Crear planos de referencia"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(preproc);
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            foreach (var spec in specs)
            {
                XYZ bubble = InspectFamilyHandler.ToXyzFeet(spec.BubbleEndMeters);
                XYZ free = InspectFamilyHandler.ToXyzFeet(spec.FreeEndMeters);
                XYZ seg = bubble - free;
                if (seg.GetLength() < 1e-6)
                    throw new ArgumentException($"El plano '{spec.PlaneName ?? "unnamed"}' tiene bubbleEnd y freeEnd coincidentes.");

                XYZ cutVec = spec.CutVector != null
                    ? new XYZ(spec.CutVector.X, spec.CutVector.Y, spec.CutVector.Z)
                    : view.ViewDirection;

                if (cutVec.GetLength() < 1e-9)
                    cutVec = XYZ.BasisZ;
                cutVec = cutVec.Normalize();

                if (Math.Abs(seg.Normalize().DotProduct(cutVec)) > 0.999)
                    throw new ArgumentException($"El vector de corte 'cutVector' es colineal con la línea del plano '{spec.PlaneName ?? "unnamed"}'.");

                var rp = doc.FamilyCreate.NewReferencePlane(bubble, free, cutVec, view)
                    ?? throw new InvalidOperationException($"Revit no pudo crear el ReferencePlane '{spec.PlaneName ?? "unnamed"}'.");

                if (!string.IsNullOrWhiteSpace(spec.PlaneName))
                    rp.Name = spec.PlaneName.Trim();

                if (!string.IsNullOrWhiteSpace(spec.ReferenceType))
                {
                    if (!Enum.TryParse<FamilyInstanceReferenceType>(spec.ReferenceType.Trim(), ignoreCase: true, out var refType))
                        throw new ArgumentException($"'referenceType' inválido: '{spec.ReferenceType}'. Valores válidos: NotAReference, WeakReference, StrongReference, Left, CenterLR, Right, Front, CenterFB, Back, Bottom, CenterElevation, Top.");

                    var refParam = rp.get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME);
                    if (refParam != null && !refParam.IsReadOnly)
                        refParam.Set((int)refType);
                }

                if (spec.IsPinned.HasValue)
                    rp.Pinned = spec.IsPinned.Value;

                createdIds.Add(rp.Id);
                createdDetails.Add($"{(string.IsNullOrWhiteSpace(rp.Name) ? "unnamed" : rp.Name)}({rp.Id.Value})");
            }

            doc.Regenerate();

            if (trans.Commit() != TransactionStatus.Committed)
            {
                string err = preproc.CapturedErrors.Count > 0
                    ? string.Join(" | ", preproc.CapturedErrors)
                    : "Transacción revertida al crear planos de referencia.";
                throw new InvalidOperationException(err);
            }
        }

        var resp = EditFamilyGeometryHandler.BuildResponse(
            "CreateReferencePlane",
            doc,
            createdIds,
            $"Se crearon {createdIds.Count} plano(s) de referencia en '{view.Name}': {string.Join(", ", createdDetails)}.");
        resp.Details = new Dictionary<string, object?>
        {
            ["viewName"] = view.Name,
            ["createdIds"] = createdIds.Select(x => x.Value).ToList()
        };
        return resp;
    }

    public static EditFamilyGeometryResponse ExecuteCreateLinearDimension(
        UIDocument uidoc,
        Document doc,
        EditFamilyGeometryRequest request)
    {
        var specs = new List<LinearDimensionSpecDto>();
        if (request.Dimensions is { Count: > 0 })
        {
            specs.AddRange(request.Dimensions);
        }
        else if (request.DimLineStartMeters != null && request.DimLineEndMeters != null && request.ReferenceTargets is { Count: >= 2 })
        {
            specs.Add(new LinearDimensionSpecDto
            {
                ViewName = request.ViewName,
                DimLineStartMeters = request.DimLineStartMeters,
                DimLineEndMeters = request.DimLineEndMeters,
                ReferenceTargets = request.ReferenceTargets,
                ParameterName = request.ParameterName,
                IsLocked = request.IsLocked,
                AreSegmentsEqual = request.AreSegmentsEqual
            });
        }
        else
        {
            throw new ArgumentException(
                "Para 'CreateLinearDimension' especifica 'dimLineStartMeters', 'dimLineEndMeters' y 'referenceTargets' (>=2), o la lista 'dimensions'.");
        }

        var famMgr = doc.FamilyManager;
        var createdIds = new List<ElementId>();
        var summary = new List<string>();
        var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();

        using (var trans = new Transaction(doc, "MCP: Crear cotas paramétricas"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(preproc);
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            foreach (var spec in specs)
            {
                if (spec.ReferenceTargets is not { Count: >= 2 })
                    throw new ArgumentException("Cada cota requiere al menos 2 elementos en 'referenceTargets'.");

                var view = ResolveTargetView(doc, uidoc, spec.ViewName ?? request.ViewName, preferElevation: false);
                var refs = new ReferenceArray();
                foreach (var target in spec.ReferenceTargets)
                {
                    refs.Append(ResolveDimensionReference(doc, target));
                }

                XYZ p0 = InspectFamilyHandler.ToXyzFeet(spec.DimLineStartMeters);
                XYZ p1 = InspectFamilyHandler.ToXyzFeet(spec.DimLineEndMeters);
                if (view.SketchPlane != null)
                {
                    Plane vp = view.SketchPlane.GetPlane();
                    p0 = EditFamilyGeometryHandler.ProjectPointOntoPlane(p0, vp);
                    p1 = EditFamilyGeometryHandler.ProjectPointOntoPlane(p1, vp);
                }

                if (p0.DistanceTo(p1) < 1e-6)
                    throw new ArgumentException("La línea de cota 'dimLineStartMeters' -> 'dimLineEndMeters' tiene longitud nula.");

                Line dimLine = Line.CreateBound(p0, p1);
                Dimension dim = doc.FamilyCreate.NewLinearDimension(view, dimLine, refs)
                    ?? throw new InvalidOperationException("Revit devolvió null al crear la cota lineal.");

                if (spec.AreSegmentsEqual == true)
                {
                    if (refs.Size < 3)
                        throw new ArgumentException("'areSegmentsEqual: true' requiere al menos 3 referencias.");
                    dim.AreSegmentsEqual = true;
                }

                if (!string.IsNullOrWhiteSpace(spec.ParameterName))
                {
                    if (famMgr == null)
                        throw new InvalidOperationException("La familia no contiene FamilyManager.");

                    var fp = famMgr.get_Parameter(spec.ParameterName.Trim())
                        ?? throw new InvalidOperationException($"No existe el parámetro de familia '{spec.ParameterName}'.");

                    dim.FamilyLabel = fp;
                    summary.Add($"Dim({dim.Id.Value})->{fp.Definition.Name}");
                }
                else
                {
                    if (spec.IsLocked == true)
                        dim.IsLocked = true;
                    summary.Add($"Dim({dim.Id.Value}){(spec.AreSegmentsEqual == true ? "[EQ]" : spec.IsLocked == true ? "[Locked]" : "")}");
                }

                createdIds.Add(dim.Id);
            }

            doc.Regenerate();

            if (trans.Commit() != TransactionStatus.Committed)
            {
                string err = preproc.CapturedErrors.Count > 0
                    ? string.Join(" | ", preproc.CapturedErrors)
                    : "Transacción revertida por restricción incompatible o sobre-restricción al crear cotas.";
                throw new InvalidOperationException(err);
            }
        }

        var resp = EditFamilyGeometryHandler.BuildResponse(
            "CreateLinearDimension",
            doc,
            createdIds,
            $"Se crearon {createdIds.Count} cota(s) lineal(es): {string.Join(", ", summary)}.");
        resp.Details = new Dictionary<string, object?>
        {
            ["createdIds"] = createdIds.Select(x => x.Value).ToList()
        };
        return resp;
    }

    public static EditFamilyGeometryResponse ExecuteAlignAndLock(
        UIDocument uidoc,
        Document doc,
        EditFamilyGeometryRequest request)
    {
        var affectedIds = new List<ElementId>();
        var notes = new List<string>();
        int totalAlignments = 0;

        long? formIdVal = request.FormId ?? request.ElementId;
        double tolFeet = UnitConverter.MetersToFeet(request.ToleranceMeters ?? 0.001);

        // 1. Alineación automática de todas las líneas ortogonales de un Sketch a los ReferencePlanes candidatos
        if (request.AutoLockOrthogonalSketchToPlanes)
        {
            if (!formIdVal.HasValue)
                throw new ArgumentException("Para 'autoLockOrthogonalSketchToPlanes: true' se requiere 'formId' o 'elementId'.");

            var formId = new ElementId(formIdVal.Value);
            var sketches = EditFamilyGeometryHandler.GetEditableSketches(doc, formId);
            var candidatePlanes = ResolveCandidatePlanes(doc, request.ElementIds);
            if (candidatePlanes.Count == 0)
                throw new InvalidOperationException("No se encontraron ReferencePlanes candidatos para alinear el croquis.");

            foreach (var sketch in sketches)
            {
                Plane sketchPlane = sketch.SketchPlane.GetPlane();
                var view = ResolveViewForPlaneNormal(doc, uidoc, request.ViewName, sketchPlane.Normal);

                var (aligned, totalTargets, unmatched) = AlignFormToPlanesInTransaction(
                    doc, view, formId, sketch, candidatePlanes, tolFeet, notes);

                totalAlignments += aligned;
                affectedIds.Add(formId);
                notes.Add($"Forma {formId.Value}: {aligned}/{totalTargets} caras/bordes bloqueados en '{view.Name}'{(unmatched.Count > 0 ? $" (sin coincidencia: {string.Join("; ", unmatched)})" : "")}.");
            }
        }

        // 2. Alineaciones explícitas (curvas de croquis, puntos finales, o caras 3D)
        if (request.Alignments is { Count: > 0 })
        {
            var sketchGroups = new Dictionary<long, List<(SketchAlignmentSpecDto Spec, Sketch Sketch, ModelCurve Curve)>>();
            var nonSketchAlignments = new List<SketchAlignmentSpecDto>();

            foreach (var spec in request.Alignments)
            {
                long? targetFormId = spec.FormId ?? formIdVal;
                if (spec.FaceNormal != null)
                {
                    nonSketchAlignments.Add(spec);
                    continue;
                }

                if (spec.CurveElementId.HasValue || (targetFormId.HasValue && spec.SegmentIndex.HasValue))
                {
                    if (spec.CurveElementId.HasValue && doc.GetElement(new ElementId(spec.CurveElementId.Value)) is ModelCurve directMc)
                    {
                        var ownerSketch = FindOwnerSketch(doc, directMc.Id);
                        if (ownerSketch != null)
                        {
                            if (!sketchGroups.TryGetValue(ownerSketch.Id.Value, out var list))
                            {
                                list = new List<(SketchAlignmentSpecDto, Sketch, ModelCurve)>();
                                sketchGroups[ownerSketch.Id.Value] = list;
                            }
                            list.Add((spec, ownerSketch, directMc));
                            continue;
                        }
                    }
                    else if (targetFormId.HasValue)
                    {
                        var sketches = EditFamilyGeometryHandler.GetEditableSketches(doc, new ElementId(targetFormId.Value));
                        var sk = sketches[0];
                        var mc = ResolveSketchModelCurve(doc, sk, spec.LoopIndex ?? 0, spec.SegmentIndex!.Value);
                        if (!sketchGroups.TryGetValue(sk.Id.Value, out var list))
                        {
                            list = new List<(SketchAlignmentSpecDto, Sketch, ModelCurve)>();
                            sketchGroups[sk.Id.Value] = list;
                        }
                        list.Add((spec, sk, mc));
                        continue;
                    }
                }

                nonSketchAlignments.Add(spec);
            }

            foreach (var grp in sketchGroups.Values)
            {
                var sketch = grp[0].Sketch;
                var view = ResolveViewForPlaneNormal(doc, uidoc, request.ViewName, sketch.SketchPlane.GetPlane().Normal);
                var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();

                void ApplyCurveAlignments()
                {
                    using var trans = new Transaction(doc, "MCP: Bloquear curvas de croquis");
                    var fho = trans.GetFailureHandlingOptions();
                    fho.SetFailuresPreprocessor(preproc);
                    fho.SetClearAfterRollback(true);
                    trans.SetFailureHandlingOptions(fho);

                    trans.Start();
                    foreach (var (spec, _, mc) in grp)
                    {
                        Reference anchorRef = ResolveAnchorReference(doc, spec.ReferencePlaneId, spec.ReferencePlaneName, spec.LevelName);
                        Reference targetRef = spec.EndPointIndex.HasValue
                            ? (mc.GeometryCurve.GetEndPointReference(spec.EndPointIndex.Value)
                               ?? throw new InvalidOperationException($"La curva {mc.Id.Value} no expone referencia de extremo {spec.EndPointIndex.Value}."))
                            : (mc.GeometryCurve.Reference
                               ?? throw new InvalidOperationException($"La curva {mc.Id.Value} no expone referencia geométrica."));

                        doc.FamilyCreate.NewAlignment(view, anchorRef, targetRef);
                        totalAlignments++;
                        affectedIds.Add(mc.Id);
                    }
                    doc.Regenerate();

                    if (trans.Commit() != TransactionStatus.Committed)
                    {
                        string err = preproc.CapturedErrors.Count > 0
                            ? string.Join(" | ", preproc.CapturedErrors)
                            : "Error al confirmar alineaciones del croquis.";
                        throw new InvalidOperationException(err);
                    }
                }

                if (!doc.IsFamilyDocument)
                {
                    using var sketchScope = new SketchEditScope(doc, "MCP: Alinear curvas de croquis");
                    sketchScope.Start(sketch.Id);
                    ApplyCurveAlignments();
                    sketchScope.Commit(new RebarFailuresPreprocessor());
                }
                else
                {
                    ApplyCurveAlignments();
                }
            }

            if (nonSketchAlignments.Count > 0)
            {
                var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();
                using var trans = new Transaction(doc, "MCP: Alinear caras/elementos de familia");
                var fho = trans.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(preproc);
                fho.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(fho);

                trans.Start();
                foreach (var spec in nonSketchAlignments)
                {
                    Reference anchorRef = ResolveAnchorReference(doc, spec.ReferencePlaneId, spec.ReferencePlaneName, spec.LevelName);
                    long tFormId = spec.FormId ?? formIdVal
                        ?? throw new ArgumentException("Se requiere 'formId' para alinear caras 3D.");
                    var elem = doc.GetElement(new ElementId(tFormId))
                        ?? throw new InvalidOperationException($"Elemento {tFormId} no encontrado.");

                    XYZ nWanted = spec.FaceNormal != null
                        ? new XYZ(spec.FaceNormal.X, spec.FaceNormal.Y, spec.FaceNormal.Z).Normalize()
                        : throw new ArgumentException("Especifica 'faceNormal' o una curva de croquis válida.");

                    bool preferElev = Math.Abs(nWanted.Z) > 0.5;
                    var view = ResolveTargetView(doc, uidoc, request.ViewName, preferElevation: preferElev);
                    var pf = FindPlanarFaceByNormal(elem, view, nWanted)
                        ?? throw new InvalidOperationException($"No se encontró una cara plana con normal ({nWanted.X:F2},{nWanted.Y:F2},{nWanted.Z:F2}) en {tFormId}.");

                    doc.FamilyCreate.NewAlignment(view, anchorRef, pf.Reference);
                    totalAlignments++;
                    affectedIds.Add(elem.Id);
                }
                doc.Regenerate();

                if (trans.Commit() != TransactionStatus.Committed)
                {
                    string err = preproc.CapturedErrors.Count > 0
                        ? string.Join(" | ", preproc.CapturedErrors)
                        : "Error al confirmar alineaciones 3D.";
                    throw new InvalidOperationException(err);
                }
            }
        }

        // 3. Bloqueo vertical de cara superior/inferior de extrusión a Levels en vista de elevación
        if (!string.IsNullOrWhiteSpace(request.AlignTopToLevelName) || !string.IsNullOrWhiteSpace(request.AlignBottomToLevelName))
        {
            if (!formIdVal.HasValue)
                throw new ArgumentException("Para alinear superior/inferior a niveles se requiere 'formId' o 'elementId'.");

            var formElem = doc.GetElement(new ElementId(formIdVal.Value))
                ?? throw new InvalidOperationException($"Elemento {formIdVal.Value} no encontrado.");

            var elevView = ResolveTargetView(doc, uidoc, request.ViewName, preferElevation: true);
            var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();

            using var trans = new Transaction(doc, "MCP: Alinear caras superior/inferior a niveles");
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(preproc);
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            if (!string.IsNullOrWhiteSpace(request.AlignBottomToLevelName))
            {
                var botLvl = FindLevelByName(doc, request.AlignBottomToLevelName);
                var botFace = FindPlanarFaceByNormal(formElem, elevView, -XYZ.BasisZ, pickExtremeZ: -1)
                    ?? throw new InvalidOperationException($"No se encontró cara inferior horizontal en el elemento {formIdVal.Value}.");
                doc.FamilyCreate.NewAlignment(elevView, botLvl.GetPlaneReference(), botFace.Reference);
                totalAlignments++;
                notes.Add($"Cara inferior bloqueada a nivel '{botLvl.Name}' en '{elevView.Name}'.");
            }

            if (!string.IsNullOrWhiteSpace(request.AlignTopToLevelName))
            {
                var topLvl = FindLevelByName(doc, request.AlignTopToLevelName);
                var topFace = FindPlanarFaceByNormal(formElem, elevView, XYZ.BasisZ, pickExtremeZ: 1)
                    ?? throw new InvalidOperationException($"No se encontró cara superior horizontal en el elemento {formIdVal.Value}.");
                doc.FamilyCreate.NewAlignment(elevView, topLvl.GetPlaneReference(), topFace.Reference);
                totalAlignments++;
                notes.Add($"Cara superior bloqueada a nivel '{topLvl.Name}' en '{elevView.Name}'.");
            }

            doc.Regenerate();
            if (trans.Commit() != TransactionStatus.Committed)
            {
                string err = preproc.CapturedErrors.Count > 0
                    ? string.Join(" | ", preproc.CapturedErrors)
                    : "Error al bloquear caras superior/inferior a niveles.";
                throw new InvalidOperationException(err);
            }

            affectedIds.Add(formElem.Id);
        }

        if (totalAlignments == 0 && notes.Count == 0)
            throw new ArgumentException("Para 'AlignAndLock' indica 'autoLockOrthogonalSketchToPlanes: true', 'alignments', o 'alignTopToLevelName'/'alignBottomToLevelName'.");

        var distinctIds = affectedIds.Distinct().ToList();
        var resp = EditFamilyGeometryHandler.BuildResponse(
            "AlignAndLock",
            doc,
            distinctIds,
            $"Alineaciones aplicadas: {totalAlignments}. {string.Join(" ", notes)}");
        resp.Details = new Dictionary<string, object?>
        {
            ["alignmentCount"] = totalAlignments,
            ["notes"] = notes
        };
        return resp;
    }

    public static EditFamilyGeometryResponse ExecuteManageFamilyTypes(
        UIDocument uidoc,
        Document doc,
        EditFamilyGeometryRequest request)
    {
        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento no contiene un FamilyManager.");

        if (string.IsNullOrWhiteSpace(request.SubOperation))
            throw new ArgumentException("Para 'ManageFamilyTypes' se requiere 'subOperation' (Create, Rename, Delete, SetCurrent, FlexTest).");

        string sub = request.SubOperation.Trim().ToLowerInvariant();
        if (sub == "flextest")
        {
            return ExecuteFlexTest(doc, famMgr, request);
        }

        using var trans = new Transaction(doc, $"MCP: Tipo de familia ({request.SubOperation})");
        trans.Start();

        switch (sub)
        {
            case "create":
            {
                string typeName = (request.NewTypeName ?? request.FamilyTypeName ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(typeName))
                    throw new ArgumentException("Para 'Create' se requiere 'newTypeName' o 'familyTypeName'.");
                var ft = famMgr.NewType(typeName);
                famMgr.CurrentType = ft;
                break;
            }

            case "setcurrent":
            {
                if (string.IsNullOrWhiteSpace(request.FamilyTypeName))
                    throw new ArgumentException("Para 'SetCurrent' se requiere 'familyTypeName'.");
                famMgr.CurrentType = FindFamilyType(famMgr, request.FamilyTypeName);
                break;
            }

            case "rename":
            {
                if (string.IsNullOrWhiteSpace(request.NewTypeName))
                    throw new ArgumentException("Para 'Rename' se requiere 'newTypeName'.");
                if (!string.IsNullOrWhiteSpace(request.FamilyTypeName))
                    famMgr.CurrentType = FindFamilyType(famMgr, request.FamilyTypeName);
                famMgr.RenameCurrentType(request.NewTypeName.Trim());
                break;
            }

            case "delete":
            {
                if (!string.IsNullOrWhiteSpace(request.FamilyTypeName))
                    famMgr.CurrentType = FindFamilyType(famMgr, request.FamilyTypeName);
                famMgr.DeleteCurrentType();
                break;
            }

            default:
                throw new ArgumentException($"'subOperation' desconocida '{request.SubOperation}'. Válidas: Create, Rename, Delete, SetCurrent, FlexTest.");
        }

        doc.Regenerate();
        trans.Commit();

        return new EditFamilyGeometryResponse
        {
            Success = true,
            Operation = "ManageFamilyTypes",
            Message = $"Operación de tipo '{request.SubOperation}' completada. Tipo actual: '{famMgr.CurrentType?.Name}'."
        };
    }

    private static EditFamilyGeometryResponse ExecuteFlexTest(
        Document doc,
        FamilyManager famMgr,
        EditFamilyGeometryRequest request)
    {
        if (request.FlexParameterValues is not { Count: > 0 })
            throw new ArgumentException("Para 'FlexTest' se requiere 'flexParameterValues'.");

        var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();
        var formSummaries = new List<Dictionary<string, object?>>();

        using (var trans = new Transaction(doc, "MCP: Prueba de flexión paramétrica (FlexTest)"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(preproc);
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            if (!string.IsNullOrWhiteSpace(request.FamilyTypeName))
                famMgr.CurrentType = FindFamilyType(famMgr, request.FamilyTypeName);
            else if (famMgr.CurrentType == null)
                famMgr.NewType("Default");

            foreach (var item in request.FlexParameterValues)
            {
                var fp = famMgr.get_Parameter(item.ParameterName)
                    ?? throw new InvalidOperationException($"Parámetro '{item.ParameterName}' no encontrado para FlexTest.");

                if (fp.IsReadOnly)
                    throw new InvalidOperationException($"El parámetro '{item.ParameterName}' es de sólo lectura o está gobernado por una fórmula.");

                var tempReq = new EditFamilyGeometryRequest
                {
                    NumericValue = item.NumericValue,
                    IntegerValue = item.IntegerValue,
                    BooleanValue = item.BooleanValue,
                    StringValue = item.StringValue
                };
                EditFamilyGeometryHandler.AssignFamilyManagerValue(famMgr, fp, tempReq);
            }

            doc.Regenerate();

            if (preproc.CapturedErrors.Count > 0)
            {
                trans.RollBack();
                throw new InvalidOperationException(
                    $"FlexTest falló por errores de restricción de Revit: {string.Join(" | ", preproc.CapturedErrors)}");
            }

            var forms = new FilteredElementCollector(doc)
                .OfClass(typeof(GenericForm))
                .Cast<GenericForm>()
                .ToList();

            foreach (var f in forms)
            {
                var bb = InspectFamilyHandler.BuildBoundingBoxMeters(f);
                formSummaries.Add(new Dictionary<string, object?>
                {
                    ["elementId"] = f.Id.Value,
                    ["kind"] = f.GetType().Name,
                    ["boundingBox"] = bb
                });
            }

            if (request.CommitFlex)
            {
                if (trans.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException($"FlexTest no pudo confirmar los cambios: {string.Join(" | ", preproc.CapturedErrors)}");
            }
            else
            {
                trans.RollBack();
            }
        }

        return new EditFamilyGeometryResponse
        {
            Success = true,
            Operation = "ManageFamilyTypes",
            Message = request.CommitFlex
                ? $"FlexTest exitoso y aplicado permanentemente sobre {request.FlexParameterValues.Count} parámetro(s)."
                : $"FlexTest exitoso (sin errores de restricción) sobre {request.FlexParameterValues.Count} parámetro(s); estado original restaurado.",
            Details = new Dictionary<string, object?>
            {
                ["subOperation"] = "FlexTest",
                ["committed"] = request.CommitFlex,
                ["forms"] = formSummaries
            }
        };
    }

    internal static ForgeTypeId ResolveParameterGroup(string? groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName))
            return GroupTypeId.Geometry;

        return groupName.Trim().ToLowerInvariant() switch
        {
            "dimensions" or "dimension" or "geometry" => GroupTypeId.Geometry,
            "constraints" => GroupTypeId.Constraints,
            "structural" => GroupTypeId.Structural,
            "data" => GroupTypeId.Data,
            "identitydata" or "identity data" => GroupTypeId.IdentityData,
            "materials" or "materials and finishes" => GroupTypeId.Materials,
            "visibility" => GroupTypeId.Visibility,
            "text" => GroupTypeId.Text,
            "general" or "other" => GroupTypeId.General,
            _ => throw new ArgumentException($"Grupo de parámetro desconocido '{groupName}'.")
        };
    }

    internal static ForgeTypeId ResolveParameterDataType(string? dataTypeName, EditFamilyGeometryRequest request)
    {
        if (string.IsNullOrWhiteSpace(dataTypeName))
        {
            if (request.BooleanValue.HasValue) return SpecTypeId.Boolean.YesNo;
            if (request.IntegerValue.HasValue) return SpecTypeId.Int.Integer;
            if (request.StringValue != null &&
                !request.StringValue.Equals("Type", StringComparison.OrdinalIgnoreCase) &&
                !request.StringValue.Equals("Instance", StringComparison.OrdinalIgnoreCase))
            {
                return SpecTypeId.String.Text;
            }
            return SpecTypeId.Length;
        }

        return dataTypeName.Trim().ToLowerInvariant() switch
        {
            "length" => SpecTypeId.Length,
            "angle" => SpecTypeId.Angle,
            "area" => SpecTypeId.Area,
            "volume" => SpecTypeId.Volume,
            "number" => SpecTypeId.Number,
            "integer" or "int" => SpecTypeId.Int.Integer,
            "yesno" or "boolean" or "bool" => SpecTypeId.Boolean.YesNo,
            "text" or "string" => SpecTypeId.String.Text,
            "material" => SpecTypeId.Reference.Material,
            _ => throw new ArgumentException($"Tipo de dato desconocido '{dataTypeName}'. Válidos: Length, Angle, Area, Volume, Number, Integer, YesNo, Text, Material.")
        };
    }

    private static (int AlignedCount, int TotalTargets, List<string> Unmatched) AlignFormToPlanesInTransaction(
        Document doc,
        View view,
        ElementId formId,
        Sketch sketch,
        List<ReferencePlane> candidatePlanes,
        double tolFeet,
        List<string> notes)
    {
        var formElem = doc.GetElement(formId)
            ?? throw new InvalidOperationException($"Elemento {formId.Value} no encontrado.");
        XYZ sketchNormal = sketch.SketchPlane.GetPlane().Normal.Normalize();

        int faceAligned = 0;
        int faceTotal = 0;
        var unmatchedFaces = new List<string>();
        var preproc = new EditFamilyGeometryHandler.RollbackOnErrorFailuresPreprocessor();

        using (var trans = new Transaction(doc, "MCP: Bloquear caras/bordes a planos de referencia"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(preproc);
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            // 1. Estrategia principal: alinear líneas rectas ModelCurve del croquis mediante su GeometryCurve.Reference
            //    (en Revit 2025 evita iterar PlanarFace/Solid mientras NewAlignment regenera la geometría nativa).
            int curveAligned = 0;
            int curveTotal = 0;
            var unmatchedCurves = new List<string>();

            var curveTargets = new List<(ElementId CurveId, Reference CurveRef, ReferencePlane Plane)>();
            var modelCurves = sketch.GetAllElements()
                .Select(id => doc.GetElement(id))
                .OfType<ModelCurve>()
                .ToList();

            foreach (var mc in modelCurves)
            {
                if (mc.GeometryCurve is not Line line || !line.IsBound)
                    continue;

                curveTotal++;
                var cRef = line.Reference;
                if (cRef == null)
                {
                    XYZ m = line.Evaluate(0.5, true);
                    unmatchedCurves.Add($"NoRef({UnitConverter.FeetToMeters(m.X):F3},{UnitConverter.FeetToMeters(m.Y):F3})");
                    continue;
                }

                XYZ dir = line.Direction.Normalize();
                XYZ mid = line.Evaluate(0.5, true);

                var bestPlane = candidatePlanes
                    .Select(rp => new
                    {
                        Plane = rp,
                        DotNormal = Math.Abs(dir.DotProduct(rp.Normal.Normalize())),
                        Dist = Math.Abs((mid - rp.BubbleEnd).DotProduct(rp.Normal.Normalize()))
                    })
                    .Where(x => x.DotNormal < 1e-3 && x.Dist <= tolFeet)
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault()?.Plane;

                if (bestPlane == null)
                {
                    unmatchedCurves.Add($"({UnitConverter.FeetToMeters(mid.X):F3},{UnitConverter.FeetToMeters(mid.Y):F3})");
                    continue;
                }

                curveTargets.Add((mc.Id, cRef, bestPlane));
            }

            foreach (var target in curveTargets)
            {
                try
                {
                    doc.FamilyCreate.NewAlignment(view, target.Plane.GetReference(), target.CurveRef);
                    curveAligned++;
                }
                catch
                {
                    try
                    {
                        doc.FamilyCreate.NewAlignment(null, target.Plane.GetReference(), target.CurveRef);
                        curveAligned++;
                    }
                    catch (Exception ex)
                    {
                        notes.Add($"Warning alineando Curve({target.CurveId.Value})->{target.Plane.Name}: {ex.Message}");
                    }
                }
            }

            if (curveTotal > 0 && curveAligned == curveTotal)
            {
                doc.Regenerate();

                if (trans.Commit() != TransactionStatus.Committed)
                {
                    string err = preproc.CapturedErrors.Count > 0
                        ? string.Join(" | ", preproc.CapturedErrors)
                        : "Error al confirmar restricciones del croquis.";
                    throw new InvalidOperationException(err);
                }

                return (curveAligned, curveTotal, unmatchedCurves);
            }

            // 2. Fallback por caras 3D (pre-capturando StableRepresentation antes de crear NewAlignment para no invalidar FaceProxy)
            var geom = formElem.get_Geometry(new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = true,
                View = view
            });

            var faceTargets = new List<(string StableRef, ReferencePlane Plane)>();
            if (geom != null)
            {
                foreach (GeometryObject gObj in geom)
                {
                    if (gObj is not Solid solid || solid.Faces.Size == 0)
                        continue;

                    foreach (Face f in solid.Faces)
                    {
                        if (f is not PlanarFace pf || pf.Reference == null)
                            continue;

                        XYZ fn = pf.FaceNormal.Normalize();
                        if (Math.Abs(fn.DotProduct(sketchNormal)) > 0.1)
                            continue;

                        faceTotal++;
                        BoundingBoxUV uv = pf.GetBoundingBox();
                        XYZ faceCenter = pf.Evaluate((uv.Min + uv.Max) * 0.5);

                        var matched = candidatePlanes
                            .Select(rp => new
                            {
                                Plane = rp,
                                DotNormal = Math.Abs(fn.DotProduct(rp.Normal.Normalize())),
                                Dist = Math.Abs((faceCenter - rp.BubbleEnd).DotProduct(rp.Normal.Normalize()))
                            })
                            .Where(x => x.DotNormal >= 0.999 && x.Dist <= tolFeet)
                            .OrderBy(x => x.Dist)
                            .FirstOrDefault()?.Plane;

                        if (matched == null)
                        {
                            unmatchedFaces.Add($"Face({UnitConverter.FeetToMeters(faceCenter.X):F3},{UnitConverter.FeetToMeters(faceCenter.Y):F3})");
                            continue;
                        }

                        string stableRef = pf.Reference.ConvertToStableRepresentation(doc);
                        faceTargets.Add((stableRef, matched));
                    }
                }
            }

            foreach (var target in faceTargets)
            {
                var fRef = Reference.ParseFromStableRepresentation(doc, target.StableRef);
                try
                {
                    doc.FamilyCreate.NewAlignment(view, target.Plane.GetReference(), fRef);
                    faceAligned++;
                }
                catch
                {
                    try
                    {
                        doc.FamilyCreate.NewAlignment(null, target.Plane.GetReference(), fRef);
                        faceAligned++;
                    }
                    catch (Exception ex)
                    {
                        notes.Add($"Warning alineando Face->{target.Plane.Name}: {ex.Message}");
                    }
                }
            }

            doc.Regenerate();

            if (trans.Commit() != TransactionStatus.Committed)
            {
                string err = preproc.CapturedErrors.Count > 0
                    ? string.Join(" | ", preproc.CapturedErrors)
                    : "Error al confirmar restricciones de la forma.";
                throw new InvalidOperationException(err);
            }

            if (curveAligned >= faceAligned && curveTotal > 0)
                return (curveAligned, curveTotal, unmatchedCurves);

            return (faceAligned, faceTotal, unmatchedFaces);
        }
    }

    private static List<ReferencePlane> ResolveCandidatePlanes(Document doc, List<long>? planeIds)
    {
        if (planeIds is { Count: > 0 })
        {
            return planeIds
                .Select(id => doc.GetElement(new ElementId(id)) as ReferencePlane
                    ?? throw new InvalidOperationException($"El elemento {id} no es un ReferencePlane."))
                .ToList();
        }

        return new FilteredElementCollector(doc)
            .OfClass(typeof(ReferencePlane))
            .Cast<ReferencePlane>()
            .ToList();
    }

    private static View ResolveTargetView(Document doc, UIDocument uidoc, string? viewName, bool preferElevation)
    {
        var allViews = new FilteredElementCollector(doc)
            .OfClass(typeof(View))
            .Cast<View>()
            .Where(v => !v.IsTemplate &&
                        v.ViewType != ViewType.ProjectBrowser &&
                        v.ViewType != ViewType.SystemBrowser &&
                        v.ViewType != ViewType.Internal &&
                        v.ViewType != ViewType.Schedule &&
                        v.ViewType != ViewType.ThreeD)
            .ToList();

        if (!string.IsNullOrWhiteSpace(viewName))
        {
            var namedMatches = allViews
                .Where(v => v.Name.Equals(viewName.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.ViewType == ViewType.FloorPlan ? 0 : v.ViewType == ViewType.Elevation ? 1 : v.ViewType == ViewType.Section ? 2 : 3)
                .ToList();
            return namedMatches.FirstOrDefault()
                ?? throw new InvalidOperationException($"No se encontró la vista 2D '{viewName}' en la familia.");
        }

        if (preferElevation)
        {
            var activeElev = uidoc.ActiveView is View av && !av.IsTemplate && av.ViewType == ViewType.Elevation
                ? av : null;
            if (activeElev != null)
                return activeElev;

            string[] preferredNames = { "Front", "Frente", "Alzado frontal", "Back", "Left", "Right" };
            foreach (var name in preferredNames)
            {
                var match = allViews.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && Math.Abs(v.ViewDirection.Z) < 0.1);
                if (match != null) return match;
            }

            return allViews.FirstOrDefault(v => Math.Abs(v.ViewDirection.Z) < 0.1)
                ?? throw new InvalidOperationException("No se encontró una vista de alzado/sección en la familia.");
        }

        if (uidoc.ActiveView != null && allViews.Any(v => v.Id == uidoc.ActiveView.Id))
            return uidoc.ActiveView;

        return allViews.FirstOrDefault(v => v.ViewType == ViewType.FloorPlan && Math.Abs(v.ViewDirection.Z) > 0.99)
            ?? allViews.OfType<ViewPlan>().FirstOrDefault(v => Math.Abs(v.ViewDirection.Z) > 0.99)
            ?? allViews.FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró una vista de planta o alzado compatible en la familia.");
    }

    private static View ResolveViewForPlaneNormal(Document doc, UIDocument uidoc, string? viewName, XYZ normal)
    {
        if (!string.IsNullOrWhiteSpace(viewName))
            return ResolveTargetView(doc, uidoc, viewName, preferElevation: false);

        var matching = new FilteredElementCollector(doc)
            .OfClass(typeof(View))
            .Cast<View>()
            .Where(v => !v.IsTemplate &&
                        (v is ViewPlan || v.ViewType == ViewType.Elevation || v.ViewType == ViewType.Section) &&
                        Math.Abs(v.ViewDirection.Normalize().DotProduct(normal.Normalize())) > 0.99)
            .ToList();

        if (uidoc.ActiveView != null && matching.Any(v => v.Id == uidoc.ActiveView.Id))
            return uidoc.ActiveView;

        return matching.FirstOrDefault() ?? ResolveTargetView(doc, uidoc, null, preferElevation: Math.Abs(normal.Z) < 0.1);
    }

    private static Reference ResolveDimensionReference(Document doc, DimensionReferenceTargetDto target)
    {
        if (target.ElementId.HasValue)
        {
            var elem = doc.GetElement(new ElementId(target.ElementId.Value))
                ?? throw new InvalidOperationException($"Elemento {target.ElementId.Value} no encontrado para cota.");

            return elem switch
            {
                ReferencePlane rp => rp.GetReference(),
                Level lvl => lvl.GetPlaneReference(),
                CurveElement ce => target.EndPointIndex.HasValue
                    ? (ce.GeometryCurve.GetEndPointReference(target.EndPointIndex.Value)
                       ?? throw new InvalidOperationException($"Curva {ce.Id.Value} sin referencia de extremo {target.EndPointIndex.Value}."))
                    : (ce.GeometryCurve.Reference
                       ?? throw new InvalidOperationException($"Curva {ce.Id.Value} sin referencia geométrica.")),
                _ => new Reference(elem)
            };
        }

        if (!string.IsNullOrWhiteSpace(target.ReferencePlaneName))
        {
            var rp = FindReferencePlaneByName(doc, target.ReferencePlaneName);
            return rp.GetReference();
        }

        if (!string.IsNullOrWhiteSpace(target.LevelName))
        {
            var lvl = FindLevelByName(doc, target.LevelName);
            return lvl.GetPlaneReference();
        }

        if (target.FormId.HasValue && target.SegmentIndex.HasValue)
        {
            var sketches = EditFamilyGeometryHandler.GetEditableSketches(doc, new ElementId(target.FormId.Value));
            var mc = ResolveSketchModelCurve(doc, sketches[0], target.LoopIndex ?? 0, target.SegmentIndex.Value);
            return target.EndPointIndex.HasValue
                ? (mc.GeometryCurve.GetEndPointReference(target.EndPointIndex.Value)
                   ?? throw new InvalidOperationException($"Curva {mc.Id.Value} sin referencia de extremo {target.EndPointIndex.Value}."))
                : (mc.GeometryCurve.Reference
                   ?? throw new InvalidOperationException($"Curva {mc.Id.Value} sin referencia geométrica."));
        }

        throw new ArgumentException("Cada target de cota requiere 'elementId', 'referencePlaneName', 'levelName', o ('formId' + 'segmentIndex').");
    }

    private static Reference ResolveAnchorReference(Document doc, long? planeId, string? planeName, string? levelName)
    {
        if (planeId.HasValue)
        {
            var elem = doc.GetElement(new ElementId(planeId.Value))
                ?? throw new InvalidOperationException($"Elemento ancla {planeId.Value} no encontrado.");
            return elem switch
            {
                ReferencePlane rp => rp.GetReference(),
                Level lvl => lvl.GetPlaneReference(),
                _ => throw new InvalidOperationException($"El elemento {planeId.Value} ({elem.GetType().Name}) no es ReferencePlane ni Level.")
            };
        }

        if (!string.IsNullOrWhiteSpace(planeName))
            return FindReferencePlaneByName(doc, planeName).GetReference();

        if (!string.IsNullOrWhiteSpace(levelName))
            return FindLevelByName(doc, levelName).GetPlaneReference();

        throw new ArgumentException("Especifica 'referencePlaneId', 'referencePlaneName' o 'levelName' en la alineación.");
    }

    private static ReferencePlane FindReferencePlaneByName(Document doc, string name) =>
        new FilteredElementCollector(doc)
            .OfClass(typeof(ReferencePlane))
            .Cast<ReferencePlane>()
            .FirstOrDefault(r => r.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"No se encontró el ReferencePlane llamado '{name}'.");

    private static Level FindLevelByName(Document doc, string name) =>
        new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .FirstOrDefault(l => l.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"No se encontró el Nivel llamado '{name}'.");

    private static FamilyType FindFamilyType(FamilyManager famMgr, string typeName)
    {
        foreach (FamilyType ft in famMgr.Types)
        {
            if (ft.Name.Equals(typeName.Trim(), StringComparison.OrdinalIgnoreCase))
                return ft;
        }
        throw new InvalidOperationException($"No se encontró el tipo de familia '{typeName}'.");
    }

    private static Sketch? FindOwnerSketch(Document doc, ElementId curveId)
    {
        return new FilteredElementCollector(doc)
            .OfClass(typeof(Sketch))
            .Cast<Sketch>()
            .FirstOrDefault(sk => sk.GetAllElements().Any(eid => eid == curveId));
    }

    private static ModelCurve ResolveSketchModelCurve(Document doc, Sketch sketch, int loopIndex, int segmentIndex)
    {
        var profile = sketch.Profile;
        if (loopIndex < 0 || loopIndex >= profile.Size)
            throw new ArgumentOutOfRangeException(nameof(loopIndex), $"loopIndex={loopIndex} fuera de rango (total={profile.Size}).");

        var ca = profile.get_Item(loopIndex);
        if (segmentIndex < 0 || segmentIndex >= ca.Size)
            throw new ArgumentOutOfRangeException(nameof(segmentIndex), $"segmentIndex={segmentIndex} fuera de rango (total={ca.Size}).");

        var targetCurve = ca.get_Item(segmentIndex);
        XYZ mid = targetCurve.Evaluate(0.5, true);
        XYZ p0 = targetCurve.GetEndPoint(0);
        XYZ p1 = targetCurve.GetEndPoint(1);

        var curves = sketch.GetAllElements()
            .Select(id => doc.GetElement(id))
            .OfType<ModelCurve>()
            .Where(mc => mc.GeometryCurve != null && mc.GeometryCurve.IsBound)
            .ToList();

        return curves.FirstOrDefault(mc =>
        {
            var gc = mc.GeometryCurve;
            return gc.Evaluate(0.5, true).DistanceTo(mid) < 1e-3 &&
                   ((gc.GetEndPoint(0).DistanceTo(p0) < 1e-3 && gc.GetEndPoint(1).DistanceTo(p1) < 1e-3) ||
                    (gc.GetEndPoint(0).DistanceTo(p1) < 1e-3 && gc.GetEndPoint(1).DistanceTo(p0) < 1e-3));
        }) ?? throw new InvalidOperationException($"No se encontró ModelCurve correspondiente a loop[{loopIndex}].segment[{segmentIndex}].");
    }

    private static PlanarFace? FindPlanarFaceByNormal(Element elem, View view, XYZ wantedNormal, int pickExtremeZ = 0)
    {
        var geom = elem.get_Geometry(new Options
        {
            ComputeReferences = true,
            IncludeNonVisibleObjects = true,
            View = view
        });

        if (geom == null)
            return null;

        PlanarFace? best = null;
        double bestZ = pickExtremeZ > 0 ? double.MinValue : double.MaxValue;

        foreach (GeometryObject gObj in geom)
        {
            if (gObj is not Solid s || s.Faces.Size == 0)
                continue;

            foreach (Face f in s.Faces)
            {
                if (f is not PlanarFace pf || pf.Reference == null)
                    continue;

                if (pf.FaceNormal.Normalize().DotProduct(wantedNormal) < 0.99)
                    continue;

                if (pickExtremeZ == 0)
                    return pf;

                double z = pf.Origin.Z;
                if ((pickExtremeZ > 0 && z > bestZ) || (pickExtremeZ < 0 && z < bestZ))
                {
                    bestZ = z;
                    best = pf;
                }
            }
        }

        return best;
    }
}

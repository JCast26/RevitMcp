using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Unifica la familia 'Barrera sobre msr.rfa' combinando la parte grande (tramo Length / L1 con zapata/aleta)
/// y la parte pequeña (tramo L2 sin zapata/aleta, con soporte simétrico derecho [Length, Length+L2] o izquierdo [-L2, 0]
/// controlado por el parámetro de ejemplar 'Tramo 2 Izquierdo') dentro de los 2 tipos unificados:
///   - 'AVP-Barrera sobre msr_lateral m=4125mm'
///   - 'AVP-Barrera sobre msr_central m=4125mm'
/// Conserva todos los parámetros y fórmulas existentes, crea los parámetros de ejemplar 'L2' (0.525 m),
/// 'Gap V2' (0.00 m, pendiente longitudinal literal: 0 = Tramo 2 horizontal real), 'Thickness L2' (0.025 m),
/// 'Thickness R2' (0.025 m) y 'Tramo 2 Izquierdo' (Sí/No), encadena ambos tramos sin interferencias
/// y ejecuta auto-verificación de flexión 3D en ambos sentidos.
/// </summary>
internal static class BarreraMsrUnifier
{
    private const string Tramo2PlaneName = "Tramo2_Fin_X";
    private const string Tramo2LeftPlaneName = "Tramo2_Izq_Fin_X";
    private const string Tramo2DerStartPlaneName = "Tramo2_Der_Start_X";
    private const string Tramo2DerVoidBackPlaneName = "Tramo2_Der_VoidBack_X";
    private const string Tramo2IzqEndPlaneName = "Tramo2_Izq_End_X";
    private const string Tramo2IzqVoidBackPlaneName = "Tramo2_Izq_VoidBack_X";
    private const string VoidTopPosYPlaneName = "Tramo2_Void_Y_Pos";
    private const string VoidTopNegYPlaneName = "Tramo2_Void_Y_Neg";
    private const string Tramo2LeftToggleParamName = "Tramo 2 Izquierdo";
    private const string VisLatRightParamName = "Vis Tramo2 Lat Der";
    private const string VisLatLeftParamName = "Vis Tramo2 Lat Izq";
    private const string VisCentRightParamName = "Vis Tramo2 Cent Der";
    private const string VisCentLeftParamName = "Vis Tramo2 Cent Izq";
    private const string LateralUnifiedTypeName = "AVP-Barrera sobre msr_lateral m=4125mm";
    private const string CentralUnifiedTypeName = "AVP-Barrera sobre msr_central m=4125mm";
    private const string OverTopLatProfileFamilyName = "AVP-Perfil Manitoba OverTop";
    private const string OverTopCentProfileFamilyName = "AVP-Perfil Manitoba Central OverTop";
    private const double OverTopOverhangMeters = 0.250;
    private const double VoidBackMarginMeters = 0.050;
    private static readonly string[] ObsoleteTypeNames =
    {
        "AVP-Barrera sobre msr_lateral m=525mm",
        "AVP-Barrera sobre msr_central m=525mm"
    };

    private static readonly string[] SidePlaneNames =
    {
        Tramo2PlaneName,
        Tramo2LeftPlaneName,
        Tramo2DerStartPlaneName,
        Tramo2DerVoidBackPlaneName,
        Tramo2IzqEndPlaneName,
        Tramo2IzqVoidBackPlaneName,
        VoidTopPosYPlaneName,
        VoidTopNegYPlaneName
    };

    private sealed class LargeSweptBlendInfo
    {
        public required SweptBlend Form { get; init; }
        public required XYZ PathStart { get; init; }
        public required XYZ PathEnd { get; init; }
        public bool PathForward => PathEnd.X >= PathStart.X;
        public double MinX => Math.Min(PathStart.X, PathEnd.X);
        public double MaxX => Math.Max(PathStart.X, PathEnd.X);
        public bool JunctionIsProfile2 => PathForward;
        public required FamilySymbol JunctionProfileSymbol { get; init; }
        public bool JunctionFlipped { get; init; }
        public double JunctionAngleRad { get; init; }
        public double JunctionOffsetXFeet { get; init; }
        public bool GapVAtMinX { get; init; }
        public bool GapVAtMaxX { get; init; }
        public bool HasLeftOverhang { get; init; }
        public bool HasRightOverhang { get; init; }
        public string MinThicknessParamName { get; init; } = "Thickness L";
        public string MaxThicknessParamName { get; init; } = "Thickness R";
        public string? JunctionOffsetFormula { get; init; }
        public required string JunctionTopRefFormula { get; init; }
        public required string LeftJunctionTopRefFormula { get; init; }
    }

    private readonly struct SolidSliceMetrics
    {
        public double SolidMinX { get; init; }
        public double SolidMaxX { get; init; }
        public double SliceMinZ { get; init; }
        public double SliceMaxZ { get; init; }
        public double SliceTopAvgY { get; init; }
        public bool FromJoinedCombination { get; init; }
        public bool FoundSlice { get; init; }
    }

    public static EditFamilyGeometryResponse Execute(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento activo no contiene un FamilyManager.");

        // Detectar familia 'Soporte de baranda' (posee 'Toe Depth' y 'Height L'/'Height R')
        if (famMgr.get_Parameter("Toe Depth") != null ||
            famMgr.get_Parameter("Height L") != null ||
            doc.Title.Contains("Soporte", StringComparison.OrdinalIgnoreCase))
        {
            return SoporteBarandaUnifier.Execute(uidoc, doc, request);
        }

        // Detectar variante de familia: si no existen 'Zapata Lateral' ni 'Manitoba central',
        // se trata de la variante lateral única con corte esviado ('Skew Angle') y parámetro 'Flip'.
        if (famMgr.get_Parameter("Zapata Lateral") == null ||
            famMgr.get_Parameter("Manitoba central") == null)
        {
            return BarreraMsrSkewedLateralUnifier.Execute(uidoc, doc, request);
        }

        double defaultL2Meters = request.NumericValue.HasValue && request.NumericValue.Value > 0
            ? request.NumericValue.Value
            : 0.525;
        double defaultGapV2Meters = request.OffsetMeters ?? 0.0;
        double defaultThick2Meters = request.StartOffsetMeters.HasValue && request.StartOffsetMeters.Value > 0
            ? request.StartOffsetMeters.Value
            : 0.025;

        double defaultL2Feet = UnitConverter.MetersToFeet(defaultL2Meters);
        double defaultGapV2Feet = UnitConverter.MetersToFeet(defaultGapV2Meters);
        double defaultThick2Feet = UnitConverter.MetersToFeet(defaultThick2Meters);

        // Validar parámetros base existentes
        ResolveBaseParameters(
            famMgr,
            out _, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _);

        var planView = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.GenLevel != null && Math.Abs(v.ViewDirection.Z) > 0.99)
            ?? new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate)
            ?? throw new InvalidOperationException("No se encontró una vista de planta (ViewPlan) en la familia.");

        // Intentar estrategias progresivas para garantizar flexión paramétrica perfecta
        // Nota: SketchEditScope solo admite documentos de proyecto en la API de Revit,
        // por lo que en familia usamos bloqueo directo de caras extremas (PathSketch nativo) con respaldo ReferenceLine.
        string[] strategyNames = { "SketchPathCapFaces", "ReferenceLine" };
        var failureLogs = new List<string>();

        foreach (string strategy in strategyNames)
        {
            using var tg = new TransactionGroup(doc, $"MCP: Unificar Barrera sobre msr ({strategy})");
            tg.Start();

            try
            {
                string report = RunUnificationAttempt(
                    doc, planView,
                    defaultL2Feet, defaultGapV2Feet, defaultThick2Feet,
                    strategy,
                    out var createdIds);

                tg.Assimilate();

                return new EditFamilyGeometryResponse
                {
                    Success = true,
                    Operation = "UnifyBarreraMsr",
                    AffectedElementIds = createdIds.Select(id => id.Value).ToList(),
                    Message = report
                };
            }
            catch (Exception ex)
            {
                RevitExternalEventHandler.LogTrace($"UnifyBarreraMsr ({strategy}) falló: {ex}");
                failureLogs.Add($"[{strategy}] {ex.Message}");
                try { tg.RollBack(); } catch { }
            }
        }

        throw new InvalidOperationException(
            "No se pudo completar la unificación paramétrica de 'Barrera sobre msr.rfa': " +
            string.Join(" || ", failureLogs));
    }

    private static void ResolveBaseParameters(
        FamilyManager famMgr,
        out FamilyParameter pLength,
        out FamilyParameter pL1,
        out FamilyParameter pGap,
        out FamilyParameter pGapV,
        out FamilyParameter pThicknessL,
        out FamilyParameter pThicknessR,
        out FamilyParameter pZapata,
        out FamilyParameter pZapataLat,
        out FamilyParameter pManitoba,
        out FamilyParameter pManitobaCent,
        out FamilyParameter? pMaterial)
    {
        pLength = famMgr.get_Parameter("Length")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Length' en la familia.");
        pL1 = famMgr.get_Parameter("L1")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'L1' en la familia.");
        pGap = famMgr.get_Parameter("Gap")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Gap' en la familia.");
        pGapV = famMgr.get_Parameter("Gap V")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Gap V' en la familia.");
        pThicknessL = famMgr.get_Parameter("Thickness L")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Thickness L' en la familia.");
        pThicknessR = famMgr.get_Parameter("Thickness R")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Thickness R' en la familia.");
        pZapata = famMgr.get_Parameter("Zapata")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Zapata' en la familia.");
        pZapataLat = famMgr.get_Parameter("Zapata Lateral")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Zapata Lateral' en la familia.");
        pManitoba = famMgr.get_Parameter("Manitoba")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Manitoba' en la familia.");
        pManitobaCent = famMgr.get_Parameter("Manitoba central")
            ?? throw new InvalidOperationException("No se encontró el parámetro 'Manitoba central' en la familia.");
        pMaterial = famMgr.get_Parameter("Structural Material");
    }

    private static string RunUnificationAttempt(
        Document doc,
        ViewPlan planView,
        double defaultL2Feet,
        double defaultGapV2Feet,
        double defaultThick2Feet,
        string strategy,
        out List<ElementId> createdIds)
    {
        createdIds = new List<ElementId>();
        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento activo no contiene un FamilyManager.");
        ResolveBaseParameters(
            famMgr,
            out var pLength, out var pL1, out var pGap, out var pGapV, out var pThicknessL, out var pThicknessR,
            out var pZapata, out var pZapataLat, out var pManitoba, out var pManitobaCent, out var pMaterial);

        double currentLengthFeet = famMgr.CurrentType?.AsDouble(pLength) ?? UnitConverter.MetersToFeet(1.0);
        if (currentLengthFeet <= 1e-4)
            currentLengthFeet = UnitConverter.MetersToFeet(1.0);

        // 1. Localizar planos de referencia base
        var allRefPlanes = new FilteredElementCollector(doc)
            .OfClass(typeof(ReferencePlane))
            .Cast<ReferencePlane>()
            .ToList();

        var rpOriginX = allRefPlanes.FirstOrDefault(r =>
            r.Name.Equals("Center (Left/Right)", StringComparison.OrdinalIgnoreCase))
            ?? allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && Math.Abs(r.BubbleEnd.X) < 1e-4 && r.Pinned)
            ?? throw new InvalidOperationException("No se encontró el plano de referencia origen 'Center (Left/Right)'.");

        var rpOriginY = allRefPlanes.FirstOrDefault(r =>
            r.Name.Equals("Center (Front/Back)", StringComparison.OrdinalIgnoreCase))
            ?? allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && Math.Abs(r.BubbleEnd.Y) < 1e-4 && r.Pinned)
            ?? throw new InvalidOperationException("No se encontró el plano de referencia origen 'Center (Front/Back)'.");

        var rpLengthEnd = ResolveLengthEndPlane(doc, allRefPlanes, rpOriginX, currentLengthFeet)
            ?? throw new InvalidOperationException("No se encontró el plano de referencia extremo controlado por 'Length'.");
        var (rpSkew0, rpSkewLen) = ResolveSkewPlanes(doc, allRefPlanes, rpOriginX, rpLengthEnd, currentLengthFeet);

        // 2. Identificar formas base canónicas (soporta re-ejecuciones sobre familias ya unificadas con clones y combinaciones)
        var allForms = new FilteredElementCollector(doc)
            .OfClass(typeof(GenericForm))
            .Cast<GenericForm>()
            .ToList();
        var allSweptBlends = allForms.OfType<SweptBlend>().ToList();
        var allExtrusions = allForms.OfType<Extrusion>().ToList();

        var pOldVisLatDer = famMgr.get_Parameter(VisLatRightParamName);
        var pOldVisLatIzq = famMgr.get_Parameter(VisLatLeftParamName);
        var pOldVisCentDer = famMgr.get_Parameter(VisCentRightParamName);
        var pOldVisCentIzq = famMgr.get_Parameter(VisCentLeftParamName);

        bool IsVisibleBy(GenericForm f, FamilyParameter? targetVis)
        {
            if (targetVis == null) return false;
            var vp = f.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
            return vp != null && famMgr.GetAssociatedFamilyParameter(vp)?.Id == targetVis.Id;
        }

        string GetProfileFamilyName(SweptBlend s)
        {
            var sym = s.BottomProfileSymbol?.Profile
                ?? (s.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId() is { } id && id != ElementId.InvalidElementId
                    ? doc.GetElement(id) as FamilySymbol
                    : null);
            return sym?.Family?.Name ?? sym?.Name ?? string.Empty;
        }

        bool SpansFullTramo1(GenericForm f)
        {
            var bb = f.get_BoundingBox(null);
            return bb != null && bb.Min.X <= 1e-3 && bb.Max.X >= currentLengthFeet - 1e-3;
        }

        var sbZapataCent = allSweptBlends
            .Where(s => s.IsSolid && IsVisibleBy(s, pZapata))
            .OrderBy(s => s.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró la zapata central ('Zapata').");

        var sbZapataLatOrig = allSweptBlends
            .Where(s => s.IsSolid &&
                        (IsVisibleBy(s, pZapataLat) || IsVisibleBy(s, pOldVisLatDer) || IsVisibleBy(s, pOldVisLatIzq)) &&
                        GetProfileFamilyName(s).Contains("Zapata", StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => IsVisibleBy(s, pZapataLat) ? 0 : (IsVisibleBy(s, pOldVisLatDer) ? 1 : 2))
            .ThenBy(s => s.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el SweptBlend de la zapata lateral ('Zapata Lateral').");

        var sbLatLargeOrig = allSweptBlends
            .Where(s => s.IsSolid &&
                        s.Id != sbZapataLatOrig.Id &&
                        (IsVisibleBy(s, pZapataLat) || IsVisibleBy(s, pOldVisLatDer) || IsVisibleBy(s, pOldVisLatIzq)) &&
                        !GetProfileFamilyName(s).Contains("Zapata", StringComparison.OrdinalIgnoreCase) &&
                        SpansFullTramo1(s))
            .OrderBy(s => IsVisibleBy(s, pZapataLat) ? 0 : (IsVisibleBy(s, pOldVisLatDer) ? 1 : 2))
            .ThenBy(s => s.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el SweptBlend de la barrera lateral grande ('Zapata Lateral').");

        var sbCentLargeOrig = allSweptBlends
            .Where(s => s.IsSolid &&
                        (IsVisibleBy(s, pManitobaCent) || IsVisibleBy(s, pOldVisCentDer) || IsVisibleBy(s, pOldVisCentIzq)) &&
                        SpansFullTramo1(s))
            .OrderBy(s => IsVisibleBy(s, pManitobaCent) ? 0 : (IsVisibleBy(s, pOldVisCentDer) ? 1 : 2))
            .ThenBy(s => s.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el SweptBlend de la barrera central grande ('Manitoba central').");

        // Vacío maestro que corta los extremos del Tramo 1 (combinado con Zapata central)
        var voidOrig = allExtrusions
            .Where(v => !v.IsSolid)
            .OrderBy(v => v.Combinations != null && !v.Combinations.IsEmpty &&
                          v.Combinations.Cast<GeomCombination>().Any(gc => gc.AllMembers.Cast<Element>().Any(m => m.Id == sbZapataCent.Id)) ? 0 : 1)
            .ThenByDescending(v =>
            {
                var bb = v.get_BoundingBox(null);
                return bb != null ? (bb.Max.X - bb.Min.X) : 0.0;
            })
            .ThenBy(v => v.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el vacío maestro Extrusion del Tramo 1.");

        // Analizar en detalle los SweptBlend grandes antes de cualquier edición
        var latInfo = AnalyzeLargeSweptBlend(doc, famMgr, sbLatLargeOrig, pGapV, currentLengthFeet);
        var centInfo = AnalyzeLargeSweptBlend(doc, famMgr, sbCentLargeOrig, pGapV, currentLengthFeet);

        RevitExternalEventHandler.LogTrace(
            $"UnifyBarreraMsr ({strategy}) LatLarge={sbLatLargeOrig.Id.Value}: path=[{UnitConverter.FeetToMeters(latInfo.PathStart.X):F3}->{UnitConverter.FeetToMeters(latInfo.PathEnd.X):F3}], " +
            $"gapVMin={latInfo.GapVAtMinX}, gapVMax={latInfo.GapVAtMaxX}, leftOv={latInfo.HasLeftOverhang}, rightOv={latInfo.HasRightOverhang}, " +
            $"juncTop='{latInfo.JunctionTopRefFormula}', leftJuncTop='{latInfo.LeftJunctionTopRefFormula}', juncSym='{latInfo.JunctionProfileSymbol.Name}', flipped={latInfo.JunctionFlipped}");

        RevitExternalEventHandler.LogTrace(
            $"UnifyBarreraMsr ({strategy}) CentLarge={sbCentLargeOrig.Id.Value}: path=[{UnitConverter.FeetToMeters(centInfo.PathStart.X):F3}->{UnitConverter.FeetToMeters(centInfo.PathEnd.X):F3}], " +
            $"gapVMin={centInfo.GapVAtMinX}, gapVMax={centInfo.GapVAtMaxX}, leftOv={centInfo.HasLeftOverhang}, rightOv={centInfo.HasRightOverhang}, " +
            $"juncTop='{centInfo.JunctionTopRefFormula}', leftJuncTop='{centInfo.LeftJunctionTopRefFormula}', juncSym='{centInfo.JunctionProfileSymbol.Name}', flipped={centInfo.JunctionFlipped}");

        // Recolectar elementos previos a limpiar (viejos Tramo 2, clones anteriores de Tramo 1/zapata lat/vacíos auxiliares)
        var keepFormIds = new HashSet<ElementId>
        {
            sbZapataCent.Id,
            sbZapataLatOrig.Id,
            sbLatLargeOrig.Id,
            sbCentLargeOrig.Id,
            voidOrig.Id
        };

        var oldFormIds = new HashSet<ElementId>();
        var oldRefLineIds = new HashSet<ElementId>();
        var oldDimIds = new HashSet<ElementId>();
        var oldPlaneIds = new HashSet<ElementId>();

        foreach (var f in allForms)
        {
            if (keepFormIds.Contains(f.Id))
                continue;

            if (!f.IsSolid ||
                IsVisibleBy(f, pManitoba) ||
                IsVisibleBy(f, pZapataLat) ||
                IsVisibleBy(f, pManitobaCent) ||
                IsVisibleBy(f, pOldVisLatDer) ||
                IsVisibleBy(f, pOldVisLatIzq) ||
                IsVisibleBy(f, pOldVisCentDer) ||
                IsVisibleBy(f, pOldVisCentIzq))
            {
                oldFormIds.Add(f.Id);
            }
        }

        foreach (var rp in allRefPlanes)
        {
            if (SidePlaneNames.Any(n => rp.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                oldPlaneIds.Add(rp.Id);
            }
        }

        // Limpiar líneas de referencia previas de Tramo 2 en Y=0 y líneas transversales de VoidTop en Y
        var existingRefLines = new FilteredElementCollector(doc)
            .OfClass(typeof(CurveElement))
            .Cast<CurveElement>()
            .OfType<ModelCurve>()
            .Where(mc => mc.IsReferenceLine && mc.GeometryCurve is Line l &&
                         ((Math.Abs(l.GetEndPoint(0).Y) < 1e-4 && Math.Abs(l.GetEndPoint(1).Y) < 1e-4 &&
                           (Math.Max(l.GetEndPoint(0).X, l.GetEndPoint(1).X) > currentLengthFeet + 1e-3 ||
                            Math.Min(l.GetEndPoint(0).X, l.GetEndPoint(1).X) < -1e-3)) ||
                          Math.Abs(l.GetEndPoint(1).Y - l.GetEndPoint(0).Y) > UnitConverter.MetersToFeet(0.8)))
            .Select(mc => mc.Id)
            .ToList();
        foreach (var id in existingRefLines)
            oldRefLineIds.Add(id);

        foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            if (d.References == null) continue;
            foreach (Reference r in d.References)
            {
                if (oldPlaneIds.Contains(r.ElementId) ||
                    oldFormIds.Contains(r.ElementId) ||
                    oldRefLineIds.Contains(r.ElementId))
                {
                    oldDimIds.Add(d.Id);
                    break;
                }
            }
        }

        var trackedIds = createdIds;
        ElementId combLatDerId;
        ElementId combLatIzqId;
        ElementId combCentDerId;
        ElementId combCentIzqId;
        ElementId combZapataCentId;
        ElementId sbLatSmallRightId;
        ElementId sbLatSmallLeftId;
        ElementId sbCentSmallRightId;
        ElementId sbCentSmallLeftId;
        FamilyParameter pL2;
        FamilyParameter pGapV2;
        FamilyParameter pThicknessL2;
        FamilyParameter pThicknessR2;
        FamilyParameter pTramo2Izq;

        var latOverTopBase = BarreraMsrSkewedLateralUnifier.EnsureManitobaOverTopBaseSymbol(
            doc, latInfo.JunctionProfileSymbol.Family, OverTopLatProfileFamilyName, OverTopOverhangMeters);
        var centOverTopBase = BarreraMsrSkewedLateralUnifier.EnsureManitobaOverTopBaseSymbol(
            doc, centInfo.JunctionProfileSymbol.Family, OverTopCentProfileFamilyName, OverTopOverhangMeters);
        var topCutBaseSymbol = SoporteBarandaUnifier.EnsureTopCutProfileBaseSymbol(
            doc, latInfo.JunctionProfileSymbol.Family);
        double latOverhangFeet = latOverTopBase.LookupParameter("Cut Overhang Top")?.AsDouble()
            ?? UnitConverter.MetersToFeet(OverTopOverhangMeters);
        double centOverhangFeet = centOverTopBase.LookupParameter("Cut Overhang Top")?.AsDouble()
            ?? UnitConverter.MetersToFeet(OverTopOverhangMeters);

        // 3. Transacción principal: parámetros, tipos, separación limpia, clonado por lado y unión monolítica Comb+Comb
        using (var trans = new Transaction(doc, $"MCP: Unificar Barrera sobre msr ({strategy})"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new RollbackOnErrorFailuresPreprocessor());
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            // 3.0 Separar combinaciones previas antes de borrar/re-combinar
            SeparateNonCanonicalCombinations(doc, sbZapataCent.Id, voidOrig.Id);

            // 3.1 Crear o recuperar parámetros de ejemplar base
            pL2 = GetOrCreateParam(famMgr, "L2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            pGapV2 = GetOrCreateParam(famMgr, "Gap V2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            pThicknessL2 = GetOrCreateParam(famMgr, "Thickness L2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            pThicknessR2 = GetOrCreateParam(famMgr, "Thickness R2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            pTramo2Izq = GetOrCreateParam(famMgr, Tramo2LeftToggleParamName, GroupTypeId.Visibility, SpecTypeId.Boolean.YesNo, true);

            // Parámetro de margen en junta (20 mm con Skew=0°, escala suavemente con tan(Skew Angle) si existiera esviaje)
            var pJunOv = GetOrCreateParam(famMgr, "Jun Ov Tramo2", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pJunOv, "if(abs(tan(Skew Angle)) < 0.002, Gap * 0.2, 0.5 * Base Width * abs(tan(Skew Angle)) + Gap * 0.2)");

            // Visibilidades exclusivas por tipo y lado
            var pVisLatDer = GetOrCreateParam(famMgr, VisLatRightParamName, GroupTypeId.Constraints, SpecTypeId.Boolean.YesNo, true);
            famMgr.SetFormula(pVisLatDer, $"and({pManitoba.Definition.Name}, not({Tramo2LeftToggleParamName}))");

            var pVisLatIzq = GetOrCreateParam(famMgr, VisLatLeftParamName, GroupTypeId.Constraints, SpecTypeId.Boolean.YesNo, true);
            famMgr.SetFormula(pVisLatIzq, $"and({pManitoba.Definition.Name}, {Tramo2LeftToggleParamName})");

            var pVisCentDer = GetOrCreateParam(famMgr, VisCentRightParamName, GroupTypeId.Constraints, SpecTypeId.Boolean.YesNo, true);
            famMgr.SetFormula(pVisCentDer, $"and({pManitobaCent.Definition.Name}, not({Tramo2LeftToggleParamName}))");

            var pVisCentIzq = GetOrCreateParam(famMgr, VisCentLeftParamName, GroupTypeId.Constraints, SpecTypeId.Boolean.YesNo, true);
            famMgr.SetFormula(pVisCentIzq, $"and({pManitobaCent.Definition.Name}, {Tramo2LeftToggleParamName})");

            // Sondear efecto exacto de 'Slope' sobre la cota superior de Lat y Cent antes de combinar
            string ResolveSlopeRiseFormula(SweptBlend sbTarget, string targetTypeName, string paramName, string labelTag)
            {
                var pSlope = famMgr.get_Parameter("Slope");
                var pTopAdd = GetOrCreateParam(famMgr, paramName, GroupTypeId.Constraints, SpecTypeId.Length, true);
                var pBaseWidth = famMgr.get_Parameter("Base Width");

                if (pSlope == null || !string.IsNullOrEmpty(pSlope.Formula))
                {
                    string fallback = "0 mm";
                    famMgr.SetFormula(pTopAdd, fallback);
                    return fallback;
                }

                var savedType = famMgr.CurrentType;
                var targetType = famMgr.Types.Cast<FamilyType>()
                    .FirstOrDefault(t => t.Name.Equals(targetTypeName, StringComparison.OrdinalIgnoreCase));
                if (targetType != null)
                    famMgr.CurrentType = targetType;

                double savedSlope = famMgr.CurrentType?.AsDouble(pSlope) ?? 0.0;
                double s0 = 0.0;
                double sTest = UnitUtils.ConvertToInternalUnits(2.0, UnitTypeId.Percentage);
                double probeX = currentLengthFeet * 0.5;
                double sliceTol = UnitConverter.MetersToFeet(0.02);

                famMgr.Set(pSlope, s0);
                doc.Regenerate();
                double z0 = MeasureSolidSliceAtX(sbTarget, probeX, sliceTol).SliceMaxZ;

                famMgr.Set(pSlope, sTest);
                doc.Regenerate();
                double z2 = MeasureSolidSliceAtX(sbTarget, probeX, sliceTol).SliceMaxZ;
                double measuredDelta = z2 - z0;

                string[] candidates =
                {
                    "0 mm",
                    "Base Width * Slope",
                    "-Base Width * Slope",
                    "0.5 * Base Width * Slope",
                    "-0.5 * Base Width * Slope",
                    "Base Width * tan(Slope)",
                    "-Base Width * tan(Slope)",
                    "Base Width * (Slope / 100%)",
                    "-Base Width * (Slope / 100%)",
                    "Base Width * (Slope / 1)",
                    "-Base Width * (Slope / 1)"
                };

                string winningFormula = "0 mm";
                if (pBaseWidth == null || Math.Abs(measuredDelta) < UnitConverter.MetersToFeet(0.0003))
                {
                    famMgr.SetFormula(pTopAdd, "0 mm");
                }
                else
                {
                    bool matched = false;
                    foreach (string cand in candidates)
                    {
                        try
                        {
                            famMgr.SetFormula(pTopAdd, cand);
                            doc.Regenerate();
                            double val = famMgr.CurrentType?.AsDouble(pTopAdd) ?? double.NaN;
                            if (Math.Abs(val - measuredDelta) < UnitConverter.MetersToFeet(0.0005))
                            {
                                winningFormula = cand;
                                matched = true;
                                break;
                            }
                        }
                        catch { }
                    }
                    if (!matched)
                        throw new InvalidOperationException($"No se encontró fórmula para '{paramName}' ({labelTag}: dZ={UnitConverter.FeetToMeters(measuredDelta) * 1000:F2}mm).");
                }

                famMgr.Set(pSlope, savedSlope);
                if (savedType != null)
                    famMgr.CurrentType = savedType;
                doc.Regenerate();

                RevitExternalEventHandler.LogTrace(
                    $"UnifyBarreraMsr TopSlopeProbe [{labelTag}]: dZ(2%)={UnitConverter.FeetToMeters(measuredDelta) * 1000:F2}mm -> '{winningFormula}'");
                return winningFormula;
            }

            string topSlopeAddLatFormula = ResolveSlopeRiseFormula(sbLatLargeOrig, LateralUnifiedTypeName, "Top Slope1 Add Lat", "Lat");
            string topSlopeAddCentFormula = ResolveSlopeRiseFormula(sbCentLargeOrig, CentralUnifiedTypeName, "Top Slope1 Add Cent", "Cent");

            // Fórmulas exactas coplanares para el cuerpo OverTop de Tramo 2 (elimina cualquier quiebre en caras inclinadas:
            // misma pendiente longitudinal y transversal que Tramo 1) + VoidTop horizontal/inclinado gobernado por 'Gap V2'.
            string BuildSlope1Formula(LargeSweptBlendInfo info)
            {
                string minTopTerm = info.GapVAtMinX ? $"Gap V + {info.MinThicknessParamName}" : info.MinThicknessParamName;
                string maxTopTerm = info.GapVAtMaxX ? $"Gap V + {info.MaxThicknessParamName}" : info.MaxThicknessParamName;
                string spanExpr = (info.HasLeftOverhang, info.HasRightOverhang) switch
                {
                    (true, true) => "Length + 2 * Gap",
                    (true, false) => "Length + Gap",
                    (false, true) => "Length + Gap",
                    (false, false) => "Length"
                };
                return $"(({maxTopTerm}) - ({minTopTerm})) / ({spanExpr})";
            }

            string BuildJuncOffsetFormula(LargeSweptBlendInfo info)
            {
                if (info.JunctionTopRefFormula.Equals("Thickness R", StringComparison.OrdinalIgnoreCase))
                    return "Thickness R - Thickness L2";
                return info.JunctionTopRefFormula.StartsWith("Thickness R + ", StringComparison.OrdinalIgnoreCase)
                    ? $"Thickness R - Thickness L2 + {info.JunctionTopRefFormula.Substring("Thickness R + ".Length)}"
                    : $"({info.JunctionTopRefFormula}) - Thickness L2";
            }

            string BuildCoplanarEndOffsetFormula(string baseTopRefFormula, string endThickParamName, string slopeParamName, int dirSign)
            {
                string signOp = dirSign >= 0 ? "+" : "-";
                return $"({baseTopRefFormula}) - {endThickParamName} {signOp} {slopeParamName} * L2";
            }

            string BuildLeftJuncOffsetFormula(LargeSweptBlendInfo info)
            {
                string expr = info.LeftJunctionTopRefFormula;
                if (expr.Equals("Thickness L", StringComparison.OrdinalIgnoreCase))
                    return "Thickness L - Thickness R2";
                if (expr.Equals("Gap V + Thickness L", StringComparison.OrdinalIgnoreCase))
                    return "Gap V + Thickness L - Thickness R2";
                return $"{expr} - Thickness R2";
            }

            var pSlopeTop1Lat = GetOrCreateParam(famMgr, "Slope Top 1 Lat", GroupTypeId.Constraints, SpecTypeId.Number, true);
            famMgr.SetFormula(pSlopeTop1Lat, BuildSlope1Formula(latInfo));

            var pSlopeTop1Cent = GetOrCreateParam(famMgr, "Slope Top 1 Cent", GroupTypeId.Constraints, SpecTypeId.Number, true);
            famMgr.SetFormula(pSlopeTop1Cent, BuildSlope1Formula(centInfo));

            var pLatJuncY = GetOrCreateParam(famMgr, "Gap V Junta Lat", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pLatJuncY, BuildJuncOffsetFormula(latInfo));

            var pLatEndY = GetOrCreateParam(famMgr, "Gap V2 Fin Lat", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pLatEndY, BuildCoplanarEndOffsetFormula(latInfo.JunctionTopRefFormula, "Thickness R2", "Slope Top 1 Lat", +1));

            var pCentJuncY = GetOrCreateParam(famMgr, "Gap V Junta Cent", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCentJuncY, BuildJuncOffsetFormula(centInfo));

            var pCentEndY = GetOrCreateParam(famMgr, "Gap V2 Fin Cent", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCentEndY, BuildCoplanarEndOffsetFormula(centInfo.JunctionTopRefFormula, "Thickness R2", "Slope Top 1 Cent", +1));

            var pLatLeftJuncY = GetOrCreateParam(famMgr, "Gap V Junta Lat Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pLatLeftJuncY, BuildLeftJuncOffsetFormula(latInfo));

            var pLatLeftEndY = GetOrCreateParam(famMgr, "Gap V2 Fin Lat Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pLatLeftEndY, BuildCoplanarEndOffsetFormula(latInfo.LeftJunctionTopRefFormula, "Thickness L2", "Slope Top 1 Lat", -1));

            var pCentLeftJuncY = GetOrCreateParam(famMgr, "Gap V Junta Cent Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCentLeftJuncY, BuildLeftJuncOffsetFormula(centInfo));

            var pCentLeftEndY = GetOrCreateParam(famMgr, "Gap V2 Fin Cent Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCentLeftEndY, BuildCoplanarEndOffsetFormula(centInfo.LeftJunctionTopRefFormula, "Thickness L2", "Slope Top 1 Cent", -1));

            // Parámetros del vacío superior (VoidTop) abisagrado en la junta para cortar la corona según 'Gap V2' (0 = horizontal real)
            var pMarginCut = GetOrCreateParam(famMgr, "Margen Corte Top", GroupTypeId.Constraints, SpecTypeId.Length, false);
            famMgr.SetFormula(pMarginCut, "200 mm");

            double voidHalfYFeet = UnitConverter.MetersToFeet(0.600);
            var pVoidHalfY = GetOrCreateParam(famMgr, "Void Half Y", GroupTypeId.Constraints, SpecTypeId.Length, false);
            famMgr.SetFormula(pVoidHalfY, "600 mm");

            var pCutVDatum = GetOrCreateParam(famMgr, "Cut V Datum", GroupTypeId.Constraints, SpecTypeId.Length, false);
            famMgr.SetFormula(pCutVDatum, "1500 mm");

            var pCutUBack = GetOrCreateParam(famMgr, "Cut U Back", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCutUBack, "Jun Ov Tramo2 + Margen Corte Top");

            var pCutUFront = GetOrCreateParam(famMgr, "Cut U Front", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCutUFront, "L2 + Margen Corte Top");

            string gapV2Name = pGapV2.Definition?.Name ?? "Gap V2";
            var pHCutBack = GetOrCreateParam(famMgr, "H Cut Back", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pHCutBack, $"Cut V Datum - Cut U Back * ({gapV2Name} / L2)");

            var pHCutFront = GetOrCreateParam(famMgr, "H Cut Front", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pHCutFront, $"Cut V Datum + Cut U Front * ({gapV2Name} / L2)");

            string hParamName = famMgr.get_Parameter("Height")?.Definition?.Name ?? "Height";
            var pZJuncVoidLatDer = GetOrCreateParam(famMgr, "Z Junc Void Lat Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncVoidLatDer, $"{hParamName} + ({latInfo.JunctionTopRefFormula}) + Top Slope1 Add Lat");

            var pZJuncVoidLatIzq = GetOrCreateParam(famMgr, "Z Junc Void Lat Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncVoidLatIzq, $"{hParamName} + ({latInfo.LeftJunctionTopRefFormula}) + Top Slope1 Add Lat");

            var pZJuncVoidCentDer = GetOrCreateParam(famMgr, "Z Junc Void Cent Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncVoidCentDer, $"{hParamName} + ({centInfo.JunctionTopRefFormula}) + Top Slope1 Add Cent");

            var pZJuncVoidCentIzq = GetOrCreateParam(famMgr, "Z Junc Void Cent Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncVoidCentIzq, $"{hParamName} + ({centInfo.LeftJunctionTopRefFormula}) + Top Slope1 Add Cent");

            _ = topSlopeAddLatFormula;
            _ = topSlopeAddCentFormula;

            // Limpiar parámetros obsoletos de anulación coplanar (Comp Coplanar*, SlopeDiff*, Eff Gap V2*) si existían
            foreach (string legacyName in new[]
            {
                "Eff Gap V2 Lat Der", "Eff Gap V2 Lat Izq", "Eff Gap V2 Cent Der", "Eff Gap V2 Cent Izq",
                "Comp Coplanar Lat Der", "Comp Coplanar Lat Izq", "Comp Coplanar Cent Der", "Comp Coplanar Cent Izq",
                "SlopeDiff Tramo2 Lat Der", "SlopeDiff Tramo2 Lat Izq", "SlopeDiff Tramo2 Cent Der", "SlopeDiff Tramo2 Cent Izq"
            })
            {
                if (famMgr.get_Parameter(legacyName) is { } pLeg)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(pLeg.Formula)) famMgr.SetFormula(pLeg, null);
                        famMgr.RemoveParameter(pLeg);
                    }
                    catch { }
                }
            }

            // Extrapolación lineal exacta del extremo cubierto por el vacío de junta (X = Length - JunOv en Der; X = +JunOv en Izq)
            var pThickOvDer = GetOrCreateParam(famMgr, "Thick Ov Tramo2 Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pThickOvDer, "Thickness L2 - (Thickness R2 - Thickness L2) * Jun Ov Tramo2 / L2");

            var pThickOvIzq = GetOrCreateParam(famMgr, "Thick Ov Tramo2 Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pThickOvIzq, "Thickness R2 - (Thickness L2 - Thickness R2) * Jun Ov Tramo2 / L2");

            var pLatOvDerY = GetOrCreateParam(famMgr, "Gap V Ov Lat Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pLatOvDerY, "Gap V Junta Lat - (Gap V2 Fin Lat - Gap V Junta Lat) * Jun Ov Tramo2 / L2");

            var pCentOvDerY = GetOrCreateParam(famMgr, "Gap V Ov Cent Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCentOvDerY, "Gap V Junta Cent - (Gap V2 Fin Cent - Gap V Junta Cent) * Jun Ov Tramo2 / L2");

            var pLatOvIzqY = GetOrCreateParam(famMgr, "Gap V Ov Lat Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pLatOvIzqY, "Gap V Junta Lat Izq - (Gap V2 Fin Lat Izq - Gap V Junta Lat Izq) * Jun Ov Tramo2 / L2");

            var pCentOvIzqY = GetOrCreateParam(famMgr, "Gap V Ov Cent Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCentOvIzqY, "Gap V Junta Cent Izq - (Gap V2 Fin Cent Izq - Gap V Junta Cent Izq) * Jun Ov Tramo2 / L2");

            // 3.2 Eliminar elementos obsoletos de ejecuciones previas en orden seguro (Forms -> RefLines -> Dims -> Planes)
            SoporteBarandaUnifier.SafeDeleteBatch(doc, oldFormIds, tolerateUnremovable: false);
            SoporteBarandaUnifier.SafeDeleteBatch(doc, oldRefLineIds, tolerateUnremovable: true);
            SoporteBarandaUnifier.SafeDeleteBatch(doc, oldDimIds, tolerateUnremovable: true);
            SoporteBarandaUnifier.SafeDeleteBatch(doc, oldPlaneIds, tolerateUnremovable: true);

            // 3.3 Configurar los 2 tipos unificados y eliminar los 2 tipos m=525mm
            var origTypeName = famMgr.CurrentType?.Name;
            var allTypes = famMgr.Types.Cast<FamilyType>().Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();

            foreach (var ft in allTypes)
            {
                if (ObsoleteTypeNames.Any(obs => ft.Name.Equals(obs, StringComparison.OrdinalIgnoreCase)))
                    continue;

                famMgr.CurrentType = ft;
                famMgr.Set(pL2, defaultL2Feet);
                famMgr.Set(pGapV2, defaultGapV2Feet);
                famMgr.Set(pThicknessL2, defaultThick2Feet);
                famMgr.Set(pThicknessR2, defaultThick2Feet);
                famMgr.Set(pTramo2Izq, 0);

                if (ft.Name.Equals(LateralUnifiedTypeName, StringComparison.OrdinalIgnoreCase))
                {
                    famMgr.Set(pZapataLat, 1);
                    famMgr.Set(pManitoba, 1);
                    famMgr.Set(pZapata, 0);
                    famMgr.Set(pManitobaCent, 0);
                }
                else if (ft.Name.Equals(CentralUnifiedTypeName, StringComparison.OrdinalIgnoreCase))
                {
                    famMgr.Set(pZapata, 1);
                    famMgr.Set(pManitobaCent, 1);
                    famMgr.Set(pZapataLat, 0);
                    famMgr.Set(pManitoba, 0);
                }
            }

            foreach (var obsName in ObsoleteTypeNames)
            {
                var obsType = famMgr.Types.Cast<FamilyType>()
                    .FirstOrDefault(t => t.Name.Equals(obsName, StringComparison.OrdinalIgnoreCase));
                if (obsType != null)
                {
                    famMgr.CurrentType = obsType;
                    famMgr.DeleteCurrentType();
                }
            }

            var restoreType = famMgr.Types.Cast<FamilyType>()
                .FirstOrDefault(t => t.Name.Equals(origTypeName, StringComparison.OrdinalIgnoreCase))
                ?? famMgr.Types.Cast<FamilyType>()
                    .FirstOrDefault(t => t.Name.Equals(LateralUnifiedTypeName, StringComparison.OrdinalIgnoreCase))
                ?? famMgr.Types.Cast<FamilyType>().FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name));

            if (restoreType != null)
                famMgr.CurrentType = restoreType;

            doc.Regenerate();

            // 3.3b Duplicar símbolos OverTop y símbolo compartido de corte superior VoidTop
            var latSymL2 = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, latInfo.JunctionProfileSymbol, latOverTopBase, "AVP-Perfil Manitoba OverTop L2", pThicknessL2, null);
            var latSymR2 = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, latInfo.JunctionProfileSymbol, latOverTopBase, "AVP-Perfil Manitoba OverTop R2", pThicknessR2, null);
            var latSymOvDer = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, latInfo.JunctionProfileSymbol, latOverTopBase, "AVP-Perfil Manitoba OverTop OvDer", pThickOvDer, null);
            var latSymOvIzq = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, latInfo.JunctionProfileSymbol, latOverTopBase, "AVP-Perfil Manitoba OverTop OvIzq", pThickOvIzq, null);

            var centSymL2 = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, centInfo.JunctionProfileSymbol, centOverTopBase, "AVP-Perfil Manitoba Central OverTop L2", pThicknessL2, null);
            var centSymR2 = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, centInfo.JunctionProfileSymbol, centOverTopBase, "AVP-Perfil Manitoba Central OverTop R2", pThicknessR2, null);
            var centSymOvDer = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, centInfo.JunctionProfileSymbol, centOverTopBase, "AVP-Perfil Manitoba Central OverTop OvDer", pThickOvDer, null);
            var centSymOvIzq = BarreraMsrSkewedLateralUnifier.GetOrCreateManitobaOverTopSymbol(doc, famMgr, centInfo.JunctionProfileSymbol, centOverTopBase, "AVP-Perfil Manitoba Central OverTop OvIzq", pThickOvIzq, null);

            var symCutShared = SoporteBarandaUnifier.GetOrCreateTopCutProfileSymbol(
                doc, famMgr, topCutBaseSymbol, "AVP-Perfil Corte Top Tramo2",
                pCutUFront, pCutUBack, pHCutBack, pHCutFront);
            doc.Regenerate();

            // Leer Length y JunOv actuales tras activar tipo
            currentLengthFeet = famMgr.CurrentType?.AsDouble(pLength) ?? currentLengthFeet;
            double currentJunOvFeet = famMgr.CurrentType?.AsDouble(pJunOv) ?? UnitConverter.MetersToFeet(0.020);
            if (currentJunOvFeet <= 1e-4) currentJunOvFeet = UnitConverter.MetersToFeet(0.020);

            double xTramo2End = currentLengthFeet + defaultL2Feet;
            double xTramo2DerStart = currentLengthFeet - currentJunOvFeet;
            double xTramo2DerVoidBack = xTramo2DerStart - UnitConverter.MetersToFeet(VoidBackMarginMeters);

            double xTramo2LeftEnd = -defaultL2Feet;
            double xTramo2IzqEnd = currentJunOvFeet;
            double xTramo2IzqVoidBack = xTramo2IzqEnd + UnitConverter.MetersToFeet(VoidBackMarginMeters);

            // 3.4 Planos de referencia y cotas paramétricas en ambos lados + planos Y para VoidTop
            ReferencePlane CreateRefPlaneX(string name, double xFeet)
            {
                var rp = doc.FamilyCreate.NewReferencePlane(
                    new XYZ(xFeet, 2.5, 0.0),
                    new XYZ(xFeet, -2.5, 0.0),
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                trackedIds.Add(rp.Id);
                return rp;
            }

            ReferencePlane CreateRefPlaneY(string name, double yFeet)
            {
                var rp = doc.FamilyCreate.NewReferencePlane(
                    new XYZ(currentLengthFeet + 2.5, yFeet, 0.0),
                    new XYZ(-2.5, yFeet, 0.0),
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                trackedIds.Add(rp.Id);
                return rp;
            }

            var rpTramo2End = CreateRefPlaneX(Tramo2PlaneName, xTramo2End);
            var rpDerStart = CreateRefPlaneX(Tramo2DerStartPlaneName, xTramo2DerStart);
            var rpDerVoidBack = CreateRefPlaneX(Tramo2DerVoidBackPlaneName, xTramo2DerVoidBack);

            var rpTramo2LeftEnd = CreateRefPlaneX(Tramo2LeftPlaneName, xTramo2LeftEnd);
            var rpIzqEnd = CreateRefPlaneX(Tramo2IzqEndPlaneName, xTramo2IzqEnd);
            var rpIzqVoidBack = CreateRefPlaneX(Tramo2IzqVoidBackPlaneName, xTramo2IzqVoidBack);

            var rpVoidPosY = CreateRefPlaneY(VoidTopPosYPlaneName, voidHalfYFeet);
            var rpVoidNegY = CreateRefPlaneY(VoidTopNegYPlaneName, -voidHalfYFeet);

            doc.Regenerate();

            Dimension CreateDimBetween(ReferencePlane rpA, double xA, ReferencePlane rpB, double xB, double yDim, FamilyParameter? labelParam, bool lockDim)
            {
                var refs = new ReferenceArray();
                refs.Append(rpA.GetReference());
                refs.Append(rpB.GetReference());
                var d = doc.FamilyCreate.NewLinearDimension(
                    planView,
                    Line.CreateBound(new XYZ(xA, yDim, 0.0), new XYZ(xB, yDim, 0.0)),
                    refs);
                if (labelParam != null) d.FamilyLabel = labelParam;
                if (lockDim) d.IsLocked = true;
                trackedIds.Add(d.Id);
                return d;
            }

            Dimension CreateDimBetweenY(ReferencePlane rpA, double yA, ReferencePlane rpB, double yB, double xDim, FamilyParameter? labelParam)
            {
                var refs = new ReferenceArray();
                refs.Append(rpA.GetReference());
                refs.Append(rpB.GetReference());
                var d = doc.FamilyCreate.NewLinearDimension(
                    planView,
                    Line.CreateBound(new XYZ(xDim, yA, 0.0), new XYZ(xDim, yB, 0.0)),
                    refs);
                if (labelParam != null) d.FamilyLabel = labelParam;
                trackedIds.Add(d.Id);
                return d;
            }

            CreateDimBetween(rpLengthEnd, currentLengthFeet, rpTramo2End, xTramo2End, 1.8, pL2, false);
            CreateDimBetween(rpDerStart, xTramo2DerStart, rpLengthEnd, currentLengthFeet, 2.2, pJunOv, false);
            CreateDimBetween(rpDerVoidBack, xTramo2DerVoidBack, rpDerStart, xTramo2DerStart, 2.5, null, true);

            CreateDimBetween(rpTramo2LeftEnd, xTramo2LeftEnd, rpOriginX, 0.0, 1.8, pL2, false);
            CreateDimBetween(rpOriginX, 0.0, rpIzqEnd, xTramo2IzqEnd, 2.2, pJunOv, false);
            CreateDimBetween(rpIzqEnd, xTramo2IzqEnd, rpIzqVoidBack, xTramo2IzqVoidBack, 2.5, null, true);

            CreateDimBetweenY(rpVoidNegY, -voidHalfYFeet, rpOriginY, 0.0, -0.8, pVoidHalfY);
            CreateDimBetweenY(rpOriginY, 0.0, rpVoidPosY, voidHalfYFeet, -0.8, pVoidHalfY);

            // 3.5 Crear los 4 SweptBlend del Tramo 2 (con margen JunOv en junta para unión Comb+Comb sin conflictos)
            var sketchPlane = planView.SketchPlane
                ?? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));

            Line pathGeomRight = Line.CreateBound(new XYZ(xTramo2DerStart, 0.0, 0.0), new XYZ(xTramo2End, 0.0, 0.0));
            Line pathGeomLeft = Line.CreateBound(new XYZ(xTramo2LeftEnd, 0.0, 0.0), new XYZ(xTramo2IzqEnd, 0.0, 0.0));

            ModelCurve? sharedRefLineRight = null;
            ModelCurve? sharedRefLineLeft = null;
            if (strategy == "ReferenceLine")
            {
                ModelCurve CreateLockedRefLine(Line lineGeom, ReferencePlane rpStart, ReferencePlane rpEnd, string sideTag)
                {
                    var mc = doc.FamilyCreate.NewModelCurve(lineGeom, sketchPlane);
                    mc.ChangeToReferenceLine();
                    doc.Regenerate();

                    var lineRef = mc.GeometryCurve.Reference
                        ?? throw new InvalidOperationException($"Referencia nula en ReferenceLine ({sideTag}).");
                    var ep0 = mc.GeometryCurve.GetEndPointReference(0)
                        ?? throw new InvalidOperationException($"Referencia nula en extremo 0 de ReferenceLine ({sideTag}).");
                    var ep1 = mc.GeometryCurve.GetEndPointReference(1)
                        ?? throw new InvalidOperationException($"Referencia nula en extremo 1 de ReferenceLine ({sideTag}).");

                    doc.FamilyCreate.NewAlignment(planView, rpOriginY.GetReference(), lineRef);
                    doc.FamilyCreate.NewAlignment(planView, rpStart.GetReference(), ep0);
                    doc.FamilyCreate.NewAlignment(planView, rpEnd.GetReference(), ep1);
                    doc.Regenerate();
                    return mc;
                }

                sharedRefLineRight = CreateLockedRefLine(pathGeomRight, rpDerStart, rpTramo2End, "Der");
                sharedRefLineLeft = CreateLockedRefLine(pathGeomLeft, rpTramo2LeftEnd, rpIzqEnd, "Izq");
                createdIds.Add(sharedRefLineRight.Id);
                createdIds.Add(sharedRefLineLeft.Id);
            }

            SweptBlend CreateTramo2SweptBlend(
                LargeSweptBlendInfo info,
                Line pathGeom,
                ModelCurve? refLine,
                FamilySymbol sym1,
                FamilySymbol sym2,
                FamilyParameter visParam,
                FamilyParameter profile1OffsetYParam,
                FamilyParameter profile2OffsetYParam)
            {
                var prof1 = doc.Application.Create.NewFamilySymbolProfile(sym1);
                var prof2 = doc.Application.Create.NewFamilySymbolProfile(sym2);
                prof1.IsFlipped = info.JunctionFlipped;
                prof2.IsFlipped = info.JunctionFlipped;
                prof1.Angle = info.JunctionAngleRad;
                prof2.Angle = info.JunctionAngleRad;
                prof1.XOffset = info.JunctionOffsetXFeet;
                prof2.XOffset = info.JunctionOffsetXFeet;

                SweptBlend sbNew = strategy == "ReferenceLine"
                    ? doc.FamilyCreate.NewSweptBlend(true, refLine!.GeometryCurve.Reference, prof1, prof2)
                    : doc.FamilyCreate.NewSweptBlend(true, pathGeom, sketchPlane, prof1, prof2);

                var visP = sbNew.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                if (visP != null && famMgr.CanElementParameterBeAssociated(visP))
                    famMgr.AssociateElementParameterToFamilyParameter(visP, visParam);

                CopyMaterialSetting(famMgr, info.Form, sbNew, pMaterial);

                var p1Y = sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y);
                if (p1Y != null && famMgr.CanElementParameterBeAssociated(p1Y))
                    famMgr.AssociateElementParameterToFamilyParameter(p1Y, profile1OffsetYParam);

                var p2Y = sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y);
                if (p2Y != null && famMgr.CanElementParameterBeAssociated(p2Y))
                    famMgr.AssociateElementParameterToFamilyParameter(p2Y, profile2OffsetYParam);

                return sbNew;
            }

            var sbLatSmallRight = CreateTramo2SweptBlend(latInfo, pathGeomRight, sharedRefLineRight, latSymOvDer, latSymR2, pVisLatDer, pLatOvDerY, pLatEndY);
            var sbCentSmallRight = CreateTramo2SweptBlend(centInfo, pathGeomRight, sharedRefLineRight, centSymOvDer, centSymR2, pVisCentDer, pCentOvDerY, pCentEndY);
            var sbLatSmallLeft = CreateTramo2SweptBlend(latInfo, pathGeomLeft, sharedRefLineLeft, latSymL2, latSymOvIzq, pVisLatIzq, pLatLeftEndY, pLatOvIzqY);
            var sbCentSmallLeft = CreateTramo2SweptBlend(centInfo, pathGeomLeft, sharedRefLineLeft, centSymL2, centSymOvIzq, pVisCentIzq, pCentLeftEndY, pCentOvIzqY);

            sbLatSmallRightId = sbLatSmallRight.Id;
            sbCentSmallRightId = sbCentSmallRight.Id;
            sbLatSmallLeftId = sbLatSmallLeft.Id;
            sbCentSmallLeftId = sbCentSmallLeft.Id;
            createdIds.Add(sbLatSmallRightId);
            createdIds.Add(sbCentSmallRightId);
            createdIds.Add(sbLatSmallLeftId);
            createdIds.Add(sbCentSmallLeftId);

            doc.Regenerate();

            // 3.6 Verificar orientación 3D y alinear tapas extremas si aplica SketchPathCapFaces
            double heightFeet = famMgr.get_Parameter("Height") is { } pH
                ? (famMgr.CurrentType?.AsDouble(pH) ?? UnitConverter.MetersToFeet(1.25))
                : UnitConverter.MetersToFeet(1.25);
            double thickL2Feet = famMgr.CurrentType?.AsDouble(pThicknessL2) ?? defaultThick2Feet;
            double thickR2Feet = famMgr.CurrentType?.AsDouble(pThicknessR2) ?? defaultThick2Feet;

            EnsureMatchingProfileOrientation(doc, famMgr, sbLatLargeOrig, sbLatSmallRight, LateralUnifiedTypeName, currentLengthFeet, heightFeet + thickL2Feet, latOverhangFeet, pTramo2Izq, 0);
            EnsureMatchingProfileOrientation(doc, famMgr, sbCentLargeOrig, sbCentSmallRight, CentralUnifiedTypeName, currentLengthFeet, heightFeet + thickL2Feet, centOverhangFeet, pTramo2Izq, 0);
            EnsureMatchingProfileOrientation(doc, famMgr, sbLatLargeOrig, sbLatSmallLeft, LateralUnifiedTypeName, 0.0, heightFeet + thickR2Feet, latOverhangFeet, pTramo2Izq, 1);
            EnsureMatchingProfileOrientation(doc, famMgr, sbCentLargeOrig, sbCentSmallLeft, CentralUnifiedTypeName, 0.0, heightFeet + thickR2Feet, centOverhangFeet, pTramo2Izq, 1);

            if (strategy == "SketchPathCapFaces")
            {
                AlignSweptBlendEndCapsToPlanes(doc, planView, sbLatSmallRight, rpDerStart, rpTramo2End, xTramo2DerStart, xTramo2End);
                AlignSweptBlendEndCapsToPlanes(doc, planView, sbCentSmallRight, rpDerStart, rpTramo2End, xTramo2DerStart, xTramo2End);
                AlignSweptBlendEndCapsToPlanes(doc, planView, sbLatSmallLeft, rpTramo2LeftEnd, rpIzqEnd, xTramo2LeftEnd, xTramo2IzqEnd);
                AlignSweptBlendEndCapsToPlanes(doc, planView, sbCentSmallLeft, rpTramo2LeftEnd, rpIzqEnd, xTramo2LeftEnd, xTramo2IzqEnd);
                doc.Regenerate();
            }

            // 3.7 Duplicar ensamblajes Tramo 1 + zapata lateral para que Der e Izq tengan combinaciones independientes y exclusivas
            SetVisibilityAssociation(famMgr, sbLatLargeOrig, pVisLatDer);
            SetVisibilityAssociation(famMgr, sbZapataLatOrig, pVisLatDer);
            SetVisibilityAssociation(famMgr, sbCentLargeOrig, pVisCentDer);

            var sbLatLargeLeft = CloneFormWithAssociations(doc, famMgr, sbLatLargeOrig, pVisLatIzq, pMaterial);
            var sbZapataLatLeft = CloneFormWithAssociations(doc, famMgr, sbZapataLatOrig, pVisLatIzq, pMaterial);
            var sbCentLargeLeft = CloneFormWithAssociations(doc, famMgr, sbCentLargeOrig, pVisCentIzq, pMaterial);
            createdIds.Add(sbLatLargeLeft.Id);
            createdIds.Add(sbZapataLatLeft.Id);
            createdIds.Add(sbCentLargeLeft.Id);

            // Clonar vacíos maestros por ensamblaje (conservando voidOrig exclusivamente para Zapata Central)
            var voidLatDer = CloneExtrusion(doc, voidOrig);
            var voidLatIzq = CloneExtrusion(doc, voidOrig);
            var voidCentDer = CloneExtrusion(doc, voidOrig);
            var voidCentIzq = CloneExtrusion(doc, voidOrig);
            createdIds.Add(voidLatDer.Id);
            createdIds.Add(voidLatIzq.Id);
            createdIds.Add(voidCentDer.Id);
            createdIds.Add(voidCentIzq.Id);

            // Vacíos locales de corte en junta para los 4 Tramo 2
            var voidSmallLatDer = CreateJunctionCutVoid(doc, planView, xTramo2DerVoidBack, currentLengthFeet, rpDerVoidBack, rpSkewLen);
            var voidSmallCentDer = CreateJunctionCutVoid(doc, planView, xTramo2DerVoidBack, currentLengthFeet, rpDerVoidBack, rpSkewLen);
            var voidSmallLatIzq = CreateJunctionCutVoid(doc, planView, 0.0, xTramo2IzqVoidBack, rpSkew0, rpIzqVoidBack);
            var voidSmallCentIzq = CreateJunctionCutVoid(doc, planView, 0.0, xTramo2IzqVoidBack, rpSkew0, rpIzqVoidBack);
            createdIds.Add(voidSmallLatDer.Id);
            createdIds.Add(voidSmallCentDer.Id);
            createdIds.Add(voidSmallLatIzq.Id);
            createdIds.Add(voidSmallCentIzq.Id);

            // Sonda rápida de orientación +U / +V del perfil de corte superior sobre ReferenceLine en Y
            bool negToPosMapsUAlongPlusX = true;
            double cutProfAngle = 0.0;
            XYZ pRightNeg = new XYZ(currentLengthFeet, -voidHalfYFeet, 0.0);
            XYZ pRightPos = new XYZ(currentLengthFeet, voidHalfYFeet, 0.0);
            XYZ pLeftNeg = new XYZ(0.0, -voidHalfYFeet, 0.0);
            XYZ pLeftPos = new XYZ(0.0, voidHalfYFeet, 0.0);
            using (var stProbe = new SubTransaction(doc))
            {
                stProbe.Start();
                var mcProbe = doc.FamilyCreate.NewModelCurve(Line.CreateBound(pRightNeg, pRightPos), sketchPlane);
                mcProbe.ChangeToReferenceLine();
                doc.Regenerate();
                var p1 = doc.Application.Create.NewFamilySymbolProfile(symCutShared);
                var p2 = doc.Application.Create.NewFamilySymbolProfile(symCutShared);
                var sbProbe = doc.FamilyCreate.NewSweptBlend(true, mcProbe.GeometryCurve.Reference, p1, p2);
                sbProbe.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y)?.Set(UnitConverter.MetersToFeet(1.0));
                sbProbe.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y)?.Set(UnitConverter.MetersToFeet(1.0));
                doc.Regenerate();

                Solid? probeSolid = sbProbe.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = true })?
                    .OfType<Solid>().FirstOrDefault(s => s.Volume > 1e-6);
                if (probeSolid != null)
                {
                    XYZ cen = probeSolid.ComputeCentroid();
                    if (cen.Z < 0.0) cutProfAngle = Math.PI;
                    bool rawPlusUIsPlusX = cen.X >= currentLengthFeet;
                    negToPosMapsUAlongPlusX = (cutProfAngle == 0.0) ? rawPlusUIsPlusX : !rawPlusUIsPlusX;
                    RevitExternalEventHandler.LogTrace(
                        $"UnifyBarreraMsr TopCutProbe(RefLine): cenZ={UnitConverter.FeetToMeters(cen.Z):F3}m, " +
                        $"cenX={UnitConverter.FeetToMeters(cen.X):F3}m, negToPosU=+X:{negToPosMapsUAlongPlusX}, angle={cutProfAngle:F2}");
                }
                stProbe.RollBack();
            }

            SweptBlend CreateAndAlignTopCutVoid(
                string sideTag,
                ReferencePlane rpJuncX,
                XYZ ptNeg,
                XYZ ptPos,
                bool wantPlusUAlongPlusX,
                FamilyParameter pZJunc)
            {
                bool useNegToPos = (wantPlusUAlongPlusX == negToPosMapsUAlongPlusX);
                XYZ pStart = useNegToPos ? ptNeg : ptPos;
                XYZ pEnd = useNegToPos ? ptPos : ptNeg;
                ReferencePlane rpEnd0Y = useNegToPos ? rpVoidNegY : rpVoidPosY;
                ReferencePlane rpEnd1Y = useNegToPos ? rpVoidPosY : rpVoidNegY;

                var mcPath = doc.FamilyCreate.NewModelCurve(Line.CreateBound(pStart, pEnd), sketchPlane);
                mcPath.ChangeToReferenceLine();
                trackedIds.Add(mcPath.Id);
                doc.Regenerate();

                var pathRef = mcPath.GeometryCurve.Reference
                    ?? throw new InvalidOperationException($"Referencia nula en ReferenceLine VoidTop ({sideTag}).");
                var ep0Ref = mcPath.GeometryCurve.GetEndPointReference(0)
                    ?? throw new InvalidOperationException($"Referencia extremo 0 nula en ReferenceLine VoidTop ({sideTag}).");
                var ep1Ref = mcPath.GeometryCurve.GetEndPointReference(1)
                    ?? throw new InvalidOperationException($"Referencia extremo 1 nula en ReferenceLine VoidTop ({sideTag}).");

                doc.FamilyCreate.NewAlignment(planView, rpJuncX.GetReference(), pathRef);
                doc.FamilyCreate.NewAlignment(planView, rpEnd0Y.GetReference(), ep0Ref);
                doc.FamilyCreate.NewAlignment(planView, rpEnd1Y.GetReference(), ep1Ref);
                doc.Regenerate();

                var prof1 = doc.Application.Create.NewFamilySymbolProfile(symCutShared);
                var prof2 = doc.Application.Create.NewFamilySymbolProfile(symCutShared);
                prof1.Angle = cutProfAngle;
                prof2.Angle = cutProfAngle;
                var sbVoid = doc.FamilyCreate.NewSweptBlend(false, pathRef, prof1, prof2);

                var off1Y = sbVoid.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y)
                    ?? throw new InvalidOperationException("El Void SweptBlend VoidTop no tiene PROFILE1_OFFSET_Y.");
                var off2Y = sbVoid.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y)
                    ?? throw new InvalidOperationException("El Void SweptBlend VoidTop no tiene PROFILE2_OFFSET_Y.");
                famMgr.AssociateElementParameterToFamilyParameter(off1Y, pZJunc);
                famMgr.AssociateElementParameterToFamilyParameter(off2Y, pZJunc);
                trackedIds.Add(sbVoid.Id);
                return sbVoid;
            }

            var voidTopLatDer = CreateAndAlignTopCutVoid("TopLatDer", rpSkewLen, pRightNeg, pRightPos, true, pZJuncVoidLatDer);
            var voidTopCentDer = CreateAndAlignTopCutVoid("TopCentDer", rpSkewLen, pRightNeg, pRightPos, true, pZJuncVoidCentDer);
            var voidTopLatIzq = CreateAndAlignTopCutVoid("TopLatIzq", rpSkew0, pLeftNeg, pLeftPos, false, pZJuncVoidLatIzq);
            var voidTopCentIzq = CreateAndAlignTopCutVoid("TopCentIzq", rpSkew0, pLeftNeg, pLeftPos, false, pZJuncVoidCentIzq);

            doc.Regenerate();

            // Separar cualquier corte automático cruzado generado por Revit antes de ensamblar los 4 Comb+Comb
            var allVoidAndSolidIds = new ElementId[]
            {
                sbZapataCent.Id, sbZapataLatOrig.Id, sbZapataLatLeft.Id,
                sbLatLargeOrig.Id, sbLatLargeLeft.Id, sbCentLargeOrig.Id, sbCentLargeLeft.Id,
                sbLatSmallRightId, sbLatSmallLeftId, sbCentSmallRightId, sbCentSmallLeftId,
                voidOrig.Id, voidLatDer.Id, voidLatIzq.Id, voidCentDer.Id, voidCentIzq.Id,
                voidSmallLatDer.Id, voidSmallCentDer.Id, voidSmallLatIzq.Id, voidSmallCentIzq.Id,
                voidTopLatDer.Id, voidTopCentDer.Id, voidTopLatIzq.Id, voidTopCentIzq.Id
            };
            SeparateNonCanonicalCombinations(doc, sbZapataCent.Id, voidOrig.Id);
            foreach (ElementId eid in allVoidAndSolidIds)
            {
                if (eid == sbZapataCent.Id || eid == voidOrig.Id) continue;
                if (doc.GetElement(eid) is CombinableElement ce && ce.Combinations != null && !ce.Combinations.IsEmpty)
                {
                    var combsToSep = ce.Combinations.Cast<GeomCombination>().ToList();
                    foreach (var gc in combsToSep)
                    {
                        try { doc.SeparateElements(gc.AllMembers); } catch { }
                    }
                }
            }
            doc.Regenerate();

            // 3.8 Uniones monolíticas vía Comb + Comb (sin línea de junta en cara inclinada, VoidTop gobierna corona con Gap V2)
            combZapataCentId = EnsureSingleCombination(doc, sbZapataCent, voidOrig).Id;
            combLatDerId = CombineMonolithicAssembly(doc, voidLatDer, sbLatLargeOrig, sbZapataLatOrig, sbLatSmallRight, voidSmallLatDer, voidTopLatDer).Id;
            combLatIzqId = CombineMonolithicAssembly(doc, voidLatIzq, sbLatLargeLeft, sbZapataLatLeft, sbLatSmallLeft, voidSmallLatIzq, voidTopLatIzq).Id;
            combCentDerId = CombineMonolithicAssembly(doc, voidCentDer, sbCentLargeOrig, null, sbCentSmallRight, voidSmallCentDer, voidTopCentDer).Id;
            combCentIzqId = CombineMonolithicAssembly(doc, voidCentIzq, sbCentLargeLeft, null, sbCentSmallLeft, voidSmallCentIzq, voidTopCentIzq).Id;

            createdIds.Add(combLatDerId);
            createdIds.Add(combLatIzqId);
            createdIds.Add(combCentDerId);
            createdIds.Add(combCentIzqId);

            if (trans.Commit() != TransactionStatus.Committed)
                throw new InvalidOperationException("La transacción principal de creación no se confirmó.");
        }

        // 4. Auto-verificación estricta de flexión (Commit real por escenario + StrictFlexFailuresPreprocessor: 0 errores y 0 warnings)
        string flexSummary = RunFullFlexVerification(
            doc, famMgr,
            combLatDerId, combLatIzqId,
            combCentDerId, combCentIzqId,
            combZapataCentId,
            sbLatSmallRightId, sbLatSmallLeftId,
            sbCentSmallRightId, sbCentSmallLeftId,
            pLength, pL2, pGapV, pGapV2, pThicknessL, pThicknessR, pThicknessL2, pThicknessR2, pTramo2Izq);

        return $"Familia 'Barrera sobre msr.rfa' unificada monolíticamente ({strategy}): " +
               $"2 tipos conservados ('{LateralUnifiedTypeName}', '{CentralUnifiedTypeName}'), " +
               $"2 tipos m=525mm eliminados, 4 ensamblajes monolíticos sin línea de junta " +
               $"[LatDer={combLatDerId.Value}, LatIzq={combLatIzqId.Value}, CentDer={combCentDerId.Value}, CentIzq={combCentIzqId.Value}] " +
               $"y Zapata central={combZapataCentId.Value}. " +
               $"Validación estricta 3D (Commit, 0 warnings/errors): {flexSummary}";
    }

    private static FamilyParameter GetOrCreateParam(
        FamilyManager famMgr,
        string name,
        ForgeTypeId groupTypeId,
        ForgeTypeId specTypeId,
        bool isInstance)
    {
        var p = famMgr.get_Parameter(name)
            ?? famMgr.AddParameter(name, groupTypeId, specTypeId, isInstance);
        if (!string.IsNullOrEmpty(p.Formula))
            famMgr.SetFormula(p, null);
        return p;
    }

    private static (ReferencePlane rpSkew0, ReferencePlane rpSkewLen) ResolveSkewPlanes(
        Document doc,
        List<ReferencePlane> allRefPlanes,
        ReferencePlane rpOriginX,
        ReferencePlane rpLengthEnd,
        double currentLengthFeet)
    {
        ReferencePlane? skew0 = null;
        ReferencePlane? skewLen = null;

        foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            string? lbl = null;
            try { lbl = d.FamilyLabel?.Definition?.Name; } catch { }
            if (!string.Equals(lbl, "Skew Angle", StringComparison.OrdinalIgnoreCase) || d.References == null)
                continue;

            var planes = new List<ReferencePlane>();
            foreach (Reference r in d.References)
            {
                if (doc.GetElement(r.ElementId) is ReferencePlane rp)
                    planes.Add(rp);
            }

            foreach (var rp in planes)
            {
                if (rp.Id == rpOriginX.Id || rp.Id == rpLengthEnd.Id) continue;
                double midX = (rp.BubbleEnd.X + rp.FreeEnd.X) * 0.5;
                if (Math.Abs(midX) < 1e-3 && skew0 == null) skew0 = rp;
                else if (Math.Abs(midX - currentLengthFeet) < 1e-3 && skewLen == null) skewLen = rp;
            }
        }

        skew0 ??= allRefPlanes.FirstOrDefault(r =>
            r.Id != rpOriginX.Id && Math.Abs(r.BubbleEnd.X) < 1e-3 && Math.Abs(r.FreeEnd.X) < 1e-3) ?? rpOriginX;
        skewLen ??= allRefPlanes.FirstOrDefault(r =>
            r.Id != rpLengthEnd.Id && Math.Abs(r.BubbleEnd.X - currentLengthFeet) < 1e-3 && Math.Abs(r.FreeEnd.X - currentLengthFeet) < 1e-3) ?? rpLengthEnd;

        return (skew0, skewLen);
    }

    private static void SeparateNonCanonicalCombinations(Document doc, ElementId zapataCentId, ElementId voidOrigId)
    {
        for (int pass = 0; pass < 4; pass++)
        {
            var allCombs = new FilteredElementCollector(doc)
                .OfClass(typeof(GeomCombination))
                .Cast<GeomCombination>()
                .ToList();

            var toDissolve = allCombs.Where(gc =>
            {
                var ids = gc.AllMembers.Cast<Element>().Select(m => m.Id).ToHashSet();
                return !(ids.Count == 2 && ids.Contains(zapataCentId) && ids.Contains(voidOrigId));
            }).ToList();

            if (toDissolve.Count == 0)
                break;

            bool dissolvedAny = false;
            foreach (var gc in toDissolve)
            {
                if (doc.GetElement(gc.Id) == null) continue;
                var arr = new CombinableElementArray();
                foreach (CombinableElement member in gc.AllMembers)
                {
                    if (doc.GetElement(member.Id) != null)
                        arr.Append(member);
                }

                if (arr.Size >= 2)
                {
                    try
                    {
                        doc.SeparateElements(arr);
                        dissolvedAny = true;
                    }
                    catch
                    {
                        // Si era una combinación interna aún anidada, la resolverá la siguiente pasada tras disolver el contenedor externo
                    }
                }
            }

            if (!dissolvedAny)
                break;
        }
    }

    private static void SetVisibilityAssociation(FamilyManager famMgr, Element element, FamilyParameter visParam)
    {
        var vp = element.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
        if (vp != null && famMgr.CanElementParameterBeAssociated(vp) &&
            famMgr.GetAssociatedFamilyParameter(vp)?.Id != visParam.Id)
        {
            famMgr.AssociateElementParameterToFamilyParameter(vp, visParam);
        }
    }

    private static void CopyMaterialSetting(FamilyManager famMgr, Element source, Element target, FamilyParameter? fallbackMaterial)
    {
        var srcMatP = source.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
        var dstMatP = target.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
        if (dstMatP == null) return;

        var srcAssoc = srcMatP != null ? famMgr.GetAssociatedFamilyParameter(srcMatP) : null;
        if (srcAssoc != null && famMgr.CanElementParameterBeAssociated(dstMatP))
        {
            if (famMgr.GetAssociatedFamilyParameter(dstMatP)?.Id != srcAssoc.Id)
                famMgr.AssociateElementParameterToFamilyParameter(dstMatP, srcAssoc);
        }
        else if (srcMatP != null && !dstMatP.IsReadOnly)
        {
            dstMatP.Set(srcMatP.AsElementId());
        }
        else if (fallbackMaterial != null && famMgr.CanElementParameterBeAssociated(dstMatP))
        {
            if (famMgr.GetAssociatedFamilyParameter(dstMatP)?.Id != fallbackMaterial.Id)
                famMgr.AssociateElementParameterToFamilyParameter(dstMatP, fallbackMaterial);
        }
    }

    private static SweptBlend CloneFormWithAssociations(
        Document doc,
        FamilyManager famMgr,
        SweptBlend source,
        FamilyParameter newVisParam,
        FamilyParameter? fallbackMaterial)
    {
        var copied = ElementTransformUtils.CopyElements(doc, new[] { source.Id }, XYZ.Zero);
        var clone = copied.Select(id => doc.GetElement(id) as SweptBlend).FirstOrDefault(s => s != null)
            ?? throw new InvalidOperationException($"No se pudo duplicar SweptBlend {source.Id.Value}.");

        SetVisibilityAssociation(famMgr, clone, newVisParam);
        CopyMaterialSetting(famMgr, source, clone, fallbackMaterial);

        BuiltInParameter[] copyAssocBips =
        {
            BuiltInParameter.PROFILE1_OFFSET_Y,
            BuiltInParameter.PROFILE2_OFFSET_Y,
            BuiltInParameter.PROFILE1_OFFSET_X,
            BuiltInParameter.PROFILE2_OFFSET_X
        };
        foreach (var bip in copyAssocBips)
        {
            var srcP = source.get_Parameter(bip);
            var dstP = clone.get_Parameter(bip);
            if (srcP == null || dstP == null) continue;
            var assoc = famMgr.GetAssociatedFamilyParameter(srcP);
            if (assoc != null && famMgr.CanElementParameterBeAssociated(dstP) &&
                famMgr.GetAssociatedFamilyParameter(dstP)?.Id != assoc.Id)
            {
                famMgr.AssociateElementParameterToFamilyParameter(dstP, assoc);
            }
        }

        return clone;
    }

    private static Extrusion CloneExtrusion(Document doc, Extrusion source)
    {
        var copied = ElementTransformUtils.CopyElements(doc, new[] { source.Id }, XYZ.Zero);
        return copied.Select(id => doc.GetElement(id) as Extrusion).FirstOrDefault(e => e != null)
            ?? throw new InvalidOperationException($"No se pudo duplicar Extrusion {source.Id.Value}.");
    }

    private static Extrusion CreateJunctionCutVoid(
        Document doc,
        ViewPlan planView,
        double xMinFeet,
        double xMaxFeet,
        ReferencePlane rpLeft,
        ReferencePlane rpRight)
    {
        var sketchPlane = planView.SketchPlane
            ?? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
        double zPlane = sketchPlane.GetPlane().Origin.Z;
        double yHalf = UnitConverter.MetersToFeet(1.2);
        var loop = new CurveArray();
        var p0 = new XYZ(xMinFeet, -yHalf, zPlane);
        var p1 = new XYZ(xMaxFeet, -yHalf, zPlane);
        var p2 = new XYZ(xMaxFeet, yHalf, zPlane);
        var p3 = new XYZ(xMinFeet, yHalf, zPlane);
        loop.Append(Line.CreateBound(p0, p1));
        loop.Append(Line.CreateBound(p1, p2));
        loop.Append(Line.CreateBound(p2, p3));
        loop.Append(Line.CreateBound(p3, p0));

        var arr = new CurveArrArray();
        arr.Append(loop);

        var voidExtr = doc.FamilyCreate.NewExtrusion(false, arr, sketchPlane, UnitConverter.MetersToFeet(5.0));
        voidExtr.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM)?.Set(UnitConverter.MetersToFeet(-5.0));
        voidExtr.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM)?.Set(UnitConverter.MetersToFeet(5.0));
        doc.Regenerate();

        double tol = UnitConverter.MetersToFeet(0.005);
        Reference? leftRef = null;
        Reference? rightRef = null;

        // 1. Alinear directamente las líneas verticales del Sketch (en vacíos sin cortar aún, Sketch.GetAllElements() expone referencias válidas)
        if (voidExtr.Sketch != null)
        {
            foreach (ElementId id in voidExtr.Sketch.GetAllElements())
            {
                if (doc.GetElement(id) is not ModelCurve mc || mc.GeometryCurve is not Line line)
                    continue;
                if (Math.Abs(line.Direction.Y) < 0.99)
                    continue;

                double edgeX = line.GetEndPoint(0).X;
                var r = line.Reference ?? new Reference(mc);
                if (Math.Abs(edgeX - xMinFeet) < tol) leftRef ??= r;
                if (Math.Abs(edgeX - xMaxFeet) < tol) rightRef ??= r;
            }
        }

        // 2. Respaldo por caras planas si ya generase sólido de vacío
        if (leftRef == null || rightRef == null)
        {
            var opts = new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = true,
                DetailLevel = ViewDetailLevel.Fine
            };
            var geom = voidExtr.get_Geometry(opts);
            if (geom != null)
            {
                foreach (GeometryObject obj in geom)
                {
                    if (obj is not Solid solid || solid.Volume < 1e-6) continue;
                    foreach (Face f in solid.Faces)
                    {
                        if (f is not PlanarFace pf || pf.Reference == null) continue;
                        if (Math.Abs(pf.FaceNormal.X) < 0.99) continue;

                        var uv = pf.GetBoundingBox();
                        var center = pf.Evaluate((uv.Min + uv.Max) * 0.5);
                        if (Math.Abs(center.X - xMinFeet) < tol) leftRef ??= pf.Reference;
                        if (Math.Abs(center.X - xMaxFeet) < tol) rightRef ??= pf.Reference;
                    }
                }
            }
        }

        if (leftRef == null || rightRef == null)
            throw new InvalidOperationException($"No se localizaron las referencias X del vacío de junta {voidExtr.Id.Value}.");

        doc.FamilyCreate.NewAlignment(planView, rpLeft.GetReference(), leftRef);
        doc.FamilyCreate.NewAlignment(planView, rpRight.GetReference(), rightRef);
        doc.Regenerate();
        return voidExtr;
    }

    private static GeomCombination EnsureSingleCombination(Document doc, CombinableElement a, CombinableElement b)
    {
        if (a.Combinations != null && !a.Combinations.IsEmpty)
        {
            foreach (GeomCombination gc in a.Combinations)
            {
                var ids = gc.AllMembers.Cast<Element>().Select(m => m.Id).ToHashSet();
                if (ids.Contains(b.Id))
                    return gc;
            }
        }

        var arr = new CombinableElementArray();
        arr.Append(a);
        arr.Append(b);
        return doc.CombineElements(arr);
    }

    private static GeomCombination CombineMonolithicAssembly(
        Document doc,
        Extrusion voidLarge,
        SweptBlend sbLarge,
        SweptBlend? sbZapataLat,
        SweptBlend sbSmall,
        Extrusion voidSmall,
        SweptBlend voidTop)
    {
        var largeArr = new CombinableElementArray();
        largeArr.Append(sbLarge);
        if (sbZapataLat != null) largeArr.Append(sbZapataLat);
        largeArr.Append(voidLarge);
        var combLarge = doc.CombineElements(largeArr);

        var smallArr = new CombinableElementArray();
        smallArr.Append(sbSmall);
        smallArr.Append(voidSmall);
        smallArr.Append(voidTop);
        var combSmall = doc.CombineElements(smallArr);

        var joinArr = new CombinableElementArray();
        joinArr.Append(combLarge);
        joinArr.Append(combSmall);
        return doc.CombineElements(joinArr);
    }

    private static ReferencePlane? ResolveLengthEndPlane(
        Document doc,
        List<ReferencePlane> allRefPlanes,
        ReferencePlane rpOriginX,
        double currentLengthFeet)
    {
        var lengthDims = new FilteredElementCollector(doc)
            .OfClass(typeof(Dimension))
            .Cast<Dimension>()
            .Where(d =>
            {
                try { return string.Equals(d.FamilyLabel?.Definition?.Name, "Length", StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            })
            .ToList();

        foreach (var d in lengthDims)
        {
            if (d.References == null) continue;
            foreach (Reference r in d.References)
            {
                if (r.ElementId != rpOriginX.Id && doc.GetElement(r.ElementId) is ReferencePlane rp)
                    return rp;
            }
        }

        // Fallback: plano vertical en X = currentLengthFeet que no participe en cotas de Skew Angle
        var skewRefIds = new HashSet<ElementId>();
        foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            string? lbl = null;
            try { lbl = d.FamilyLabel?.Definition?.Name; } catch { }
            if (string.Equals(lbl, "Skew Angle", StringComparison.OrdinalIgnoreCase) && d.References != null)
            {
                foreach (Reference r in d.References)
                    skewRefIds.Add(r.ElementId);
            }
        }

        return allRefPlanes.FirstOrDefault(r =>
            r.Id != rpOriginX.Id &&
            !skewRefIds.Contains(r.Id) &&
            Math.Abs(r.Normal.X) > 0.99 &&
            Math.Abs(r.BubbleEnd.X - currentLengthFeet) < 1e-3);
    }

    private static LargeSweptBlendInfo AnalyzeLargeSweptBlend(
        Document doc,
        FamilyManager famMgr,
        SweptBlend sb,
        FamilyParameter pGapV,
        double currentLengthFeet)
    {
        // 1. Extraer curva del camino (PathSketch o SelectedPath)
        Curve? pathCurve = null;
        if (sb.PathSketch?.Profile != null)
        {
            foreach (CurveArray ca in sb.PathSketch.Profile)
            {
                foreach (Curve c in ca)
                {
                    if (c.IsBound)
                    {
                        pathCurve = c;
                        break;
                    }
                }
                if (pathCurve != null) break;
            }
        }
        if (pathCurve == null && sb.SelectedPath != null && sb.SelectedPath.IsBound)
        {
            pathCurve = sb.SelectedPath;
        }

        XYZ pStart, pEnd;
        if (pathCurve != null)
        {
            pStart = pathCurve.GetEndPoint(0);
            pEnd = pathCurve.GetEndPoint(1);
        }
        else
        {
            var bb = sb.get_BoundingBox(null)
                ?? throw new InvalidOperationException($"No se pudo obtener path ni BoundingBox del SweptBlend {sb.Id.Value}.");
            pStart = new XYZ(bb.Min.X, 0.0, 0.0);
            pEnd = new XYZ(bb.Max.X, 0.0, 0.0);
        }

        bool pathForward = pEnd.X >= pStart.X;
        double minX = Math.Min(pStart.X, pEnd.X);
        double maxX = Math.Max(pStart.X, pEnd.X);

        // 2. Resolver símbolos de Profile 1 y Profile 2
        FamilySymbol? sym1 = sb.BottomProfileSymbol?.Profile;
        if (sym1 == null)
        {
            var id1 = sb.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId();
            if (id1 != null && id1 != ElementId.InvalidElementId)
                sym1 = doc.GetElement(id1) as FamilySymbol;
        }

        FamilySymbol? sym2 = sb.TopProfileSymbol?.Profile;
        if (sym2 == null)
        {
            var id2 = sb.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE)?.AsElementId();
            if (id2 != null && id2 != ElementId.InvalidElementId)
                sym2 = doc.GetElement(id2) as FamilySymbol;
        }

        FamilySymbol juncSym = (pathForward ? (sym2 ?? sym1) : (sym1 ?? sym2))
            ?? throw new InvalidOperationException($"No se pudo resolver el FamilySymbol de perfil del SweptBlend {sb.Id.Value}.");

        bool juncFlipped = (sb.get_Parameter(pathForward ? BuiltInParameter.PROFILE2_FLIPPED_HOR : BuiltInParameter.PROFILE1_FLIPPED_HOR)?.AsInteger() ?? 0) != 0;
        double juncAngle = sb.get_Parameter(pathForward ? BuiltInParameter.PROFILE2_ANGLE : BuiltInParameter.PROFILE1_ANGLE)?.AsDouble() ?? 0.0;
        double juncOffsetX = sb.get_Parameter(pathForward ? BuiltInParameter.PROFILE2_OFFSET_X : BuiltInParameter.PROFILE1_OFFSET_X)?.AsDouble() ?? 0.0;

        // 3. Verificar asociación de Gap V en Profile 1 y Profile 2
        var p1Y = sb.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y);
        var p2Y = sb.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y);
        bool p1HasGapV = p1Y != null && famMgr.GetAssociatedFamilyParameter(p1Y)?.Id == pGapV.Id;
        bool p2HasGapV = p2Y != null && famMgr.GetAssociatedFamilyParameter(p2Y)?.Id == pGapV.Id;

        bool gapVAtMinX = pathForward ? p1HasGapV : p2HasGapV;
        bool gapVAtMaxX = pathForward ? p2HasGapV : p1HasGapV;

        double overhangTol = UnitConverter.MetersToFeet(0.01);
        bool hasLeftOverhang = minX < -overhangTol;
        bool hasRightOverhang = maxX > currentLengthFeet + overhangTol;

        // 4. Calcular la fórmula exacta de base y de referencia superior (Z_top(Length) - Height) en X = Length
        string ResolveThicknessParamName(FamilySymbol? sym, string fallback)
        {
            if (sym == null) return fallback;
            var tp = sym.LookupParameter("Thickness");
            return (tp != null ? famMgr.GetAssociatedFamilyParameter(tp)?.Definition?.Name : null) ?? fallback;
        }

        string minThickName = ResolveThicknessParamName(pathForward ? sym1 : sym2, "Thickness L");
        string maxThickName = ResolveThicknessParamName(pathForward ? sym2 : sym1, "Thickness R");

        string? juncFormula = null;
        if (gapVAtMinX && gapVAtMaxX)
        {
            juncFormula = "Gap V";
        }
        else if (gapVAtMinX && !gapVAtMaxX)
        {
            if (hasRightOverhang)
            {
                juncFormula = hasLeftOverhang
                    ? "Gap V * Gap / (Length + 2 * Gap)"
                    : "Gap V * Gap / (Length + Gap)";
            }
            else
            {
                juncFormula = null; // Z = 0 exacto en X = Length
            }
        }
        else if (!gapVAtMinX && gapVAtMaxX)
        {
            if (hasRightOverhang)
            {
                juncFormula = hasLeftOverhang
                    ? "Gap V * (Length + Gap) / (Length + 2 * Gap)"
                    : "Gap V * Length / (Length + Gap)";
            }
            else
            {
                juncFormula = "Gap V"; // Z = Gap V exacto en X = Length
            }
        }

        string minTopTerm = gapVAtMinX ? $"Gap V + {minThickName}" : minThickName;
        string maxTopTerm = gapVAtMaxX ? $"Gap V + {maxThickName}" : maxThickName;
        string denom = hasLeftOverhang && hasRightOverhang
            ? "Length + 2 * Gap"
            : "Length + Gap";

        string juncTopRefFormula;
        if (!hasRightOverhang)
        {
            juncTopRefFormula = maxTopTerm;
        }
        else
        {
            if (!gapVAtMinX && !gapVAtMaxX)
            {
                juncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? maxThickName
                    : $"{maxThickName} + ({minThickName} - {maxThickName}) * Gap / ({denom})";
            }
            else if (gapVAtMinX && !gapVAtMaxX)
            {
                juncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? $"{maxThickName} + Gap V * Gap / ({denom})"
                    : $"{maxThickName} + (Gap V + {minThickName} - {maxThickName}) * Gap / ({denom})";
            }
            else if (!gapVAtMinX && gapVAtMaxX)
            {
                juncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? $"{maxThickName} + Gap V * ({(hasLeftOverhang ? "Length + Gap" : "Length")}) / ({denom})"
                    : $"{minThickName} + (Gap V + {maxThickName} - {minThickName}) * ({(hasLeftOverhang ? "Length + Gap" : "Length")}) / ({denom})";
            }
            else
            {
                juncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? $"{maxThickName} + Gap V"
                    : $"Gap V + {maxThickName} + ({minThickName} - {maxThickName}) * Gap / ({denom})";
            }
        }

        string leftJuncTopRefFormula;
        if (!hasLeftOverhang)
        {
            leftJuncTopRefFormula = minTopTerm;
        }
        else
        {
            if (!gapVAtMinX && !gapVAtMaxX)
            {
                leftJuncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? minThickName
                    : $"{minThickName} + ({maxThickName} - {minThickName}) * Gap / ({denom})";
            }
            else if (gapVAtMinX && !gapVAtMaxX)
            {
                leftJuncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? $"{minThickName} + Gap V * ({(hasRightOverhang ? "Length + Gap" : "Length")}) / ({denom})"
                    : $"{minThickName} + Gap V - (Gap V + {minThickName} - {maxThickName}) * Gap / ({denom})";
            }
            else if (!gapVAtMinX && gapVAtMaxX)
            {
                leftJuncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? $"{minThickName} + Gap V * Gap / ({denom})"
                    : $"{minThickName} + (Gap V + {maxThickName} - {minThickName}) * Gap / ({denom})";
            }
            else
            {
                leftJuncTopRefFormula = minThickName.Equals(maxThickName, StringComparison.OrdinalIgnoreCase)
                    ? $"{minThickName} + Gap V"
                    : $"Gap V + {minThickName} + ({maxThickName} - {minThickName}) * Gap / ({denom})";
            }
        }

        return new LargeSweptBlendInfo
        {
            Form = sb,
            PathStart = pStart,
            PathEnd = pEnd,
            JunctionProfileSymbol = juncSym,
            JunctionFlipped = juncFlipped,
            JunctionAngleRad = juncAngle,
            JunctionOffsetXFeet = juncOffsetX,
            GapVAtMinX = gapVAtMinX,
            GapVAtMaxX = gapVAtMaxX,
            HasLeftOverhang = hasLeftOverhang,
            HasRightOverhang = hasRightOverhang,
            MinThicknessParamName = minThickName,
            MaxThicknessParamName = maxThickName,
            JunctionOffsetFormula = juncFormula,
            JunctionTopRefFormula = juncTopRefFormula,
            LeftJunctionTopRefFormula = leftJuncTopRefFormula
        };
    }

    internal static FamilySymbol GetOrCreateTramo2ProfileSymbol(
        Document doc,
        FamilyManager famMgr,
        FamilySymbol sourceSym,
        string targetSymbolName,
        FamilyParameter targetThicknessParam,
        FamilyParameter? targetSlopeParam = null)
    {
        FamilySymbol? sym = sourceSym.Family.GetFamilySymbolIds()
            .Select(id => doc.GetElement(id) as FamilySymbol)
            .FirstOrDefault(s => s != null && s.Name.Equals(targetSymbolName, StringComparison.OrdinalIgnoreCase));

        if (sym == null)
        {
            sym = (FamilySymbol)sourceSym.Duplicate(targetSymbolName);
        }

        if (!sym.IsActive)
            sym.Activate();

        foreach (Parameter srcP in sourceSym.Parameters)
        {
            if (srcP.Definition == null)
                continue;

            Parameter? dstP = sym.get_Parameter(srcP.Definition) ?? sym.LookupParameter(srcP.Definition.Name);
            if (dstP == null || dstP.IsReadOnly)
                continue;

            FamilyParameter? desiredFamParam;
            if (srcP.Definition.Name.Equals("Thickness", StringComparison.OrdinalIgnoreCase))
                desiredFamParam = targetThicknessParam;
            else if (targetSlopeParam != null && srcP.Definition.Name.Equals("Slope", StringComparison.OrdinalIgnoreCase))
                desiredFamParam = targetSlopeParam;
            else
                desiredFamParam = famMgr.GetAssociatedFamilyParameter(srcP);

            if (desiredFamParam == null)
                continue;

            var currentAssoc = famMgr.GetAssociatedFamilyParameter(dstP);
            if (currentAssoc?.Id == desiredFamParam.Id)
                continue;

            if (!famMgr.CanElementParameterBeAssociated(dstP))
            {
                throw new InvalidOperationException(
                    $"No se pudo asociar '{dstP.Definition.Name}' del perfil '{targetSymbolName}' a '{desiredFamParam.Definition.Name}'.");
            }

            famMgr.AssociateElementParameterToFamilyParameter(dstP, desiredFamParam);
        }

        return sym;
    }

    private static void EnsureMatchingProfileOrientation(
        Document doc,
        FamilyManager famMgr,
        SweptBlend sbLarge,
        SweptBlend sbSmall,
        string typeName,
        double junctionXFeet,
        double expectedSmallTotalHeightFeet,
        double expectedTopOverhangFeet,
        FamilyParameter pTramo2Izq,
        int targetIzqValue)
    {
        var origType = famMgr.CurrentType;
        var targetType = famMgr.Types.Cast<FamilyType>()
            .FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
        if (targetType != null && famMgr.CurrentType?.Name != targetType.Name)
        {
            famMgr.CurrentType = targetType;
        }
        int? origIzqVal = famMgr.CurrentType?.AsInteger(pTramo2Izq);
        famMgr.Set(pTramo2Izq, targetIzqValue);
        doc.Regenerate();

        double sliceTol = UnitConverter.MetersToFeet(0.015);
        var largeSlice = MeasureSolidSliceAtX(sbLarge, junctionXFeet, sliceTol);
        if (largeSlice.FoundSlice)
        {
            double expectedSmallMaxZ = largeSlice.SliceMaxZ + expectedTopOverhangFeet;
            double expectedSmallMinZ = largeSlice.SliceMaxZ - expectedSmallTotalHeightFeet;

            double bestErr = double.MaxValue;
            double bestAngleRad = sbSmall.get_Parameter(BuiltInParameter.PROFILE1_ANGLE)?.AsDouble() ?? 0.0;
            int bestFlip = sbSmall.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR)?.AsInteger() ?? 0;

            var curSlice = MeasureSolidSliceAtX(sbSmall, junctionXFeet, sliceTol);
            double EvalErr(SolidSliceMetrics s) =>
                !s.FoundSlice
                    ? double.MaxValue
                    : Math.Abs(s.SliceMaxZ - expectedSmallMaxZ) +
                      Math.Abs(s.SliceMinZ - expectedSmallMinZ) +
                      Math.Abs(s.SliceTopAvgY - largeSlice.SliceTopAvgY);

            bestErr = EvalErr(curSlice);

            if (bestErr > UnitConverter.MetersToFeet(0.015))
            {
                double baseAngle = bestAngleRad;
                double[] angleCandidates =
                {
                    baseAngle,
                    baseAngle + Math.PI * 0.5,
                    baseAngle - Math.PI * 0.5,
                    baseAngle + Math.PI
                };
                int[] flipCandidates = { bestFlip, bestFlip == 0 ? 1 : 0 };

                var a1 = sbSmall.get_Parameter(BuiltInParameter.PROFILE1_ANGLE);
                var a2 = sbSmall.get_Parameter(BuiltInParameter.PROFILE2_ANGLE);
                var f1 = sbSmall.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR);
                var f2 = sbSmall.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR);

                foreach (double ang in angleCandidates)
                {
                    foreach (int flp in flipCandidates)
                    {
                        if (a1 != null && !a1.IsReadOnly) a1.Set(ang);
                        if (a2 != null && !a2.IsReadOnly) a2.Set(ang);
                        if (f1 != null && !f1.IsReadOnly) f1.Set(flp);
                        if (f2 != null && !f2.IsReadOnly) f2.Set(flp);
                        doc.Regenerate();

                        var testSlice = MeasureSolidSliceAtX(sbSmall, junctionXFeet, sliceTol);
                        double err = EvalErr(testSlice);
                        if (err < bestErr)
                        {
                            bestErr = err;
                            bestAngleRad = ang;
                            bestFlip = flp;
                        }
                    }
                }

                if (a1 != null && !a1.IsReadOnly) a1.Set(bestAngleRad);
                if (a2 != null && !a2.IsReadOnly) a2.Set(bestAngleRad);
                if (f1 != null && !f1.IsReadOnly) f1.Set(bestFlip);
                if (f2 != null && !f2.IsReadOnly) f2.Set(bestFlip);
                doc.Regenerate();

                RevitExternalEventHandler.LogTrace(
                    $"UnifyBarreraMsr ({typeName}, izq={targetIzqValue}): orientación ajustada -> Angle={UnitConverter.RadiansToDegrees(bestAngleRad):F1}°, Flip={bestFlip}, err={UnitConverter.FeetToMeters(bestErr) * 1000:F2}mm.");
            }
        }

        if (origIzqVal.HasValue)
            famMgr.Set(pTramo2Izq, origIzqVal.Value);
        if (origType != null && famMgr.CurrentType?.Name != origType.Name)
        {
            famMgr.CurrentType = origType;
        }
        doc.Regenerate();
    }

    internal static void AlignSweptBlendEndCapsToPlanes(
        Document doc,
        ViewPlan planView,
        SweptBlend sb,
        ReferencePlane rpStart,
        ReferencePlane rpEnd,
        double xStartFeet,
        double xEndFeet)
    {
        var opts = new Options
        {
            ComputeReferences = true,
            IncludeNonVisibleObjects = true,
            DetailLevel = ViewDetailLevel.Fine
        };
        var geom = sb.get_Geometry(opts);
        if (geom == null)
            throw new InvalidOperationException($"No se pudo obtener geometría con referencias de SweptBlend {sb.Id.Value}.");

        PlanarFace? startFace = null;
        PlanarFace? endFace = null;
        double tol = UnitConverter.MetersToFeet(0.005);

        foreach (GeometryObject obj in geom)
        {
            if (obj is not Solid solid || solid.Volume < 1e-6) continue;
            foreach (Face f in solid.Faces)
            {
                if (f is not PlanarFace pf || pf.Reference == null) continue;
                if (Math.Abs(pf.FaceNormal.X) < 0.99) continue;

                var uv = pf.GetBoundingBox();
                var center = pf.Evaluate((uv.Min + uv.Max) * 0.5);
                if (Math.Abs(center.X - xStartFeet) < tol) startFace = pf;
                if (Math.Abs(center.X - xEndFeet) < tol) endFace = pf;
            }
        }

        if (startFace == null || endFace == null)
            throw new InvalidOperationException($"No se localizaron las caras extremas en X de SweptBlend {sb.Id.Value}.");

        doc.FamilyCreate.NewAlignment(planView, rpStart.GetReference(), startFace.Reference);
        doc.FamilyCreate.NewAlignment(planView, rpEnd.GetReference(), endFace.Reference);
    }

    private static string RunFullFlexVerification(
        Document doc,
        FamilyManager famMgr,
        ElementId combLatDerId,
        ElementId combLatIzqId,
        ElementId combCentDerId,
        ElementId combCentIzqId,
        ElementId combZapataCentId,
        ElementId sbLatSmallRightId,
        ElementId sbLatSmallLeftId,
        ElementId sbCentSmallRightId,
        ElementId sbCentSmallLeftId,
        FamilyParameter pLength,
        FamilyParameter pL2,
        FamilyParameter pGapV,
        FamilyParameter pGapV2,
        FamilyParameter pThicknessL,
        FamilyParameter pThicknessR,
        FamilyParameter pThicknessL2,
        FamilyParameter pThicknessR2,
        FamilyParameter pTramo2Izq)
    {
        var logs = new List<string>();

        using (var tgFlex = new TransactionGroup(doc, "MCP: Validación estricta de flexión Barrera sobre msr"))
        {
            tgFlex.Start();

            try
            {
                double xTol = UnitConverter.MetersToFeet(0.003);
                double zTol = UnitConverter.MetersToFeet(0.003);
                double yTol = UnitConverter.MetersToFeet(0.003);
                double sliceTol = UnitConverter.MetersToFeet(0.004);
                ElementId[] allSmallIds = { sbLatSmallRightId, sbLatSmallLeftId, sbCentSmallRightId, sbCentSmallLeftId };
                ElementId[] allBarrierCombIds = { combLatDerId, combLatIzqId, combCentDerId, combCentIzqId };

                void VerifyScenario(
                    string scenarioLabel,
                    string typeName,
                    ElementId activeCombId,
                    ElementId activeSmallId,
                    bool tramo2Izq,
                    double lenM,
                    double l2M,
                    double gapVM,
                    double gapV2M,
                    double thickLM,
                    double thickRM,
                    double thickL2M,
                    double thickR2M)
                {
                    var preproc = new StrictFlexFailuresPreprocessor();
                    using (var flexTx = new Transaction(doc, $"MCP Flex: {scenarioLabel}"))
                    {
                        var fho = flexTx.GetFailureHandlingOptions();
                        fho.SetFailuresPreprocessor(preproc);
                        fho.SetClearAfterRollback(true);
                        flexTx.SetFailureHandlingOptions(fho);

                        flexTx.Start();

                        var ft = famMgr.Types.Cast<FamilyType>()
                            .FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                            ?? throw new InvalidOperationException($"Tipo '{typeName}' no encontrado en validación.");

                        famMgr.CurrentType = ft;
                        famMgr.Set(pLength, UnitConverter.MetersToFeet(lenM));
                        famMgr.Set(pL2, UnitConverter.MetersToFeet(l2M));
                        famMgr.Set(pGapV, UnitConverter.MetersToFeet(gapVM));
                        famMgr.Set(pGapV2, UnitConverter.MetersToFeet(gapV2M));
                        famMgr.Set(pThicknessL, UnitConverter.MetersToFeet(thickLM));
                        famMgr.Set(pThicknessR, UnitConverter.MetersToFeet(thickRM));
                        famMgr.Set(pThicknessL2, UnitConverter.MetersToFeet(thickL2M));
                        famMgr.Set(pThicknessR2, UnitConverter.MetersToFeet(thickR2M));
                        famMgr.Set(pTramo2Izq, tramo2Izq ? 1 : 0);

                        if (flexTx.Commit() != TransactionStatus.Committed || preproc.CapturedIssues.Count > 0)
                        {
                            throw new InvalidOperationException(
                                $"Fallo en Commit [{scenarioLabel}]: " +
                                (preproc.CapturedIssues.Count > 0 ? string.Join(" | ", preproc.CapturedIssues) : "Commit abortado."));
                        }
                    }

                    // 0. Verificar visibilidad exclusiva en elementos y combinaciones
                    foreach (var sid in allSmallIds)
                    {
                        var sEl = doc.GetElement(sid)
                            ?? throw new InvalidOperationException($"Elemento pequeño {sid.Value} no encontrado.");
                        int isVis = sEl.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                        int expectedVis = sid == activeSmallId ? 1 : 0;
                        if (isVis != expectedVis)
                        {
                            throw new InvalidOperationException(
                                $"Flex [{scenarioLabel}]: visibilidad incorrecta en SweptBlend {sid.Value}: obtenido={isVis}, esperado={expectedVis}.");
                        }
                    }

                    var visibleOpts = new Options
                    {
                        DetailLevel = ViewDetailLevel.Fine,
                        IncludeNonVisibleObjects = false,
                        ComputeReferences = false
                    };

                    foreach (var cid in allBarrierCombIds)
                    {
                        var cEl = doc.GetElement(cid) as GeomCombination
                            ?? throw new InvalidOperationException($"Combinación {cid.Value} no encontrada.");
                        bool isActiveComb = cid == activeCombId;
                        AssertCombinationSolidMembersVisibility(cEl, isActiveComb, scenarioLabel);

                        if (isActiveComb)
                        {
                            int solidCount = CountVisibleSolids(cEl.get_Geometry(visibleOpts));
                            if (solidCount != 1)
                            {
                                throw new InvalidOperationException(
                                    $"Flex [{scenarioLabel}]: sólidos visibles en GeomCombination activa {cid.Value} = {solidCount}, esperado 1 sólido monolítico.");
                            }
                        }
                    }

                    bool isCentral = typeName.Contains("central", StringComparison.OrdinalIgnoreCase);
                    var elZapataCent = doc.GetElement(combZapataCentId) as GeomCombination;
                    if (elZapataCent != null)
                    {
                        AssertCombinationSolidMembersVisibility(elZapataCent, isCentral, scenarioLabel);
                        if (isCentral)
                        {
                            int zapSolids = CountVisibleSolids(elZapataCent.get_Geometry(visibleOpts));
                            if (zapSolids != 1)
                            {
                                throw new InvalidOperationException(
                                    $"Flex [{scenarioLabel}]: sólidos visibles en Zapata Central = {zapSolids}, esperado 1.");
                            }
                        }
                    }

                    var elComb = doc.GetElement(activeCombId)
                        ?? throw new InvalidOperationException($"Combinación activa {activeCombId.Value} no encontrada.");

                    double juncXFeet = tramo2Izq ? 0.0 : UnitConverter.MetersToFeet(lenM);
                    double juncLargeProbeFeet = tramo2Izq ? UnitConverter.MetersToFeet(0.010) : UnitConverter.MetersToFeet(lenM - 0.010);
                    double juncSmallProbeFeet = tramo2Izq ? UnitConverter.MetersToFeet(-0.010) : UnitConverter.MetersToFeet(lenM + 0.010);
                    double endXFeet = tramo2Izq ? -UnitConverter.MetersToFeet(l2M) : UnitConverter.MetersToFeet(lenM + l2M);
                    double expectedMinXFeet = tramo2Izq ? -UnitConverter.MetersToFeet(l2M) : 0.0;
                    double expectedMaxXFeet = tramo2Izq ? UnitConverter.MetersToFeet(lenM) : UnitConverter.MetersToFeet(lenM + l2M);

                    var largeNearJunc = MeasureSolidSliceAtX(elComb, juncLargeProbeFeet, sliceTol, allowCombinationAndHiddenFallback: false);
                    var smallAtJunc = MeasureSolidSliceAtX(elComb, juncXFeet, sliceTol, allowCombinationAndHiddenFallback: false);
                    var smallNearJunc = MeasureSolidSliceAtX(elComb, juncSmallProbeFeet, sliceTol, allowCombinationAndHiddenFallback: false);
                    var smallAtEnd = MeasureSolidSliceAtX(elComb, endXFeet, sliceTol, allowCombinationAndHiddenFallback: false);

                    if (!largeNearJunc.FoundSlice || !smallAtJunc.FoundSlice || !smallNearJunc.FoundSlice || !smallAtEnd.FoundSlice)
                    {
                        string FmtBox(BoundingBoxXYZ? b) => b == null
                            ? "null"
                            : $"[{UnitConverter.FeetToMeters(b.Min.X):F3}..{UnitConverter.FeetToMeters(b.Max.X):F3},Y:{UnitConverter.FeetToMeters(b.Min.Y):F3}..{UnitConverter.FeetToMeters(b.Max.Y):F3},Z:{UnitConverter.FeetToMeters(b.Min.Z):F3}..{UnitConverter.FeetToMeters(b.Max.Z):F3}]";
                        string FmtHiddenBox(Element e)
                        {
                            var b = e.get_BoundingBox(null);
                            if (b != null) return FmtBox(b);
                            var g = e.get_Geometry(new Options { IncludeNonVisibleObjects = true, DetailLevel = ViewDetailLevel.Fine });
                            if (g == null) return "noGeom";
                            double x0 = 1e9, x1 = -1e9, y0 = 1e9, y1 = -1e9, z0 = 1e9, z1 = -1e9;
                            int cnt = 0;
                            foreach (GeometryObject o in g)
                            {
                                if (o is Solid s && s.Volume > 1e-9)
                                {
                                    cnt++;
                                    foreach (Edge ed in s.Edges)
                                    {
                                        foreach (XYZ pt in ed.Tessellate())
                                        {
                                            if (pt.X < x0) x0 = pt.X; if (pt.X > x1) x1 = pt.X;
                                            if (pt.Y < y0) y0 = pt.Y; if (pt.Y > y1) y1 = pt.Y;
                                            if (pt.Z < z0) z0 = pt.Z; if (pt.Z > z1) z1 = pt.Z;
                                        }
                                    }
                                }
                            }
                            return cnt == 0
                                ? "noSolid"
                                : $"({cnt}S)[{UnitConverter.FeetToMeters(x0):F3}..{UnitConverter.FeetToMeters(x1):F3},Y:{UnitConverter.FeetToMeters(y0):F3}..{UnitConverter.FeetToMeters(y1):F3},Z:{UnitConverter.FeetToMeters(z0):F3}..{UnitConverter.FeetToMeters(z1):F3}]";
                        }
                        var memberDescs = new List<string>();
                        if (elComb is GeomCombination topGc)
                        {
                            foreach (CombinableElement m in topGc.AllMembers)
                            {
                                if (m is GeomCombination subGc)
                                {
                                    var subNames = subGc.AllMembers.Cast<Element>().Select(sm =>
                                        $"{sm.Id.Value}({sm.GetType().Name},vis={sm.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger()}):{FmtHiddenBox(sm)}");
                                    memberDescs.Add($"SubComb{subGc.Id.Value}={FmtBox(subGc.get_BoundingBox(null))}[{string.Join(";", subNames)}]");
                                }
                                else
                                {
                                    memberDescs.Add($"{m.Id.Value}:{FmtHiddenBox(m)}");
                                }
                            }
                        }
                        string sRange = $"solX=[{UnitConverter.FeetToMeters(largeNearJunc.SolidMinX):F3}..{UnitConverter.FeetToMeters(largeNearJunc.SolidMaxX):F3}]";
                        string msg =
                            $"Flex [{scenarioLabel}]: sólido monolítico sin sección esperada en junta/extremo " +
                            $"(lNJ={largeNearJunc.FoundSlice}, sJ={smallAtJunc.FoundSlice}, sNJ={smallNearJunc.FoundSlice}, sE={smallAtEnd.FoundSlice}, {sRange}, " +
                            $"comb={FmtBox(elComb.get_BoundingBox(null))} | {string.Join(" || ", memberDescs)}).";
                        RevitExternalEventHandler.LogTrace(msg);
                        throw new InvalidOperationException(msg);
                    }

                    // 1. Verificar extensión longitudinal total del sólido monolítico unificado
                    if (Math.Abs(smallAtJunc.SolidMinX - expectedMinXFeet) > xTol ||
                        Math.Abs(smallAtJunc.SolidMaxX - expectedMaxXFeet) > xTol)
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: desajuste longitudinal total del sólido monolítico: " +
                            $"obtenido X=[{UnitConverter.FeetToMeters(smallAtJunc.SolidMinX):F4}, {UnitConverter.FeetToMeters(smallAtJunc.SolidMaxX):F4}] m, " +
                            $"esperado [{UnitConverter.FeetToMeters(expectedMinXFeet):F4}, {UnitConverter.FeetToMeters(expectedMaxXFeet):F4}] m.");
                    }

                    // 2. Verificar continuidad vertical en junta y alturas exactas Thickness L2 / R2 en Tramo 2 (siguiendo literalmente 'Gap V2': 0 = horizontal real)
                    double heightFeet = famMgr.get_Parameter("Height") is { } pHeight
                        ? (famMgr.CurrentType?.AsDouble(pHeight) ?? UnitConverter.MetersToFeet(1.25))
                        : UnitConverter.MetersToFeet(1.25);
                    double juncThickM = tramo2Izq ? thickR2M : thickL2M;
                    double endThickM = tramo2Izq ? thickL2M : thickR2M;
                    double gapM = famMgr.get_Parameter("Gap") is { } pGapParam
                        ? UnitConverter.FeetToMeters(famMgr.CurrentType?.AsDouble(pGapParam) ?? UnitConverter.MetersToFeet(0.1))
                        : 0.1;
                    double slope1DenomM = isCentral ? lenM : (lenM + 2.0 * gapM);
                    double slope1Calc = (thickRM - (thickLM + gapVM)) / slope1DenomM;
                    double slopeDiffCalc = (tramo2Izq ? -gapV2M / l2M : gapV2M / l2M) - slope1Calc;
                    bool expectSmoothUpper = Math.Abs(slopeDiffCalc) < 1e-4;

                    double slope1FeetPerFoot = slope1Calc;
                    double juncTopTheoryZ = isCentral
                        ? (tramo2Izq ? (heightFeet + UnitConverter.MetersToFeet(gapVM + thickLM)) : (heightFeet + UnitConverter.MetersToFeet(thickRM)))
                        : (tramo2Izq
                            ? heightFeet + UnitConverter.MetersToFeet(thickLM + gapVM - (gapVM + thickLM - thickRM) * gapM / slope1DenomM)
                            : heightFeet + UnitConverter.MetersToFeet(thickRM + (gapVM + thickLM - thickRM) * gapM / slope1DenomM));

                    // Con OverTop + VoidTop, el fondo y las caras inclinadas siguen exactamente 'slope1Calc' (misma pendiente que Tramo 1)
                    // mientras el tope superior sigue literalmente 'Gap V2'.
                    double signedSlope1 = tramo2Izq ? -slope1Calc : slope1Calc;
                    double bodyTopNearJuncZ = smallAtJunc.SliceMaxZ + signedSlope1 * UnitConverter.MetersToFeet(0.010);
                    double bodyTopEndZ = smallAtJunc.SliceMaxZ + signedSlope1 * UnitConverter.MetersToFeet(l2M);
                    double expectedSmallBotNearJuncZ = bodyTopNearJuncZ - (heightFeet +
                        UnitConverter.MetersToFeet(juncThickM + (endThickM - juncThickM) * (0.010 / l2M)));
                    double expectedSmallBotEndZ = bodyTopEndZ - (heightFeet + UnitConverter.MetersToFeet(endThickM));

                    // Verificar continuidad en corona justo en junta (Step <= 0.50 mm)
                    double diffTopZ = Math.Abs(smallAtJunc.SliceMaxZ - largeNearJunc.SliceMaxZ);
                    double diffBotJuncZ = Math.Abs(smallNearJunc.SliceMinZ - expectedSmallBotNearJuncZ);
                    double diffBotEndZ = Math.Abs(smallAtEnd.SliceMinZ - expectedSmallBotEndZ);
                    if (diffTopZ > UnitConverter.MetersToFeet(0.012) || diffBotJuncZ > zTol || diffBotEndZ > zTol)
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: desajuste vertical en junta/fondo " +
                            $"(LargeNearJunc topZ={UnitConverter.FeetToMeters(largeNearJunc.SliceMaxZ):F4}, " +
                            $"Junc topZ={UnitConverter.FeetToMeters(smallAtJunc.SliceMaxZ):F4}, " +
                            $"SmallNearJunc Z=[{UnitConverter.FeetToMeters(smallNearJunc.SliceMinZ):F4},{UnitConverter.FeetToMeters(smallNearJunc.SliceMaxZ):F4}] expBot={UnitConverter.FeetToMeters(expectedSmallBotNearJuncZ):F4}, " +
                            $"SmallEnd Z=[{UnitConverter.FeetToMeters(smallAtEnd.SliceMinZ):F4},{UnitConverter.FeetToMeters(smallAtEnd.SliceMaxZ):F4}] expBot={UnitConverter.FeetToMeters(expectedSmallBotEndZ):F4}).");
                    }

                    // 3. Verificar orientación transversal Y idéntica en la junta (y coherente tras el corte superior en el extremo)
                    double diffJuncY = Math.Abs(smallNearJunc.SliceTopAvgY - largeNearJunc.SliceTopAvgY);
                    double diffEndY = Math.Abs(smallAtEnd.SliceTopAvgY - largeNearJunc.SliceTopAvgY);
                    if (diffJuncY > yTol || diffEndY > yTol + UnitConverter.MetersToFeet(0.025))
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: orientación transversal Y invertida/desplazada " +
                            $"(Large topY={UnitConverter.FeetToMeters(largeNearJunc.SliceTopAvgY):F4} m vs " +
                            $"NearJunc topY={UnitConverter.FeetToMeters(smallNearJunc.SliceTopAvgY):F4} m, " +
                            $"End topY={UnitConverter.FeetToMeters(smallAtEnd.SliceTopAvgY):F4} m).");
                    }

                    // 4. Verificar desnivel longitudinal literal en Tramo 2 ('Gap V2 = 0' -> ΔZ2 = 0.0 mm horizontal real)
                    double slopeTermFeet = UnitConverter.MetersToFeet(gapV2M * (0.010 / l2M));
                    double actualDeltaZ2 = smallAtEnd.SliceMaxZ - smallAtJunc.SliceMaxZ;
                    double expectedDeltaZ2 = UnitConverter.MetersToFeet(gapV2M);
                    double expectedDeltaFromProbe = expectedDeltaZ2 - slopeTermFeet;
                    double actualDeltaFromProbe = smallAtEnd.SliceMaxZ - smallNearJunc.SliceMaxZ;
                    if (Math.Abs(actualDeltaZ2 - expectedDeltaZ2) > zTol ||
                        Math.Abs(actualDeltaFromProbe - expectedDeltaFromProbe) > zTol)
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: desnivel longitudinal Tramo 2 no coincide con 'Gap V2' " +
                            $"(ΔZ2={UnitConverter.FeetToMeters(actualDeltaZ2):F4} m, exp={UnitConverter.FeetToMeters(expectedDeltaZ2):F4} m, " +
                            $"probe={UnitConverter.FeetToMeters(actualDeltaFromProbe):F4} m vs exp={UnitConverter.FeetToMeters(expectedDeltaFromProbe):F4} m).");
                    }

                    double EvalTop1(double x) => juncTopTheoryZ + slope1FeetPerFoot * (x - juncXFeet);
                    double EvalUpperDatum(double x) => EvalTop1(x) - heightFeet * 0.5;
                    var cr = SoporteBarandaUnifier.InspectUpperJunctionCreases(
                        elComb, XYZ.BasisX, juncXFeet,
                        UnitConverter.MetersToFeet(0.0015),
                        EvalUpperDatum, EvalTop1, includeNonVisible: false);
                    if (cr.MaxTopStepFeet > UnitConverter.MetersToFeet(0.0005))
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: desfase superior en junta ({UnitConverter.FeetToMeters(cr.MaxTopStepFeet) * 1000:F2} mm > 0.50 mm).");
                    }

                    var (edgeSummary, creaseCount, upperVertCount) = InspectJunctionEdges(elComb, juncXFeet, scenarioLabel);
                    if (upperVertCount > 0)
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: persistieron {upperVertCount} líneas de quiebre en la cara inclinada de junta ({edgeSummary}).");
                    }
                    if (expectSmoothUpper && creaseCount > 0)
                    {
                        throw new InvalidOperationException(
                            $"Flex [{scenarioLabel}]: persistieron {creaseCount} aristas de quiebre en la junta cuando las pendientes coinciden ({edgeSummary}).");
                    }

                    logs.Add($"{scenarioLabel}: OK [X=[{UnitConverter.FeetToMeters(smallAtJunc.SolidMinX):F3},{UnitConverter.FeetToMeters(smallAtJunc.SolidMaxX):F3}], " +
                             $"step={UnitConverter.FeetToMeters(cr.MaxTopStepFeet) * 1000:F2}mm, ΔZ2={(UnitConverter.FeetToMeters(actualDeltaZ2) * 1000):F1}mm, " +
                             $"H2_end={(UnitConverter.FeetToMeters(smallAtEnd.SliceMaxZ - smallAtEnd.SliceMinZ) * 1000):F0}mm, {edgeSummary}]");
                }

                // A. Los 6 ejemplares reales auditados en el modelo activo
                VerifyScenario("Model-4758506-CentDer", CentralUnifiedTypeName, combCentDerId, sbCentSmallRightId, false, 4.125, 0.525, -0.2062, 0.000, 0.6978, 0.5977, 0.050, 0.050);
                VerifyScenario("Model-4761834-CentIzq", CentralUnifiedTypeName, combCentIzqId, sbCentSmallLeftId, true, 4.125, 0.525, 0.2062, 0.000, 0.5900, 0.7294, 0.050, 0.050);
                VerifyScenario("Model-4779221-LatDer", LateralUnifiedTypeName, combLatDerId, sbLatSmallRightId, false, 4.125, 0.525, -0.2162, 0.000, 0.5142, 0.4084, 0.050, 0.050);
                VerifyScenario("Model-4784130-LatDer", LateralUnifiedTypeName, combLatDerId, sbLatSmallRightId, false, 4.125, 0.525, -0.2162, 0.000, 0.5134, 0.4094, 0.050, 0.050);
                VerifyScenario("Model-4784494-LatIzq", LateralUnifiedTypeName, combLatIzqId, sbLatSmallLeftId, true, 4.125, 0.525, 0.2161, 0.000, 0.4009, 0.5467, 0.050, 0.050);
                VerifyScenario("Model-4789083-LatIzq", LateralUnifiedTypeName, combLatIzqId, sbLatSmallLeftId, true, 4.125, 0.525, 0.2161, 0.000, 0.4008, 0.5466, 0.025, 0.025);

                // B. Escenarios paramétricos de estrés (L, L2, GapV2 +/-, TL2 != TR2, alternancia Lat<->Cent y Der<->Izq)
                VerifyScenario("Flex-LatDer-Var1", LateralUnifiedTypeName, combLatDerId, sbLatSmallRightId, false, 3.000, 0.800, 0.2161, 0.060, 0.1000, 0.5467, 0.025, 0.120);
                VerifyScenario("Flex-LatDer-Short", LateralUnifiedTypeName, combLatDerId, sbLatSmallRightId, false, 0.800, 0.350, 0.0500, -0.040, 0.2000, 0.1500, 0.080, 0.025);
                VerifyScenario("Flex-CentDer-Var1", CentralUnifiedTypeName, combCentDerId, sbCentSmallRightId, false, 2.500, 0.900, -0.2062, -0.050, 0.6978, 0.5977, 0.050, 0.150);
                VerifyScenario("Flex-LatIzq-Var1", LateralUnifiedTypeName, combLatIzqId, sbLatSmallLeftId, true, 3.000, 0.800, -0.2162, -0.060, 0.5142, 0.1500, 0.120, 0.025);
                VerifyScenario("Flex-LatIzq-Short", LateralUnifiedTypeName, combLatIzqId, sbLatSmallLeftId, true, 1.200, 0.350, 0.1500, 0.040, 0.2500, 0.4500, 0.025, 0.090);
                VerifyScenario("Flex-CentIzq-Var1", CentralUnifiedTypeName, combCentIzqId, sbCentSmallLeftId, true, 2.500, 0.900, 0.2062, -0.050, 0.5900, 0.7294, 0.150, 0.050);

                // C. Sondas diagnósticas de aristas en junta (pendiente igualada vs plana)
                VerifyScenario("Probe-4758506-SameSlope", CentralUnifiedTypeName, combCentDerId, sbCentSmallRightId, false, 4.125, 0.525, -0.2062, 0.0135, 0.6978, 0.5977, 0.050, 0.050);
                VerifyScenario("Probe-4779221-SameSlope", LateralUnifiedTypeName, combLatDerId, sbLatSmallRightId, false, 4.125, 0.525, -0.2162, 0.0134, 0.5142, 0.4084, 0.050, 0.050);
                VerifyScenario("Probe-LatDer-Flat", LateralUnifiedTypeName, combLatDerId, sbLatSmallRightId, false, 4.125, 0.525, 0.0000, 0.0000, 0.0500, 0.0500, 0.050, 0.050);
                VerifyScenario("Probe-CentDer-Flat", CentralUnifiedTypeName, combCentDerId, sbCentSmallRightId, false, 4.125, 0.525, 0.0000, 0.0000, 0.0500, 0.0500, 0.050, 0.050);
                VerifyScenario("Probe-LatIzq-Flat", LateralUnifiedTypeName, combLatIzqId, sbLatSmallLeftId, true, 4.125, 0.525, 0.0000, 0.0000, 0.0500, 0.0500, 0.050, 0.050);
                VerifyScenario("Probe-CentIzq-Flat", CentralUnifiedTypeName, combCentIzqId, sbCentSmallLeftId, true, 4.125, 0.525, 0.0000, 0.0000, 0.0500, 0.0500, 0.050, 0.050);

                return $"{logs.Count}/{logs.Count} escenarios estrictos OK (Commit + 0 warnings): " + string.Join("; ", logs);
            }
            finally
            {
                try { tgFlex.RollBack(); } catch { }
            }
        }
    }

    private static (string Summary, int CreaseCount, int UpperVertCount) InspectJunctionEdges(Element combEl, double juncXFeet, string scenarioLabel)
    {
        var opts = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            IncludeNonVisibleObjects = false,
            ComputeReferences = false
        };
        double xTol = UnitConverter.MetersToFeet(0.002);
        double minLen = UnitConverter.MetersToFeet(0.05);
        int edgeCount = 0;
        int upperVertEdges = 0;
        int creaseCount = 0;
        var details = new List<string>();

        void Scan(GeometryElement? g)
        {
            if (g == null) return;
            foreach (GeometryObject obj in g)
            {
                if (obj is Solid s && s.Volume > 1e-6)
                {
                    foreach (Edge e in s.Edges)
                    {
                        var pts = e.Tessellate();
                        if (pts.Count < 2) continue;
                        var p0 = pts[0];
                        var p1 = pts[pts.Count - 1];
                        if (Math.Abs(p0.X - juncXFeet) > xTol || Math.Abs(p1.X - juncXFeet) > xTol)
                            continue;
                        if (p0.DistanceTo(p1) < minLen)
                            continue;

                        edgeCount++;
                        bool isUpper = Math.Max(p0.Z, p1.Z) > UnitConverter.MetersToFeet(0.8);
                        if (isUpper && Math.Abs(p0.Z - p1.Z) > UnitConverter.MetersToFeet(0.1))
                            upperVertEdges++;

                        var f0 = e.GetFace(0);
                        var f1 = e.GetFace(1);
                        string f0Type = f0?.GetType().Name ?? "?";
                        string f1Type = f1?.GetType().Name ?? "?";
                        string angStr = "?";
                        if (f0 != null && f1 != null)
                        {
                            try
                            {
                                var uv0 = e.EvaluateOnFace(0.5, f0);
                                var uv1 = e.EvaluateOnFace(0.5, f1);
                                var n0 = f0.ComputeNormal(uv0).Normalize();
                                var n1 = f1.ComputeNormal(uv1).Normalize();
                                double deg = n0.AngleTo(n1) * 180.0 / Math.PI;
                                if (deg < 45.0)
                                    creaseCount++;
                                angStr = $"{deg:F2}°";
                            }
                            catch { }
                        }

                        details.Add($"Y[{UnitConverter.FeetToMeters(p0.Y):F3}->{UnitConverter.FeetToMeters(p1.Y):F3}]" +
                                    $"Z[{UnitConverter.FeetToMeters(p0.Z):F3}->{UnitConverter.FeetToMeters(p1.Z):F3}]" +
                                    $"({f0Type}/{f1Type},ang={angStr})");
                    }
                }
                else if (obj is GeometryInstance gi)
                {
                    Scan(gi.GetInstanceGeometry());
                }
            }
        }

        Scan(combEl.get_Geometry(opts));
        RevitExternalEventHandler.LogTrace(
            $"InspectJunctionEdges [{scenarioLabel}] X={UnitConverter.FeetToMeters(juncXFeet):F3}: edges={edgeCount}, upperVert={upperVertEdges}, creases={creaseCount} -> " +
            string.Join(" ; ", details));
        return ($"juncEdges={edgeCount}(upperVert={upperVertEdges},creases={creaseCount})", creaseCount, upperVertEdges);
    }

    private static void AssertCombinationSolidMembersVisibility(
        GeomCombination comb,
        bool expectedVisible,
        string scenarioLabel)
    {
        int expectedInt = expectedVisible ? 1 : 0;
        foreach (CombinableElement member in comb.AllMembers)
        {
            if (member is GeomCombination nestedComb)
            {
                AssertCombinationSolidMembersVisibility(nestedComb, expectedVisible, scenarioLabel);
            }
            else if (member is GenericForm gf && gf.IsSolid)
            {
                int isVis = gf.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                if (isVis != expectedInt)
                {
                    throw new InvalidOperationException(
                        $"Flex [{scenarioLabel}]: miembro sólido {gf.Id.Value} en combinación {comb.Id.Value} tiene IS_VISIBLE_PARAM={isVis}, esperado={expectedInt}.");
                }
            }
        }
    }

    private static int CountVisibleSolids(GeometryElement? geom)
    {
        if (geom == null) return 0;
        int count = 0;
        foreach (GeometryObject obj in geom)
        {
            if (obj is Solid s && s.Volume > 1e-6)
                count++;
            else if (obj is GeometryInstance gi)
                count += CountVisibleSolids(gi.GetInstanceGeometry());
        }
        return count;
    }

    private static SolidSliceMetrics MeasureSolidSliceAtX(
        Element element,
        double targetXFeet,
        double xTolFeet,
        bool allowCombinationAndHiddenFallback = true)
    {
        double solidMinX = double.MaxValue;
        double solidMaxX = double.MinValue;
        var slicePoints = new List<XYZ>();
        bool fromJoinedCombination = false;

        var opts = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            IncludeNonVisibleObjects = false,
            ComputeReferences = false
        };

        var geom = element.get_Geometry(opts);
        if (geom != null)
        {
            CollectSolidPoints(geom, ref solidMinX, ref solidMaxX, targetXFeet, xTolFeet, slicePoints);
        }

        // Si el elemento pertenece a una GeomCombination (p.ej. barrera lateral unida con zapata y cortada por vacío),
        // la geometría sólida booleana resultante puede vivir en GeomCombination, en otro miembro o en geometría oculta del miembro.
        if (slicePoints.Count == 0 && allowCombinationAndHiddenFallback)
        {
            // Primero intentar geometría interna propia del SweptBlend (exacta del perfil barrera, sin zapata)
            var hiddenOpts = new Options
            {
                DetailLevel = ViewDetailLevel.Fine,
                IncludeNonVisibleObjects = true,
                ComputeReferences = false
            };
            var hiddenGeom = element.get_Geometry(hiddenOpts);
            if (hiddenGeom != null)
            {
                CollectSolidPoints(hiddenGeom, ref solidMinX, ref solidMaxX, targetXFeet, xTolFeet, slicePoints);
            }

            if (slicePoints.Count == 0 && element is CombinableElement ce && ce.Combinations != null && !ce.Combinations.IsEmpty)
            {
                foreach (GeomCombination gc in ce.Combinations)
                {
                    int solidMemberCount = 0;
                    foreach (CombinableElement member in gc.AllMembers)
                    {
                        if (member is GenericForm gf && gf.IsSolid)
                            solidMemberCount++;
                    }

                    var gcGeom = gc.get_Geometry(opts);
                    if (gcGeom != null)
                    {
                        CollectSolidPoints(gcGeom, ref solidMinX, ref solidMaxX, targetXFeet, xTolFeet, slicePoints);
                    }

                    if (slicePoints.Count == 0)
                    {
                        foreach (CombinableElement member in gc.AllMembers)
                        {
                            if (member.Id == element.Id) continue;
                            if (member is GenericForm gf && !gf.IsSolid) continue;
                            var mGeom = member.get_Geometry(opts);
                            if (mGeom != null)
                                CollectSolidPoints(mGeom, ref solidMinX, ref solidMaxX, targetXFeet, xTolFeet, slicePoints);
                        }
                    }

                    if (slicePoints.Count > 0)
                    {
                        fromJoinedCombination = solidMemberCount > 1;
                        break;
                    }
                }
            }
        }

        if (slicePoints.Count == 0)
        {
            return new SolidSliceMetrics
            {
                SolidMinX = solidMinX == double.MaxValue ? 0.0 : solidMinX,
                SolidMaxX = solidMaxX == double.MinValue ? 0.0 : solidMaxX,
                FromJoinedCombination = fromJoinedCombination,
                FoundSlice = false
            };
        }

        double minZ = slicePoints.Min(p => p.Z);
        double maxZ = slicePoints.Max(p => p.Z);
        double topBand = UnitConverter.MetersToFeet(0.02);
        var topPts = slicePoints.Where(p => p.Z >= maxZ - topBand).ToList();
        double topAvgY = topPts.Count > 0
            ? (topPts.Min(p => p.Y) + topPts.Max(p => p.Y)) * 0.5
            : 0.0;

        return new SolidSliceMetrics
        {
            SolidMinX = solidMinX,
            SolidMaxX = solidMaxX,
            SliceMinZ = minZ,
            SliceMaxZ = maxZ,
            SliceTopAvgY = topAvgY,
            FromJoinedCombination = fromJoinedCombination,
            FoundSlice = true
        };
    }

    internal static void CollectSolidPoints(
        GeometryElement geom,
        ref double solidMinX,
        ref double solidMaxX,
        double targetXFeet,
        double xTolFeet,
        List<XYZ> slicePoints)
    {
        foreach (GeometryObject obj in geom)
        {
            if (obj is Solid solid && solid.Volume > 1e-6)
            {
                foreach (Edge edge in solid.Edges)
                {
                    var pts = edge.Tessellate();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        var pt = pts[i];
                        if (pt.X < solidMinX) solidMinX = pt.X;
                        if (pt.X > solidMaxX) solidMaxX = pt.X;
                        if (Math.Abs(pt.X - targetXFeet) <= xTolFeet)
                            slicePoints.Add(pt);

                        // Intersección analítica de cada segmento con el plano X = targetXFeet
                        // (clave para sólidos continuos o recortados por vacío en junta X = Length)
                        if (i > 0)
                        {
                            var prev = pts[i - 1];
                            double dx = pt.X - prev.X;
                            if (Math.Abs(dx) > 1e-9 &&
                                ((prev.X <= targetXFeet && pt.X >= targetXFeet) ||
                                 (pt.X <= targetXFeet && prev.X >= targetXFeet)))
                            {
                                double t = (targetXFeet - prev.X) / dx;
                                slicePoints.Add(prev + (pt - prev) * t);
                            }
                        }
                    }
                }

                if (slicePoints.Count == 0)
                {
                    foreach (Face face in solid.Faces)
                    {
                        var mesh = face.Triangulate();
                        if (mesh == null) continue;
                        for (int i = 0; i < mesh.Vertices.Count; i++)
                        {
                            var pt = mesh.Vertices[i];
                            if (pt.X < solidMinX) solidMinX = pt.X;
                            if (pt.X > solidMaxX) solidMaxX = pt.X;
                            if (Math.Abs(pt.X - targetXFeet) <= xTolFeet)
                                slicePoints.Add(pt);
                        }
                    }
                }
            }
            else if (obj is GeometryInstance gi)
            {
                var instGeom = gi.GetInstanceGeometry();
                if (instGeom != null)
                    CollectSolidPoints(instGeom, ref solidMinX, ref solidMaxX, targetXFeet, xTolFeet, slicePoints);
            }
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
                    RevitExternalEventHandler.LogTrace($"BarreraMsrUnifier Error: {desc}");
                    hasError = true;
                }
            }
            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    internal sealed class StrictFlexFailuresPreprocessor : IFailuresPreprocessor
    {
        public List<string> CapturedIssues { get; } = new();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            bool hasIssue = false;
            foreach (var fmsg in failuresAccessor.GetFailureMessages())
            {
                var sev = fmsg.GetSeverity();
                if (sev == FailureSeverity.Warning || sev == FailureSeverity.Error)
                {
                    string desc = $"[{sev}] {fmsg.GetDescriptionText()}";
                    CapturedIssues.Add(desc);
                    RevitExternalEventHandler.LogTrace($"BarreraMsrUnifier StrictFlex Issue: {desc}");
                    hasIssue = true;
                }
            }
            return hasIssue ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}

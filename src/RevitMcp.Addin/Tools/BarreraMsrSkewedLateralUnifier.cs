using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Unifica la variante lateral única esviada de 'Barrera sobre msr.rfa':
///   - Conserva únicamente el tipo 'AVP-Barrera sobre msr_lateral m=4125mm' (elimina 'm=525mm').
///   - Crea los parámetros de ejemplar 'L2' (0.525 m), 'Gap V2' (0.00 m), 'Thickness L2' (0.05 m),
///     'Thickness R2' (0.05 m), 'Slope 2' (1.81%) y 'Tramo 2 Izquierdo' (Sí/No, No por defecto).
///   - Comparte 'Flip' entre el tramo principal y ambos lados de Tramo 2.
///   - Crea dos conjuntos monolíticos excluyentes (Derecho = Principal + Tramo 2 Der bajo 'Vis Tramo2 Der';
///     Izquierdo = Principal Izq + Tramo 2 Izq bajo 'Vis Tramo2 Izq'), unidos en GeomCombinations separadas
///     para eliminar la línea de unión sin romper visibilidad ni interferir con la zapata.
/// </summary>
internal static class BarreraMsrSkewedLateralUnifier
{
    private const string UnifiedTypeName = "AVP-Barrera sobre msr_lateral m=4125mm";
    private const string ObsoleteTypeName = "AVP-Barrera sobre msr_lateral m=525mm";
    private const string OverTopProfileFamilyName = "AVP-Perfil Manitoba OverTop";
    private const string Tramo2LeftToggleParamName = "Tramo 2 Izquierdo";
    private const string VisRightParamName = "Vis Tramo2 Der";
    private const string VisLeftParamName = "Vis Tramo2 Izq";
    private const string Tramo2PlanePrefix = "Tramo2_";

    private readonly struct PlaneSliceMetrics
    {
        public double MinS { get; init; }
        public double MaxS { get; init; }
        public double SliceMinZ { get; init; }
        public double SliceMaxZ { get; init; }
        public double SliceBotAvgZ { get; init; }
        public double SliceTopAvgZ { get; init; }
        public double SliceTopAvgY { get; init; }
        public bool FoundSlice { get; init; }
    }

    public static EditFamilyGeometryResponse Execute(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento activo no contiene un FamilyManager.");

        double defaultL2Meters = request.NumericValue.HasValue && request.NumericValue.Value > 0
            ? request.NumericValue.Value
            : 0.525;
        double defaultGapV2Meters = request.OffsetMeters ?? 0.0;
        double defaultThick2Meters = request.StartOffsetMeters.HasValue && request.StartOffsetMeters.Value > 0
            ? request.StartOffsetMeters.Value
            : 0.050;
        double defaultSlope2Percent = request.EndOffsetMeters ?? 1.81;

        double defaultL2Feet = UnitConverter.MetersToFeet(defaultL2Meters);
        double defaultGapV2Feet = UnitConverter.MetersToFeet(defaultGapV2Meters);
        double defaultThick2Feet = UnitConverter.MetersToFeet(defaultThick2Meters);
        double defaultSlope2Internal = UnitUtils.ConvertToInternalUnits(defaultSlope2Percent, UnitTypeId.Percentage);

        var planView = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.GenLevel != null && Math.Abs(v.ViewDirection.Z) > 0.99)
            ?? new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate)
            ?? throw new InvalidOperationException("No se encontró una vista de planta (ViewPlan) en la familia.");

        var attempts = new (string AlignStrategy, string JoinStrategy)[]
        {
            ("LinearOnly", "Auto"),
            ("LinearOnly", "Form+Form"),
            ("LinearOnly", "DedicatedVoid+Comb"),
            ("LinearAndAngular", "Auto")
        };
        var failureLogs = new List<string>();

        foreach (var (strategy, joinStrategy) in attempts)
        {
            using var tg = new TransactionGroup(doc, $"MCP: Unificar Barrera sobre msr Lateral Esviada ({strategy}/{joinStrategy})");
            tg.Start();

            try
            {
                string report = RunUnificationAttempt(
                    doc, planView,
                    defaultL2Feet, defaultGapV2Feet, defaultThick2Feet, defaultSlope2Internal,
                    defaultSlope2Percent, strategy, joinStrategy,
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
                RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral ({strategy}/{joinStrategy}) falló: {ex}");
                failureLogs.Add($"[{strategy}/{joinStrategy}] {ex.Message}");
                try { tg.RollBack(); } catch { }
            }
        }

        throw new InvalidOperationException(
            "No se pudo completar la unificación de la variante lateral esviada de 'Barrera sobre msr.rfa': " +
            string.Join(" || ", failureLogs));
    }

    private static FamilyParameter? FindParam(FamilyManager famMgr, string name) =>
        famMgr.Parameters.Cast<FamilyParameter>()
            .FirstOrDefault(p => string.Equals(p.Definition?.Name, name, StringComparison.OrdinalIgnoreCase));

    private static FamilyParameter RequireParam(FamilyManager famMgr, string name) =>
        FindParam(famMgr, name)
        ?? throw new InvalidOperationException($"No se encontró el parámetro '{name}' en la familia.");

    private static string RunUnificationAttempt(
        Document doc,
        ViewPlan planView,
        double defaultL2Feet,
        double defaultGapV2Feet,
        double defaultThick2Feet,
        double defaultSlope2Internal,
        double defaultSlope2Percent,
        string strategy,
        string joinStrategy,
        out List<ElementId> createdIds)
    {
        var localIds = new List<ElementId>();
        createdIds = localIds;

        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento activo no contiene un FamilyManager.");

        var pLength = RequireParam(famMgr, "Length");
        var pL1 = RequireParam(famMgr, "L1");
        var pSkewAngle = RequireParam(famMgr, "Skew Angle");
        var pFootingWidth = RequireParam(famMgr, "Footing Width");
        var pGapV = RequireParam(famMgr, "Gap V");
        var pThicknessL = RequireParam(famMgr, "Thickness L");
        var pThicknessR = RequireParam(famMgr, "Thickness R");
        var pSlope = RequireParam(famMgr, "Slope");
        var pFlip = RequireParam(famMgr, "Flip");
        var pZapata = RequireParam(famMgr, "Zapata");
        var pManitoba = RequireParam(famMgr, "Manitoba");
        var pHeight = RequireParam(famMgr, "Height");
        var pTopWidth = RequireParam(famMgr, "Top Width");
        var pBaseWidth = RequireParam(famMgr, "Base Width");
        var pMaterial = FindParam(famMgr, "Structural Material");

        double currentLenFeet = famMgr.CurrentType?.AsDouble(pLength) ?? UnitConverter.MetersToFeet(1.0);
        if (currentLenFeet <= 1e-4) currentLenFeet = UnitConverter.MetersToFeet(1.0);
        double currentL1Feet = famMgr.CurrentType?.AsDouble(pL1) ?? currentLenFeet;
        double currentSkewRad = famMgr.CurrentType?.AsDouble(pSkewAngle) ?? 0.0;
        double currentFwFeet = famMgr.CurrentType?.AsDouble(pFootingWidth) ?? UnitConverter.MetersToFeet(1.0);

        // 1. Localizar planos de referencia base
        var allRefPlanes = new FilteredElementCollector(doc)
            .OfClass(typeof(ReferencePlane))
            .Cast<ReferencePlane>()
            .ToList();

        var rpOriginX = allRefPlanes.FirstOrDefault(r =>
            r.Name.Equals("Center (Left/Right)", StringComparison.OrdinalIgnoreCase))
            ?? allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && Math.Abs(r.BubbleEnd.X) < 1e-4 && r.Pinned)
            ?? throw new InvalidOperationException("No se encontró el plano origen 'Center (Left/Right)'.");

        var rpOriginY = allRefPlanes.FirstOrDefault(r =>
            r.Name.Equals("Center (Front/Back)", StringComparison.OrdinalIgnoreCase))
            ?? allRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && Math.Abs(r.BubbleEnd.Y) < 1e-4 && r.Pinned)
            ?? throw new InvalidOperationException("No se encontró el plano origen 'Center (Front/Back)'.");

        var rpL1End = ResolveVerticalPlaneFromDim(doc, allRefPlanes, rpOriginX, "L1", currentL1Feet)
            ?? throw new InvalidOperationException("No se encontró el plano vertical controlado por 'L1'.");

        var (rpLeftSkew, rpRightSkew) = ResolveSkewEndPlanes(doc, allRefPlanes, currentLenFeet, currentSkewRad, currentFwFeet);

        // 2. Identificar sólidos y vacío originales, además de posibles restos de ejecuciones previas
        bool IsVisibleBy(Element el, FamilyParameter? fp)
        {
            if (fp == null) return false;
            var vp = el.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
            return vp != null && famMgr.GetAssociatedFamilyParameter(vp)?.Id == fp.Id;
        }

        bool UsesTramo2Profile(SweptBlend s)
        {
            if (!s.IsSolid) return false;
            bool IsT2Sym(FamilySymbol? sym)
            {
                if (sym == null) return false;
                if (sym.Family.Name.Equals(OverTopProfileFamilyName, StringComparison.OrdinalIgnoreCase))
                    return true;
                var tp = sym.LookupParameter("Thickness");
                string? thickName = tp != null ? famMgr.GetAssociatedFamilyParameter(tp)?.Definition?.Name : null;
                if (string.Equals(thickName, "Thickness L2", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(thickName, "Thickness R2", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                string sName = sym.Name ?? string.Empty;
                return sName.EndsWith(" L2", StringComparison.OrdinalIgnoreCase) ||
                       sName.EndsWith(" R2", StringComparison.OrdinalIgnoreCase);
            }

            var s1 = s.BottomProfileSymbol?.Profile
                ?? (doc.GetElement(s.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol);
            var s2 = s.TopProfileSymbol?.Profile
                ?? (doc.GetElement(s.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol);
            return IsT2Sym(s1) || IsT2Sym(s2);
        }

        var allSweptBlends = new FilteredElementCollector(doc)
            .OfClass(typeof(SweptBlend))
            .Cast<SweptBlend>()
            .ToList();

        var sbZapata = allSweptBlends.FirstOrDefault(s => s.IsSolid && IsVisibleBy(s, pZapata))
            ?? throw new InvalidOperationException("No se encontró el SweptBlend de la zapata ('Zapata').");

        var zapataVoidIds = new HashSet<ElementId>();
        if (sbZapata.Combinations != null)
        {
            foreach (GeomCombination gc in sbZapata.Combinations)
            {
                foreach (CombinableElement ce in gc.AllMembers)
                {
                    if (ce is GenericForm gf && !gf.IsSolid)
                        zapataVoidIds.Add(gf.Id);
                }
            }
        }

        bool HasCombinationWithVoid(SweptBlend s, HashSet<ElementId> voidSet)
        {
            if (s.Combinations == null || voidSet.Count == 0) return false;
            foreach (GeomCombination gc in s.Combinations)
            {
                foreach (CombinableElement ce in gc.AllMembers)
                {
                    if (voidSet.Contains(ce.Id))
                        return true;
                }
            }
            return false;
        }

        var pOldVisDer = FindParam(famMgr, VisRightParamName);
        var pOldVisIzq = FindParam(famMgr, VisLeftParamName);

        var tramo2Planes = allRefPlanes
            .Where(rp => rp.Name.StartsWith(Tramo2PlanePrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var tramo2PlaneIds = tramo2Planes.Select(rp => rp.Id).ToHashSet();

        var sbLarge = allSweptBlends
            .Where(s => s.IsSolid &&
                        s.Id != sbZapata.Id &&
                        !UsesTramo2Profile(s) &&
                        (IsVisibleBy(s, pManitoba) || IsVisibleBy(s, pOldVisDer) || IsVisibleBy(s, pOldVisIzq)))
            .OrderByDescending(s => HasCombinationWithVoid(s, zapataVoidIds))
            .ThenByDescending(s => IsVisibleBy(s, pManitoba))
            .ThenByDescending(s => IsVisibleBy(s, pOldVisDer))
            .ThenBy(s => s.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el SweptBlend de la barrera principal ('Manitoba').");

        var origVoidIds = new HashSet<ElementId>(zapataVoidIds);
        if (tramo2Planes.Count == 0 && sbLarge.Combinations != null)
        {
            foreach (GeomCombination gc in sbLarge.Combinations)
            {
                foreach (CombinableElement ce in gc.AllMembers)
                {
                    if (ce is GenericForm gf && !gf.IsSolid)
                        origVoidIds.Add(gf.Id);
                }
            }
        }

        var oldFormIds = new HashSet<ElementId>();
        var oldRefLineIds = new HashSet<ElementId>();
        var oldDimIds = new HashSet<ElementId>();
        var oldPlaneIds = new HashSet<ElementId>();

        foreach (var s in allSweptBlends)
        {
            if (s.Id == sbZapata.Id || s.Id == sbLarge.Id)
                continue;

            if (!s.IsSolid && !origVoidIds.Contains(s.Id))
            {
                oldFormIds.Add(s.Id);
            }
            else if (UsesTramo2Profile(s) ||
                IsVisibleBy(s, pManitoba) ||
                IsVisibleBy(s, pOldVisDer) ||
                IsVisibleBy(s, pOldVisIzq))
            {
                oldFormIds.Add(s.Id);
            }
        }

        foreach (var ext in new FilteredElementCollector(doc).OfClass(typeof(Extrusion)).Cast<Extrusion>())
        {
            if (!ext.IsSolid && !origVoidIds.Contains(ext.Id))
                oldFormIds.Add(ext.Id);
        }

        if (tramo2PlaneIds.Count > 0)
        {
            foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (d.References == null) continue;
                foreach (Reference r in d.References)
                {
                    if (tramo2PlaneIds.Contains(r.ElementId))
                    {
                        oldDimIds.Add(d.Id);
                        break;
                    }
                }
            }
            foreach (ModelCurve mc in new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().OfType<ModelCurve>())
            {
                if (!mc.IsReferenceLine || mc.GeometryCurve is not Line ml || !ml.IsBound) continue;
                double minY = Math.Min(ml.GetEndPoint(0).Y, ml.GetEndPoint(1).Y);
                double maxY = Math.Max(ml.GetEndPoint(0).Y, ml.GetEndPoint(1).Y);
                if (maxY - minY > UnitConverter.MetersToFeet(1.0))
                    oldRefLineIds.Add(mc.Id);
            }
            foreach (var rpId in tramo2PlaneIds)
                oldPlaneIds.Add(rpId);
        }

        // 3. Analizar símbolos, offsets y parámetros de sbLarge antes de modificar nada
        FamilySymbol symLarge1 = sbLarge.BottomProfileSymbol?.Profile
            ?? (doc.GetElement(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol)
            ?? throw new InvalidOperationException("No se pudo resolver Profile1Symbol de la barrera principal.");
        FamilySymbol symLarge2 = sbLarge.TopProfileSymbol?.Profile
            ?? (doc.GetElement(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol)
            ?? symLarge1;

        var p1LargeY = sbLarge.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y);
        var p2LargeY = sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y);
        bool gapVAtMinX = p1LargeY != null && famMgr.GetAssociatedFamilyParameter(p1LargeY)?.Id == pGapV.Id;
        bool gapVAtMaxX = p2LargeY != null && famMgr.GetAssociatedFamilyParameter(p2LargeY)?.Id == pGapV.Id;

        string ResolveThickName(FamilySymbol sym, string fallback)
        {
            var tp = sym.LookupParameter("Thickness");
            return (tp != null ? famMgr.GetAssociatedFamilyParameter(tp)?.Definition?.Name : null) ?? fallback;
        }
        string minThickName = ResolveThickName(symLarge1, "Thickness L");
        string maxThickName = ResolveThickName(symLarge2, "Thickness R");
        string minTopTerm = gapVAtMinX ? $"Gap V + {minThickName}" : minThickName;
        string maxTopTerm = gapVAtMaxX ? $"Gap V + {maxThickName}" : maxThickName;

        string topRefDerFormula = $"{maxTopTerm} + (({minTopTerm}) - ({maxTopTerm})) * (0.5 * Footing Width * tan(Skew Angle)) / L1";
        string topRefIzqFormula = $"{minTopTerm} + (({maxTopTerm}) - ({minTopTerm})) * (0.5 * Footing Width * tan(Skew Angle)) / L1";
        string slopeDiffDerFormula = $"(({maxTopTerm}) - ({minTopTerm})) / L1 - Gap V2 * cos(Skew Angle) / L2";
        string slopeDiffIzqFormula = $"(({maxTopTerm}) - ({minTopTerm})) / L1 + Gap V2 * cos(Skew Angle) / L2";

        // Registrar fórmulas del perfil anidado (solo lectura) para trazabilidad de 'Slope'
        try
        {
            Document? profDoc = doc.EditFamily(symLarge2.Family);
            if (profDoc != null)
            {
                try
                {
                    var pfList = profDoc.FamilyManager.Parameters.Cast<FamilyParameter>()
                        .Where(fp => !string.IsNullOrEmpty(fp.Formula))
                        .Select(fp => $"{fp.Definition?.Name}='{fp.Formula}'")
                        .ToList();
                    RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral Perfil '{symLarge2.Family.Name}' fórmulas: {string.Join("; ", pfList)}");
                }
                finally
                {
                    profDoc.Close(false);
                }
            }
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"Aviso al inspeccionar perfil anidado: {ex.Message}");
        }

        double marginFeet = UnitConverter.MetersToFeet(0.05);
        double voidYHalfInit = Math.Max(UnitConverter.MetersToFeet(0.85), 0.5 * currentFwFeet + UnitConverter.MetersToFeet(0.35));

        var overTopBaseSymbol = EnsureManitobaOverTopBaseSymbol(doc, symLarge2.Family);
        var topCutBaseSymbol = SoporteBarandaUnifier.EnsureTopCutProfileBaseSymbol(doc, symLarge2.Family);

        ElementId sbLargeLeftId;
        ElementId sbRightId;
        ElementId sbLeftId;
        ElementId voidRightId;
        ElementId voidLeftId;
        ElementId voidLargeLeftId;
        ElementId voidTopDerId;
        ElementId voidTopIzqId;
        ElementId combRightId;
        ElementId combLeftId;

        FamilyParameter pL2, pGapV2, pThicknessL2, pThicknessR2, pSlope2, pTramo2Izq;
        FamilyParameter pVisDer, pVisIzq;

        ReferencePlane rpVoidTopY, rpVoidBotY;
        ReferencePlane rpRStartVert, rpREndVert, rpRVoidOuterLeft, rpRVoidOuterRight, rpTramo2RightEndSkew;
        ReferencePlane rpLStartVert, rpLEndVert, rpLVoidOuterLeft, rpLVoidOuterRight, rpTramo2LeftEndSkew;
        ReferencePlane rpLargeVoidLeftOuter, rpLargeVoidRightOuter;

        // 4. Transacción principal: parámetros, tipos, perfiles L2/R2, planos, SweptBlends y Voids
        using (var trans = new Transaction(doc, $"MCP: Crear y unir geometría paramétrica Tramo 2 esviado ({strategy})"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new BarreraMsrUnifier.RollbackOnErrorFailuresPreprocessor());
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            // 4.1 Parámetros visibles al usuario (Instance)
            pL2 = FindParam(famMgr, "L2") ?? famMgr.AddParameter("L2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pL2.Formula)) famMgr.SetFormula(pL2, null);

            pGapV2 = FindParam(famMgr, "Gap V2") ?? famMgr.AddParameter("Gap V2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pGapV2.Formula)) famMgr.SetFormula(pGapV2, null);

            pThicknessL2 = FindParam(famMgr, "Thickness L2") ?? famMgr.AddParameter("Thickness L2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pThicknessL2.Formula)) famMgr.SetFormula(pThicknessL2, null);

            pThicknessR2 = FindParam(famMgr, "Thickness R2") ?? famMgr.AddParameter("Thickness R2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pThicknessR2.Formula)) famMgr.SetFormula(pThicknessR2, null);

            pSlope2 = FindParam(famMgr, "Slope 2") ?? famMgr.AddParameter("Slope 2", GroupTypeId.Geometry, SpecTypeId.Slope, true);
            if (!string.IsNullOrEmpty(pSlope2.Formula)) famMgr.SetFormula(pSlope2, null);

            pTramo2Izq = FindParam(famMgr, Tramo2LeftToggleParamName)
                ?? famMgr.AddParameter(Tramo2LeftToggleParamName, GroupTypeId.Visibility, SpecTypeId.Boolean.YesNo, true);
            if (!string.IsNullOrEmpty(pTramo2Izq.Formula)) famMgr.SetFormula(pTramo2Izq, null);

            var pMargin = FindParam(famMgr, "Margen Corte Tramo 2")
                ?? famMgr.AddParameter("Margen Corte Tramo 2", GroupTypeId.Constraints, SpecTypeId.Length, false);
            if (!string.IsNullOrEmpty(pMargin.Formula)) famMgr.SetFormula(pMargin, null);

            var pVoidHalfY = FindParam(famMgr, "Void Half Y")
                ?? famMgr.AddParameter("Void Half Y", GroupTypeId.Constraints, SpecTypeId.Length, false);
            if (!string.IsNullOrEmpty(pVoidHalfY.Formula)) famMgr.SetFormula(pVoidHalfY, null);

            var pCutUBack = FindParam(famMgr, "Cut U Back")
                ?? famMgr.AddParameter("Cut U Back", GroupTypeId.Constraints, SpecTypeId.Length, false);
            if (!string.IsNullOrEmpty(pCutUBack.Formula)) famMgr.SetFormula(pCutUBack, null);

            var pCutVDatum = FindParam(famMgr, "Cut V Datum")
                ?? famMgr.AddParameter("Cut V Datum", GroupTypeId.Constraints, SpecTypeId.Length, false);
            if (!string.IsNullOrEmpty(pCutVDatum.Formula)) famMgr.SetFormula(pCutVDatum, null);

            // 4.2 Limpiar elementos obsoletos previos por orden de dependencia y eliminar tipo m=525mm
            if (oldFormIds.Count > 0 || oldRefLineIds.Count > 0 || oldDimIds.Count > 0 || oldPlaneIds.Count > 0)
            {
                var allPrevCombinable = oldFormIds.Concat(oldRefLineIds);
                var toSeparate = new CombinableElementArray();
                foreach (var id in allPrevCombinable)
                {
                    if (doc.GetElement(id) is CombinableElement ce && ce.Combinations != null && !ce.Combinations.IsEmpty)
                        toSeparate.Append(ce);
                }
                if (toSeparate.Size > 0)
                {
                    doc.SeparateElements(toSeparate);
                    doc.Regenerate();
                }

                SoporteBarandaUnifier.SafeDeleteBatch(doc, oldFormIds, tolerateUnremovable: false);
                SoporteBarandaUnifier.SafeDeleteBatch(doc, oldRefLineIds, tolerateUnremovable: true);
                SoporteBarandaUnifier.SafeDeleteBatch(doc, oldDimIds, tolerateUnremovable: true);
                SoporteBarandaUnifier.SafeDeleteBatch(doc, oldPlaneIds, tolerateUnremovable: true);

                if ((sbLarge.Combinations == null || sbLarge.Combinations.IsEmpty) && origVoidIds.Count > 0)
                {
                    var restoreArr = new CombinableElementArray();
                    restoreArr.Append(sbLarge);
                    foreach (var vid in origVoidIds)
                    {
                        if (doc.GetElement(vid) is CombinableElement vce)
                            restoreArr.Append(vce);
                    }
                    if (restoreArr.Size >= 2)
                    {
                        doc.CombineElements(restoreArr);
                        doc.Regenerate();
                    }
                }
            }

            // Limpiar parámetros obsoletos de compensación coplanar de versiones anteriores si existían
            foreach (string legacyName in new[]
            {
                "Comp Coplanar Junc Der", "Comp Coplanar Fin Der",
                "Comp Coplanar Junc Izq", "Comp Coplanar Fin Izq",
                "SlopeDiff Tramo2 Der", "SlopeDiff Tramo2 Izq"
            })
            {
                if (FindParam(famMgr, legacyName) is { } pLeg)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(pLeg.Formula)) famMgr.SetFormula(pLeg, null);
                        famMgr.RemoveParameter(pLeg);
                    }
                    catch { }
                }
            }

            var obsType = famMgr.Types.Cast<FamilyType>()
                .FirstOrDefault(t => t.Name.Equals(ObsoleteTypeName, StringComparison.OrdinalIgnoreCase));
            if (obsType != null)
            {
                famMgr.CurrentType = obsType;
                famMgr.DeleteCurrentType();
            }

            var allTypes = famMgr.Types.Cast<FamilyType>().Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();
            foreach (var ft in allTypes)
            {
                famMgr.CurrentType = ft;
                famMgr.Set(pZapata, 1);
                famMgr.Set(pManitoba, 1);
                famMgr.Set(pMargin, marginFeet);
                famMgr.Set(pVoidHalfY, voidYHalfInit);
                famMgr.Set(pCutUBack, UnitConverter.MetersToFeet(0.65));
                famMgr.Set(pCutVDatum, UnitConverter.MetersToFeet(1.50));
                famMgr.Set(pL2, defaultL2Feet);
                famMgr.Set(pGapV2, defaultGapV2Feet);
                famMgr.Set(pThicknessL2, defaultThick2Feet);
                famMgr.Set(pThicknessR2, defaultThick2Feet);
                famMgr.Set(pSlope2, defaultSlope2Internal);
                famMgr.Set(pTramo2Izq, 0);
            }

            var unifiedType = famMgr.Types.Cast<FamilyType>()
                .FirstOrDefault(t => t.Name.Equals(UnifiedTypeName, StringComparison.OrdinalIgnoreCase))
                ?? famMgr.Types.Cast<FamilyType>().FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name))
                ?? throw new InvalidOperationException("No quedó ningún tipo de familia válido tras eliminar el obsoleto.");
            famMgr.CurrentType = unifiedType;

            // 4.3 Parámetros auxiliares con fórmulas (Constraints)
            var pDistCorte = FindParam(famMgr, "Dist Corte Tramo 2")
                ?? famMgr.AddParameter("Dist Corte Tramo 2", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pDistCorte, "Footing Width * tan(Skew Angle) + Margen Corte Tramo 2");

            var pDistExt = FindParam(famMgr, "Dist Ext Tramo 2")
                ?? famMgr.AddParameter("Dist Ext Tramo 2", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pDistExt, "L2 / cos(Skew Angle) + Margen Corte Tramo 2");

            pVisDer = FindParam(famMgr, VisRightParamName)
                ?? famMgr.AddParameter(VisRightParamName, GroupTypeId.Constraints, SpecTypeId.Boolean.YesNo, true);
            famMgr.SetFormula(pVisDer, $"and({pManitoba.Definition?.Name ?? "Manitoba"}, not({Tramo2LeftToggleParamName}))");

            pVisIzq = FindParam(famMgr, VisLeftParamName)
                ?? famMgr.AddParameter(VisLeftParamName, GroupTypeId.Constraints, SpecTypeId.Boolean.YesNo, true);
            famMgr.SetFormula(pVisIzq, $"and({pManitoba.Definition?.Name ?? "Manitoba"}, {Tramo2LeftToggleParamName})");

            var pTopRefDer = FindParam(famMgr, "TopRef Tramo2 Der")
                ?? famMgr.AddParameter("TopRef Tramo2 Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pTopRefDer, topRefDerFormula);

            var pTopRefIzq = FindParam(famMgr, "TopRef Tramo2 Izq")
                ?? famMgr.AddParameter("TopRef Tramo2 Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pTopRefIzq, topRefIzqFormula);

            var pExtrapGV2 = FindParam(famMgr, "Extrap GV2 Tramo 2")
                ?? famMgr.AddParameter("Extrap GV2 Tramo 2", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pExtrapGV2, "Gap V2 * (0.5 * Footing Width * sin(Skew Angle) + Margen Corte Tramo 2 * cos(Skew Angle)) / L2");

            // Compensación exacta de Slope (+Base Width * Slope) para Comp Slope Tramo 2 y Top Slope1 Add
            var pCompSlope = FindParam(famMgr, "Comp Slope Tramo 2")
                ?? famMgr.AddParameter("Comp Slope Tramo 2", GroupTypeId.Constraints, SpecTypeId.Length, true);
            var pTopSlope1Add = FindParam(famMgr, "Top Slope1 Add")
                ?? famMgr.AddParameter("Top Slope1 Add", GroupTypeId.Constraints, SpecTypeId.Length, true);
            {
                double baseWFeet = pBaseWidth != null
                    ? (famMgr.CurrentType?.AsDouble(pBaseWidth) ?? UnitConverter.MetersToFeet(0.45))
                    : UnitConverter.MetersToFeet(0.45);
                double origSlope1 = famMgr.CurrentType?.AsDouble(pSlope) ?? 0.0;
                double origSlope2 = famMgr.CurrentType?.AsDouble(pSlope2) ?? defaultSlope2Internal;
                double testSlope1 = Math.Abs(origSlope1) < 1e-6 ? UnitUtils.ConvertToInternalUnits(1.81, UnitTypeId.Percentage) : origSlope1;
                double testSlope2 = Math.Abs(testSlope1 - origSlope2) < 1e-6 ? UnitUtils.ConvertToInternalUnits(0.50, UnitTypeId.Percentage) : origSlope2;
                if (Math.Abs(testSlope1 - origSlope1) > 1e-9) famMgr.Set(pSlope, testSlope1);
                if (Math.Abs(testSlope2 - origSlope2) > 1e-9) famMgr.Set(pSlope2, testSlope2);

                double slope1Pct = UnitUtils.ConvertFromInternalUnits(testSlope1, UnitTypeId.Percentage);
                double slope2Pct = UnitUtils.ConvertFromInternalUnits(testSlope2, UnitTypeId.Percentage);
                double expectedCompFeet = baseWFeet * ((slope1Pct - slope2Pct) / 100.0);
                double expectedTopSlope1AddFeet = baseWFeet * (slope1Pct / 100.0);

                var compCandidates = new (string DiffFormula, string Slope1Formula)[]
                {
                    ("Base Width * (Slope - Slope 2)", "Base Width * Slope"),
                    ("Base Width * (tan(Slope) - tan(Slope 2))", "Base Width * tan(Slope)"),
                    ("Base Width * ((Slope - Slope 2) / 100%)", "Base Width * (Slope / 100%)"),
                    ("Base Width * ((Slope - Slope 2) / 1)", "Base Width * (Slope / 1)"),
                    ("Base Width * (Slope / 1 - Slope 2 / 1)", "Base Width * (Slope / 1)")
                };

                string? winningDiffFormula = null;
                foreach (var (diffCand, slope1Cand) in compCandidates)
                {
                    try
                    {
                        famMgr.SetFormula(pCompSlope, diffCand);
                        famMgr.SetFormula(pTopSlope1Add, slope1Cand);
                        doc.Regenerate();
                        double actualDiff = famMgr.CurrentType?.AsDouble(pCompSlope) ?? double.NaN;
                        double actualAdd = famMgr.CurrentType?.AsDouble(pTopSlope1Add) ?? double.NaN;
                        RevitExternalEventHandler.LogTrace(
                            $"BarreraMsrSkewedLateral CompSlope prueba '{diffCand}' -> diff={UnitConverter.FeetToMeters(actualDiff) * 1000:F2}mm (esp {UnitConverter.FeetToMeters(expectedCompFeet) * 1000:F2}mm), add={UnitConverter.FeetToMeters(actualAdd) * 1000:F2}mm (esp {UnitConverter.FeetToMeters(expectedTopSlope1AddFeet) * 1000:F2}mm).");
                        if (Math.Abs(actualDiff - expectedCompFeet) < UnitConverter.MetersToFeet(0.0005) &&
                            Math.Abs(actualAdd - expectedTopSlope1AddFeet) < UnitConverter.MetersToFeet(0.0005))
                        {
                            winningDiffFormula = diffCand;
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral CompSlope '{diffCand}' rechazada: {ex.Message}");
                    }
                }

                if (Math.Abs(testSlope1 - origSlope1) > 1e-9) famMgr.Set(pSlope, origSlope1);
                if (Math.Abs(testSlope2 - origSlope2) > 1e-9) famMgr.Set(pSlope2, origSlope2);

                if (winningDiffFormula == null)
                    throw new InvalidOperationException("No se encontró una fórmula válida de Revit para compensar 'Base Width * (Slope - Slope 2)' y 'Base Width * Slope'.");
            }

            // Parámetros del sólido coplanar de Tramo 2 (0.000 mm de desfase en caras inclinadas y laterales)
            // y del Void SweptBlend superior abisagrado al esviaje (Gap V2 = 0 -> corona 100% horizontal)
            string hParamName = pHeight.Definition?.Name ?? "Height";
            var pSlopeTop1 = FindParam(famMgr, "Slope Top 1")
                ?? famMgr.AddParameter("Slope Top 1", GroupTypeId.Constraints, SpecTypeId.Number, true);
            famMgr.SetFormula(pSlopeTop1, $"(({maxTopTerm}) - ({minTopTerm})) / L1");

            var pDerJuncY = FindParam(famMgr, "Gap V Junta Der")
                ?? famMgr.AddParameter("Gap V Junta Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pDerJuncY, "TopRef Tramo2 Der - Thickness L2 + Comp Slope Tramo 2 - Slope Top 1 * (0.5 * Footing Width * tan(Skew Angle) + Margen Corte Tramo 2)");

            var pDerEndY = FindParam(famMgr, "Gap V2 Fin Der")
                ?? famMgr.AddParameter("Gap V2 Fin Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pDerEndY, "TopRef Tramo2 Der - Thickness R2 + Comp Slope Tramo 2 + Slope Top 1 * (L2 / cos(Skew Angle) + 0.5 * Footing Width * tan(Skew Angle) + Margen Corte Tramo 2)");

            var pIzqJuncY = FindParam(famMgr, "Gap V Junta Izq")
                ?? famMgr.AddParameter("Gap V Junta Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pIzqJuncY, "TopRef Tramo2 Izq - Thickness R2 + Comp Slope Tramo 2 + Slope Top 1 * (0.5 * Footing Width * tan(Skew Angle) + Margen Corte Tramo 2)");

            var pIzqEndY = FindParam(famMgr, "Gap V2 Fin Izq")
                ?? famMgr.AddParameter("Gap V2 Fin Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pIzqEndY, "TopRef Tramo2 Izq - Thickness L2 + Comp Slope Tramo 2 - Slope Top 1 * (L2 / cos(Skew Angle) + 0.5 * Footing Width * tan(Skew Angle) + Margen Corte Tramo 2)");

            var pCutUFront = FindParam(famMgr, "Cut U Front")
                ?? famMgr.AddParameter("Cut U Front", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pCutUFront, "L2 + Footing Width * tan(Skew Angle) + Cut U Back");

            var pZJuncYNegDer = FindParam(famMgr, "Z Junc YNeg Der")
                ?? famMgr.AddParameter("Z Junc YNeg Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncYNegDer, $"{hParamName} + TopRef Tramo2 Der + Top Slope1 Add + Slope Top 1 * Void Half Y * tan(Skew Angle)");

            var pZJuncYPosDer = FindParam(famMgr, "Z Junc YPos Der")
                ?? famMgr.AddParameter("Z Junc YPos Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncYPosDer, $"{hParamName} + TopRef Tramo2 Der + Top Slope1 Add - Slope Top 1 * Void Half Y * tan(Skew Angle)");

            var pDropSDer = FindParam(famMgr, "DropS Der")
                ?? famMgr.AddParameter("DropS Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pDropSDer, "Gap V2");

            var pHCutBackDer = FindParam(famMgr, "H Cut Back Der")
                ?? famMgr.AddParameter("H Cut Back Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pHCutBackDer, "Cut V Datum - Cut U Back * (DropS Der / L2)");

            var pHCutFrontDer = FindParam(famMgr, "H Cut Front Der")
                ?? famMgr.AddParameter("H Cut Front Der", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pHCutFrontDer, "Cut V Datum + Cut U Front * (DropS Der / L2)");

            var pZJuncYNegIzq = FindParam(famMgr, "Z Junc YNeg Izq")
                ?? famMgr.AddParameter("Z Junc YNeg Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncYNegIzq, $"{hParamName} + TopRef Tramo2 Izq + Top Slope1 Add + Slope Top 1 * Void Half Y * tan(Skew Angle)");

            var pZJuncYPosIzq = FindParam(famMgr, "Z Junc YPos Izq")
                ?? famMgr.AddParameter("Z Junc YPos Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pZJuncYPosIzq, $"{hParamName} + TopRef Tramo2 Izq + Top Slope1 Add - Slope Top 1 * Void Half Y * tan(Skew Angle)");

            var pDropSIzq = FindParam(famMgr, "DropS Izq")
                ?? famMgr.AddParameter("DropS Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pDropSIzq, "Gap V2");

            var pHCutBackIzq = FindParam(famMgr, "H Cut Back Izq")
                ?? famMgr.AddParameter("H Cut Back Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pHCutBackIzq, "Cut V Datum - Cut U Back * (DropS Izq / L2)");

            var pHCutFrontIzq = FindParam(famMgr, "H Cut Front Izq")
                ?? famMgr.AddParameter("H Cut Front Izq", GroupTypeId.Constraints, SpecTypeId.Length, true);
            famMgr.SetFormula(pHCutFrontIzq, "Cut V Datum + Cut U Front * (DropS Izq / L2)");

            doc.Regenerate();

            // 4.5 Duplicar símbolos OverTop para L2 / R2 y cuñas de corte superior esviado
            var symL2 = GetOrCreateManitobaOverTopSymbol(doc, famMgr, symLarge2, overTopBaseSymbol, $"{OverTopProfileFamilyName} L2", pThicknessL2, pSlope2);
            var symR2 = GetOrCreateManitobaOverTopSymbol(doc, famMgr, symLarge2, overTopBaseSymbol, $"{OverTopProfileFamilyName} R2", pThicknessR2, pSlope2);
            var symCutDer = SoporteBarandaUnifier.GetOrCreateTopCutProfileSymbol(doc, famMgr, topCutBaseSymbol, "AVP-Perfil Corte Top Tramo2 Der", pCutUFront, pCutUBack, pHCutBackDer, pHCutFrontDer);
            var symCutIzq = SoporteBarandaUnifier.GetOrCreateTopCutProfileSymbol(doc, famMgr, topCutBaseSymbol, "AVP-Perfil Corte Top Tramo2 Izq", pCutUFront, pCutUBack, pHCutBackIzq, pHCutFrontIzq);
            doc.Regenerate();

            // Releer valores activos exactos para crear los planos en posición exacta
            currentLenFeet = famMgr.CurrentType?.AsDouble(pLength) ?? currentLenFeet;
            currentL1Feet = famMgr.CurrentType?.AsDouble(pL1) ?? currentL1Feet;
            currentSkewRad = famMgr.CurrentType?.AsDouble(pSkewAngle) ?? currentSkewRad;
            currentFwFeet = famMgr.CurrentType?.AsDouble(pFootingWidth) ?? currentFwFeet;

            // Normal orientada en +X de los cortes esviados
            XYZ skewN = new XYZ(rpRightSkew.Normal.X, rpRightSkew.Normal.Y, 0.0).Normalize();
            if (skewN.X < 0) skewN = -skewN;

            double cosS = Math.Cos(currentSkewRad);
            double tanS = Math.Tan(currentSkewRad);
            double fwTan = currentFwFeet * tanS;

            double xRStart = currentL1Feet - fwTan - marginFeet;
            double xREnd = currentL1Feet + defaultL2Feet / cosS + marginFeet;
            double xLStart = -defaultL2Feet / cosS - marginFeet;
            double xLEnd = fwTan + marginFeet;

            double voidYHalf = voidYHalfInit;
            double voidOuterPad = Math.Max(UnitConverter.MetersToFeet(1.00), voidYHalf * 1.5);
            double largeVoidPad = Math.Max(UnitConverter.MetersToFeet(1.00), voidYHalf * 1.5);

            ReferencePlane MakeVertPlane(string name, double xCoord)
            {
                var rp = doc.FamilyCreate.NewReferencePlane(
                    new XYZ(xCoord, 3.0, 0.0),
                    new XYZ(xCoord, -3.0, 0.0),
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                localIds.Add(rp.Id);
                return rp;
            }

            ReferencePlane MakeHorizPlane(string name, double yCoord)
            {
                var rp = doc.FamilyCreate.NewReferencePlane(
                    new XYZ(currentL1Feet + 3.0, yCoord, 0.0),
                    new XYZ(-3.0, yCoord, 0.0),
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                localIds.Add(rp.Id);
                return rp;
            }

            ReferencePlane MakeParallelSkewPlane(string name, ReferencePlane srcPlane, double offsetAlongNFeet)
            {
                XYZ b = new XYZ(srcPlane.BubbleEnd.X, srcPlane.BubbleEnd.Y, 0.0) + skewN * offsetAlongNFeet;
                XYZ f = new XYZ(srcPlane.FreeEnd.X, srcPlane.FreeEnd.Y, 0.0) + skewN * offsetAlongNFeet;
                // Asegurar extensión amplia en Y para evitar fallos en arcos angulares o intersecciones
                XYZ dir = (f - b).Normalize();
                XYZ mid = (b + f) * 0.5;
                var rp = doc.FamilyCreate.NewReferencePlane(
                    mid - dir * 5.0,
                    mid + dir * 5.0,
                    XYZ.BasisZ,
                    planView);
                rp.Name = name;
                localIds.Add(rp.Id);
                return rp;
            }

            rpVoidTopY = MakeHorizPlane("Tramo2_Void_Y_Pos", voidYHalf);
            rpVoidBotY = MakeHorizPlane("Tramo2_Void_Y_Neg", -voidYHalf);

            rpRStartVert = MakeVertPlane("Tramo2_Der_Inicio_X", xRStart);
            rpREndVert = MakeVertPlane("Tramo2_Der_Fin_X", xREnd);
            rpLStartVert = MakeVertPlane("Tramo2_Izq_Inicio_X", xLStart);
            rpLEndVert = MakeVertPlane("Tramo2_Izq_Fin_X", xLEnd);

            rpRVoidOuterLeft = MakeVertPlane("Tramo2_Der_Void_Izq_X", xRStart - voidOuterPad);
            rpRVoidOuterRight = MakeVertPlane("Tramo2_Der_Void_Der_X", xREnd + voidOuterPad);
            rpLVoidOuterLeft = MakeVertPlane("Tramo2_Izq_Void_Izq_X", xLStart - voidOuterPad);
            rpLVoidOuterRight = MakeVertPlane("Tramo2_Izq_Void_Der_X", xLEnd + voidOuterPad);

            rpLargeVoidLeftOuter = MakeVertPlane("Tramo2_Large_Void_Izq_X", -largeVoidPad);
            rpLargeVoidRightOuter = MakeVertPlane("Tramo2_Large_Void_Der_X", currentL1Feet + largeVoidPad);

            rpTramo2RightEndSkew = MakeParallelSkewPlane("Tramo2_Der_Corte_Fin", rpRightSkew, defaultL2Feet);
            rpTramo2LeftEndSkew = MakeParallelSkewPlane("Tramo2_Izq_Corte_Fin", rpLeftSkew, -defaultL2Feet);

            doc.Regenerate();

            void AddDim(ReferencePlane a, ReferencePlane b, Line dimLine, FamilyParameter? labelParam, bool lockDim)
            {
                var ra = new ReferenceArray();
                ra.Append(a.GetReference());
                ra.Append(b.GetReference());
                var d = doc.FamilyCreate.NewLinearDimension(planView, dimLine, ra);
                if (labelParam != null)
                    d.FamilyLabel = labelParam;
                else if (lockDim)
                    d.IsLocked = true;
                localIds.Add(d.Id);
            }

            // Cotas en Y (vinculadas a Void Half Y al eje Y=0)
            AddDim(rpOriginY, rpVoidTopY, Line.CreateBound(new XYZ(-0.8, 0.0, 0.0), new XYZ(-0.8, voidYHalf, 0.0)), pVoidHalfY, false);
            AddDim(rpVoidBotY, rpOriginY, Line.CreateBound(new XYZ(-0.8, -voidYHalf, 0.0), new XYZ(-0.8, 0.0, 0.0)), pVoidHalfY, false);

            // Cotas paramétricas de extremos de SweptBlends
            AddDim(rpRStartVert, rpL1End, Line.CreateBound(new XYZ(xRStart, 1.8, 0.0), new XYZ(currentL1Feet, 1.8, 0.0)), pDistCorte, false);
            AddDim(rpL1End, rpREndVert, Line.CreateBound(new XYZ(currentL1Feet, 2.2, 0.0), new XYZ(xREnd, 2.2, 0.0)), pDistExt, false);
            AddDim(rpLStartVert, rpOriginX, Line.CreateBound(new XYZ(xLStart, 2.2, 0.0), new XYZ(0.0, 2.2, 0.0)), pDistExt, false);
            AddDim(rpOriginX, rpLEndVert, Line.CreateBound(new XYZ(0.0, 1.8, 0.0), new XYZ(xLEnd, 1.8, 0.0)), pDistCorte, false);

            // Cotas bloqueadas de bordes exteriores de vacíos
            AddDim(rpRVoidOuterLeft, rpRStartVert, Line.CreateBound(new XYZ(xRStart - voidOuterPad, -1.8, 0.0), new XYZ(xRStart, -1.8, 0.0)), null, true);
            AddDim(rpREndVert, rpRVoidOuterRight, Line.CreateBound(new XYZ(xREnd, -1.8, 0.0), new XYZ(xREnd + voidOuterPad, -1.8, 0.0)), null, true);
            AddDim(rpLVoidOuterLeft, rpLStartVert, Line.CreateBound(new XYZ(xLStart - voidOuterPad, -1.8, 0.0), new XYZ(xLStart, -1.8, 0.0)), null, true);
            AddDim(rpLEndVert, rpLVoidOuterRight, Line.CreateBound(new XYZ(xLEnd, -1.8, 0.0), new XYZ(xLEnd + voidOuterPad, -1.8, 0.0)), null, true);
            AddDim(rpLargeVoidLeftOuter, rpOriginX, Line.CreateBound(new XYZ(-largeVoidPad, -2.2, 0.0), new XYZ(0.0, -2.2, 0.0)), null, true);
            AddDim(rpL1End, rpLargeVoidRightOuter, Line.CreateBound(new XYZ(currentL1Feet, -2.2, 0.0), new XYZ(currentL1Feet + largeVoidPad, -2.2, 0.0)), null, true);

            // Cotas perpendiculares 'L2' entre los cortes esviados
            XYZ midRightSkew = new XYZ((rpRightSkew.BubbleEnd.X + rpRightSkew.FreeEnd.X) * 0.5, (rpRightSkew.BubbleEnd.Y + rpRightSkew.FreeEnd.Y) * 0.5, 0.0);
            AddDim(rpRightSkew, rpTramo2RightEndSkew, Line.CreateBound(midRightSkew, midRightSkew + skewN * defaultL2Feet), pL2, false);

            XYZ midLeftSkew = new XYZ((rpLeftSkew.BubbleEnd.X + rpLeftSkew.FreeEnd.X) * 0.5, (rpLeftSkew.BubbleEnd.Y + rpLeftSkew.FreeEnd.Y) * 0.5, 0.0);
            AddDim(rpTramo2LeftEndSkew, rpLeftSkew, Line.CreateBound(midLeftSkew - skewN * defaultL2Feet, midLeftSkew), pL2, false);

            if (strategy == "LinearAndAngular" && Math.Abs(Math.Sin(currentSkewRad)) > 1e-4)
            {
                void AddSkewAngularDim(ReferencePlane vertPlane, double vertX, ReferencePlane skewPlane)
                {
                    XYZ sOrigin = new XYZ(skewPlane.BubbleEnd.X, skewPlane.BubbleEnd.Y, 0.0);
                    double c = skewN.DotProduct(sOrigin);
                    double yInt = (c - skewN.X * vertX) / skewN.Y;
                    XYZ center = new XYZ(vertX, yInt, 0.0);

                    XYZ uVert = yInt <= 0 ? XYZ.BasisY : -XYZ.BasisY;
                    XYZ sTangent = new XYZ(-skewN.Y, skewN.X, 0.0).Normalize();
                    if (sTangent.DotProduct(uVert) < 0) sTangent = -sTangent;

                    double r = UnitConverter.MetersToFeet(0.45);
                    XYZ p1 = center + uVert * r;
                    XYZ p2 = center + sTangent * r;
                    XYZ pMid = center + (uVert + sTangent).Normalize() * r;
                    var arc = Arc.Create(p1, p2, pMid);
                    var angDim = doc.FamilyCreate.NewAngularDimension(planView, arc, vertPlane.GetReference(), skewPlane.GetReference());
                    angDim.FamilyLabel = pSkewAngle;
                    localIds.Add(angDim.Id);
                }

                AddSkewAngularDim(rpREndVert, xREnd, rpTramo2RightEndSkew);
                AddSkewAngularDim(rpLStartVert, xLStart, rpTramo2LeftEndSkew);
            }

            doc.Regenerate();

            // 4.6 Crear los 2 SweptBlend (Derecho e Izquierdo)
            var sketchPlane = planView.SketchPlane
                ?? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));

            double largeAngle = sbLarge.get_Parameter(BuiltInParameter.PROFILE2_ANGLE)?.AsDouble() ?? 0.0;
            double largeOffX = sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_X)?.AsDouble() ?? 0.0;
            var largeMatP = sbLarge.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
            var largeMatAssoc = largeMatP != null ? famMgr.GetAssociatedFamilyParameter(largeMatP) : null;

            SweptBlend CreateSideSweptBlend(
                double xStart,
                double xEnd,
                FamilyParameter visParam,
                FamilyParameter p1OffsetY,
                FamilyParameter p2OffsetY)
            {
                Line pathGeom = Line.CreateBound(new XYZ(xStart, 0.0, 0.0), new XYZ(xEnd, 0.0, 0.0));
                var prof1 = doc.Application.Create.NewFamilySymbolProfile(symL2);
                var prof2 = doc.Application.Create.NewFamilySymbolProfile(symR2);
                prof1.Angle = largeAngle;
                prof2.Angle = largeAngle;
                prof1.XOffset = largeOffX;
                prof2.XOffset = largeOffX;

                var sbNew = doc.FamilyCreate.NewSweptBlend(true, pathGeom, sketchPlane, prof1, prof2);

                var visP = sbNew.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                if (visP != null && famMgr.CanElementParameterBeAssociated(visP))
                    famMgr.AssociateElementParameterToFamilyParameter(visP, visParam);

                var f1 = sbNew.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR);
                if (f1 != null && famMgr.CanElementParameterBeAssociated(f1))
                    famMgr.AssociateElementParameterToFamilyParameter(f1, pFlip);

                var f2 = sbNew.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR);
                if (f2 != null && famMgr.CanElementParameterBeAssociated(f2))
                    famMgr.AssociateElementParameterToFamilyParameter(f2, pFlip);

                var matP = sbNew.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                if (matP != null)
                {
                    if (largeMatAssoc != null && famMgr.CanElementParameterBeAssociated(matP))
                        famMgr.AssociateElementParameterToFamilyParameter(matP, largeMatAssoc);
                    else if (largeMatP != null && !matP.IsReadOnly)
                        matP.Set(largeMatP.AsElementId());
                    else if (pMaterial != null && famMgr.CanElementParameterBeAssociated(matP))
                        famMgr.AssociateElementParameterToFamilyParameter(matP, pMaterial);
                }

                var p1Y = sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y);
                if (p1Y != null && famMgr.CanElementParameterBeAssociated(p1Y))
                    famMgr.AssociateElementParameterToFamilyParameter(p1Y, p1OffsetY);

                var p2Y = sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y);
                if (p2Y != null && famMgr.CanElementParameterBeAssociated(p2Y))
                    famMgr.AssociateElementParameterToFamilyParameter(p2Y, p2OffsetY);

                return sbNew;
            }

            // 4.6b Crear gemelo izquierdo de la barrera principal (Vis Tramo2 Izq) y cambiar original a Vis Tramo2 Der
            var largeMatAssocP = sbLarge.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
            void CopyParamBindingOrValue(Parameter? srcP, Parameter? dstP)
            {
                if (srcP == null || dstP == null) return;
                var fp = famMgr.GetAssociatedFamilyParameter(srcP);
                if (fp != null && famMgr.CanElementParameterBeAssociated(dstP))
                {
                    famMgr.AssociateElementParameterToFamilyParameter(dstP, fp);
                    return;
                }
                if (dstP.IsReadOnly) return;
                switch (srcP.StorageType)
                {
                    case StorageType.Double:
                        dstP.Set(srcP.AsDouble());
                        break;
                    case StorageType.Integer:
                        dstP.Set(srcP.AsInteger());
                        break;
                    case StorageType.ElementId:
                        dstP.Set(srcP.AsElementId());
                        break;
                }
            }

            SweptBlend CreateLargeLeftSweptBlend()
            {
                Curve largePath = sbLarge.SelectedPath ?? Line.CreateBound(XYZ.Zero, new XYZ(currentL1Feet, 0.0, 0.0));
                XYZ p0 = largePath.GetEndPoint(0);
                XYZ p1 = largePath.GetEndPoint(1);
                bool forwardX = p1.X >= p0.X;
                double x0 = forwardX ? 0.0 : currentL1Feet;
                double x1 = forwardX ? currentL1Feet : 0.0;
                ReferencePlane rpCap0 = forwardX ? rpOriginX : rpL1End;
                ReferencePlane rpCap1 = forwardX ? rpL1End : rpOriginX;

                Line pathGeom = Line.CreateBound(new XYZ(x0, 0.0, 0.0), new XYZ(x1, 0.0, 0.0));
                var prof1 = doc.Application.Create.NewFamilySymbolProfile(symLarge1);
                var prof2 = doc.Application.Create.NewFamilySymbolProfile(symLarge2);
                prof1.Angle = sbLarge.get_Parameter(BuiltInParameter.PROFILE1_ANGLE)?.AsDouble() ?? largeAngle;
                prof2.Angle = largeAngle;
                prof1.XOffset = sbLarge.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_X)?.AsDouble() ?? largeOffX;
                prof2.XOffset = largeOffX;

                var sbNew = doc.FamilyCreate.NewSweptBlend(true, pathGeom, sketchPlane, prof1, prof2);

                var visP = sbNew.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                if (visP == null || !famMgr.CanElementParameterBeAssociated(visP))
                    throw new InvalidOperationException("No se pudo asociar la visibilidad de la barrera principal izquierda.");
                famMgr.AssociateElementParameterToFamilyParameter(visP, pVisIzq);

                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_X), sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_X));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_X), sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_X));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y), sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y), sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_ANGLE), sbNew.get_Parameter(BuiltInParameter.PROFILE1_ANGLE));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_ANGLE), sbNew.get_Parameter(BuiltInParameter.PROFILE2_ANGLE));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR), sbNew.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR), sbNew.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR));
                CopyParamBindingOrValue(largeMatAssocP, sbNew.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM));

                // Asegurar enlace explícito a 'Flip' y material si alguno no estuviera asociado
                var f1New = sbNew.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR);
                if (f1New != null && famMgr.GetAssociatedFamilyParameter(f1New) == null && famMgr.CanElementParameterBeAssociated(f1New))
                    famMgr.AssociateElementParameterToFamilyParameter(f1New, pFlip);
                var f2New = sbNew.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR);
                if (f2New != null && famMgr.GetAssociatedFamilyParameter(f2New) == null && famMgr.CanElementParameterBeAssociated(f2New))
                    famMgr.AssociateElementParameterToFamilyParameter(f2New, pFlip);

                doc.Regenerate();
                BarreraMsrUnifier.AlignSweptBlendEndCapsToPlanes(doc, planView, sbNew, rpCap0, rpCap1, x0, x1);
                return sbNew;
            }

            // Reasociar la barrera principal original al conjunto derecho ('Vis Tramo2 Der')
            var visLargeOrigP = sbLarge.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
            if (visLargeOrigP == null || !famMgr.CanElementParameterBeAssociated(visLargeOrigP))
                throw new InvalidOperationException("No se pudo asociar la visibilidad de la barrera principal derecha ('Vis Tramo2 Der').");
            famMgr.AssociateElementParameterToFamilyParameter(visLargeOrigP, pVisDer);

            var sbLargeLeft = CreateLargeLeftSweptBlend();
            sbLargeLeftId = sbLargeLeft.Id;
            createdIds.Add(sbLargeLeftId);

            var sbRight = CreateSideSweptBlend(xRStart, xREnd, pVisDer, pDerJuncY, pDerEndY);
            var sbLeft = CreateSideSweptBlend(xLStart, xLEnd, pVisIzq, pIzqEndY, pIzqJuncY);
            sbRightId = sbRight.Id;
            sbLeftId = sbLeft.Id;
            createdIds.Add(sbRightId);
            createdIds.Add(sbLeftId);

            doc.Regenerate();

            // Bloquear tapas extremas en X a los planos verticales
            BarreraMsrUnifier.AlignSweptBlendEndCapsToPlanes(doc, planView, sbRight, rpRStartVert, rpREndVert, xRStart, xREnd);
            BarreraMsrUnifier.AlignSweptBlendEndCapsToPlanes(doc, planView, sbLeft, rpLStartVert, rpLEndVert, xLStart, xLEnd);

            // 4.7 Crear los vacíos de corte independientes (Tramo 2 Der, Tramo 2 Izq y Principal Izq)
            double voidStartZ = UnitConverter.MetersToFeet(-3.0);
            double voidEndZ = UnitConverter.MetersToFeet(3.0);

            Extrusion CreateSkewVoidForSide(
                double xOuterLeft,
                ReferencePlane rpInnerLeftSkew,
                ReferencePlane rpInnerRightSkew,
                double xOuterRight)
            {
                double XOnPlane(ReferencePlane rp, double y)
                {
                    XYZ o = new XYZ(rp.BubbleEnd.X, rp.BubbleEnd.Y, 0.0);
                    return (skewN.X * o.X + skewN.Y * o.Y - skewN.Y * y) / skewN.X;
                }

                double xLBot = XOnPlane(rpInnerLeftSkew, -voidYHalf);
                double xLTop = XOnPlane(rpInnerLeftSkew, voidYHalf);
                double xRBot = XOnPlane(rpInnerRightSkew, -voidYHalf);
                double xRTop = XOnPlane(rpInnerRightSkew, voidYHalf);

                var profile = new CurveArrArray();

                void AddQuad(XYZ p0, XYZ p1, XYZ p2, XYZ p3)
                {
                    var ca = new CurveArray();
                    ca.Append(Line.CreateBound(p0, p1));
                    ca.Append(Line.CreateBound(p1, p2));
                    ca.Append(Line.CreateBound(p2, p3));
                    ca.Append(Line.CreateBound(p3, p0));
                    profile.Append(ca);
                }

                AddQuad(
                    new XYZ(xOuterLeft, -voidYHalf, 0.0),
                    new XYZ(xLBot, -voidYHalf, 0.0),
                    new XYZ(xLTop, voidYHalf, 0.0),
                    new XYZ(xOuterLeft, voidYHalf, 0.0));

                AddQuad(
                    new XYZ(xRBot, -voidYHalf, 0.0),
                    new XYZ(xOuterRight, -voidYHalf, 0.0),
                    new XYZ(xOuterRight, voidYHalf, 0.0),
                    new XYZ(xRTop, voidYHalf, 0.0));

                var voidExt = doc.FamilyCreate.NewExtrusion(false, profile, sketchPlane, voidEndZ);
                voidExt.StartOffset = voidStartZ;
                voidExt.EndOffset = voidEndZ;
                return voidExt;
            }

            var voidRight = CreateSkewVoidForSide(
                xRStart - voidOuterPad,
                rpRightSkew, rpTramo2RightEndSkew,
                xREnd + voidOuterPad);
            voidRightId = voidRight.Id;
            createdIds.Add(voidRightId);

            var voidLeft = CreateSkewVoidForSide(
                xLStart - voidOuterPad,
                rpTramo2LeftEndSkew, rpLeftSkew,
                xLEnd + voidOuterPad);
            voidLeftId = voidLeft.Id;
            createdIds.Add(voidLeftId);

            var voidLargeLeft = CreateSkewVoidForSide(
                -largeVoidPad,
                rpLeftSkew, rpRightSkew,
                currentL1Feet + largeVoidPad);
            voidLargeLeftId = voidLargeLeft.Id;
            createdIds.Add(voidLargeLeftId);

            doc.Regenerate();

            // 4.7b Vacíos superiores esviados (Void SweptBlend sobre rpRightSkew / rpLeftSkew)
            XYZ PointOnSkewAtY(ReferencePlane rpSkew, double yVal)
            {
                XYZ o = new XYZ(rpSkew.BubbleEnd.X, rpSkew.BubbleEnd.Y, 0.0);
                double xVal = (skewN.X * o.X + skewN.Y * o.Y - skewN.Y * yVal) / skewN.X;
                return new XYZ(xVal, yVal, 0.0);
            }

            XYZ pRightNeg = PointOnSkewAtY(rpRightSkew, -voidYHalf);
            XYZ pRightPos = PointOnSkewAtY(rpRightSkew, voidYHalf);
            XYZ pLeftNeg = PointOnSkewAtY(rpLeftSkew, -voidYHalf);
            XYZ pLeftPos = PointOnSkewAtY(rpLeftSkew, voidYHalf);

            bool negToPosMapsUAlongSkewN = true;
            double cutProfAngle = 0.0;
            using (var stProbe = new SubTransaction(doc))
            {
                stProbe.Start();
                var mcProbe = doc.FamilyCreate.NewModelCurve(Line.CreateBound(pRightNeg, pRightPos), sketchPlane);
                mcProbe.ChangeToReferenceLine();
                doc.Regenerate();
                var p1 = doc.Application.Create.NewFamilySymbolProfile(symCutDer);
                var p2 = doc.Application.Create.NewFamilySymbolProfile(symCutDer);
                var sbProbe = doc.FamilyCreate.NewSweptBlend(true, mcProbe.GeometryCurve.Reference, p1, p2);
                sbProbe.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y)?.Set(UnitConverter.MetersToFeet(1.0));
                sbProbe.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y)?.Set(UnitConverter.MetersToFeet(1.0));
                doc.Regenerate();

                Solid? probeSolid = sbProbe.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = true })?
                    .OfType<Solid>().FirstOrDefault(s => s.Volume > 1e-6);
                if (probeSolid != null)
                {
                    XYZ cen = probeSolid.ComputeCentroid();
                    if (cen.Z < 0.0)
                    {
                        cutProfAngle = Math.PI;
                        RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral TopCutProbe detectó cen.Z={UnitConverter.FeetToMeters(cen.Z):F3}m < 0 -> cutProfAngle=PI.");
                    }
                    double sCen = cen.X * skewN.X + cen.Y * skewN.Y;
                    double sJuncRight = midRightSkew.X * skewN.X + midRightSkew.Y * skewN.Y;
                    bool rawPlusUIsSkewN = sCen >= sJuncRight;
                    negToPosMapsUAlongSkewN = (cutProfAngle == 0.0) ? rawPlusUIsSkewN : !rawPlusUIsSkewN;
                    var bbProbe = sbProbe.get_BoundingBox(null);
                    RevitExternalEventHandler.LogTrace(
                        $"BarreraMsrSkewedLateral TopCutProbe(RefLine): cenZ={UnitConverter.FeetToMeters(cen.Z):F3}m, " +
                        $"dS={UnitConverter.FeetToMeters(sCen - sJuncRight):F3}m, Z=[{UnitConverter.FeetToMeters(bbProbe.Min.Z):F3},{UnitConverter.FeetToMeters(bbProbe.Max.Z):F3}]m, " +
                        $"negToPosU=+skewN:{negToPosMapsUAlongSkewN}, angle={cutProfAngle:F2}.");
                }
                stProbe.RollBack();
            }

            SweptBlend CreateAndAlignTopCutVoid(
                string sideTag,
                ReferencePlane rpSkewJunc,
                XYZ ptNeg,
                XYZ ptPos,
                bool wantPlusUAlongSkewN,
                FamilySymbol cutSym,
                FamilyParameter pZNeg,
                FamilyParameter pZPos)
            {
                bool useNegToPos = (wantPlusUAlongSkewN == negToPosMapsUAlongSkewN);
                XYZ pStart = useNegToPos ? ptNeg : ptPos;
                XYZ pEnd = useNegToPos ? ptPos : ptNeg;
                ReferencePlane rpEnd0Y = useNegToPos ? rpVoidBotY : rpVoidTopY;
                ReferencePlane rpEnd1Y = useNegToPos ? rpVoidTopY : rpVoidBotY;
                FamilyParameter pOff1 = useNegToPos ? pZNeg : pZPos;
                FamilyParameter pOff2 = useNegToPos ? pZPos : pZNeg;

                var mcPath = doc.FamilyCreate.NewModelCurve(Line.CreateBound(pStart, pEnd), sketchPlane);
                mcPath.ChangeToReferenceLine();
                localIds.Add(mcPath.Id);
                doc.Regenerate();

                var pathRef = mcPath.GeometryCurve.Reference
                    ?? throw new InvalidOperationException($"Referencia nula en ReferenceLine {sideTag}.");
                var ep0Ref = mcPath.GeometryCurve.GetEndPointReference(0)
                    ?? throw new InvalidOperationException($"Referencia extremo 0 nula en ReferenceLine {sideTag}.");
                var ep1Ref = mcPath.GeometryCurve.GetEndPointReference(1)
                    ?? throw new InvalidOperationException($"Referencia extremo 1 nula en ReferenceLine {sideTag}.");

                doc.FamilyCreate.NewAlignment(planView, rpSkewJunc.GetReference(), pathRef);
                doc.FamilyCreate.NewAlignment(planView, rpEnd0Y.GetReference(), ep0Ref);
                doc.FamilyCreate.NewAlignment(planView, rpEnd1Y.GetReference(), ep1Ref);
                doc.Regenerate();

                var prof1 = doc.Application.Create.NewFamilySymbolProfile(cutSym);
                var prof2 = doc.Application.Create.NewFamilySymbolProfile(cutSym);
                prof1.Angle = cutProfAngle;
                prof2.Angle = cutProfAngle;
                var sbVoid = doc.FamilyCreate.NewSweptBlend(false, pathRef, prof1, prof2);

                var off1Y = sbVoid.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y)
                    ?? throw new InvalidOperationException("El Void SweptBlend no tiene PROFILE1_OFFSET_Y.");
                var off2Y = sbVoid.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y)
                    ?? throw new InvalidOperationException("El Void SweptBlend no tiene PROFILE2_OFFSET_Y.");
                famMgr.AssociateElementParameterToFamilyParameter(off1Y, pOff1);
                famMgr.AssociateElementParameterToFamilyParameter(off2Y, pOff2);

                doc.Regenerate();
                RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral VoidTop({sideTag}) creado sobre ReferenceLine {mcPath.Id.Value}.");
                return sbVoid;
            }

            var voidTopDer = CreateAndAlignTopCutVoid("TopDer", rpRightSkew, pRightNeg, pRightPos, true, symCutDer, pZJuncYNegDer, pZJuncYPosDer);
            var voidTopIzq = CreateAndAlignTopCutVoid("TopIzq", rpLeftSkew, pLeftNeg, pLeftPos, false, symCutIzq, pZJuncYNegIzq, pZJuncYPosIzq);
            voidTopDerId = voidTopDer.Id;
            voidTopIzqId = voidTopIzq.Id;
            createdIds.Add(voidTopDerId);
            createdIds.Add(voidTopIzqId);

            doc.Regenerate();

            // Separar y validar que Revit no haya auto-combinado ninguno de los vacíos nuevos
            void DetachUnexpectedVoids(SweptBlend targetSb, params ElementId[] forbiddenVoidIds)
            {
                if (targetSb.Combinations == null) return;
                var badSet = forbiddenVoidIds.ToHashSet();
                var toSep = new CombinableElementArray();
                foreach (GeomCombination gc in targetSb.Combinations)
                {
                    foreach (CombinableElement ce in gc.AllMembers)
                    {
                        if (badSet.Contains(ce.Id))
                            toSep.Append(ce);
                    }
                }
                if (toSep.Size > 0)
                {
                    doc.SeparateElements(toSep);
                    doc.Regenerate();
                }
            }

            void EnsureNoUnexpectedCombination(SweptBlend targetSb, string label, params ElementId[] forbiddenVoidIds)
            {
                DetachUnexpectedVoids(targetSb, forbiddenVoidIds);
                if (targetSb.Combinations == null) return;
                var badSet = forbiddenVoidIds.ToHashSet();
                foreach (GeomCombination gc in targetSb.Combinations)
                {
                    foreach (CombinableElement ce in gc.AllMembers)
                    {
                        if (badSet.Contains(ce.Id))
                        {
                            throw new InvalidOperationException(
                                $"Revit combinó automáticamente el vacío {ce.Id.Value} con {label} ({targetSb.Id.Value}).");
                        }
                    }
                }
            }
            EnsureNoUnexpectedCombination(sbLarge, "sbLarge", voidRightId, voidLeftId, voidLargeLeftId, voidTopDerId, voidTopIzqId);
            EnsureNoUnexpectedCombination(sbZapata, "sbZapata", voidRightId, voidLeftId, voidLargeLeftId, voidTopDerId, voidTopIzqId);
            EnsureNoUnexpectedCombination(sbLargeLeft, "sbLargeLeft", voidRightId, voidLeftId, voidTopDerId, voidTopIzqId);

            // Alinear las 8 caras laterales/esviadas de cada Void a los ReferencePlanes antes de CombineElements
            void AlignVoidToPlanesNative(Extrusion ext, string sideTag, params ReferencePlane[] candidatePlanes)
            {
                int faceAligned = 0;
                var geomElem = ext.get_Geometry(new Options
                {
                    ComputeReferences = true,
                    IncludeNonVisibleObjects = true,
                    DetailLevel = ViewDetailLevel.Fine
                });

                if (geomElem != null)
                {
                    foreach (GeometryObject obj in geomElem)
                    {
                        if (obj is not Solid solid || solid.Volume < 1e-6) continue;
                        foreach (Face face in solid.Faces)
                        {
                            if (face is not PlanarFace pf || pf.Reference == null) continue;
                            if (Math.Abs(pf.FaceNormal.Z) > 0.1) continue;

                            XYZ fn = new XYZ(pf.FaceNormal.X, pf.FaceNormal.Y, 0.0).Normalize();
                            var uv = pf.GetBoundingBox();
                            XYZ center = pf.Evaluate((uv.Min + uv.Max) * 0.5);

                            ReferencePlane? matched = null;
                            foreach (var rp in candidatePlanes)
                            {
                                XYZ rpN = new XYZ(rp.Normal.X, rp.Normal.Y, 0.0).Normalize();
                                if (Math.Abs(fn.DotProduct(rpN)) < 0.999) continue;

                                XYZ rpO = new XYZ(rp.BubbleEnd.X, rp.BubbleEnd.Y, 0.0);
                                double dist = Math.Abs((center.X - rpO.X) * rpN.X + (center.Y - rpO.Y) * rpN.Y);
                                if (dist < 1e-3)
                                {
                                    matched = rp;
                                    break;
                                }
                            }

                            if (matched != null)
                            {
                                try
                                {
                                    doc.FamilyCreate.NewAlignment(planView, matched.GetReference(), pf.Reference);
                                    faceAligned++;
                                }
                                catch
                                {
                                    try
                                    {
                                        doc.FamilyCreate.NewAlignment(null, matched.GetReference(), pf.Reference);
                                        faceAligned++;
                                    }
                                    catch (Exception ex)
                                    {
                                        RevitExternalEventHandler.LogTrace($"Void face alignment warning ({sideTag}): {ex.Message}");
                                    }
                                }
                            }
                        }
                    }
                }

                int curveAligned = 0;
                if (faceAligned < 8 && ext.Sketch != null)
                {
                    foreach (ElementId id in ext.Sketch.GetAllElements())
                    {
                        if (doc.GetElement(id) is not ModelCurve mc ||
                            mc.GeometryCurve is not Line line ||
                            !line.IsBound ||
                            line.Reference == null)
                        {
                            continue;
                        }

                        XYZ p0 = line.GetEndPoint(0);
                        XYZ p1 = line.GetEndPoint(1);
                        ReferencePlane? matched = null;

                        foreach (var rp in candidatePlanes)
                        {
                            XYZ rpN = new XYZ(rp.Normal.X, rp.Normal.Y, 0.0).Normalize();
                            XYZ rpO = new XYZ(rp.BubbleEnd.X, rp.BubbleEnd.Y, 0.0);
                            double d0 = Math.Abs((p0.X - rpO.X) * rpN.X + (p0.Y - rpO.Y) * rpN.Y);
                            double d1 = Math.Abs((p1.X - rpO.X) * rpN.X + (p1.Y - rpO.Y) * rpN.Y);
                            if (d0 < 1e-4 && d1 < 1e-4)
                            {
                                matched = rp;
                                break;
                            }
                        }

                        if (matched != null)
                        {
                            try
                            {
                                doc.FamilyCreate.NewAlignment(planView, matched.GetReference(), line.Reference);
                                curveAligned++;
                            }
                            catch
                            {
                                try
                                {
                                    doc.FamilyCreate.NewAlignment(null, matched.GetReference(), line.Reference);
                                    curveAligned++;
                                }
                                catch (Exception ex)
                                {
                                    RevitExternalEventHandler.LogTrace($"Void curve alignment warning ({sideTag}): {ex.Message}");
                                }
                            }
                        }
                    }
                }

                RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral AlignVoid({sideTag}, {strategy}): faces={faceAligned}/8, curves={curveAligned}/8.");
                if (Math.Max(faceAligned, curveAligned) < 8)
                    throw new InvalidOperationException($"Solo se bloquearon faces={faceAligned}/8, curves={curveAligned}/8 del vacío {sideTag} ({ext.Id.Value}).");
            }

            AlignVoidToPlanesNative(voidRight, "Der", rpVoidBotY, rpVoidTopY, rpRVoidOuterLeft, rpRightSkew, rpTramo2RightEndSkew, rpRVoidOuterRight);
            AlignVoidToPlanesNative(voidLeft, "Izq", rpVoidBotY, rpVoidTopY, rpLVoidOuterLeft, rpTramo2LeftEndSkew, rpLeftSkew, rpLVoidOuterRight);
            AlignVoidToPlanesNative(voidLargeLeft, "LargeIzq", rpVoidBotY, rpVoidTopY, rpLargeVoidLeftOuter, rpLeftSkew, rpRightSkew, rpLargeVoidRightOuter);

            // 4.8 Cortar cada par y unir monolíticamente cada conjunto (Der y Izq) por separado
            double sJoinTol = UnitConverter.MetersToFeet(0.005);
            double curLargeMinS = 0.5 * currentFwFeet * Math.Sin(currentSkewRad);
            double curLargeMaxS = curLargeMinS + currentLenFeet;

            GeomCombination JoinCutSide(
                string sideTag,
                SweptBlend sbLargeSide,
                Extrusion? voidLargeSide,
                SweptBlend sbSmallSide,
                Extrusion voidSmallSide,
                SweptBlend voidTopSide,
                double expMinS,
                double expMaxS,
                bool allowDetachOriginalVoid,
                out string usedMode)
            {
                var cSmallArr = new CombinableElementArray();
                cSmallArr.Append(sbSmallSide);
                cSmallArr.Append(voidSmallSide);
                cSmallArr.Append(voidTopSide);
                var combSmall = doc.CombineElements(cSmallArr);

                GeomCombination? combLarge = null;
                if (sbLargeSide.Combinations != null && !sbLargeSide.Combinations.IsEmpty)
                    combLarge = sbLargeSide.Combinations.Cast<GeomCombination>().FirstOrDefault();
                else if (voidLargeSide != null)
                {
                    var cLargeArr = new CombinableElementArray();
                    cLargeArr.Append(sbLargeSide);
                    cLargeArr.Append(voidLargeSide);
                    combLarge = doc.CombineElements(cLargeArr);
                }

                if (combLarge == null)
                    throw new InvalidOperationException($"No se encontró combinación base de corte para el lado {sideTag}.");

                doc.Regenerate();

                var attemptLogs = new List<string>();
                bool ValidateJoined(GeomCombination candidate, string modeName, out string detail)
                {
                    var span = InspectElementSolids(candidate, skewN, includeNonVisible: false, allowCombinationFallback: false);
                    var zapSpan = InspectElementSolids(sbZapata, skewN, includeNonVisible: false, allowCombinationFallback: true);
                    var members = candidate.AllMembers.Cast<CombinableElement>().Select(m => m.Id).ToHashSet();
                    bool hasZapata = members.Contains(sbZapata.Id);
                    detail = $"solids={span.SolidCount}, S=[{UnitConverter.FeetToMeters(span.MinS):F4}, {UnitConverter.FeetToMeters(span.MaxS):F4}]m " +
                             $"(exp [{UnitConverter.FeetToMeters(expMinS):F4}, {UnitConverter.FeetToMeters(expMaxS):F4}]m), " +
                             $"zapSolids={zapSpan.SolidCount}, hasZap={hasZapata}";
                    RevitExternalEventHandler.LogTrace($"JoinCutSide({sideTag}, {modeName}): {detail}");
                    return span.SolidCount == 1 &&
                           !hasZapata &&
                           zapSpan.SolidCount == 1 &&
                           Math.Abs(span.MinS - expMinS) <= sJoinTol &&
                           Math.Abs(span.MaxS - expMaxS) <= sJoinTol;
                }

                GeomCombination? TryJoinPair(CombinableElement a, CombinableElement b, string modeName)
                {
                    using var st = new SubTransaction(doc);
                    st.Start();
                    try
                    {
                        var joinArr = new CombinableElementArray();
                        joinArr.Append(a);
                        joinArr.Append(b);
                        var joined = doc.CombineElements(joinArr);
                        doc.Regenerate();
                        if (ValidateJoined(joined, modeName, out string detail))
                        {
                            st.Commit();
                            return joined;
                        }
                        attemptLogs.Add($"{modeName}: validación fallida ({detail})");
                        st.RollBack();
                        return null;
                    }
                    catch (Exception ex)
                    {
                        attemptLogs.Add($"{modeName}: excepción '{ex.Message}'");
                        try { st.RollBack(); } catch { }
                        return null;
                    }
                }

                // Releer referencias por si CombineElements validó
                combLarge = sbLargeSide.Combinations?.Cast<GeomCombination>().FirstOrDefault() ?? combLarge;
                combSmall = sbSmallSide.Combinations?.Cast<GeomCombination>().FirstOrDefault() ?? combSmall;

                if (joinStrategy == "Auto")
                {
                    var result = TryJoinPair(combLarge, combSmall, "Comb+Comb");
                    if (result != null)
                    {
                        usedMode = "Comb+Comb";
                        return result;
                    }
                }

                if (joinStrategy == "Auto" || joinStrategy == "Form+Form")
                {
                    combSmall = sbSmallSide.Combinations?.Cast<GeomCombination>().FirstOrDefault() ?? combSmall;
                    var result = TryJoinPair(sbLargeSide, sbSmallSide, "Form+Form");
                    if (result != null)
                    {
                        usedMode = "Form+Form";
                        return result;
                    }
                }

                if (allowDetachOriginalVoid && (joinStrategy == "Auto" || joinStrategy == "DedicatedVoid+Comb"))
                {
                    using var stDed = new SubTransaction(doc);
                    stDed.Start();
                    try
                    {
                        var sepArr = new CombinableElementArray();
                        sepArr.Append(sbLargeSide);
                        doc.SeparateElements(sepArr);

                        var voidLargeDed = CreateSkewVoidForSide(
                            -largeVoidPad,
                            rpLeftSkew, rpRightSkew,
                            currentL1Feet + largeVoidPad);
                        doc.Regenerate();
                        AlignVoidToPlanesNative(voidLargeDed, "LargeDer", rpVoidBotY, rpVoidTopY, rpLargeVoidLeftOuter, rpLeftSkew, rpRightSkew, rpLargeVoidRightOuter);

                        var cLargeDedArr = new CombinableElementArray();
                        cLargeDedArr.Append(sbLargeSide);
                        cLargeDedArr.Append(voidLargeDed);
                        var combLargeDed = doc.CombineElements(cLargeDedArr);

                        var cSmallNow = sbSmallSide.Combinations?.Cast<GeomCombination>().FirstOrDefault() ?? combSmall;
                        doc.Regenerate();

                        var jArr = new CombinableElementArray();
                        jArr.Append(combLargeDed);
                        jArr.Append(cSmallNow);
                        var joined = doc.CombineElements(jArr);
                        doc.Regenerate();

                        if (ValidateJoined(joined, "DedicatedVoid+Comb", out string detail))
                        {
                            localIds.Add(voidLargeDed.Id);
                            stDed.Commit();
                            usedMode = "DedicatedVoid+Comb";
                            return joined;
                        }
                        attemptLogs.Add($"DedicatedVoid+Comb: validación fallida ({detail})");
                        stDed.RollBack();
                    }
                    catch (Exception ex)
                    {
                        attemptLogs.Add($"DedicatedVoid+Comb: excepción '{ex.Message}'");
                        try { stDed.RollBack(); } catch { }
                    }
                }

                if (!allowDetachOriginalVoid && joinStrategy == "DedicatedVoid+Comb")
                {
                    var result = TryJoinPair(combLarge, combSmall, "Comb+Comb");
                    if (result != null)
                    {
                        usedMode = "Comb+Comb";
                        return result;
                    }
                }

                throw new InvalidOperationException(
                    $"No se pudo unir monolíticamente el conjunto {sideTag}: " + string.Join(" | ", attemptLogs));
            }

            // Right activo actualmente (Tramo 2 Izquierdo = 0)
            var combRight = JoinCutSide(
                "Der", sbLarge, null, sbRight, voidRight, voidTopDer,
                curLargeMinS, curLargeMaxS + defaultL2Feet,
                allowDetachOriginalVoid: true,
                out string rightJoinMode);
            combRightId = combRight.Id;
            createdIds.Add(combRightId);

            // Activar temporalmente Left (Tramo 2 Izquierdo = 1) para verificar unión monolítica izquierda
            GeomCombination combLeft;
            string leftJoinMode;
            famMgr.Set(pTramo2Izq, 1);
            doc.Regenerate();
            try
            {
                combLeft = JoinCutSide(
                    "Izq", sbLargeLeft, voidLargeLeft, sbLeft, voidLeft, voidTopIzq,
                    curLargeMinS - defaultL2Feet, curLargeMaxS,
                    allowDetachOriginalVoid: false,
                    out leftJoinMode);
            }
            finally
            {
                famMgr.Set(pTramo2Izq, 0);
                doc.Regenerate();
            }
            combLeftId = combLeft.Id;
            createdIds.Add(combLeftId);

            var postRightVis = InspectElementSolids(combRight, skewN, includeNonVisible: false, allowCombinationFallback: false);
            var postRightHid = InspectElementSolids(combRight, skewN, includeNonVisible: true, allowCombinationFallback: false);
            RevitExternalEventHandler.LogTrace(
                $"PostToggle Der ({combRightId.Value}): visSolids={postRightVis.SolidCount}, hiddenSolids={postRightHid.SolidCount}.");

            if (trans.Commit() != TransactionStatus.Committed)
                throw new InvalidOperationException("La transacción principal de creación no se confirmó.");

            RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral unión completada ({strategy}/{joinStrategy}): Der={rightJoinMode} ({combRightId.Value}), Izq={leftJoinMode} ({combLeftId.Value}).");
        }

        // 5. Auto-verificación completa de flexión 3D (Conjuntos unidos Derecho/Izquierdo, Flip, Skew Angle, Slope 2)
        string flexSummary = RunFullFlexVerification(
            doc, famMgr,
            sbZapata.Id, sbLarge.Id, sbLargeLeftId, sbRightId, sbLeftId,
            combRightId, combLeftId,
            gapVAtMinX, gapVAtMaxX,
            pLength, pL1, pL2, pSkewAngle, pFootingWidth,
            pGapV, pGapV2, pThicknessL, pThicknessR, pThicknessL2, pThicknessR2,
            pSlope, pSlope2, pFlip, pZapata, pManitoba, pTramo2Izq);

        return $"Familia lateral esviada 'Barrera sobre msr.rfa' unificada y unida monolíticamente ({strategy}): " +
               $"tipo único conservado ('{UnifiedTypeName}'), tipo obsoleto '{ObsoleteTypeName}' eliminado, " +
               $"dos conjuntos independientes sin línea de unión (Derecho comb={combRightId.Value}: {sbLarge.Id.Value}+{sbRightId.Value}; " +
               $"Izquierdo comb={combLeftId.Value}: {sbLargeLeftId.Value}+{sbLeftId.Value}), zapata ({sbZapata.Id.Value}) separada, " +
               $"parámetros de ejemplar 'L2' ({UnitConverter.FeetToMeters(defaultL2Feet) * 1000:F0} mm), 'Gap V2' ({UnitConverter.FeetToMeters(defaultGapV2Feet) * 1000:F0} mm), " +
               $"'Thickness L2' ({UnitConverter.FeetToMeters(defaultThick2Feet) * 1000:F1} mm), 'Thickness R2' ({UnitConverter.FeetToMeters(defaultThick2Feet) * 1000:F1} mm), " +
               $"'Slope 2' ({defaultSlope2Percent:F2}%), 'Flip' enlazado y '{Tramo2LeftToggleParamName}' (No por defecto). " +
               $"Validación de flexión 3D: {flexSummary}";
    }

    private static ReferencePlane? ResolveVerticalPlaneFromDim(
        Document doc,
        List<ReferencePlane> allRefPlanes,
        ReferencePlane rpOriginX,
        string dimParamName,
        double expectedXFeet)
    {
        foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            string? lbl = null;
            try { lbl = d.FamilyLabel?.Definition?.Name; } catch { }
            if (!string.Equals(lbl, dimParamName, StringComparison.OrdinalIgnoreCase) || d.References == null)
                continue;

            foreach (Reference r in d.References)
            {
                if (r.ElementId != rpOriginX.Id &&
                    doc.GetElement(r.ElementId) is ReferencePlane rp &&
                    Math.Abs(rp.Normal.X) > 0.99)
                {
                    return rp;
                }
            }
        }

        return allRefPlanes.FirstOrDefault(r =>
            r.Id != rpOriginX.Id &&
            Math.Abs(r.Normal.X) > 0.99 &&
            Math.Abs(r.BubbleEnd.X - expectedXFeet) < 1e-2);
    }

    private static (ReferencePlane LeftSkew, ReferencePlane RightSkew) ResolveSkewEndPlanes(
        Document doc,
        List<ReferencePlane> allRefPlanes,
        double currentLenFeet,
        double currentSkewRad,
        double currentFwFeet)
    {
        var dimPlanes = new List<ReferencePlane>();
        foreach (Dimension d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            string? lbl = null;
            try { lbl = d.FamilyLabel?.Definition?.Name; } catch { }
            if (!string.Equals(lbl, "Length", StringComparison.OrdinalIgnoreCase) || d.References == null)
                continue;

            foreach (Reference r in d.References)
            {
                if (doc.GetElement(r.ElementId) is ReferencePlane rp && Math.Abs(rp.Normal.Z) < 0.1)
                    dimPlanes.Add(rp);
            }
            if (dimPlanes.Count >= 2) break;
        }

        XYZ expectedNormal = new XYZ(Math.Cos(currentSkewRad), Math.Sin(currentSkewRad), 0.0).Normalize();
        double OffsetAlongN(ReferencePlane rp)
        {
            XYZ n = new XYZ(rp.Normal.X, rp.Normal.Y, 0.0).Normalize();
            if (n.DotProduct(expectedNormal) < 0) n = -n;
            XYZ mid = new XYZ((rp.BubbleEnd.X + rp.FreeEnd.X) * 0.5, (rp.BubbleEnd.Y + rp.FreeEnd.Y) * 0.5, 0.0);
            return mid.DotProduct(n);
        }

        if (dimPlanes.Count >= 2)
        {
            var ordered = dimPlanes.OrderBy(OffsetAlongN).ToList();
            return (ordered[0], ordered[^1]);
        }

        // Fallback por ecuación del plano en coordenadas esviadas
        double leftTargetS = 0.5 * currentFwFeet * Math.Sin(currentSkewRad);
        double rightTargetS = leftTargetS + currentLenFeet;
        var skewCandidates = allRefPlanes
            .Where(r => !r.Name.StartsWith(Tramo2PlanePrefix, StringComparison.OrdinalIgnoreCase) &&
                        Math.Abs(r.Normal.Z) < 0.1 &&
                        Math.Abs(new XYZ(r.Normal.X, r.Normal.Y, 0.0).Normalize().DotProduct(expectedNormal)) > 0.99)
            .ToList();

        var rpLeft = skewCandidates.OrderBy(r => Math.Abs(OffsetAlongN(r) - leftTargetS)).FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el plano de corte esviado izquierdo.");
        var rpRight = skewCandidates.OrderBy(r => Math.Abs(OffsetAlongN(r) - rightTargetS)).FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el plano de corte esviado derecho.");

        return (rpLeft, rpRight);
    }

    private readonly struct SolidSpanSummary
    {
        public int SolidCount { get; init; }
        public double MinS { get; init; }
        public double MaxS { get; init; }
        public double TotalVolume { get; init; }
    }

    private static SolidSpanSummary InspectElementSolids(
        Element element,
        XYZ skewNormalXY,
        bool includeNonVisible,
        bool allowCombinationFallback)
    {
        int solidCount = 0;
        double minS = double.MaxValue;
        double maxS = double.MinValue;
        double totalVol = 0.0;

        var opts = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            IncludeNonVisibleObjects = includeNonVisible,
            ComputeReferences = false
        };

        void ScanGeom(GeometryElement? geom)
        {
            if (geom == null) return;
            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid solid && solid.Volume > 1e-6)
                {
                    solidCount++;
                    totalVol += solid.Volume;
                    foreach (Edge edge in solid.Edges)
                    {
                        foreach (XYZ pt in edge.Tessellate())
                        {
                            double s = pt.X * skewNormalXY.X + pt.Y * skewNormalXY.Y;
                            if (s < minS) minS = s;
                            if (s > maxS) maxS = s;
                        }
                    }
                }
                else if (obj is GeometryInstance gi)
                {
                    ScanGeom(gi.GetInstanceGeometry());
                }
            }
        }

        ScanGeom(element.get_Geometry(opts));

        if (solidCount == 0 && allowCombinationFallback &&
            element is CombinableElement ce && ce.Combinations != null && !ce.Combinations.IsEmpty)
        {
            foreach (GeomCombination gc in ce.Combinations)
            {
                ScanGeom(gc.get_Geometry(opts));
                if (solidCount > 0) break;
            }
        }

        return new SolidSpanSummary
        {
            SolidCount = solidCount,
            MinS = minS == double.MaxValue ? 0.0 : minS,
            MaxS = maxS == double.MinValue ? 0.0 : maxS,
            TotalVolume = totalVol
        };
    }

    private static string RunFullFlexVerification(
        Document doc,
        FamilyManager famMgr,
        ElementId sbZapataId,
        ElementId sbLargeId,
        ElementId sbLargeLeftId,
        ElementId sbRightId,
        ElementId sbLeftId,
        ElementId combRightId,
        ElementId combLeftId,
        bool gapVAtMinX,
        bool gapVAtMaxX,
        FamilyParameter pLength,
        FamilyParameter pL1,
        FamilyParameter pL2,
        FamilyParameter pSkewAngle,
        FamilyParameter pFootingWidth,
        FamilyParameter pGapV,
        FamilyParameter pGapV2,
        FamilyParameter pThicknessL,
        FamilyParameter pThicknessR,
        FamilyParameter pThicknessL2,
        FamilyParameter pThicknessR2,
        FamilyParameter pSlope,
        FamilyParameter pSlope2,
        FamilyParameter pFlip,
        FamilyParameter pZapata,
        FamilyParameter pManitoba,
        FamilyParameter pTramo2Izq)
    {
        var logs = new List<string>();

        using var tgFlex = new TransactionGroup(doc, "MCP: Validación flexión Barrera Lateral Esviada Unida");
        tgFlex.Start();

        try
        {
            double sTol = UnitConverter.MetersToFeet(0.003);
            double zTol = UnitConverter.MetersToFeet(0.003);
            double yTol = UnitConverter.MetersToFeet(0.003);
            double innerOffset = UnitConverter.MetersToFeet(0.005);
            double sliceTol = UnitConverter.MetersToFeet(0.002);
            double marginFeet = FindParam(famMgr, "Margen Corte Tramo 2") is { } pMargin
                ? (famMgr.CurrentType?.AsDouble(pMargin) ?? UnitConverter.MetersToFeet(0.05))
                : UnitConverter.MetersToFeet(0.05);

            void VerifyScenario(
                string tag,
                bool tramo2Izq,
                bool flip,
                double lenM,
                double l2M,
                double skewDeg,
                double gapVM,
                double gapV2M,
                double thickLM,
                double thickRM,
                double thickL2M,
                double thickR2M,
                double slopePct,
                double slope2Pct)
            {
                var preproc = new StrictFlexFailuresPreprocessor();
                using var flexTx = new Transaction(doc, $"MCP: Flex {tag}");
                var fho = flexTx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(preproc);
                fho.SetClearAfterRollback(true);
                flexTx.SetFailureHandlingOptions(fho);

                flexTx.Start();

                double skewRad = UnitConverter.DegreesToRadians(skewDeg);
                famMgr.Set(pLength, UnitConverter.MetersToFeet(lenM));
                famMgr.Set(pL2, UnitConverter.MetersToFeet(l2M));
                famMgr.Set(pSkewAngle, skewRad);
                famMgr.Set(pGapV, UnitConverter.MetersToFeet(gapVM));
                famMgr.Set(pGapV2, UnitConverter.MetersToFeet(gapV2M));
                famMgr.Set(pThicknessL, UnitConverter.MetersToFeet(thickLM));
                famMgr.Set(pThicknessR, UnitConverter.MetersToFeet(thickRM));
                famMgr.Set(pThicknessL2, UnitConverter.MetersToFeet(thickL2M));
                famMgr.Set(pThicknessR2, UnitConverter.MetersToFeet(thickR2M));
                famMgr.Set(pSlope, UnitUtils.ConvertToInternalUnits(slopePct, UnitTypeId.Percentage));
                famMgr.Set(pSlope2, UnitUtils.ConvertToInternalUnits(slope2Pct, UnitTypeId.Percentage));
                famMgr.Set(pFlip, flip ? 1 : 0);
                famMgr.Set(pZapata, 1);
                famMgr.Set(pManitoba, 1);
                famMgr.Set(pTramo2Izq, tramo2Izq ? 1 : 0);
                doc.Regenerate();

                var elZapata = doc.GetElement(sbZapataId) ?? throw new InvalidOperationException("No se encontró sbZapata.");
                var elLargeRight = doc.GetElement(sbLargeId) ?? throw new InvalidOperationException("No se encontró sbLarge (Der).");
                var elLargeLeft = doc.GetElement(sbLargeLeftId) ?? throw new InvalidOperationException("No se encontró sbLargeLeft (Izq).");
                var elSmallRight = doc.GetElement(sbRightId) ?? throw new InvalidOperationException("No se encontró sbRight.");
                var elSmallLeft = doc.GetElement(sbLeftId) ?? throw new InvalidOperationException("No se encontró sbLeft.");
                var gcRight = doc.GetElement(combRightId) as GeomCombination
                    ?? throw new InvalidOperationException("No se encontró la combinación geométrica derecha.");
                var gcLeft = doc.GetElement(combLeftId) as GeomCombination
                    ?? throw new InvalidOperationException("No se encontró la combinación geométrica izquierda.");

                // 1. Verificar exclusividad de visibilidad en los 4 sólidos de barrera y en la zapata
                int visLargeR = elLargeRight.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visSmallR = elSmallRight.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visLargeL = elLargeLeft.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visSmallL = elSmallLeft.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visZap = elZapata.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;

                int expDer = tramo2Izq ? 0 : 1;
                int expIzq = tramo2Izq ? 1 : 0;
                if (visLargeR != expDer || visSmallR != expDer || visLargeL != expIzq || visSmallL != expIzq || visZap != 1)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: visibilidad incorrecta (LargeR={visLargeR}, SmallR={visSmallR}, LargeL={visLargeL}, SmallL={visSmallL}, Zap={visZap}, Izq={tramo2Izq}).");
                }

                // Verificar aislamiento de combinaciones (sin mezclar Izq/Der ni Zapata)
                var rightMemberIds = gcRight.AllMembers.Cast<CombinableElement>().Select(m => m.Id).ToHashSet();
                var leftMemberIds = gcLeft.AllMembers.Cast<CombinableElement>().Select(m => m.Id).ToHashSet();
                if (!rightMemberIds.Contains(sbLargeId) || !rightMemberIds.Contains(sbRightId) ||
                    rightMemberIds.Contains(sbZapataId) || rightMemberIds.Contains(sbLargeLeftId) || rightMemberIds.Contains(sbLeftId))
                {
                    throw new InvalidOperationException($"Flex [{tag}]: membresía inválida en combinación derecha.");
                }
                if (!leftMemberIds.Contains(sbLargeLeftId) || !leftMemberIds.Contains(sbLeftId) ||
                    leftMemberIds.Contains(sbZapataId) || leftMemberIds.Contains(sbLargeId) || leftMemberIds.Contains(sbRightId))
                {
                    throw new InvalidOperationException($"Flex [{tag}]: membresía inválida en combinación izquierda.");
                }

                GeomCombination activeComb = tramo2Izq ? gcLeft : gcRight;
                GeomCombination inactiveComb = tramo2Izq ? gcRight : gcLeft;
                XYZ skewN = new XYZ(Math.Cos(skewRad), Math.Sin(skewRad), 0.0).Normalize();

                double fwFeet = famMgr.CurrentType?.AsDouble(pFootingWidth) ?? UnitConverter.MetersToFeet(1.0);
                double lenFeet = UnitConverter.MetersToFeet(lenM);
                double l2Feet = UnitConverter.MetersToFeet(l2M);
                double largeMinSExp = 0.5 * fwFeet * Math.Sin(skewRad);
                double largeMaxSExp = largeMinSExp + lenFeet;

                double juncS = tramo2Izq ? largeMinSExp : largeMaxSExp;
                double endS = tramo2Izq ? largeMinSExp - l2Feet : largeMaxSExp + l2Feet;
                double expTotalMinS = tramo2Izq ? endS : largeMinSExp;
                double expTotalMaxS = tramo2Izq ? largeMaxSExp : endS;

                // 2. Verificar que el conjunto activo forme 1 único sólido monolítico (línea de unión eliminada)
                bool useHidden = false;
                var activeSolids = InspectElementSolids(activeComb, skewN, includeNonVisible: false, allowCombinationFallback: false);
                var activeHiddenSolids = activeSolids.SolidCount == 1
                    ? activeSolids
                    : InspectElementSolids(activeComb, skewN, includeNonVisible: true, allowCombinationFallback: false);
                if (activeSolids.SolidCount == 0 && activeHiddenSolids.SolidCount == 1)
                {
                    RevitExternalEventHandler.LogTrace(
                        $"Flex [{tag}]: activeComb ({activeComb.Id.Value}) devolvió visSolids=0 y hiddenSolids=1 en FamilyDoc; validando B-Rep completo.");
                    activeSolids = activeHiddenSolids;
                    useHidden = true;
                }

                if (activeSolids.SolidCount != 1)
                {
                    string ProbeState(string pName, double pLenM, double pSkewDeg, double pGapVM, double pTL, double pTR, double pS2Pct)
                    {
                        using var stP = new SubTransaction(doc);
                        stP.Start();
                        try
                        {
                            famMgr.Set(pLength, UnitConverter.MetersToFeet(pLenM));
                            famMgr.Set(pSkewAngle, UnitConverter.DegreesToRadians(pSkewDeg));
                            famMgr.Set(pGapV, UnitConverter.MetersToFeet(pGapVM));
                            famMgr.Set(pGapV2, 0.0);
                            famMgr.Set(pThicknessL, UnitConverter.MetersToFeet(pTL));
                            famMgr.Set(pThicknessR, UnitConverter.MetersToFeet(pTR));
                            famMgr.Set(pSlope2, UnitUtils.ConvertToInternalUnits(pS2Pct, UnitTypeId.Percentage));
                            doc.Regenerate();
                            XYZ nP = new XYZ(Math.Cos(UnitConverter.DegreesToRadians(pSkewDeg)), Math.Sin(UnitConverter.DegreesToRadians(pSkewDeg)), 0.0).Normalize();
                            var sv = InspectElementSolids(activeComb, nP, includeNonVisible: false, allowCombinationFallback: false);
                            var sh = InspectElementSolids(activeComb, nP, includeNonVisible: true, allowCombinationFallback: false);
                            var sz = InspectElementSolids(elZapata, nP, includeNonVisible: true, allowCombinationFallback: true);
                            return $"{pName}=(vis:{sv.SolidCount},hid:{sh.SolidCount},zap:{sz.SolidCount},S:[{UnitConverter.FeetToMeters(sh.MinS):F3},{UnitConverter.FeetToMeters(sh.MaxS):F3}])";
                        }
                        catch (Exception ex) { return $"{pName}=ERR:{ex.Message}"; }
                        finally { try { stP.RollBack(); } catch { } }
                    }

                    string probeReport = string.Join(" ; ", new[]
                    {
                        ProbeState("Base1.0", 1.0, 11.0, 0.0, 0.10, 0.10, 1.81),
                        ProbeState("Len4.125", 4.125, 11.0, 0.0, 0.10, 0.10, 1.81),
                        ProbeState("Skew10", 4.125, 10.0, 0.0, 0.10, 0.10, 1.81),
                        ProbeState("Slope2_0", 4.125, 10.0, 0.0, 0.10, 0.10, 0.0),
                        ProbeState("ThickDiff", 4.125, 10.0, 0.0, 0.094, 0.2945, 0.0),
                        ProbeState("GapV_0.2182", 4.125, 10.0, 0.2182, 0.10, 0.10, 0.0),
                        ProbeState("SlopeMatch0", 4.125, 10.0, 0.2182, 0.094, 0.3122, 0.0)
                    });
                    RevitExternalEventHandler.LogTrace($"Flex [{tag}] Probes: {probeReport}");

                    throw new InvalidOperationException(
                        $"Flex [{tag}]: la barrera activa no está unida en un único sólido monolítico " +
                        $"(visSolids={activeSolids.SolidCount}, hiddenSolids={activeHiddenSolids.SolidCount}, esperado=1) | Probes: [{probeReport}].");
                }
                if (Math.Abs(activeSolids.MinS - expTotalMinS) > sTol ||
                    Math.Abs(activeSolids.MaxS - expTotalMaxS) > sTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: rango esviado S total incorrecto en sólido unido: " +
                        $"obtenido [{UnitConverter.FeetToMeters(activeSolids.MinS):F4}, {UnitConverter.FeetToMeters(activeSolids.MaxS):F4}] m, " +
                        $"esperado [{UnitConverter.FeetToMeters(expTotalMinS):F4}, {UnitConverter.FeetToMeters(expTotalMaxS):F4}] m.");
                }

                // Verificar que la combinación inactiva no genere sólidos visibles bajo IncludeNonVisibleObjects=false
                var inactiveSolids = InspectElementSolids(inactiveComb, skewN, includeNonVisible: false, allowCombinationFallback: false);
                if (inactiveSolids.SolidCount != 0)
                {
                    RevitExternalEventHandler.LogTrace(
                        $"Flex [{tag}] aviso: inactiveComb en FamilyDoc devolvió {inactiveSolids.SolidCount} sólidos con IncludeNonVisibleObjects=false (en proyecto IS_VISIBLE_PARAM=0 en todos los miembros).");
                }

                // Verificar que Zapata conserva su propio sólido único independiente
                var zapataSolids = InspectElementSolids(elZapata, skewN, includeNonVisible: false, allowCombinationFallback: true);
                if (zapataSolids.SolidCount == 0)
                    zapataSolids = InspectElementSolids(elZapata, skewN, includeNonVisible: true, allowCombinationFallback: true);
                if (zapataSolids.SolidCount != 1 ||
                    Math.Abs(zapataSolids.MinS - largeMinSExp) > sTol ||
                    Math.Abs(zapataSolids.MaxS - largeMaxSExp) > sTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: la zapata fue alterada o unida indebidamente (solids={zapataSolids.SolidCount}, " +
                        $"S=[{UnitConverter.FeetToMeters(zapataSolids.MinS):F4}, {UnitConverter.FeetToMeters(zapataSolids.MaxS):F4}] m).");
                }

                // 3. Secciones a ambos lados de la junta y en extremo exterior sobre el único sólido unido
                double sTramo1Junc = tramo2Izq ? juncS + innerOffset : juncS - innerOffset;
                double sTramo2Junc = tramo2Izq ? juncS - innerOffset : juncS + innerOffset;
                double sTramo2End = tramo2Izq ? endS + innerOffset : endS - innerOffset;

                var tramo1AtJunc = MeasurePlaneSlice(activeComb, skewN, sTramo1Junc, sliceTol, allowCombinationFallback: false, allowHiddenFallback: useHidden);
                var tramo2AtJunc = MeasurePlaneSlice(activeComb, skewN, sTramo2Junc, sliceTol, allowCombinationFallback: false, allowHiddenFallback: useHidden);
                var tramo2AtEnd = MeasurePlaneSlice(activeComb, skewN, sTramo2End, sliceTol, allowCombinationFallback: false, allowHiddenFallback: useHidden);

                if (!tramo1AtJunc.FoundSlice || !tramo2AtJunc.FoundSlice || !tramo2AtEnd.FoundSlice)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: sección no encontrada sobre el sólido unido (t1J={tramo1AtJunc.FoundSlice}, t2J={tramo2AtJunc.FoundSlice}, t2E={tramo2AtEnd.FoundSlice}).");
                }

                // Continuidad del tope superior en la junta
                double topDiff = Math.Abs(tramo2AtJunc.SliceTopAvgZ - tramo1AtJunc.SliceTopAvgZ);
                if (topDiff > zTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: salto vertical superior en junta demasiado alto " +
                        $"(T1 topZ={UnitConverter.FeetToMeters(tramo1AtJunc.SliceTopAvgZ):F4}, T2 topZ={UnitConverter.FeetToMeters(tramo2AtJunc.SliceTopAvgZ):F4}, diff={UnitConverter.FeetToMeters(topDiff) * 1000:F2}mm).");
                }

                // Desnivel longitudinal entre extremo exterior y junta siguiendo literalmente 'Gap V2' (0 mm = horizontal real)
                double l1CalcFeet = lenFeet / Math.Cos(skewRad) + fwFeet * Math.Tan(skewRad);
                double minTopCalc = UnitConverter.MetersToFeet((gapVAtMinX ? gapVM : 0.0) + thickLM);
                double maxTopCalc = UnitConverter.MetersToFeet((gapVAtMaxX ? gapVM : 0.0) + thickRM);
                double mLargeCalc = (maxTopCalc - minTopCalc) / l1CalcFeet;
                double mSmallRawSigned = UnitConverter.MetersToFeet(gapV2M) * Math.Cos(skewRad) / l2Feet;
                double slopeDiffCalc = tramo2Izq ? (mLargeCalc + mSmallRawSigned) : (mLargeCalc - mSmallRawSigned);

                double actualDeltaZ2 = tramo2AtEnd.SliceTopAvgZ - tramo2AtJunc.SliceTopAvgZ;
                double expectedDeltaZ2 = UnitConverter.MetersToFeet(gapV2M) * ((l2Feet - 2.0 * innerOffset) / l2Feet);
                if (Math.Abs(actualDeltaZ2 - expectedDeltaZ2) > zTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: desnivel longitudinal Tramo 2 incorrecto (obtenido={UnitConverter.FeetToMeters(actualDeltaZ2):F4} m, esperado={UnitConverter.FeetToMeters(expectedDeltaZ2):F4} m).");
                }

                // Orientación transversal Y (incluyendo Flip)
                double diffTopY = Math.Abs(tramo2AtJunc.SliceTopAvgY - tramo1AtJunc.SliceTopAvgY);
                if (diffTopY > yTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: orientación transversal Y/Flip desfasada " +
                        $"(T1 topY={UnitConverter.FeetToMeters(tramo1AtJunc.SliceTopAvgY):F4}, T2 topY={UnitConverter.FeetToMeters(tramo2AtJunc.SliceTopAvgY):F4}).");
                }

                // Altura de perfil en junta y extremo de Tramo 2 (incluyendo Base Width * |Slope 2|)
                double heightFeet = FindParam(famMgr, "Height") is { } pHeight
                    ? (famMgr.CurrentType?.AsDouble(pHeight) ?? UnitConverter.MetersToFeet(1.25))
                    : UnitConverter.MetersToFeet(1.25);
                double baseWidthFeet = FindParam(famMgr, "Base Width") is { } pBw
                    ? (famMgr.CurrentType?.AsDouble(pBw) ?? UnitConverter.MetersToFeet(0.45))
                    : UnitConverter.MetersToFeet(0.45);
                double slope1AddFeet = baseWidthFeet * (slopePct / 100.0);
                double slope2MidRiseFeet = 0.5 * baseWidthFeet * Math.Abs(slope2Pct / 100.0);
                double uFeet = 0.5 * fwFeet * Math.Tan(skewRad) + marginFeet;
                double lcFeet = l2Feet / Math.Cos(skewRad);
                double tJuncFrac = uFeet / (lcFeet + 2.0 * uFeet);
                double tEndFrac = 1.0 - tJuncFrac;
                double leftThickFeet = UnitConverter.MetersToFeet(thickL2M);
                double rightThickFeet = UnitConverter.MetersToFeet(thickR2M);
                double expectedJuncThick = tramo2Izq
                    ? leftThickFeet + (rightThickFeet - leftThickFeet) * tEndFrac
                    : leftThickFeet + (rightThickFeet - leftThickFeet) * tJuncFrac;
                double expectedEndThick = tramo2Izq
                    ? leftThickFeet + (rightThickFeet - leftThickFeet) * tJuncFrac
                    : leftThickFeet + (rightThickFeet - leftThickFeet) * tEndFrac;

                double coplDeltaZ = (tramo2Izq ? -mLargeCalc : mLargeCalc) * ((l2Feet - 2.0 * innerOffset) / Math.Cos(skewRad));
                double actualJuncH = tramo2AtJunc.SliceTopAvgZ - tramo2AtJunc.SliceBotAvgZ;
                double actualEndH = tramo2AtEnd.SliceTopAvgZ - tramo2AtEnd.SliceBotAvgZ;
                double expectedJuncH = heightFeet + expectedJuncThick + slope2MidRiseFeet;
                double expectedEndH = heightFeet + expectedEndThick + slope2MidRiseFeet + (expectedDeltaZ2 - coplDeltaZ);
                if (Math.Abs(actualJuncH - expectedJuncH) > zTol || Math.Abs(actualEndH - expectedEndH) > zTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: altura total del perfil en Tramo 2 incorrecta " +
                        $"(JuncH={UnitConverter.FeetToMeters(actualJuncH):F4} exp={UnitConverter.FeetToMeters(expectedJuncH):F4}, " +
                        $"EndH={UnitConverter.FeetToMeters(actualEndH):F4} exp={UnitConverter.FeetToMeters(expectedEndH):F4} | " +
                        $"T1Top={UnitConverter.FeetToMeters(tramo1AtJunc.SliceTopAvgZ):F4}, " +
                        $"T2J=[top:{UnitConverter.FeetToMeters(tramo2AtJunc.SliceTopAvgZ):F4},bot:{UnitConverter.FeetToMeters(tramo2AtJunc.SliceBotAvgZ):F4},min:{UnitConverter.FeetToMeters(tramo2AtJunc.SliceMinZ):F4},max:{UnitConverter.FeetToMeters(tramo2AtJunc.SliceMaxZ):F4}], " +
                        $"T2E=[top:{UnitConverter.FeetToMeters(tramo2AtEnd.SliceTopAvgZ):F4},bot:{UnitConverter.FeetToMeters(tramo2AtEnd.SliceBotAvgZ):F4},min:{UnitConverter.FeetToMeters(tramo2AtEnd.SliceMinZ):F4},max:{UnitConverter.FeetToMeters(tramo2AtEnd.SliceMaxZ):F4}]).");
                }

                // Verificar desfase cero en la arista esviada superior de junta (y 0 aristas cuando es coplanar puro)
                double EvalTop1(double x) => heightFeet + slope1AddFeet + minTopCalc + mLargeCalc * x;
                double EvalUpperDatum(double x) => EvalTop1(x) - heightFeet * 0.5;
                var cr = SoporteBarandaUnifier.InspectUpperJunctionCreases(
                    activeComb, skewN, juncS,
                    UnitConverter.MetersToFeet(0.0015),
                    EvalUpperDatum, EvalTop1, useHidden);
                if (cr.MaxTopStepFeet > UnitConverter.MetersToFeet(0.0005))
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: desfase superior en junta esviada ({UnitConverter.FeetToMeters(cr.MaxTopStepFeet) * 1000:F2} mm > 0.50 mm).");
                }
                bool expectSmoothUpper = Math.Abs(slopeDiffCalc) < 1e-4 && Math.Abs(slopePct - slope2Pct) < 1e-3;
                if (expectSmoothUpper && cr.CreaseEdgesAboveDatum > 0)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: aristas residuales en junta coplanar ({cr.CreaseEdgesAboveDatum}: {cr.Detail}).");
                }

                // Confirmar transacción real para activar PreprocessFailures exactamente igual que al cargar en proyecto
                var txStatus = flexTx.Commit();
                if (txStatus != TransactionStatus.Committed ||
                    preproc.CapturedErrors.Count > 0 ||
                    preproc.CapturedWarnings.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: Revit reportó fallos al confirmar ({txStatus}): " +
                        $"Errors=[{string.Join(" | ", preproc.CapturedErrors)}], " +
                        $"Warnings=[{string.Join(" | ", preproc.CapturedWarnings)}].");
                }

                logs.Add(
                    $"{tag}: OK [1 sólido, step={UnitConverter.FeetToMeters(cr.MaxTopStepFeet) * 1000:F2}mm, " +
                    $"creases={cr.CreaseEdgesAboveDatum}, ΔZ2={(UnitConverter.FeetToMeters(actualDeltaZ2) * 1000):F1}mm]");
            }

            // 4 ejemplares Próceres (11°) + 4 ejemplares AVP-1PD05 (9°) con Gap V2=0 (horizontal real) + estrés
            VerifyScenario("Proceres-4997303", false, false, 4.125, 0.525, 11.0, -0.2198, 0.000, 0.2610, 0.1176, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("Proceres-4999218", false, true,  4.125, 0.525, 11.0, -0.2198, 0.000, 0.1994, 0.0877, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("Proceres-5005574", true,  true,  4.125, 0.525, 11.0,  0.2198, 0.000, 0.1198, 0.2435, 0.045, 0.045, 0.00, 1.81);
            VerifyScenario("Proceres-5044069", true,  false, 4.125, 0.525, 11.0,  0.2198, 0.000, 0.0859, 0.1722, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("1PD05-5520987",    true,  true,  4.125, 0.525,  9.0,  0.2169, 0.000, 0.0950, 0.2710, 0.045, 0.045, 0.00, 1.81);
            VerifyScenario("1PD05-5521007",    true,  false, 4.125, 0.525,  9.0,  0.2169, 0.000, 0.0900, 0.2470, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("1PD05-5527578",    false, false, 4.125, 0.525,  9.0, -0.2168, 0.000, 0.2270, 0.0960, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("1PD05-5530018",    false, true,  4.125, 0.525,  9.0, -0.2168, 0.000, 0.2140, 0.0985, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("Der-Est1(S=0)", false, false, 4.125, 0.525, 10.0, 0.2182, 0.000, 0.0940, 0.2945, 0.050, 0.050, 0.00, 0.00);
            VerifyScenario("Der-Est1(Slope2=1.81%)", false, false, 4.125, 0.525, 10.0, 0.2182, 0.000, 0.0940, 0.2945, 0.050, 0.050, 0.00, 1.81);
            VerifyScenario("Izq-Est2(S=0)", true, false, 4.125, 0.525, 10.0, -0.2182, 0.000, 0.3250, 0.0974, 0.046, 0.046, 0.00, 0.00);
            VerifyScenario("Izq-Est2(Slope2=1.81%)", true, false, 4.125, 0.525, 10.0, -0.2182, 0.000, 0.3250, 0.0974, 0.046, 0.046, 0.00, 1.81);
            VerifyScenario("Der-Slope1(1.81%)", false, false, 4.125, 0.525, 10.0, 0.2182, 0.000, 0.0940, 0.2945, 0.050, 0.050, 1.81, 0.00);
            VerifyScenario("Der-Flip(Skew15)", false, true, 3.000, 0.800, 15.0, 0.2182, 0.060, 0.1000, 0.3120, 0.050, 0.120, 0.00, 0.00);
            VerifyScenario("Izq-Flip(Skew20)", true, true, 2.500, 0.750, 20.0, -0.2112, -0.050, 0.3109, 0.1052, 0.100, 0.050, 0.00, 0.00);
            VerifyScenario("Der-Skew1(Flat)", false, false, 2.000, 0.525, 1.0, 0.0000, 0.000, 0.2500, 0.2500, 0.050, 0.050, 0.00, 0.00);
            VerifyScenario("Izq-Skew1(Flat)", true, false, 2.000, 0.525, 1.0, 0.0000, 0.000, 0.2500, 0.2500, 0.050, 0.050, 0.00, 0.00);
            VerifyScenario("Der-Skew5(GV2=+30)", false, false, 2.000, 0.525, 5.0, 0.1500, 0.030, 0.2000, 0.3000, 0.050, 0.050, 0.00, 0.00);
            VerifyScenario("Izq-Skew15(GV2=-30)", true, false, 2.000, 0.525, 15.0, -0.1500, -0.030, 0.3000, 0.2000, 0.050, 0.050, 0.00, 0.00);

            {
                var preMan = new StrictFlexFailuresPreprocessor();
                using var txMan = new Transaction(doc, "MCP: Flex Manitoba=No");
                var fhoM = txMan.GetFailureHandlingOptions();
                fhoM.SetFailuresPreprocessor(preMan);
                fhoM.SetClearAfterRollback(true);
                txMan.SetFailureHandlingOptions(fhoM);

                txMan.Start();
                famMgr.Set(pManitoba, 0);
                doc.Regenerate();
                var elZap = doc.GetElement(sbZapataId);
                var elLR = doc.GetElement(sbLargeId);
                var elSR = doc.GetElement(sbRightId);
                var elLL = doc.GetElement(sbLargeLeftId);
                var elSL = doc.GetElement(sbLeftId);
                bool allHidden =
                    (elLR?.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1) == 0 &&
                    (elSR?.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1) == 0 &&
                    (elLL?.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1) == 0 &&
                    (elSL?.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1) == 0 &&
                    (elZap?.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1) == 1;
                var manStatus = txMan.Commit();
                if (!allHidden || manStatus != TransactionStatus.Committed || preMan.CapturedErrors.Count > 0 || preMan.CapturedWarnings.Count > 0)
                    throw new InvalidOperationException(
                        $"Flex [Manitoba=No]: falló verificación (allHidden={allHidden}, status={manStatus}, errs={preMan.CapturedErrors.Count}, warns={preMan.CapturedWarnings.Count}).");
            }
        }
        finally
        {
            if (tgFlex.HasStarted())
                tgFlex.RollBack();
        }

        return string.Join("; ", logs);
    }

    private sealed class StrictFlexFailuresPreprocessor : IFailuresPreprocessor
    {
        public List<string> CapturedErrors { get; } = new();
        public List<string> CapturedWarnings { get; } = new();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            bool hasError = false;
            foreach (var fmsg in failuresAccessor.GetFailureMessages())
            {
                var sev = fmsg.GetSeverity();
                string desc = fmsg.GetDescriptionText();
                if (sev == FailureSeverity.Warning)
                {
                    CapturedWarnings.Add(desc);
                    RevitExternalEventHandler.LogTrace($"Flex StrictWarning: {desc}");
                    failuresAccessor.DeleteWarning(fmsg);
                }
                else if (sev == FailureSeverity.Error)
                {
                    CapturedErrors.Add(desc);
                    RevitExternalEventHandler.LogTrace($"Flex StrictError: {desc}");
                    hasError = true;
                }
            }
            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    private static PlaneSliceMetrics MeasurePlaneSlice(
        Element element,
        XYZ skewNormalXY,
        double targetSFeet,
        double sTolFeet,
        bool allowCombinationFallback,
        bool allowHiddenFallback)
    {
        double minS = double.MaxValue;
        double maxS = double.MinValue;
        var slicePoints = new List<XYZ>();

        var opts = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            IncludeNonVisibleObjects = false,
            ComputeReferences = false
        };

        void ScanGeom(GeometryElement? geom)
        {
            if (geom == null) return;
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
                            double s = pt.X * skewNormalXY.X + pt.Y * skewNormalXY.Y;
                            if (s < minS) minS = s;
                            if (s > maxS) maxS = s;
                            if (Math.Abs(s - targetSFeet) <= sTolFeet)
                                slicePoints.Add(pt);

                            if (i > 0)
                            {
                                var prev = pts[i - 1];
                                double sPrev = prev.X * skewNormalXY.X + prev.Y * skewNormalXY.Y;
                                double ds = s - sPrev;
                                if (Math.Abs(ds) > 1e-9 &&
                                    ((sPrev <= targetSFeet && s >= targetSFeet) ||
                                     (s <= targetSFeet && sPrev >= targetSFeet)))
                                {
                                    double t = (targetSFeet - sPrev) / ds;
                                    slicePoints.Add(prev + (pt - prev) * t);
                                }
                            }
                        }
                    }
                }
                else if (obj is GeometryInstance gi)
                {
                    ScanGeom(gi.GetInstanceGeometry());
                }
            }
        }

        ScanGeom(element.get_Geometry(opts));

        if (slicePoints.Count == 0 && allowCombinationFallback &&
            element is CombinableElement ce && ce.Combinations != null && !ce.Combinations.IsEmpty)
        {
            foreach (GeomCombination gc in ce.Combinations)
            {
                ScanGeom(gc.get_Geometry(opts));
                if (slicePoints.Count > 0) break;
            }
        }

        if (slicePoints.Count == 0 && allowHiddenFallback)
        {
            var hiddenOpts = new Options
            {
                DetailLevel = ViewDetailLevel.Fine,
                IncludeNonVisibleObjects = true,
                ComputeReferences = false
            };
            ScanGeom(element.get_Geometry(hiddenOpts));
        }

        if (slicePoints.Count == 0)
        {
            return new PlaneSliceMetrics
            {
                MinS = minS == double.MaxValue ? 0.0 : minS,
                MaxS = maxS == double.MinValue ? 0.0 : maxS,
                FoundSlice = false
            };
        }

        double sliceMinZ = slicePoints.Min(p => p.Z);
        double sliceMaxZ = slicePoints.Max(p => p.Z);
        double topBand = UnitConverter.MetersToFeet(0.025);
        double botBand = UnitConverter.MetersToFeet(0.020);
        var topPts = slicePoints.Where(p => p.Z >= sliceMaxZ - topBand).ToList();
        var botPts = slicePoints.Where(p => p.Z <= sliceMinZ + botBand).ToList();
        double topAvgZ = topPts.Count > 0 ? (topPts.Min(p => p.Z) + topPts.Max(p => p.Z)) * 0.5 : sliceMaxZ;
        double botAvgZ = botPts.Count > 0 ? (botPts.Min(p => p.Z) + botPts.Max(p => p.Z)) * 0.5 : sliceMinZ;
        double topAvgY = topPts.Count > 0 ? (topPts.Min(p => p.Y) + topPts.Max(p => p.Y)) * 0.5 : 0.0;

        return new PlaneSliceMetrics
        {
            MinS = minS,
            MaxS = maxS,
            SliceMinZ = sliceMinZ,
            SliceMaxZ = sliceMaxZ,
            SliceBotAvgZ = botAvgZ,
            SliceTopAvgZ = topAvgZ,
            SliceTopAvgY = topAvgY,
            FoundSlice = true
        };
    }

    /// <summary>
    /// Crea o reutiliza un símbolo de 'AVP-Perfil Manitoba OverTop' copiando asociaciones base de symLarge2
    /// y enlazando 'Thickness' y 'Slope' a los parámetros propios de Tramo 2.
    /// </summary>
    internal static FamilySymbol GetOrCreateManitobaOverTopSymbol(
        Document doc,
        FamilyManager famMgr,
        FamilySymbol sourceAssocSym,
        FamilySymbol overTopTemplateSym,
        string targetSymbolName,
        FamilyParameter targetThicknessParam,
        FamilyParameter? targetSlopeParam)
    {
        FamilySymbol? sym = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .FirstOrDefault(s =>
                s.Family.Id == overTopTemplateSym.Family.Id &&
                s.Name.Equals(targetSymbolName, StringComparison.OrdinalIgnoreCase));

        if (sym == null)
        {
            sym = overTopTemplateSym.Duplicate(targetSymbolName) as FamilySymbol
                ?? throw new InvalidOperationException($"No se pudo duplicar '{overTopTemplateSym.Name}' como '{targetSymbolName}'.");
        }
        if (!sym.IsActive)
            sym.Activate();

        foreach (Parameter srcP in sourceAssocSym.Parameters)
        {
            if (srcP.Definition == null)
                continue;
            string pName = srcP.Definition.Name;
            if (pName.Equals("Thickness", StringComparison.OrdinalIgnoreCase) ||
                pName.Equals("Slope", StringComparison.OrdinalIgnoreCase) ||
                pName.Equals("Cut Overhang Top", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Parameter? dstP = sym.get_Parameter(srcP.Definition) ?? sym.LookupParameter(pName);
            if (dstP == null || dstP.IsReadOnly)
                continue;

            FamilyParameter? assoc = famMgr.GetAssociatedFamilyParameter(srcP);
            if (assoc != null && famMgr.CanElementParameterBeAssociated(dstP))
            {
                if (famMgr.GetAssociatedFamilyParameter(dstP)?.Id != assoc.Id)
                    famMgr.AssociateElementParameterToFamilyParameter(dstP, assoc);
            }
            else
            {
                switch (srcP.StorageType)
                {
                    case StorageType.Double:
                        dstP.Set(srcP.AsDouble());
                        break;
                    case StorageType.Integer:
                        dstP.Set(srcP.AsInteger());
                        break;
                    case StorageType.ElementId:
                        dstP.Set(srcP.AsElementId());
                        break;
                }
            }
        }

        void BindReq(string pName, FamilyParameter hostFp)
        {
            var dp = sym.LookupParameter(pName)
                ?? throw new InvalidOperationException($"El perfil '{sym.Name}' no contiene el parámetro '{pName}'.");
            if (!famMgr.CanElementParameterBeAssociated(dp))
                throw new InvalidOperationException($"No se pudo asociar '{pName}' en '{sym.Name}'.");
            if (famMgr.GetAssociatedFamilyParameter(dp)?.Id != hostFp.Id)
                famMgr.AssociateElementParameterToFamilyParameter(dp, hostFp);
        }

        BindReq("Thickness", targetThicknessParam);
        if (targetSlopeParam != null)
        {
            BindReq("Slope", targetSlopeParam);
        }
        else if (sourceAssocSym.LookupParameter("Slope") is { } srcSlopeP &&
                 famMgr.GetAssociatedFamilyParameter(srcSlopeP) is { } srcSlopeFp &&
                 sym.LookupParameter("Slope") != null)
        {
            BindReq("Slope", srcSlopeFp);
        }
        return sym;
    }

    /// <summary>
    /// Crea y valida (4/4 estados) la familia de perfil anidada OverTop, extendiendo de forma continua las caras
    /// superiores por encima de la corona para que VoidTop corte con 0.000 mm de desfase y sin arista frontal.
    /// Soporta tanto perfiles laterales (5 curvas) como centrales simétricos (6 curvas).
    /// </summary>
    internal static FamilySymbol EnsureManitobaOverTopBaseSymbol(
        Document hostDoc,
        Family manitobaTemplateFamily,
        string? overTopFamilyName = null,
        double overhangMeters = 0.120)
    {
        string targetFamName = string.IsNullOrWhiteSpace(overTopFamilyName)
            ? OverTopProfileFamilyName
            : overTopFamilyName;

        FamilySymbol? FindExistingValidOverTopSymbol()
        {
            var fam = new FilteredElementCollector(hostDoc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.Name.Equals(targetFamName, StringComparison.OrdinalIgnoreCase));
            if (fam == null)
                return null;

            foreach (ElementId sid in fam.GetFamilySymbolIds())
            {
                if (hostDoc.GetElement(sid) is FamilySymbol s &&
                    s.LookupParameter("Cut Overhang Top") != null &&
                    s.LookupParameter("Height") != null &&
                    s.LookupParameter("Thickness") != null &&
                    s.LookupParameter("Slope") != null)
                {
                    return s;
                }
            }
            return null;
        }

        var existing = FindExistingValidOverTopSymbol();
        if (existing != null)
            return existing;

        string tempDir = Path.Combine(Path.GetTempPath(), "RevitMcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempPath = Path.Combine(tempDir, $"{targetFamName}.rfa");

        var flexStates = new (double ThickM, double SlopePct)[]
        {
            (0.050, 0.00),
            (0.250, 0.00),
            (0.050, 1.81),
            (0.200, 3.00)
        };
        double overFeet = UnitConverter.MetersToFeet(overhangMeters);

        List<CurveElement> GetLoopCurves(Document d) =>
            new FilteredElementCollector(d)
                .OfClass(typeof(CurveElement))
                .Cast<CurveElement>()
                .Where(c => c is DetailCurve && c.GeometryCurve is Line l && l.IsBound)
                .ToList();

        (double BotLeftY, double BotRightY, double KneeY, double TopY) MeasureLoopMetrics(List<CurveElement> loop)
        {
            var pts = new List<XYZ>();
            foreach (var c in loop)
            {
                pts.Add(c.GeometryCurve.GetEndPoint(0));
                pts.Add(c.GeometryCurve.GetEndPoint(1));
            }
            double minX = pts.Min(p => p.X);
            double maxX = pts.Max(p => p.X);
            double maxY = pts.Max(p => p.Y);
            double xTol = UnitConverter.MetersToFeet(0.005);
            double botLeftY = pts.Where(p => Math.Abs(p.X - minX) <= xTol).Min(p => p.Y);
            var rightPts = pts.Where(p => Math.Abs(p.X - maxX) <= xTol).Select(p => p.Y).OrderBy(y => y).ToList();
            double botRightY = rightPts.First();
            double kneeY = rightPts.Last();
            return (botLeftY, botRightY, kneeY, maxY);
        }

        bool TryBuildOverTopVariant(bool nonDestructiveInPlace, out string failureDetail)
        {
            failureDetail = string.Empty;
            Document? profDoc = null;
            try
            {
                profDoc = hostDoc.EditFamily(manitobaTemplateFamily)
                    ?? throw new InvalidOperationException($"EditFamily devolvió null para '{manitobaTemplateFamily.Name}'.");

                var profFamMgr = profDoc.FamilyManager
                    ?? throw new InvalidOperationException("La familia de perfil Manitoba no contiene FamilyManager.");
                var profPlanView = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(ViewPlan))
                    .Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate)
                    ?? throw new InvalidOperationException("La familia de perfil Manitoba no contiene vista de planta.");

                var pThick = RequireParam(profFamMgr, "Thickness");
                var pSlope = RequireParam(profFamMgr, "Slope");
                var pHeight = RequireParam(profFamMgr, "Height");
                double origThick = profFamMgr.CurrentType?.AsDouble(pThick) ?? UnitConverter.MetersToFeet(0.05);
                double origSlope = profFamMgr.CurrentType?.AsDouble(pSlope) ?? 0.0;

                var initCurves = GetLoopCurves(profDoc);
                if (initCurves.Count < 4)
                    throw new InvalidOperationException($"El perfil '{manitobaTemplateFamily.Name}' solo tiene {initCurves.Count} curvas.");

                var allRps = new FilteredElementCollector(profDoc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
                var allDims = new FilteredElementCollector(profDoc).OfClass(typeof(Dimension)).Cast<Dimension>().ToList();
                if (nonDestructiveInPlace)
                {
                    RevitExternalEventHandler.LogTrace(
                        $"ManitobaOverTop insp: RPs={string.Join("; ", allRps.Select(r => $"{r.Name}({r.Id.Value}:N=({r.Normal.X:F2},{r.Normal.Y:F2}),B=({UnitConverter.FeetToMeters(r.BubbleEnd.X):F4},{UnitConverter.FeetToMeters(r.BubbleEnd.Y):F4}))"))}");
                    RevitExternalEventHandler.LogTrace(
                        $"ManitobaOverTop curves: {string.Join("; ", initCurves.Select(c => { var p0 = c.GeometryCurve.GetEndPoint(0); var p1 = c.GeometryCurve.GetEndPoint(1); return $"{c.Id.Value}:({UnitConverter.FeetToMeters(p0.X):F4},{UnitConverter.FeetToMeters(p0.Y):F4})->({UnitConverter.FeetToMeters(p1.X):F4},{UnitConverter.FeetToMeters(p1.Y):F4})"; }))}");
                    var dimDescs = new List<string>();
                    foreach (var d in allDims)
                    {
                        string lbl = "";
                        try { lbl = d.FamilyLabel?.Definition?.Name ?? ""; } catch { lbl = "<align>"; }
                        var rids = new List<long>();
                        if (d.References != null)
                        {
                            foreach (Reference r in d.References) rids.Add(r.ElementId.Value);
                        }
                        dimDescs.Add($"{d.Id.Value}[{lbl},lk={d.IsLocked},refs=({string.Join(",", rids)})]");
                    }
                    RevitExternalEventHandler.LogTrace($"ManitobaOverTop dims: {string.Join("; ", dimDescs)}");
                }

                // Capturar línea base exacta de AVP-Perfil Manitoba sin modificar en los 4 estados de flexión
                var baselineMetrics = new List<(double BotLeftY, double BotRightY, double KneeY, double TopY)>();
                using (var tgBase = new TransactionGroup(profDoc, "MCP: Baseline Manitoba"))
                {
                    tgBase.Start();
                    foreach (var (thickM, slopePct) in flexStates)
                    {
                        using var btx = new Transaction(profDoc, $"MCP: Base T={thickM} S={slopePct}");
                        btx.Start();
                        profFamMgr.Set(pThick, UnitConverter.MetersToFeet(thickM));
                        profFamMgr.Set(pSlope, UnitUtils.ConvertToInternalUnits(slopePct, UnitTypeId.Percentage));
                        profDoc.Regenerate();
                        var bm = MeasureLoopMetrics(GetLoopCurves(profDoc));
                        baselineMetrics.Add(bm);
                        if (nonDestructiveInPlace && Math.Abs(slopePct - 1.81) < 1e-3)
                        {
                            var rpSnap = allRps
                                .Where(r => Math.Abs(r.Normal.Y) > 0.99)
                                .Select(r => $"{r.Id.Value}:{UnitConverter.FeetToMeters(r.BubbleEnd.Y):F4}");
                            RevitExternalEventHandler.LogTrace(
                                $"ManitobaOverTop baseline(T={thickM:F3},S={slopePct:F2}%): " +
                                $"botL={UnitConverter.FeetToMeters(bm.BotLeftY):F4}, botR={UnitConverter.FeetToMeters(bm.BotRightY):F4}, " +
                                $"knee={UnitConverter.FeetToMeters(bm.KneeY):F4}, top={UnitConverter.FeetToMeters(bm.TopY):F4} | HorizRPs=[{string.Join(", ", rpSnap)}]");
                        }
                        btx.Commit();
                    }
                    tgBase.RollBack();
                }

                // Releer curvas limpias tras RollBack
                initCurves = GetLoopCurves(profDoc);
                allRps = new FilteredElementCollector(profDoc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();

                double initMaxY = initCurves.Max(c => Math.Max(c.GeometryCurve.GetEndPoint(0).Y, c.GeometryCurve.GetEndPoint(1).Y));
                var topCurve = initCurves
                    .Where(c => Math.Abs(c.GeometryCurve.GetEndPoint(0).Y - c.GeometryCurve.GetEndPoint(1).Y) < 1e-4 &&
                                Math.Abs(c.GeometryCurve.GetEndPoint(0).Y - initMaxY) < 1e-3)
                    .OrderByDescending(c => c.GeometryCurve.Length)
                    .FirstOrDefault()
                    ?? throw new InvalidOperationException("No se encontró la arista superior horizontal en AVP-Perfil Manitoba.");

                XYZ tp0 = topCurve.GeometryCurve.GetEndPoint(0);
                XYZ tp1 = topCurve.GeometryCurve.GetEndPoint(1);
                XYZ pL = tp0.X <= tp1.X ? tp0 : tp1;
                XYZ pR = tp0.X <= tp1.X ? tp1 : tp0;

                bool SharesPoint(CurveElement c, XYZ target, out XYZ other)
                {
                    XYZ a = c.GeometryCurve.GetEndPoint(0);
                    XYZ b = c.GeometryCurve.GetEndPoint(1);
                    if (a.DistanceTo(target) < 1e-4) { other = b; return true; }
                    if (b.DistanceTo(target) < 1e-4) { other = a; return true; }
                    other = XYZ.Zero;
                    return false;
                }

                CurveElement? leftCurve = null, rightCurve = null;
                XYZ pLOther = XYZ.Zero, pROther = XYZ.Zero;
                foreach (var c in initCurves)
                {
                    if (c.Id == topCurve.Id) continue;
                    if (leftCurve == null && SharesPoint(c, pL, out XYZ oL)) { leftCurve = c; pLOther = oL; }
                    else if (rightCurve == null && SharesPoint(c, pR, out XYZ oR)) { rightCurve = c; pROther = oR; }
                }
                if (leftCurve == null || rightCurve == null)
                    throw new InvalidOperationException("No se localizaron las dos aristas laterales conectadas al tope de AVP-Perfil Manitoba.");

                CurveElement? FindAdjLower(XYZ pt, ElementId skipId, out XYZ otherPt)
                {
                    foreach (var c in initCurves)
                    {
                        if (c.Id == topCurve.Id || c.Id == skipId) continue;
                        if (SharesPoint(c, pt, out otherPt)) return c;
                    }
                    otherPt = XYZ.Zero;
                    return null;
                }
                var leftAdjCurve = FindAdjLower(pLOther, leftCurve.Id, out XYZ pBotLeft);
                var rightBotVert = FindAdjLower(pROther, rightCurve.Id, out XYZ pBotRight);
                CurveElement? bottomHorizCurve = null;
                if (leftAdjCurve != null && rightBotVert != null && pBotLeft.DistanceTo(pBotRight) > 1e-3)
                {
                    bottomHorizCurve = FindAdjLower(pBotLeft, leftAdjCurve.Id, out _);
                }

                double dyL = pL.Y - pLOther.Y;
                double dyR = pR.Y - pROther.Y;
                if (Math.Abs(dyL) < 1e-4 || Math.Abs(dyR) < 1e-4)
                    throw new InvalidOperationException("Las aristas laterales junto a la corona tienen altura cero.");

                double slopeL = (pL.X - pLOther.X) / dyL;
                double slopeR = (pR.X - pROther.X) / dyR;

                // Sondear qué ReferencePlanes siguen exactamente a cada esquina al flexionar Thickness y Slope
                var initHorizCoords = allRps.Where(r => Math.Abs(r.Normal.Y) > 0.99)
                    .ToDictionary(r => r.Id, r => r.BubbleEnd.Y);
                var initVertCoords = allRps.Where(r => Math.Abs(r.Normal.X) > 0.99)
                    .ToDictionary(r => r.Id, r => r.BubbleEnd.X);

                ElementId? rpTopId = null, rpLeftTopId = null, rpRightTopId = null;
                ElementId? rpLOtherXId = null, rpLOtherYId = null, rpROtherXId = null, rpROtherYId = null;
                ElementId? rpBotLeftXId = null, rpBotLeftYId = null, rpBotRightXId = null, rpBotRightYId = null;

                using (var probeTx = new Transaction(profDoc, "MCP: Sondear planos Manitoba"))
                {
                    probeTx.Start();
                    profFamMgr.Set(pThick, origThick + UnitConverter.MetersToFeet(0.10));
                    profFamMgr.Set(pSlope, origSlope + UnitUtils.ConvertToInternalUnits(2.0, UnitTypeId.Percentage));
                    profDoc.Regenerate();

                    var tcNow = profDoc.GetElement(topCurve.Id) as CurveElement;
                    var lcNow = profDoc.GetElement(leftCurve.Id) as CurveElement;
                    var rcNow = profDoc.GetElement(rightCurve.Id) as CurveElement;
                    var laNow = leftAdjCurve != null ? profDoc.GetElement(leftAdjCurve.Id) as CurveElement : null;
                    var rvNow = rightBotVert != null ? profDoc.GetElement(rightBotVert.Id) as CurveElement : null;
                    if (tcNow != null && lcNow != null && rcNow != null)
                    {
                        XYZ t0 = tcNow.GeometryCurve.GetEndPoint(0);
                        XYZ t1 = tcNow.GeometryCurve.GetEndPoint(1);
                        XYZ pL2 = t0.X <= t1.X ? t0 : t1;
                        XYZ pR2 = t0.X <= t1.X ? t1 : t0;
                        double newMaxY = pL2.Y;
                        SharesPoint(lcNow, pL2, out XYZ pLOther2);
                        SharesPoint(rcNow, pR2, out XYZ pROther2);
                        XYZ pBotLeftNow = pBotLeft;
                        if (laNow != null)
                            SharesPoint(laNow, pLOther2, out pBotLeftNow);
                        XYZ pBotRightNow = pBotRight;
                        if (rvNow != null)
                            SharesPoint(rvNow, pROther2, out pBotRightNow);

                        ElementId? MatchPlane(Dictionary<ElementId, double> initMap, bool isVert, double v0, double v1)
                        {
                            ElementId? bestId = null;
                            double bestScore = double.MaxValue;
                            foreach (var kv in initMap)
                            {
                                if (profDoc.GetElement(kv.Key) is not ReferencePlane rp) continue;
                                double cur = isVert ? rp.BubbleEnd.X : rp.BubbleEnd.Y;
                                double err = Math.Abs(kv.Value - v0) + Math.Abs(cur - v1);
                                if (Math.Abs(kv.Value - v0) < 2e-3 && Math.Abs(cur - v1) < 2e-3 && err < bestScore)
                                {
                                    bestScore = err;
                                    bestId = kv.Key;
                                }
                            }
                            return bestId;
                        }

                        rpTopId = MatchPlane(initHorizCoords, false, initMaxY, newMaxY);
                        rpLeftTopId = MatchPlane(initVertCoords, true, pL.X, pL2.X);
                        rpRightTopId = MatchPlane(initVertCoords, true, pR.X, pR2.X);
                        rpLOtherXId = MatchPlane(initVertCoords, true, pLOther.X, pLOther2.X);
                        rpLOtherYId = MatchPlane(initHorizCoords, false, pLOther.Y, pLOther2.Y);
                        rpROtherXId = MatchPlane(initVertCoords, true, pROther.X, pROther2.X);
                        rpROtherYId = MatchPlane(initHorizCoords, false, pROther.Y, pROther2.Y);
                        rpBotLeftXId = MatchPlane(initVertCoords, true, pBotLeft.X, pBotLeftNow.X);
                        rpBotLeftYId = MatchPlane(initHorizCoords, false, pBotLeft.Y, pBotLeftNow.Y);
                        rpBotRightXId = MatchPlane(initVertCoords, true, pBotRight.X, pBotRightNow.X);
                        rpBotRightYId = MatchPlane(initHorizCoords, false, pBotRight.Y, pBotRightNow.Y);
                    }

                    probeTx.RollBack();
                }

                // Releer referencias tras RollBack de probeTx
                topCurve = (CurveElement)profDoc.GetElement(topCurve.Id)!;
                leftCurve = (CurveElement)profDoc.GetElement(leftCurve.Id)!;
                rightCurve = (CurveElement)profDoc.GetElement(rightCurve.Id)!;
                leftAdjCurve = leftAdjCurve != null ? profDoc.GetElement(leftAdjCurve.Id) as CurveElement : null;
                rightBotVert = rightBotVert != null ? profDoc.GetElement(rightBotVert.Id) as CurveElement : null;
                bottomHorizCurve = bottomHorizCurve != null ? profDoc.GetElement(bottomHorizCurve.Id) as CurveElement : null;

                RevitExternalEventHandler.LogTrace(
                    $"ManitobaOverTop sonda (inPlace={nonDestructiveInPlace}): topRP={rpTopId?.Value}, leftTopRP={rpLeftTopId?.Value}, rightTopRP={rpRightTopId?.Value}, " +
                    $"slopeL={slopeL:F4}, slopeR={slopeR:F4}, LOther=({rpLOtherXId?.Value},{rpLOtherYId?.Value}), ROther=({rpROtherXId?.Value},{rpROtherYId?.Value}), BotR=({rpBotRightXId?.Value},{rpBotRightYId?.Value}).");

                int expectedCurveCount = initCurves.Count;

                using (var tx = new Transaction(profDoc, "MCP: Extender perfil Manitoba OverTop"))
                {
                    var fho = tx.GetFailureHandlingOptions();
                    fho.SetFailuresPreprocessor(new StrictFlexFailuresPreprocessor());
                    fho.SetClearAfterRollback(true);
                    tx.SetFailureHandlingOptions(fho);
                    tx.Start();

                    ReferencePlane ResolveOrMakePlane(ElementId? id, bool isVert, double coord, string name)
                    {
                        if (id != null && profDoc.GetElement(id) is ReferencePlane existingRp)
                            return existingRp;
                        var rp = isVert
                            ? profDoc.FamilyCreate.NewReferencePlane(new XYZ(coord, 3.0, 0.0), new XYZ(coord, -1.0, 0.0), XYZ.BasisZ, profPlanView)
                            : profDoc.FamilyCreate.NewReferencePlane(new XYZ(2.0, coord, 0.0), new XYZ(-2.0, coord, 0.0), XYZ.BasisZ, profPlanView);
                        rp.Name = name;
                        return rp;
                    }

                    var rpTop = ResolveOrMakePlane(rpTopId, false, initMaxY, "Manitoba_Top_Ref");
                    var rpLeftTop = ResolveOrMakePlane(rpLeftTopId, true, pL.X, "Manitoba_TopLeft_Ref");
                    var rpRightTop = ResolveOrMakePlane(rpRightTopId, true, pR.X, "Manitoba_TopRight_Ref");
                    profDoc.Regenerate();

                    void TransferDimsFromCurveToPlane(ElementId curveId, ReferencePlane targetRp)
                    {
                        var dims = new FilteredElementCollector(profDoc).OfClass(typeof(Dimension)).Cast<Dimension>().ToList();
                        foreach (var d in dims)
                        {
                            if (!d.IsValidObject || d is SpotDimension) continue;
                            if (d.DimensionShape != DimensionShape.Linear || d.NumberOfSegments > 1) continue;
                            if (d.References == null || d.References.Size != 2) continue;

                            FamilyParameter? lbl;
                            try { lbl = d.FamilyLabel; }
                            catch { continue; }

                            bool hasCurveRef = false;
                            var newArr = new ReferenceArray();
                            foreach (Reference r in d.References)
                            {
                                if (r.ElementId == curveId)
                                {
                                    hasCurveRef = true;
                                    newArr.Append(targetRp.GetReference());
                                }
                                else
                                {
                                    newArr.Append(r);
                                }
                            }
                            if (!hasCurveRef || d.Curve is not Line dLine) continue;

                            bool locked = d.IsLocked;
                            if (lbl == null && !locked) continue;

                            if (d.Pinned) d.Pinned = false;
                            profDoc.Delete(d.Id);
                            var nd = profDoc.FamilyCreate.NewLinearDimension(profPlanView, dLine, newArr);
                            if (lbl != null) nd.FamilyLabel = lbl;
                            else if (locked) nd.IsLocked = true;
                        }
                    }

                    TransferDimsFromCurveToPlane(topCurve.Id, rpTop);
                    if (!nonDestructiveInPlace)
                    {
                        if (Math.Abs(slopeL) < 1e-3) TransferDimsFromCurveToPlane(leftCurve.Id, rpLeftTop);
                        if (Math.Abs(slopeR) < 1e-3) TransferDimsFromCurveToPlane(rightCurve.Id, rpRightTop);
                    }

                    var pCutOver = FindParam(profFamMgr, "Cut Overhang Top")
                        ?? profFamMgr.AddParameter("Cut Overhang Top", GroupTypeId.Geometry, SpecTypeId.Length, false);
                    if (!string.IsNullOrEmpty(pCutOver.Formula)) profFamMgr.SetFormula(pCutOver, null);
                    profFamMgr.Set(pCutOver, overFeet);

                    var rpOverTop = profDoc.FamilyCreate.NewReferencePlane(
                        new XYZ(2.5, initMaxY + overFeet, 0.0),
                        new XYZ(-2.5, initMaxY + overFeet, 0.0),
                        XYZ.BasisZ,
                        profPlanView);
                    rpOverTop.Name = "OverTop_Top_Y";
                    profDoc.Regenerate();

                    var raY = new ReferenceArray();
                    raY.Append(rpTop.GetReference());
                    raY.Append(rpOverTop.GetReference());
                    var dimOverY = profDoc.FamilyCreate.NewLinearDimension(
                        profPlanView,
                        Line.CreateBound(new XYZ(pL.X - 0.5, initMaxY, 0.0), new XYZ(pL.X - 0.5, initMaxY + overFeet, 0.0)),
                        raY);
                    dimOverY.FamilyLabel = pCutOver;

                    var pProfBaseW = FindParam(profFamMgr, "Base Width");
                    var pProfTopW = FindParam(profFamMgr, "Top Width");
                    double baseWM = pProfBaseW != null ? (profFamMgr.CurrentType?.AsDouble(pProfBaseW) ?? 0.0) : 0.0;
                    double topWM = pProfTopW != null ? (profFamMgr.CurrentType?.AsDouble(pProfTopW) ?? 0.0) : 0.0;
                    double profHeightVal = profFamMgr.CurrentType?.AsDouble(pHeight) ?? 0.0;
                    bool isSymmSloped = Math.Abs(slopeL) > 1e-3 && Math.Abs(slopeR) > 1e-3 && Math.Abs(slopeL + slopeR) < 1e-3;

                    ReferencePlane MakeSlopedOverXPlane(ReferencePlane baseRp, double baseX, double slope, string rpName, string dxParamName)
                    {
                        if (Math.Abs(slope) * overFeet < UnitConverter.MetersToFeet(0.001))
                            return baseRp;

                        double dxSigned = slope * overFeet;
                        double targetX = baseX + dxSigned;
                        var rpNew = profDoc.FamilyCreate.NewReferencePlane(
                            new XYZ(targetX, initMaxY + overFeet + 1.0, 0.0),
                            new XYZ(targetX, initMaxY - 0.5, 0.0),
                            XYZ.BasisZ,
                            profPlanView);
                        rpNew.Name = rpName;
                        profDoc.Regenerate();

                        var pDx = FindParam(profFamMgr, dxParamName)
                            ?? profFamMgr.AddParameter(dxParamName, GroupTypeId.Constraints, SpecTypeId.Length, false);

                        string? dynFormula = null;
                        if (pProfBaseW != null && pProfTopW != null && profHeightVal > 1e-4 && baseWM > topWM)
                        {
                            double denomScale = isSymmSloped ? 2.0 : 1.0;
                            double geomSlope = (baseWM - topWM) / (denomScale * profHeightVal);
                            if (Math.Abs(geomSlope - Math.Abs(slope)) < 1e-3)
                            {
                                dynFormula = isSymmSloped
                                    ? "Cut Overhang Top * (Base Width - Top Width) / (2 * Height)"
                                    : "Cut Overhang Top * (Base Width - Top Width) / Height";
                            }
                        }

                        string magExpr = Math.Abs(slope).ToString("F8", CultureInfo.InvariantCulture);
                        profFamMgr.SetFormula(pDx, dynFormula ?? $"Cut Overhang Top * {magExpr}");

                        var raX = new ReferenceArray();
                        if (dxSigned >= 0.0)
                        {
                            raX.Append(baseRp.GetReference());
                            raX.Append(rpNew.GetReference());
                        }
                        else
                        {
                            raX.Append(rpNew.GetReference());
                            raX.Append(baseRp.GetReference());
                        }
                        var dimX = profDoc.FamilyCreate.NewLinearDimension(
                            profPlanView,
                            Line.CreateBound(new XYZ(Math.Min(baseX, targetX), initMaxY + overFeet + 0.3, 0.0), new XYZ(Math.Max(baseX, targetX), initMaxY + overFeet + 0.3, 0.0)),
                            raX);
                        dimX.FamilyLabel = pDx;
                        return rpNew;
                    }

                    var rpOverLeft = MakeSlopedOverXPlane(rpLeftTop, pL.X, slopeL, "OverTop_Left_X", "OverDX Left");
                    var rpOverRight = MakeSlopedOverXPlane(rpRightTop, pR.X, slopeR, "OverTop_Right_X", "OverDX Right");
                    profDoc.Regenerate();

                    XYZ pLOv = new XYZ(Math.Abs(slopeL) * overFeet < UnitConverter.MetersToFeet(0.001) ? pL.X : pL.X + slopeL * overFeet, initMaxY + overFeet, 0.0);
                    XYZ pROv = new XYZ(Math.Abs(slopeR) * overFeet < UnitConverter.MetersToFeet(0.001) ? pR.X : pR.X + slopeR * overFeet, initMaxY + overFeet, 0.0);

                    void AlignEp(CurveElement ce, int epIdx, ReferencePlane rpX, ReferencePlane rpY)
                    {
                        var r = ce.GeometryCurve.GetEndPointReference(epIdx)
                            ?? throw new InvalidOperationException("Referencia nula de extremo en OverTop.");
                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpX.GetReference(), r);
                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpY.GetReference(), r);
                    }

                    profDoc.Delete(topCurve.Id);

                    if (nonDestructiveInPlace)
                    {
                        bool lEnd0IsTop = leftCurve.GeometryCurve.GetEndPoint(0).DistanceTo(pL) < 1e-4;
                        bool rEnd0IsTop = rightCurve.GeometryCurve.GetEndPoint(0).DistanceTo(pR) < 1e-4;
                        leftCurve.SetGeometryCurve(lEnd0IsTop ? Line.CreateBound(pLOv, pLOther) : Line.CreateBound(pLOther, pLOv), false);
                        rightCurve.SetGeometryCurve(rEnd0IsTop ? Line.CreateBound(pROv, pROther) : Line.CreateBound(pROther, pROv), false);
                        var newTop = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pLOv, pROv));
                        profDoc.Regenerate();

                        int lTopIdx = lEnd0IsTop ? 0 : 1;
                        int rTopIdx = rEnd0IsTop ? 0 : 1;
                        AlignEp(newTop, 0, rpOverLeft, rpOverTop);
                        AlignEp(newTop, 1, rpOverRight, rpOverTop);
                        AlignEp(leftCurve, lTopIdx, rpOverLeft, rpOverTop);
                        AlignEp(rightCurve, rTopIdx, rpOverRight, rpOverTop);
                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpOverTop.GetReference(), newTop.GeometryCurve.Reference);
                    }
                    else
                    {
                        profDoc.Delete(leftCurve.Id);
                        profDoc.Delete(rightCurve.Id);
                        profDoc.Regenerate();

                        var newLeft = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pLOther, pLOv));
                        var newTop = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pLOv, pROv));
                        var newRight = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pROv, pROther));
                        profDoc.Regenerate();

                        var rpLBotX = (ReferencePlane)profDoc.GetElement(rpLOtherXId!)!;
                        var rpLBotY = (ReferencePlane)profDoc.GetElement(rpLOtherYId!)!;
                        var rpRBotX = (ReferencePlane)profDoc.GetElement(rpROtherXId!)!;
                        var rpRBotY = (ReferencePlane)profDoc.GetElement(rpROtherYId!)!;

                        AlignEp(newLeft, 0, rpLBotX, rpLBotY);
                        AlignEp(newLeft, 1, rpOverLeft, rpOverTop);
                        AlignEp(newTop, 0, rpOverLeft, rpOverTop);
                        AlignEp(newTop, 1, rpOverRight, rpOverTop);
                        AlignEp(newRight, 0, rpOverRight, rpOverTop);
                        AlignEp(newRight, 1, rpRBotX, rpRBotY);

                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpOverTop.GetReference(), newTop.GeometryCurve.Reference);
                        if (rpOverLeft.Id == rpLeftTop.Id && newLeft.GeometryCurve.Reference != null)
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpOverLeft.GetReference(), newLeft.GeometryCurve.Reference);
                        if (rpOverRight.Id == rpRightTop.Id && newRight.GeometryCurve.Reference != null)
                            profDoc.FamilyCreate.NewAlignment(profPlanView, rpOverRight.GetReference(), newRight.GeometryCurve.Reference);

                        // Reasegurar explícitamente los extremos inferiores contra sus planos sondeados (5 o 6 curvas)
                        if (leftAdjCurve != null && rpBotLeftXId != null && rpBotLeftYId != null)
                        {
                            var rpBlX = (ReferencePlane)profDoc.GetElement(rpBotLeftXId)!;
                            var rpBlY = (ReferencePlane)profDoc.GetElement(rpBotLeftYId)!;
                            int laLeftIdx = leftAdjCurve.GeometryCurve.GetEndPoint(0).DistanceTo(pLOther) < 1e-4 ? 0 : 1;
                            AlignEp(leftAdjCurve, laLeftIdx, rpLBotX, rpLBotY);
                            AlignEp(leftAdjCurve, 1 - laLeftIdx, rpBlX, rpBlY);
                        }
                        if (rightBotVert != null && rpBotRightXId != null && rpBotRightYId != null)
                        {
                            var rpBrX = (ReferencePlane)profDoc.GetElement(rpBotRightXId)!;
                            var rpBrY = (ReferencePlane)profDoc.GetElement(rpBotRightYId)!;
                            int rvBotIdx = rightBotVert.GeometryCurve.GetEndPoint(0).DistanceTo(pBotRight) < 1e-4 ? 0 : 1;
                            AlignEp(rightBotVert, rvBotIdx, rpBrX, rpBrY);
                            AlignEp(rightBotVert, 1 - rvBotIdx, rpRBotX, rpRBotY);
                        }
                        if (bottomHorizCurve != null && rpBotLeftXId != null && rpBotLeftYId != null && rpBotRightXId != null && rpBotRightYId != null)
                        {
                            var rpBlX = (ReferencePlane)profDoc.GetElement(rpBotLeftXId)!;
                            var rpBlY = (ReferencePlane)profDoc.GetElement(rpBotLeftYId)!;
                            var rpBrX = (ReferencePlane)profDoc.GetElement(rpBotRightXId)!;
                            var rpBrY = (ReferencePlane)profDoc.GetElement(rpBotRightYId)!;
                            int bhLeftIdx = bottomHorizCurve.GeometryCurve.GetEndPoint(0).DistanceTo(pBotLeft) < 1e-4 ? 0 : 1;
                            AlignEp(bottomHorizCurve, bhLeftIdx, rpBlX, rpBlY);
                            AlignEp(bottomHorizCurve, 1 - bhLeftIdx, rpBrX, rpBrY);
                        }
                    }

                    profDoc.Regenerate();
                    if (tx.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("No se confirmó la extensión OverTop en AVP-Perfil Manitoba OverTop.");
                }

                // Flex-test estricto 4/4 comparando cada esquina contra la línea base sin modificar de AVP-Perfil Manitoba
                using (var tgOvFlex = new TransactionGroup(profDoc, "MCP: Flex Manitoba OverTop"))
                {
                    tgOvFlex.Start();
                    double minEdgeFeet = UnitConverter.MetersToFeet(0.001);
                    double exactTolFeet = UnitConverter.MetersToFeet(0.0005);

                    for (int si = 0; si < flexStates.Length; si++)
                    {
                        var (thickM, slopePct) = flexStates[si];
                        var bm = baselineMetrics[si];
                        var pre = new StrictFlexFailuresPreprocessor();
                        using var ftx = new Transaction(profDoc, $"MCP: Flex OverTop T={thickM} S={slopePct}");
                        var fho = ftx.GetFailureHandlingOptions();
                        fho.SetFailuresPreprocessor(pre);
                        fho.SetClearAfterRollback(true);
                        ftx.SetFailureHandlingOptions(fho);
                        ftx.Start();

                        profFamMgr.Set(pThick, UnitConverter.MetersToFeet(thickM));
                        profFamMgr.Set(pSlope, UnitUtils.ConvertToInternalUnits(slopePct, UnitTypeId.Percentage));
                        profDoc.Regenerate();

                        var curLoop = GetLoopCurves(profDoc);
                        if (curLoop.Count != expectedCurveCount)
                            throw new InvalidOperationException($"ManitobaOverTop flex esperó {expectedCurveCount} curvas, obtuvo {curLoop.Count}.");

                        var endpoints = new List<XYZ>();
                        foreach (var c in curLoop)
                        {
                            if (c.GeometryCurve.Length < minEdgeFeet)
                                throw new InvalidOperationException($"ManitobaOverTop flex arista corta ({UnitConverter.FeetToMeters(c.GeometryCurve.Length) * 1000:F2}mm).");
                            endpoints.Add(c.GeometryCurve.GetEndPoint(0));
                            endpoints.Add(c.GeometryCurve.GetEndPoint(1));
                        }

                        foreach (var pt in endpoints)
                        {
                            if (endpoints.Count(q => q.DistanceTo(pt) < 1e-4) < 2)
                                throw new InvalidOperationException($"ManitobaOverTop flex lazo abierto en ({UnitConverter.FeetToMeters(pt.X):F4},{UnitConverter.FeetToMeters(pt.Y):F4})m.");
                        }

                        var om = MeasureLoopMetrics(curLoop);
                        if (Math.Abs(om.BotLeftY - bm.BotLeftY) > exactTolFeet ||
                            Math.Abs(om.BotRightY - bm.BotRightY) > exactTolFeet ||
                            Math.Abs(om.KneeY - bm.KneeY) > exactTolFeet ||
                            Math.Abs(om.TopY - (bm.TopY + overFeet)) > exactTolFeet)
                        {
                            throw new InvalidOperationException(
                                $"ManitobaOverTop flex (T={thickM:F3},S={slopePct:F2}%) divergió de baseline: " +
                                $"botL={UnitConverter.FeetToMeters(om.BotLeftY):F4}(exp {UnitConverter.FeetToMeters(bm.BotLeftY):F4}), " +
                                $"botR={UnitConverter.FeetToMeters(om.BotRightY):F4}(exp {UnitConverter.FeetToMeters(bm.BotRightY):F4}), " +
                                $"knee={UnitConverter.FeetToMeters(om.KneeY):F4}(exp {UnitConverter.FeetToMeters(bm.KneeY):F4}), " +
                                $"top={UnitConverter.FeetToMeters(om.TopY):F4}(exp {UnitConverter.FeetToMeters(bm.TopY + overFeet):F4}).");
                        }

                        var st = ftx.Commit();
                        if (st != TransactionStatus.Committed || pre.CapturedErrors.Count > 0 || pre.CapturedWarnings.Count > 0)
                            throw new InvalidOperationException($"ManitobaOverTop flex errores={pre.CapturedErrors.Count}, avisos={pre.CapturedWarnings.Count}.");
                    }
                    tgOvFlex.RollBack();
                    RevitExternalEventHandler.LogTrace($"BarreraMsrSkewedLateral PerfilManitobaOverTop (inPlace={nonDestructiveInPlace}) flex verification 4/4 EXACT MATCH PASSED (0 warnings, 0 errors).");
                }

                profDoc.SaveAs(tempPath, new SaveAsOptions { OverwriteExistingFile = true });
                profDoc.Close(false);
                profDoc = null;
                return true;
            }
            catch (Exception ex)
            {
                failureDetail = ex.Message;
                RevitExternalEventHandler.LogTrace($"ManitobaOverTop variante (inPlace={nonDestructiveInPlace}) rechazada: {ex.Message}");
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

        try
        {
            if (!TryBuildOverTopVariant(true, out string errA) &&
                !TryBuildOverTopVariant(false, out string errB))
            {
                throw new InvalidOperationException(
                    $"No se pudo construir '{targetFamName}' fiel al perfil Manitoba original: [InPlace] {errA} || [Rebuild] {errB}");
            }

            Family? overFam = null;
            using (var loadTx = new Transaction(hostDoc, $"MCP: Cargar perfil {targetFamName}"))
            {
                var lFho = loadTx.GetFailureHandlingOptions();
                lFho.SetFailuresPreprocessor(new BarreraMsrUnifier.RollbackOnErrorFailuresPreprocessor());
                loadTx.SetFailureHandlingOptions(lFho);
                loadTx.Start();
                hostDoc.LoadFamily(tempPath, new SoporteBarandaUnifier.SimpleFamilyLoadOptions(), out overFam);
                loadTx.Commit();
            }

            overFam ??= new FilteredElementCollector(hostDoc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.Name.Equals(targetFamName, StringComparison.OrdinalIgnoreCase));
            if (overFam == null)
                throw new InvalidOperationException($"No se pudo cargar '{targetFamName}' en '{hostDoc.Title}'.");

            var baseId = overFam.GetFamilySymbolIds().FirstOrDefault();
            return (baseId != null ? hostDoc.GetElement(baseId) as FamilySymbol : null)
                ?? throw new InvalidOperationException($"'{targetFamName}' no contiene FamilySymbol.");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            catch { }
        }
    }
}

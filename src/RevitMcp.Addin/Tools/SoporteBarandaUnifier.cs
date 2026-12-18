using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Core.Models;
using RevitMcp.Core.Units;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Unifica la familia esviada de soporte en L 'Soporte de baranda.rfa':
///   - Conserva únicamente el tipo 'AVP-Soporte de baranda_m=3350mm' (elimina 'AVP-Soporte de baranda_m=775mm').
///   - Respeta íntegros los parámetros y fórmulas existentes ('Length', 'L1', 'L2 = Base Width * tan(Skew Angle)',
///     'Gap V', 'Height L', 'Height R', 'Toe Depth', 'Toe Width', 'Thickness', 'Top Width', 'Base Width', 'Flip').
///   - Añade los parámetros de ejemplar 'Length 2' (0.775 m), 'Gap V2' (0.000 m), 'Height 2' (0.000 m = coplanar)
///     y 'Tramo 2 Izquierdo' (No por defecto), más los parámetros de tipo 'Toe Depth 2' (0.000 m) y 'Toe Width 2' (0.000 m).
///   - Crea dos conjuntos monolíticos excluyentes mediante Comb+Comb ('Vis Tramo2 Der' y 'Vis Tramo2 Izq')
///     para eliminar la línea de unión sin afectar los valores ni la flexión paramétrica.
/// </summary>
internal static class SoporteBarandaUnifier
{
    private const string UnifiedTypeName = "AVP-Soporte de baranda_m=3350mm";
    private const string ObsoleteTypeName = "AVP-Soporte de baranda_m=775mm";
    private const string NoToeProfileFamilyName = "AVP-Perfil Soporte de baranda SinPuntera";
    private const string TopCutProfileFamilyName = "AVP-Perfil Corte Top Tramo2";
    private const string Tramo2LeftToggleParamName = "Tramo 2 Izquierdo";
    private const string VisRightParamName = "Vis Tramo2 Der";
    private const string VisLeftParamName = "Vis Tramo2 Izq";
    private const string Tramo2PlanePrefix = "Tramo2_";

    private readonly struct SolidSpanSummary
    {
        public int SolidCount { get; init; }
        public double MinS { get; init; }
        public double MaxS { get; init; }
        public double TotalVolume { get; init; }
    }

    private readonly struct ProfileMetrics
    {
        public bool Found { get; init; }
        public double MinZAtPoint { get; init; }
        public double MaxZErr { get; init; }
        public double MinZErr { get; init; }
        public double MinZ { get; init; }
        public double MaxZ { get; init; }
    }

    public static EditFamilyGeometryResponse Execute(UIDocument uidoc, Document doc, EditFamilyGeometryRequest request)
    {
        _ = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento activo no contiene un FamilyManager.");

        double defaultLen2Meters = request.NumericValue.HasValue && request.NumericValue.Value > 0
            ? request.NumericValue.Value
            : 0.775;
        double defaultGapV2Meters = request.OffsetMeters ?? 0.0;
        double defaultHeight2Meters = request.StartOffsetMeters ?? 0.0;
        double defaultToe2Meters = request.EndOffsetMeters ?? 0.0;

        double defaultLen2Feet = UnitConverter.MetersToFeet(defaultLen2Meters);
        double defaultGapV2Feet = UnitConverter.MetersToFeet(defaultGapV2Meters);
        double defaultHeight2Feet = UnitConverter.MetersToFeet(defaultHeight2Meters);
        _ = defaultToe2Meters;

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
            using var tg = new TransactionGroup(doc, $"MCP: Unificar Soporte de baranda ({strategy}/{joinStrategy})");
            tg.Start();

            try
            {
                string report = RunUnificationAttempt(
                    doc, planView,
                    defaultLen2Feet, defaultGapV2Feet, defaultHeight2Feet,
                    strategy, joinStrategy,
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
                failureLogs.Add($"[{strategy}/{joinStrategy}] {ex.Message}");
                RevitExternalEventHandler.LogTrace($"SoporteBaranda intento [{strategy}/{joinStrategy}] revertido: {ex}");
                try
                {
                    if (tg.HasStarted()) tg.RollBack();
                }
                catch { }
            }
        }

        throw new InvalidOperationException(
            $"No se pudo completar la unificación monolítica de 'Soporte de baranda.rfa'. Intentos: {string.Join(" | ", failureLogs)}");
    }

    private static FamilyParameter? FindParam(FamilyManager famMgr, string name) =>
        famMgr.Parameters.Cast<FamilyParameter>()
            .FirstOrDefault(p => p.Definition != null &&
                                 p.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string RunUnificationAttempt(
        Document doc,
        ViewPlan planView,
        double defaultLen2Feet,
        double defaultGapV2Feet,
        double defaultHeight2Feet,
        string strategy,
        string joinStrategy,
        out List<ElementId> createdIds)
    {
        createdIds = new List<ElementId>();
        var localIds = createdIds;

        var famMgr = doc.FamilyManager
            ?? throw new InvalidOperationException("El documento activo no contiene un FamilyManager.");

        // 1. Validar parámetros existentes clave de Soporte de baranda
        var pLength = FindParam(famMgr, "Length") ?? throw new InvalidOperationException("Falta parámetro 'Length'.");
        var pL1 = FindParam(famMgr, "L1") ?? throw new InvalidOperationException("Falta parámetro 'L1'.");
        var pL2 = FindParam(famMgr, "L2") ?? throw new InvalidOperationException("Falta parámetro 'L2'.");
        var pSkewAngle = FindParam(famMgr, "Skew Angle") ?? throw new InvalidOperationException("Falta parámetro 'Skew Angle'.");
        var pGapV = FindParam(famMgr, "Gap V") ?? throw new InvalidOperationException("Falta parámetro 'Gap V'.");
        var pHeightL = FindParam(famMgr, "Height L") ?? throw new InvalidOperationException("Falta parámetro 'Height L'.");
        var pHeightR = FindParam(famMgr, "Height R") ?? throw new InvalidOperationException("Falta parámetro 'Height R'.");
        var pBaseWidth = FindParam(famMgr, "Base Width") ?? throw new InvalidOperationException("Falta parámetro 'Base Width'.");
        var pTopWidth = FindParam(famMgr, "Top Width") ?? throw new InvalidOperationException("Falta parámetro 'Top Width'.");
        var pThickness = FindParam(famMgr, "Thickness") ?? throw new InvalidOperationException("Falta parámetro 'Thickness'.");
        var pToeDepth = FindParam(famMgr, "Toe Depth") ?? throw new InvalidOperationException("Falta parámetro 'Toe Depth'.");
        var pToeWidth = FindParam(famMgr, "Toe Width") ?? throw new InvalidOperationException("Falta parámetro 'Toe Width'.");
        var pFlip = FindParam(famMgr, "Flip") ?? throw new InvalidOperationException("Falta parámetro 'Flip'.");

        double currentLenFeet = famMgr.CurrentType?.AsDouble(pLength) ?? UnitConverter.MetersToFeet(3.0);
        double currentL1Feet = famMgr.CurrentType?.AsDouble(pL1) ?? UnitConverter.MetersToFeet(3.3477);
        double currentL2Feet = famMgr.CurrentType?.AsDouble(pL2) ?? UnitConverter.MetersToFeet(0.2916);
        double currentSkewRad = famMgr.CurrentType?.AsDouble(pSkewAngle) ?? UnitConverter.DegreesToRadians(11.0);
        double currentBwFeet = famMgr.CurrentType?.AsDouble(pBaseWidth) ?? UnitConverter.MetersToFeet(1.50);
        double marginFeet = UnitConverter.MetersToFeet(0.050);

        // 2. Separar GeomCombinations no canónicas de ejecuciones previas antes de consultar/eliminar elementos
        using (var sepTx = new Transaction(doc, "MCP: Normalizar GeomCombinations Soporte previas"))
        {
            sepTx.Start();
            SeparateNonCanonicalCombinations(doc, famMgr);
            doc.Regenerate();
            sepTx.Commit();
        }

        // 3. Resolver ReferencePlanes existentes y geometría original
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

        var (rpLeftSkew, rpRightSkew) = ResolveSkewEndPlanes(doc, allRefPlanes, currentLenFeet, currentSkewRad, currentBwFeet);

        bool IsVisibleBy(Element el, FamilyParameter? fp)
        {
            if (fp == null) return false;
            var vp = el.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
            return vp != null && famMgr.GetAssociatedFamilyParameter(vp)?.Id == fp.Id;
        }

        bool UsesTramo2Profile(SweptBlend s)
        {
            bool IsT2Sym(FamilySymbol? sym)
            {
                if (sym == null) return false;
                if (sym.Family.Name.Equals(NoToeProfileFamilyName, StringComparison.OrdinalIgnoreCase) ||
                    sym.Family.Name.Equals(TopCutProfileFamilyName, StringComparison.OrdinalIgnoreCase))
                    return true;
                var tp = sym.LookupParameter("Toe Depth");
                string? toeName = tp != null ? famMgr.GetAssociatedFamilyParameter(tp)?.Definition?.Name : null;
                if (string.Equals(toeName, "Toe Depth 2", StringComparison.OrdinalIgnoreCase))
                    return true;
                string sName = sym.Name ?? string.Empty;
                return sName.Contains("T2Der", StringComparison.OrdinalIgnoreCase) ||
                       sName.Contains("T2Izq", StringComparison.OrdinalIgnoreCase) ||
                       sName.Contains("CorteTop", StringComparison.OrdinalIgnoreCase);
            }

            var s1 = s.BottomProfileSymbol?.Profile
                ?? (doc.GetElement(s.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol);
            var s2 = s.TopProfileSymbol?.Profile
                ?? (doc.GetElement(s.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol);
            return IsT2Sym(s1) || IsT2Sym(s2);
        }

        var pOldVisDer = FindParam(famMgr, VisRightParamName);
        var pOldVisIzq = FindParam(famMgr, VisLeftParamName);

        var allSweptBlends = new FilteredElementCollector(doc)
            .OfClass(typeof(SweptBlend))
            .Cast<SweptBlend>()
            .ToList();

        var sbLarge = allSweptBlends
            .Where(s => !UsesTramo2Profile(s))
            .OrderByDescending(s => !IsVisibleBy(s, pOldVisIzq))
            .ThenByDescending(s => IsVisibleBy(s, pOldVisDer))
            .ThenBy(s => s.Id.Value)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontró el SweptBlend principal de 'Soporte de baranda'.");

        var symLarge1 = sbLarge.BottomProfileSymbol?.Profile
            ?? (doc.GetElement(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol)
            ?? throw new InvalidOperationException("No se encontró el perfil izquierdo original de 'Soporte de baranda'.");
        var symLarge2 = sbLarge.TopProfileSymbol?.Profile
            ?? (doc.GetElement(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_FAM_TYPE)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol)
            ?? throw new InvalidOperationException("No se encontró el perfil derecho original de 'Soporte de baranda'.");

        var tramo2Planes = allRefPlanes
            .Where(rp => rp.Name.StartsWith(Tramo2PlanePrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var tramo2PlaneIds = tramo2Planes.Select(rp => rp.Id).ToHashSet();

        // Identificar vacío original (en combinación con sbLarge o el de menor Id que no toque planos Tramo2_)
        var origVoidIds = new HashSet<ElementId>();
        if (sbLarge.Combinations != null)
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

        var allVoids = new FilteredElementCollector(doc)
            .OfClass(typeof(GenericForm))
            .Cast<GenericForm>()
            .Where(gf => !gf.IsSolid)
            .OrderBy(gf => gf.Id.Value)
            .ToList();

        if (origVoidIds.Count == 0 && allVoids.Count > 0)
        {
            var nonTramo2Void = allVoids.FirstOrDefault(v =>
            {
                if (v is not Extrusion) return false;
                var deps = v.GetDependentElements(new ElementClassFilter(typeof(Dimension)));
                foreach (ElementId dId in deps)
                {
                    if (doc.GetElement(dId) is Dimension dim && dim.References != null)
                    {
                        foreach (Reference r in dim.References)
                        {
                            if (tramo2PlaneIds.Contains(r.ElementId)) return false;
                        }
                    }
                }
                return true;
            });
            if (nonTramo2Void != null)
                origVoidIds.Add(nonTramo2Void.Id);
        }

        // Elementos previos de Tramo 2 a limpiar en re-ejecución (por orden de dependencia)
        var oldFormIds = new HashSet<ElementId>();
        var oldRefLineIds = new HashSet<ElementId>();
        var oldDimIds = new HashSet<ElementId>();
        var oldPlaneIds = new HashSet<ElementId>();

        foreach (var sb in allSweptBlends)
        {
            if (sb.Id != sbLarge.Id && (UsesTramo2Profile(sb) || IsVisibleBy(sb, pOldVisIzq)))
                oldFormIds.Add(sb.Id);
        }
        foreach (var v in allVoids)
        {
            if (!origVoidIds.Contains(v.Id))
                oldFormIds.Add(v.Id);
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
                if (maxY - minY > UnitConverter.MetersToFeet(1.8))
                    oldRefLineIds.Add(mc.Id);
            }
            foreach (var rpId in tramo2PlaneIds)
                oldPlaneIds.Add(rpId);
        }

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

        FamilyParameter pLen2, pGapV2, pHeight2, pTramo2Izq;
        FamilyParameter pVisDer, pVisIzq;

        ReferencePlane rpVoidTopY, rpVoidBotY;
        ReferencePlane rpRStartVert, rpREndVert, rpRVoidOuterLeft, rpRVoidOuterRight, rpTramo2RightEndSkew;
        ReferencePlane rpLStartVert, rpLEndVert, rpLVoidOuterLeft, rpLVoidOuterRight, rpTramo2LeftEndSkew;
        ReferencePlane rpLargeVoidLeftOuter, rpLargeVoidRightOuter;

        // 3.5 Crear/cargar familias de perfil limpias: sin puntera y cuña de corte superior esviado
        var noToeBaseSymbol = EnsureNoToeProfileBaseSymbol(doc, symLarge1.Family);
        var topCutBaseSymbol = EnsureTopCutProfileBaseSymbol(doc, noToeBaseSymbol.Family);
        double voidYHalfInit = Math.Max(UnitConverter.MetersToFeet(1.20), 0.5 * currentBwFeet + UnitConverter.MetersToFeet(0.35));

        // 4. Transacción principal: parámetros, tipo único, perfiles, planos, sólidos, vacíos y combinaciones Comb+Comb
        using (var trans = new Transaction(doc, $"MCP: Unificar Soporte de baranda ({strategy})"))
        {
            var fho = trans.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new BarreraMsrUnifier.RollbackOnErrorFailuresPreprocessor());
            fho.SetClearAfterRollback(true);
            trans.SetFailureHandlingOptions(fho);

            trans.Start();

            // 4.1 Parámetros visibles al usuario
            pLen2 = FindParam(famMgr, "Length 2") ?? famMgr.AddParameter("Length 2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pLen2.Formula)) famMgr.SetFormula(pLen2, null);

            pGapV2 = FindParam(famMgr, "Gap V2") ?? famMgr.AddParameter("Gap V2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pGapV2.Formula)) famMgr.SetFormula(pGapV2, null);

            pHeight2 = FindParam(famMgr, "Height 2") ?? famMgr.AddParameter("Height 2", GroupTypeId.Geometry, SpecTypeId.Length, true);
            if (!string.IsNullOrEmpty(pHeight2.Formula)) famMgr.SetFormula(pHeight2, null);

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

            var pCutOverhang = FindParam(famMgr, "Cut Overhang Top")
                ?? famMgr.AddParameter("Cut Overhang Top", GroupTypeId.Constraints, SpecTypeId.Length, false);
            if (!string.IsNullOrEmpty(pCutOverhang.Formula)) famMgr.SetFormula(pCutOverhang, null);

            // 4.2 Limpiar restos previos si existían y eliminar el tipo obsoleto m=775mm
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

                SafeDeleteBatch(doc, oldFormIds, tolerateUnremovable: false);
                SafeDeleteBatch(doc, oldRefLineIds, tolerateUnremovable: true);
                SafeDeleteBatch(doc, oldDimIds, tolerateUnremovable: true);
                SafeDeleteBatch(doc, oldPlaneIds, tolerateUnremovable: true);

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

            var obsType = famMgr.Types.Cast<FamilyType>()
                .FirstOrDefault(t => t.Name.Equals(ObsoleteTypeName, StringComparison.OrdinalIgnoreCase));
            if (obsType != null)
            {
                famMgr.CurrentType = obsType;
                famMgr.DeleteCurrentType();
            }

            double cutUBackFeet = UnitConverter.MetersToFeet(0.65);
            double cutVDatumFeet = UnitConverter.MetersToFeet(1.50);
            double cutOverhangFeet = UnitConverter.MetersToFeet(0.40);

            var allTypes = famMgr.Types.Cast<FamilyType>().Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();
            foreach (var ft in allTypes)
            {
                famMgr.CurrentType = ft;
                famMgr.Set(pMargin, marginFeet);
                famMgr.Set(pVoidHalfY, voidYHalfInit);
                famMgr.Set(pCutUBack, cutUBackFeet);
                famMgr.Set(pCutVDatum, cutVDatumFeet);
                famMgr.Set(pCutOverhang, cutOverhangFeet);
                famMgr.Set(pLen2, defaultLen2Feet);
                famMgr.Set(pGapV2, defaultGapV2Feet);
                famMgr.Set(pHeight2, defaultHeight2Feet);
                famMgr.Set(pTramo2Izq, 0);
            }

            var unifiedType = famMgr.Types.Cast<FamilyType>()
                .FirstOrDefault(t => t.Name.Equals(UnifiedTypeName, StringComparison.OrdinalIgnoreCase))
                ?? famMgr.Types.Cast<FamilyType>().FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name))
                ?? throw new InvalidOperationException("No quedó ningún tipo de familia válido.");
            famMgr.CurrentType = unifiedType;

            // 4.3 Fórmulas paramétricas de geometría coplanar y control de Tramo 2 (sin tocar 'L2')
            FamilyParameter SetFormulaParam(
                string paramName,
                ForgeTypeId specType,
                params string[] candidateFormulas)
            {
                var p = FindParam(famMgr, paramName)
                    ?? famMgr.AddParameter(paramName, GroupTypeId.Constraints, specType, true);
                foreach (string f in candidateFormulas)
                {
                    try
                    {
                        famMgr.SetFormula(p, f);
                        return p;
                    }
                    catch (Exception ex)
                    {
                        RevitExternalEventHandler.LogTrace($"SoporteBaranda fórmula '{paramName}' = '{f}' rechazada: {ex.Message}");
                    }
                }
                throw new InvalidOperationException($"No se pudo asignar fórmula válida al parámetro '{paramName}'.");
            }

            FamilyParameter SetThresholdFormulaParam(
                string paramName,
                ForgeTypeId specType,
                Func<string, string> builder)
            {
                string[] thresholds = { "1 mm", "0.001 m", "0.00328084 ft" };
                return SetFormulaParam(paramName, specType, thresholds.Select(builder).ToArray());
            }

            var pDistCorte = SetFormulaParam("Dist Corte Tramo 2", SpecTypeId.Length,
                "L2 + Margen Corte Tramo 2",
                "Base Width * tan(Skew Angle) + Margen Corte Tramo 2");

            var pDistExt = SetFormulaParam("Dist Ext Tramo 2", SpecTypeId.Length,
                "Length 2 / cos(Skew Angle) + Margen Corte Tramo 2");

            pVisDer = SetFormulaParam(VisRightParamName, SpecTypeId.Boolean.YesNo,
                $"not({Tramo2LeftToggleParamName})");

            pVisIzq = SetFormulaParam(VisLeftParamName, SpecTypeId.Boolean.YesNo,
                Tramo2LeftToggleParamName);

            SetFormulaParam("Extrap Ratio Tramo 2", SpecTypeId.Number,
                "(0.5 * L2 + Margen Corte Tramo 2) / (Length 2 / cos(Skew Angle))");

            SetFormulaParam("Slope Top 1", SpecTypeId.Number,
                "(Height R - Height L - Gap V) / L1");

            SetFormulaParam("DX Wall Skew", SpecTypeId.Length,
                "if(Flip, -1, 1) * (0.5 * Base Width - 0.5 * Top Width) * tan(Skew Angle)");

            SetThresholdFormulaParam("Eff Gap V2", SpecTypeId.Length, t =>
                $"if(abs(Gap V2) < {t}, 0 * L2, if(and(abs(Gap V2 / (Length 2 / cos(Skew Angle))) < 0.045, abs(Gap V2 / (Length 2 / cos(Skew Angle))) * 0.5 * L2 < {t}), 0 * L2, Gap V2))");

            var pGvDerP1 = SetFormulaParam("GV Der P1", SpecTypeId.Length,
                "Gap V * (Dist Corte Tramo 2 / L1) - Eff Gap V2 * Extrap Ratio Tramo 2");

            var pGvDerP2 = SetFormulaParam("GV Der P2", SpecTypeId.Length,
                "-Gap V * (Dist Ext Tramo 2 / L1) + Eff Gap V2 * (1 + Extrap Ratio Tramo 2)");

            var pGvIzqP1 = SetFormulaParam("GV Izq P1", SpecTypeId.Length,
                "Gap V * (1 + Dist Ext Tramo 2 / L1) + Eff Gap V2 * (1 + Extrap Ratio Tramo 2)");

            var pGvIzqP2 = SetFormulaParam("GV Izq P2", SpecTypeId.Length,
                "Gap V * (1 - Dist Corte Tramo 2 / L1) - Eff Gap V2 * Extrap Ratio Tramo 2");

            SetFormulaParam("TopCopl End Der", SpecTypeId.Length,
                "(Gap V + Height L) + Slope Top 1 * (L1 - 0.5 * L2 + DX Wall Skew + Length 2 / cos(Skew Angle))");

            SetFormulaParam("Dat End Der", SpecTypeId.Length,
                "Gap V * (1 - (L1 - 0.5 * L2 + DX Wall Skew + Length 2 / cos(Skew Angle)) / L1) + Eff Gap V2");

            SetThresholdFormulaParam("Req DeltaTop Der", SpecTypeId.Length, t =>
                $"if(Height 2 > {t}, (Dat End Der + Height 2) - TopCopl End Der, 0 * L2)");

            var pHDerP1 = SetFormulaParam("H Der P1", SpecTypeId.Length,
                "Height R - (Height R - Height L - Gap V) * (Dist Corte Tramo 2 / L1) - GV Der P1 + Cut Overhang Top + abs(Req DeltaTop Der) * (1 + Extrap Ratio Tramo 2)");

            var pHDerP2 = SetFormulaParam("H Der P2", SpecTypeId.Length,
                "Height R + (Height R - Height L - Gap V) * (Dist Ext Tramo 2 / L1) - GV Der P2 + Cut Overhang Top + abs(Req DeltaTop Der) * (1 + Extrap Ratio Tramo 2)");

            SetFormulaParam("TopCopl End Izq", SpecTypeId.Length,
                "(Gap V + Height L) + Slope Top 1 * (0.5 * L2 + DX Wall Skew - Length 2 / cos(Skew Angle))");

            SetFormulaParam("Dat End Izq", SpecTypeId.Length,
                "Gap V * (1 - (0.5 * L2 + DX Wall Skew - Length 2 / cos(Skew Angle)) / L1) + Eff Gap V2");

            SetThresholdFormulaParam("Req DeltaTop Izq", SpecTypeId.Length, t =>
                $"if(Height 2 > {t}, (Dat End Izq + Height 2) - TopCopl End Izq, 0 * L2)");

            var pHIzqP1 = SetFormulaParam("H Izq P1", SpecTypeId.Length,
                "(Gap V + Height L) - (Height R - Height L - Gap V) * (Dist Ext Tramo 2 / L1) - GV Izq P1 + Cut Overhang Top + abs(Req DeltaTop Izq) * (1 + Extrap Ratio Tramo 2)");

            var pHIzqP2 = SetFormulaParam("H Izq P2", SpecTypeId.Length,
                "(Gap V + Height L) + (Height R - Height L - Gap V) * (Dist Corte Tramo 2 / L1) - GV Izq P2 + Cut Overhang Top + abs(Req DeltaTop Izq) * (1 + Extrap Ratio Tramo 2)");

            var pCutUFront = SetFormulaParam("Cut U Front", SpecTypeId.Length,
                "Length 2 + L2 + Cut U Back",
                "Length 2 + Base Width * tan(Skew Angle) + Cut U Back");

            var pZJuncYNegDer = SetFormulaParam("Z Junc YNeg Der", SpecTypeId.Length,
                "(Gap V + Height L) + Slope Top 1 * (L1 - 0.5 * L2 + Void Half Y * tan(Skew Angle))");

            var pZJuncYPosDer = SetFormulaParam("Z Junc YPos Der", SpecTypeId.Length,
                "(Gap V + Height L) + Slope Top 1 * (L1 - 0.5 * L2 - Void Half Y * tan(Skew Angle))");

            SetFormulaParam("DropS Der", SpecTypeId.Length,
                "Slope Top 1 * Length 2 * cos(Skew Angle) + Req DeltaTop Der");

            var pHCutBackDer = SetFormulaParam("H Cut Back Der", SpecTypeId.Length,
                "Cut V Datum - Cut U Back * (DropS Der / Length 2)");

            var pHCutFrontDer = SetFormulaParam("H Cut Front Der", SpecTypeId.Length,
                "Cut V Datum + Cut U Front * (DropS Der / Length 2)");

            var pZJuncYNegIzq = SetFormulaParam("Z Junc YNeg Izq", SpecTypeId.Length,
                "(Gap V + Height L) + Slope Top 1 * (0.5 * L2 + Void Half Y * tan(Skew Angle))");

            var pZJuncYPosIzq = SetFormulaParam("Z Junc YPos Izq", SpecTypeId.Length,
                "(Gap V + Height L) + Slope Top 1 * (0.5 * L2 - Void Half Y * tan(Skew Angle))");

            SetFormulaParam("DropS Izq", SpecTypeId.Length,
                "-Slope Top 1 * Length 2 * cos(Skew Angle) + Req DeltaTop Izq");

            var pHCutBackIzq = SetFormulaParam("H Cut Back Izq", SpecTypeId.Length,
                "Cut V Datum - Cut U Back * (DropS Izq / Length 2)");

            var pHCutFrontIzq = SetFormulaParam("H Cut Front Izq", SpecTypeId.Length,
                "Cut V Datum + Cut U Front * (DropS Izq / Length 2)");

            doc.Regenerate();

            // 4.4 Crear o actualizar los símbolos de perfil de Tramo 2 y cuñas de corte superior esviado
            var symDerP1 = GetOrCreateSoporteProfileSymbol(doc, famMgr, symLarge1, noToeBaseSymbol, $"{NoToeProfileFamilyName} T2DerP1", pHDerP1);
            var symDerP2 = GetOrCreateSoporteProfileSymbol(doc, famMgr, symLarge1, noToeBaseSymbol, $"{NoToeProfileFamilyName} T2DerP2", pHDerP2);
            var symIzqP1 = GetOrCreateSoporteProfileSymbol(doc, famMgr, symLarge1, noToeBaseSymbol, $"{NoToeProfileFamilyName} T2IzqP1", pHIzqP1);
            var symIzqP2 = GetOrCreateSoporteProfileSymbol(doc, famMgr, symLarge1, noToeBaseSymbol, $"{NoToeProfileFamilyName} T2IzqP2", pHIzqP2);
            var symCutDer = GetOrCreateTopCutProfileSymbol(doc, famMgr, topCutBaseSymbol, $"{TopCutProfileFamilyName} Der", pCutUFront, pCutUBack, pHCutBackDer, pHCutFrontDer);
            var symCutIzq = GetOrCreateTopCutProfileSymbol(doc, famMgr, topCutBaseSymbol, $"{TopCutProfileFamilyName} Izq", pCutUFront, pCutUBack, pHCutBackIzq, pHCutFrontIzq);
            doc.Regenerate();

            // Releer valores activos tras Regenerate()
            currentLenFeet = famMgr.CurrentType?.AsDouble(pLength) ?? currentLenFeet;
            currentL1Feet = famMgr.CurrentType?.AsDouble(pL1) ?? currentL1Feet;
            currentL2Feet = famMgr.CurrentType?.AsDouble(pL2) ?? currentL2Feet;
            currentSkewRad = famMgr.CurrentType?.AsDouble(pSkewAngle) ?? currentSkewRad;
            currentBwFeet = famMgr.CurrentType?.AsDouble(pBaseWidth) ?? currentBwFeet;

            XYZ skewN = new XYZ(rpRightSkew.Normal.X, rpRightSkew.Normal.Y, 0.0).Normalize();
            if (skewN.X < 0) skewN = -skewN;

            double cosS = Math.Cos(currentSkewRad);
            double xRStart = currentL1Feet - currentL2Feet - marginFeet;
            double xREnd = currentL1Feet + defaultLen2Feet / cosS + marginFeet;
            double xLStart = -defaultLen2Feet / cosS - marginFeet;
            double xLEnd = currentL2Feet + marginFeet;

            double voidYHalf = Math.Max(UnitConverter.MetersToFeet(1.20), 0.5 * currentBwFeet + UnitConverter.MetersToFeet(0.35));
            double voidOuterPad = UnitConverter.MetersToFeet(1.50);
            double largeVoidPad = UnitConverter.MetersToFeet(1.50);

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

            rpTramo2RightEndSkew = MakeParallelSkewPlane("Tramo2_Der_Corte_Fin", rpRightSkew, defaultLen2Feet);
            rpTramo2LeftEndSkew = MakeParallelSkewPlane("Tramo2_Izq_Corte_Fin", rpLeftSkew, -defaultLen2Feet);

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

            // Cotas en Y (bloqueadas al eje Center Front/Back)
            AddDim(rpOriginY, rpVoidTopY, Line.CreateBound(new XYZ(-0.8, 0.0, 0.0), new XYZ(-0.8, voidYHalf, 0.0)), null, true);
            AddDim(rpVoidBotY, rpOriginY, Line.CreateBound(new XYZ(-0.8, -voidYHalf, 0.0), new XYZ(-0.8, 0.0, 0.0)), null, true);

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

            // Cotas perpendiculares 'Length 2' entre los cortes esviados
            XYZ midRightSkew = new XYZ((rpRightSkew.BubbleEnd.X + rpRightSkew.FreeEnd.X) * 0.5, (rpRightSkew.BubbleEnd.Y + rpRightSkew.FreeEnd.Y) * 0.5, 0.0);
            AddDim(rpRightSkew, rpTramo2RightEndSkew, Line.CreateBound(midRightSkew, midRightSkew + skewN * defaultLen2Feet), pLen2, false);

            XYZ midLeftSkew = new XYZ((rpLeftSkew.BubbleEnd.X + rpLeftSkew.FreeEnd.X) * 0.5, (rpLeftSkew.BubbleEnd.Y + rpLeftSkew.FreeEnd.Y) * 0.5, 0.0);
            AddDim(rpTramo2LeftEndSkew, rpLeftSkew, Line.CreateBound(midLeftSkew - skewN * defaultLen2Feet, midLeftSkew), pLen2, false);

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

            // 4.5 Crear gemelo izquierdo (Vis Tramo2 Izq) y dos Tramo 2 (Der / Izq)
            var sketchPlane = planView.SketchPlane
                ?? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));

            double largeAngle = sbLarge.get_Parameter(BuiltInParameter.PROFILE2_ANGLE)?.AsDouble() ?? 0.0;
            double largeOffX = sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_X)?.AsDouble() ?? 0.0;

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

            void CopyFlipAndMaterialBindings(SweptBlend srcSb, SweptBlend dstSb)
            {
                CopyParamBindingOrValue(srcSb.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR), dstSb.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR));
                CopyParamBindingOrValue(srcSb.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR), dstSb.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR));
                CopyParamBindingOrValue(srcSb.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM), dstSb.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM));

                // Replicar también cualquier parámetro adicional de sbLarge enlazado a 'Flip'
                foreach (Parameter sp in srcSb.Parameters)
                {
                    var fp = famMgr.GetAssociatedFamilyParameter(sp);
                    if (fp == null || fp.Id != pFlip.Id) continue;
                    if (sp.Definition is InternalDefinition idDef && idDef.BuiltInParameter != BuiltInParameter.INVALID)
                    {
                        var dp = dstSb.get_Parameter(idDef.BuiltInParameter);
                        if (dp != null && famMgr.CanElementParameterBeAssociated(dp))
                            famMgr.AssociateElementParameterToFamilyParameter(dp, pFlip);
                    }
                }

                var f1 = dstSb.get_Parameter(BuiltInParameter.PROFILE1_FLIPPED_HOR);
                if (f1 != null && famMgr.GetAssociatedFamilyParameter(f1) == null && famMgr.CanElementParameterBeAssociated(f1))
                    famMgr.AssociateElementParameterToFamilyParameter(f1, pFlip);
                var f2 = dstSb.get_Parameter(BuiltInParameter.PROFILE2_FLIPPED_HOR);
                if (f2 != null && famMgr.GetAssociatedFamilyParameter(f2) == null && famMgr.CanElementParameterBeAssociated(f2))
                    famMgr.AssociateElementParameterToFamilyParameter(f2, pFlip);
            }

            SweptBlend CreateSideSweptBlend(
                double xStart,
                double xEnd,
                FamilySymbol profSym1,
                FamilySymbol profSym2,
                FamilyParameter visParam,
                FamilyParameter p1OffsetY,
                FamilyParameter p2OffsetY)
            {
                Line pathGeom = Line.CreateBound(new XYZ(xStart, 0.0, 0.0), new XYZ(xEnd, 0.0, 0.0));
                var prof1 = doc.Application.Create.NewFamilySymbolProfile(profSym1);
                var prof2 = doc.Application.Create.NewFamilySymbolProfile(profSym2);
                prof1.Angle = largeAngle;
                prof2.Angle = largeAngle;
                prof1.XOffset = largeOffX;
                prof2.XOffset = largeOffX;

                var sbNew = doc.FamilyCreate.NewSweptBlend(true, pathGeom, sketchPlane, prof1, prof2);

                var visP = sbNew.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                if (visP == null || !famMgr.CanElementParameterBeAssociated(visP))
                    throw new InvalidOperationException("No se pudo asociar la visibilidad de Tramo 2.");
                famMgr.AssociateElementParameterToFamilyParameter(visP, visParam);

                var off1Y = sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y)
                    ?? throw new InvalidOperationException("El nuevo SweptBlend no tiene parámetro PROFILE1_OFFSET_Y.");
                var off2Y = sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y)
                    ?? throw new InvalidOperationException("El nuevo SweptBlend no tiene parámetro PROFILE2_OFFSET_Y.");

                famMgr.AssociateElementParameterToFamilyParameter(off1Y, p1OffsetY);
                famMgr.AssociateElementParameterToFamilyParameter(off2Y, p2OffsetY);
                CopyFlipAndMaterialBindings(sbLarge, sbNew);
                return sbNew;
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
                    throw new InvalidOperationException("No se pudo asociar la visibilidad del tramo principal izquierdo.");
                famMgr.AssociateElementParameterToFamilyParameter(visP, pVisIzq);

                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_X), sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_X));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_X), sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_X));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y), sbNew.get_Parameter(BuiltInParameter.PROFILE1_OFFSET_Y));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y), sbNew.get_Parameter(BuiltInParameter.PROFILE2_OFFSET_Y));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE1_ANGLE), sbNew.get_Parameter(BuiltInParameter.PROFILE1_ANGLE));
                CopyParamBindingOrValue(sbLarge.get_Parameter(BuiltInParameter.PROFILE2_ANGLE), sbNew.get_Parameter(BuiltInParameter.PROFILE2_ANGLE));
                CopyFlipAndMaterialBindings(sbLarge, sbNew);

                doc.Regenerate();
                BarreraMsrUnifier.AlignSweptBlendEndCapsToPlanes(doc, planView, sbNew, rpCap0, rpCap1, x0, x1);
                return sbNew;
            }

            // Reasociar tramo principal original a 'Vis Tramo2 Der'
            var visLargeOrigP = sbLarge.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
            if (visLargeOrigP == null || !famMgr.CanElementParameterBeAssociated(visLargeOrigP))
                throw new InvalidOperationException("No se pudo asociar la visibilidad del tramo principal derecho.");
            famMgr.AssociateElementParameterToFamilyParameter(visLargeOrigP, pVisDer);

            var sbLargeLeft = CreateLargeLeftSweptBlend();
            sbLargeLeftId = sbLargeLeft.Id;
            createdIds.Add(sbLargeLeftId);

            var sbRight = CreateSideSweptBlend(xRStart, xREnd, symDerP1, symDerP2, pVisDer, pGvDerP1, pGvDerP2);
            var sbLeft = CreateSideSweptBlend(xLStart, xLEnd, symIzqP1, symIzqP2, pVisIzq, pGvIzqP1, pGvIzqP2);
            sbRightId = sbRight.Id;
            sbLeftId = sbLeft.Id;
            createdIds.Add(sbRightId);
            createdIds.Add(sbLeftId);
            doc.Regenerate();

            // Bloquear tapas extremas en X
            BarreraMsrUnifier.AlignSweptBlendEndCapsToPlanes(doc, planView, sbRight, rpRStartVert, rpREndVert, xRStart, xREnd);
            BarreraMsrUnifier.AlignSweptBlendEndCapsToPlanes(doc, planView, sbLeft, rpLStartVert, rpLEndVert, xLStart, xLEnd);

            // 4.6 Crear los 3 vacíos esviados (Tramo 2 Der, Tramo 2 Izq y Principal Izq)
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

            // 4.6b Cuñas de corte superior esviado (Void SweptBlend sobre rpRightSkew / rpLeftSkew)
            // para inclinar la cara superior exactamente alrededor de la arista de junta con 0.000 mm de desfase.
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
                        RevitExternalEventHandler.LogTrace($"SoporteBaranda TopCutProbe detectó cen.Z={UnitConverter.FeetToMeters(cen.Z):F3}m < 0 -> aplicando cutProfAngle=PI.");
                    }
                    double sCen = cen.X * skewN.X + cen.Y * skewN.Y;
                    double sJuncRight = midRightSkew.X * skewN.X + midRightSkew.Y * skewN.Y;
                    bool rawPlusUIsSkewN = sCen >= sJuncRight;
                    negToPosMapsUAlongSkewN = (cutProfAngle == 0.0) ? rawPlusUIsSkewN : !rawPlusUIsSkewN;
                    var bbProbe = sbProbe.get_BoundingBox(null);
                    RevitExternalEventHandler.LogTrace(
                        $"SoporteBaranda TopCutProbe(RefLine): cenZ={UnitConverter.FeetToMeters(cen.Z):F3}m, " +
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
                    ?? throw new InvalidOperationException($"Referencia de extremo 0 nula en ReferenceLine {sideTag}.");
                var ep1Ref = mcPath.GeometryCurve.GetEndPointReference(1)
                    ?? throw new InvalidOperationException($"Referencia de extremo 1 nula en ReferenceLine {sideTag}.");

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
                RevitExternalEventHandler.LogTrace($"SoporteBaranda VoidTop({sideTag}) creado sobre ReferenceLine {mcPath.Id.Value}.");
                return sbVoid;
            }

            var voidTopDer = CreateAndAlignTopCutVoid("TopDer", rpRightSkew, pRightNeg, pRightPos, true, symCutDer, pZJuncYNegDer, pZJuncYPosDer);
            var voidTopIzq = CreateAndAlignTopCutVoid("TopIzq", rpLeftSkew, pLeftNeg, pLeftPos, false, symCutIzq, pZJuncYNegIzq, pZJuncYPosIzq);
            voidTopDerId = voidTopDer.Id;
            voidTopIzqId = voidTopIzq.Id;
            createdIds.Add(voidTopDerId);
            createdIds.Add(voidTopIzqId);

            doc.Regenerate();

            // Separar si Revit auto-combinó alguno de los vacíos nuevos con otro sólido inesperado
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
            DetachUnexpectedVoids(sbLarge, voidRightId, voidLeftId, voidLargeLeftId, voidTopDerId, voidTopIzqId);
            DetachUnexpectedVoids(sbLargeLeft, voidRightId, voidLeftId, voidTopDerId, voidTopIzqId);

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
                                        RevitExternalEventHandler.LogTrace($"SoporteBaranda void face align ({sideTag}): {ex.Message}");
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
                                    RevitExternalEventHandler.LogTrace($"SoporteBaranda void curve align ({sideTag}): {ex.Message}");
                                }
                            }
                        }
                    }
                }

                RevitExternalEventHandler.LogTrace($"SoporteBaranda AlignVoid({sideTag}, {strategy}): faces={faceAligned}/8, curves={curveAligned}/8.");
                if (Math.Max(faceAligned, curveAligned) < 8)
                    throw new InvalidOperationException($"Solo se bloquearon faces={faceAligned}/8, curves={curveAligned}/8 del vacío {sideTag} ({ext.Id.Value}).");
            }

            AlignVoidToPlanesNative(voidRight, "Der", rpVoidBotY, rpVoidTopY, rpRVoidOuterLeft, rpRightSkew, rpTramo2RightEndSkew, rpRVoidOuterRight);
            AlignVoidToPlanesNative(voidLeft, "Izq", rpVoidBotY, rpVoidTopY, rpLVoidOuterLeft, rpTramo2LeftEndSkew, rpLeftSkew, rpLVoidOuterRight);
            AlignVoidToPlanesNative(voidLargeLeft, "LargeIzq", rpVoidBotY, rpVoidTopY, rpLargeVoidLeftOuter, rpLeftSkew, rpRightSkew, rpLargeVoidRightOuter);

            // 4.7 Cortar cada lado y unir monolíticamente (Comb+Comb) para eliminar la línea de unión
            double sJoinTol = UnitConverter.MetersToFeet(0.005);
            double curLargeMinS = 0.5 * currentBwFeet * Math.Sin(currentSkewRad);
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
                    detail = $"solids={span.SolidCount}, S=[{UnitConverter.FeetToMeters(span.MinS):F4}, {UnitConverter.FeetToMeters(span.MaxS):F4}]m " +
                             $"(exp [{UnitConverter.FeetToMeters(expMinS):F4}, {UnitConverter.FeetToMeters(expMaxS):F4}]m)";
                    RevitExternalEventHandler.LogTrace($"SoporteBaranda JoinCutSide({sideTag}, {modeName}): {detail}");
                    return span.SolidCount == 1 &&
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

            // Unir Derecho (Tramo 2 Izquierdo = 0)
            var combRight = JoinCutSide(
                "Der", sbLarge, null, sbRight, voidRight, voidTopDer,
                curLargeMinS, curLargeMaxS + defaultLen2Feet,
                allowDetachOriginalVoid: true,
                out string rightJoinMode);
            combRightId = combRight.Id;
            createdIds.Add(combRightId);

            // Unir Izquierdo (Tramo 2 Izquierdo = 1 temporalmente)
            famMgr.Set(pTramo2Izq, 1);
            doc.Regenerate();

            var combLeft = JoinCutSide(
                "Izq", sbLargeLeft, voidLargeLeft, sbLeft, voidLeft, voidTopIzq,
                curLargeMinS - defaultLen2Feet, curLargeMaxS,
                allowDetachOriginalVoid: false,
                out string leftJoinMode);
            combLeftId = combLeft.Id;
            createdIds.Add(combLeftId);

            // Restaurar Derecho por defecto (Tramo 2 Izquierdo = No)
            famMgr.Set(pTramo2Izq, 0);
            doc.Regenerate();

            if (trans.Commit() != TransactionStatus.Committed)
                throw new InvalidOperationException("La transacción principal no se confirmó.");

            RevitExternalEventHandler.LogTrace(
                $"SoporteBaranda unión completada ({strategy}/{joinStrategy}): Der={rightJoinMode} ({combRightId.Value}), Izq={leftJoinMode} ({combLeftId.Value}).");
        }

        // 5. Auto-verificación estricta de flexión 3D con los 4 pares reales del proyecto + escenarios de estrés
        string flexSummary = RunFullFlexVerification(
            doc, famMgr,
            sbLarge.Id, sbLargeLeftId, sbRightId, sbLeftId,
            combRightId, combLeftId,
            pLength, pL1, pL2, pLen2, pSkewAngle, pBaseWidth,
            pGapV, pGapV2, pHeightL, pHeightR, pHeight2,
            pToeDepth, pFlip, pTramo2Izq);

        return $"Familia 'Soporte de baranda.rfa' unificada y unida monolíticamente ({strategy}): " +
               $"tipo único conservado ('{UnifiedTypeName}'), tipo obsoleto '{ObsoleteTypeName}' eliminado, " +
               $"dos conjuntos independientes sin línea de unión (Derecho comb={combRightId.Value}: {sbLarge.Id.Value}+{sbRightId.Value}; " +
               $"Izquierdo comb={combLeftId.Value}: {sbLargeLeftId.Value}+{sbLeftId.Value}), " +
               $"perfil limpio sin puntera ('{NoToeProfileFamilyName}'), 'L2' conservado intacto, nuevos parámetros de ejemplar 'Length 2' ({UnitConverter.FeetToMeters(defaultLen2Feet) * 1000:F0} mm), " +
               $"'Gap V2' ({UnitConverter.FeetToMeters(defaultGapV2Feet) * 1000:F0} mm), 'Height 2' ({UnitConverter.FeetToMeters(defaultHeight2Feet) * 1000:F0} mm = auto coplanar) " +
               $"y '{Tramo2LeftToggleParamName}' (No por defecto). Validación de flexión 3D: {flexSummary}";
    }

    private static FamilySymbol GetOrCreateSoporteProfileSymbol(
        Document doc,
        FamilyManager famMgr,
        FamilySymbol sourceAssocSym,
        FamilySymbol profileTemplateSym,
        string targetSymbolName,
        FamilyParameter targetHeightParam)
    {
        FamilySymbol? sym = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .FirstOrDefault(s =>
                s.Family.Id == profileTemplateSym.Family.Id &&
                s.Name.Equals(targetSymbolName, StringComparison.OrdinalIgnoreCase));

        if (sym == null)
        {
            if (profileTemplateSym.Duplicate(targetSymbolName) is not FamilySymbol dup)
                throw new InvalidOperationException($"No se pudo duplicar el perfil '{profileTemplateSym.Name}' como '{targetSymbolName}'.");
            sym = dup;
        }
        if (!sym.IsActive) sym.Activate();

        // Copiar asociaciones base desde symLarge1 ('Top Width', 'Base Width', 'Thickness', etc.)
        foreach (Parameter srcP in sourceAssocSym.Parameters)
        {
            if (srcP.Definition == null) continue;
            string pName = srcP.Definition.Name;
            if (pName.Equals("Height", StringComparison.OrdinalIgnoreCase) ||
                pName.Equals("Toe Depth", StringComparison.OrdinalIgnoreCase) ||
                pName.Equals("Toe Width", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var dstP = sym.LookupParameter(pName);
            if (dstP == null) continue;

            var assoc = famMgr.GetAssociatedFamilyParameter(srcP);
            if (assoc != null && famMgr.CanElementParameterBeAssociated(dstP))
            {
                famMgr.AssociateElementParameterToFamilyParameter(dstP, assoc);
            }
            else if (!dstP.IsReadOnly)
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

        var hp = sym.LookupParameter("Height")
            ?? throw new InvalidOperationException($"El perfil '{sym.Name}' no contiene el parámetro 'Height'.");
        if (!famMgr.CanElementParameterBeAssociated(hp))
            throw new InvalidOperationException($"No se puede asociar 'Height' del perfil '{sym.Name}'.");
        famMgr.AssociateElementParameterToFamilyParameter(hp, targetHeightParam);

        return sym;
    }

    /// <summary>
    /// Elimina por lotes los elementos indicados desbloqueando pin primero y tolerando eliminaciones en cascada si procede.
    /// </summary>
    internal static void SafeDeleteBatch(Document doc, IEnumerable<ElementId> ids, bool tolerateUnremovable)
    {
        var list = ids.ToList();
        if (list.Count == 0) return;
        foreach (var id in list)
        {
            var el = doc.GetElement(id);
            if (el == null) continue;
            if (el.Pinned) el.Pinned = false;
            try
            {
                doc.Delete(id);
            }
            catch (Exception ex)
            {
                if (!tolerateUnremovable) throw;
                RevitExternalEventHandler.LogTrace($"SafeDeleteBatch({id.Value}) omitido: {ex.Message}");
            }
        }
        doc.Regenerate();
    }

    internal static FamilySymbol GetOrCreateTopCutProfileSymbol(
        Document doc,
        FamilyManager famMgr,
        FamilySymbol profileTemplateSym,
        string targetSymbolName,
        FamilyParameter pCutUFront,
        FamilyParameter pCutUBack,
        FamilyParameter pHBack,
        FamilyParameter pHFront)
    {
        FamilySymbol? sym = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .FirstOrDefault(s =>
                s.Family.Id == profileTemplateSym.Family.Id &&
                s.Name.Equals(targetSymbolName, StringComparison.OrdinalIgnoreCase));

        if (sym == null)
        {
            if (profileTemplateSym.Duplicate(targetSymbolName) is not FamilySymbol dup)
                throw new InvalidOperationException($"No se pudo duplicar el perfil de corte '{profileTemplateSym.Name}' como '{targetSymbolName}'.");
            sym = dup;
        }
        if (!sym.IsActive) sym.Activate();

        void BindReq(string pName, FamilyParameter hostP)
        {
            var dp = sym.LookupParameter(pName)
                ?? throw new InvalidOperationException($"El perfil '{sym.Name}' no contiene el parámetro '{pName}'.");
            if (!famMgr.CanElementParameterBeAssociated(dp))
                throw new InvalidOperationException($"No se puede asociar '{pName}' en '{sym.Name}'.");
            famMgr.AssociateElementParameterToFamilyParameter(dp, hostP);
        }

        BindReq("Cut U Front", pCutUFront);
        BindReq("Cut U Back", pCutUBack);
        BindReq("H Back", pHBack);
        BindReq("H Front", pHFront);
        return sym;
    }

    internal static FamilySymbol EnsureTopCutProfileBaseSymbol(Document hostDoc, Family baseProfileTemplateFamily)
    {
        FamilySymbol? FindExistingValidTopCutSymbol()
        {
            var existingFam = new FilteredElementCollector(hostDoc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.Name.Equals(TopCutProfileFamilyName, StringComparison.OrdinalIgnoreCase));
            if (existingFam == null) return null;

            foreach (ElementId sid in existingFam.GetFamilySymbolIds())
            {
                if (hostDoc.GetElement(sid) is FamilySymbol s &&
                    s.LookupParameter("Cut U Front") != null &&
                    s.LookupParameter("Cut U Back") != null &&
                    s.LookupParameter("H Back") != null &&
                    s.LookupParameter("H Front") != null)
                {
                    return s;
                }
            }
            return null;
        }

        var existing = FindExistingValidTopCutSymbol();
        if (existing != null) return existing;

        Document? profDoc = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "RevitMcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempPath = Path.Combine(tempDir, $"{TopCutProfileFamilyName}.rfa");

        try
        {
            profDoc = hostDoc.EditFamily(baseProfileTemplateFamily)
                ?? throw new InvalidOperationException($"EditFamily devolvió null para '{baseProfileTemplateFamily.Name}'.");

            var profFamMgr = profDoc.FamilyManager
                ?? throw new InvalidOperationException("La familia plantilla de perfil no contiene FamilyManager.");
            var profPlanView = new FilteredElementCollector(profDoc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate)
                ?? throw new InvalidOperationException("La familia plantilla no contiene vista de planta.");

            double uBackInit = UnitConverter.MetersToFeet(0.65);
            double uFrontInit = UnitConverter.MetersToFeet(1.40);
            double vDatumOff = UnitConverter.MetersToFeet(1.50);
            double vTopOff = UnitConverter.MetersToFeet(1.50);

            FamilyParameter pUBack, pUFront, pHBack, pHFront;
            using (var tx = new Transaction(profDoc, "MCP: Crear perfil cuña corte superior"))
            {
                var fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new StrictFlexFailuresPreprocessor());
                fho.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(fho);
                tx.Start();

                var profRefPlanes = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(ReferencePlane))
                    .Cast<ReferencePlane>()
                    .ToList();

                var rpCenterX = profRefPlanes.FirstOrDefault(r => r.Name.Equals("Center (Left/Right)", StringComparison.OrdinalIgnoreCase))
                    ?? profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && Math.Abs(r.BubbleEnd.X) < 1e-4)
                    ?? throw new InvalidOperationException("Falta plano 'Center (Left/Right)' en perfil de corte.");
                var rpCenterY = profRefPlanes.FirstOrDefault(r => r.Name.Equals("Center (Front/Back)", StringComparison.OrdinalIgnoreCase))
                    ?? profRefPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && Math.Abs(r.BubbleEnd.Y) < 1e-4)
                    ?? throw new InvalidOperationException("Falta plano 'Center (Front/Back)' en perfil de corte.");

                // Eliminar cotas, curvas y planos auxiliares previos
                var oldDims = new FilteredElementCollector(profDoc).OfClass(typeof(Dimension)).Select(e => e.Id).ToList();
                foreach (var did in oldDims)
                {
                    if (profDoc.GetElement(did) is { Pinned: true } de) de.Pinned = false;
                }
                if (oldDims.Count > 0) profDoc.Delete(oldDims);

                var oldCurves = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(CurveElement))
                    .Cast<CurveElement>()
                    .Where(c => c is DetailCurve)
                    .Select(c => c.Id)
                    .ToList();
                foreach (var cid in oldCurves)
                {
                    if (profDoc.GetElement(cid) is { Pinned: true } ce) ce.Pinned = false;
                }
                if (oldCurves.Count > 0) profDoc.Delete(oldCurves);

                var oldPlanes = profRefPlanes
                    .Where(r => r.Id != rpCenterX.Id && r.Id != rpCenterY.Id && !r.Pinned)
                    .Select(r => r.Id)
                    .ToList();
                if (oldPlanes.Count > 0)
                {
                    try { profDoc.Delete(oldPlanes); } catch { }
                }

                // Tipos y parámetros limpios
                var namedTypes = profFamMgr.Types.Cast<FamilyType>().Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();
                var keepType = namedTypes.FirstOrDefault() ?? profFamMgr.NewType("CorteTop");
                foreach (var ft in namedTypes)
                {
                    if (ft.Name == keepType.Name) continue;
                    profFamMgr.CurrentType = ft;
                    try { profFamMgr.DeleteCurrentType(); } catch { }
                }
                profFamMgr.CurrentType = keepType;
                try { profFamMgr.RenameCurrentType("CorteTop"); } catch { }

                // Limpiar fórmulas previas primero y eliminar parámetros heredados de plantilla que no son de CorteTop
                var existingProfParams = profFamMgr.Parameters.Cast<FamilyParameter>()
                    .Where(p => !p.IsReadOnly && p.Definition != null && p.Id.Value >= 0)
                    .ToList();
                foreach (var oldParam in existingProfParams)
                {
                    if (!string.IsNullOrEmpty(oldParam.Formula))
                    {
                        try { profFamMgr.SetFormula(oldParam, null); } catch { }
                    }
                }
                foreach (var oldParam in existingProfParams)
                {
                    string n = oldParam.Definition!.Name;
                    if (n.Equals("Cut U Back", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("Cut U Front", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("H Back", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("H Front", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("Material", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    try { profFamMgr.RemoveParameter(oldParam); } catch { }
                }

                FamilyParameter GetOrCreateLen(string name, double initVal)
                {
                    var fp = FindParam(profFamMgr, name)
                        ?? profFamMgr.AddParameter(name, GroupTypeId.Geometry, SpecTypeId.Length, false);
                    if (!string.IsNullOrEmpty(fp.Formula)) profFamMgr.SetFormula(fp, null);
                    profFamMgr.Set(fp, initVal);
                    return fp;
                }

                pUBack = GetOrCreateLen("Cut U Back", uBackInit);
                pUFront = GetOrCreateLen("Cut U Front", uFrontInit);
                pHBack = GetOrCreateLen("H Back", vDatumOff);
                pHFront = GetOrCreateLen("H Front", vDatumOff);

                ReferencePlane MakeVPlane(double xVal, string name)
                {
                    var rp = profDoc.FamilyCreate.NewReferencePlane(
                        new XYZ(xVal, vTopOff + 2.0, 0.0),
                        new XYZ(xVal, -vDatumOff - 2.0, 0.0),
                        XYZ.BasisZ,
                        profPlanView);
                    rp.Name = name;
                    return rp;
                }

                ReferencePlane MakeHPlane(double yVal, string name)
                {
                    var rp = profDoc.FamilyCreate.NewReferencePlane(
                        new XYZ(uFrontInit + 2.0, yVal, 0.0),
                        new XYZ(-uBackInit - 2.0, yVal, 0.0),
                        XYZ.BasisZ,
                        profPlanView);
                    rp.Name = name;
                    return rp;
                }

                var rpULeft = MakeVPlane(-uBackInit, "Cut_U_Back");
                var rpURight = MakeVPlane(uFrontInit, "Cut_U_Front");
                var rpVDatum = MakeHPlane(-vDatumOff, "Cut_V_Datum");
                var rpVTop = MakeHPlane(vTopOff, "Cut_V_Top");
                var rpVBack = MakeHPlane(0.0, "Cut_V_Back");
                var rpVFront = MakeHPlane(0.0, "Cut_V_Front");
                profDoc.Regenerate();

                void AddProfDim(Reference r1, Reference r2, Line line, FamilyParameter? fp, bool isLocked)
                {
                    var ra = new ReferenceArray();
                    ra.Append(r1);
                    ra.Append(r2);
                    var d = profDoc.FamilyCreate.NewLinearDimension(profPlanView, line, ra);
                    if (fp != null) d.FamilyLabel = fp;
                    else if (isLocked) d.IsLocked = true;
                }

                AddProfDim(rpULeft.GetReference(), rpCenterX.GetReference(),
                    Line.CreateBound(new XYZ(-uBackInit, -vDatumOff - 0.6, 0.0), new XYZ(0.0, -vDatumOff - 0.6, 0.0)), pUBack, false);
                AddProfDim(rpCenterX.GetReference(), rpURight.GetReference(),
                    Line.CreateBound(new XYZ(0.0, -vDatumOff - 0.6, 0.0), new XYZ(uFrontInit, -vDatumOff - 0.6, 0.0)), pUFront, false);

                AddProfDim(rpVDatum.GetReference(), rpCenterY.GetReference(),
                    Line.CreateBound(new XYZ(-uBackInit - 0.6, -vDatumOff, 0.0), new XYZ(-uBackInit - 0.6, 0.0, 0.0)), null, true);
                AddProfDim(rpVDatum.GetReference(), rpVTop.GetReference(),
                    Line.CreateBound(new XYZ(-uBackInit - 1.2, -vDatumOff, 0.0), new XYZ(-uBackInit - 1.2, vTopOff, 0.0)), null, true);

                AddProfDim(rpVDatum.GetReference(), rpVBack.GetReference(),
                    Line.CreateBound(new XYZ(-uBackInit - 1.8, -vDatumOff, 0.0), new XYZ(-uBackInit - 1.8, 0.0, 0.0)), pHBack, false);
                AddProfDim(rpVDatum.GetReference(), rpVFront.GetReference(),
                    Line.CreateBound(new XYZ(uFrontInit + 0.8, -vDatumOff, 0.0), new XYZ(uFrontInit + 0.8, 0.0, 0.0)), pHFront, false);

                var pTopL = new XYZ(-uBackInit, vTopOff, 0.0);
                var pTopR = new XYZ(uFrontInit, vTopOff, 0.0);
                var pBotR = new XYZ(uFrontInit, 0.0, 0.0);
                var pBotL = new XYZ(-uBackInit, 0.0, 0.0);

                var topCurve = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pTopL, pTopR));
                var rightCurve = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pTopR, pBotR));
                var botCurve = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pBotR, pBotL));
                var leftCurve = profDoc.FamilyCreate.NewDetailCurve(profPlanView, Line.CreateBound(pBotL, pTopL));
                profDoc.Regenerate();

                void AlignEdgeAndEps(CurveElement ce, ReferencePlane? rpLine, ReferencePlane rpX0, ReferencePlane rpY0, ReferencePlane rpX1, ReferencePlane rpY1)
                {
                    if (rpLine != null && ce.GeometryCurve.Reference != null)
                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpLine.GetReference(), ce.GeometryCurve.Reference);
                    var e0 = ce.GeometryCurve.GetEndPointReference(0)
                        ?? throw new InvalidOperationException("Referencia de extremo 0 nula en perfil de corte.");
                    var e1 = ce.GeometryCurve.GetEndPointReference(1)
                        ?? throw new InvalidOperationException("Referencia de extremo 1 nula en perfil de corte.");
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpX0.GetReference(), e0);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpY0.GetReference(), e0);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpX1.GetReference(), e1);
                    profDoc.FamilyCreate.NewAlignment(profPlanView, rpY1.GetReference(), e1);
                }

                AlignEdgeAndEps(topCurve, rpVTop, rpULeft, rpVTop, rpURight, rpVTop);
                AlignEdgeAndEps(rightCurve, rpURight, rpURight, rpVTop, rpURight, rpVFront);
                AlignEdgeAndEps(botCurve, null, rpURight, rpVFront, rpULeft, rpVBack);
                AlignEdgeAndEps(leftCurve, rpULeft, rpULeft, rpVBack, rpULeft, rpVTop);

                profDoc.Regenerate();
                if (tx.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("No se confirmó la creación del perfil de corte superior.");
            }

            // Flex-test estricto del perfil de corte inclinado (0 avisos, 0 errores)
            using (var tgCutFlex = new TransactionGroup(profDoc, "MCP: Flex perfil CorteTop"))
            {
                tgCutFlex.Start();
                var cutStates = new (double UB, double UF, double HB, double HF)[]
                {
                    (0.65, 1.40, 1.55, 1.38),
                    (0.55, 1.60, 1.42, 1.62),
                    (0.75, 1.25, 1.50, 1.50),
                    (0.65, 1.40, 1.35, 1.45)
                };
                double tol = UnitConverter.MetersToFeet(0.0015);
                foreach (var (uB, uF, hB, hF) in cutStates)
                {
                    var pre = new StrictFlexFailuresPreprocessor();
                    using var ftx = new Transaction(profDoc, "MCP: Flex Cut State");
                    var fho = ftx.GetFailureHandlingOptions();
                    fho.SetFailuresPreprocessor(pre);
                    fho.SetClearAfterRollback(true);
                    ftx.SetFailureHandlingOptions(fho);
                    ftx.Start();

                    double ubF = UnitConverter.MetersToFeet(uB);
                    double ufF = UnitConverter.MetersToFeet(uF);
                    double hbF = UnitConverter.MetersToFeet(hB);
                    double hfF = UnitConverter.MetersToFeet(hF);

                    profFamMgr.Set(pUBack, ubF);
                    profFamMgr.Set(pUFront, ufF);
                    profFamMgr.Set(pHBack, hbF);
                    profFamMgr.Set(pHFront, hfF);
                    profDoc.Regenerate();

                    var lines = new FilteredElementCollector(profDoc)
                        .OfClass(typeof(CurveElement))
                        .Cast<CurveElement>()
                        .Where(c => c is DetailCurve && c.GeometryCurve is Line l && l.IsBound)
                        .ToList();
                    if (lines.Count != 4)
                        throw new InvalidOperationException($"CutTop flex esperó 4 líneas, obtuvo {lines.Count}.");

                    var pts = lines.SelectMany(l => new[] { l.GeometryCurve.GetEndPoint(0), l.GeometryCurve.GetEndPoint(1) }).ToList();
                    double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X), maxY = pts.Max(p => p.Y);
                    var botLeft = pts.Where(p => Math.Abs(p.X - (-ubF)) < tol).OrderBy(p => p.Y).First();
                    var botRight = pts.Where(p => Math.Abs(p.X - ufF) < tol).OrderBy(p => p.Y).First();

                    if (Math.Abs(minX - (-ubF)) > tol ||
                        Math.Abs(maxX - ufF) > tol ||
                        Math.Abs(maxY - vTopOff) > tol ||
                        Math.Abs(botLeft.Y - (hbF - vDatumOff)) > tol ||
                        Math.Abs(botRight.Y - (hfF - vDatumOff)) > tol)
                    {
                        throw new InvalidOperationException($"CutTop flex mismatch en ({uB},{uF},{hB},{hF}).");
                    }

                    var st = ftx.Commit();
                    if (st != TransactionStatus.Committed || pre.CapturedErrors.Count > 0 || pre.CapturedWarnings.Count > 0)
                        throw new InvalidOperationException($"CutTop flex warnings={pre.CapturedWarnings.Count}, errs={pre.CapturedErrors.Count}.");
                }
                tgCutFlex.RollBack();
                RevitExternalEventHandler.LogTrace("SoporteBaranda PerfilCorteTop flex verification 4/4 PASSED (0 warnings, 0 errors).");
            }

            profDoc.SaveAs(tempPath, new SaveAsOptions { OverwriteExistingFile = true });
            profDoc.Close(false);
            profDoc = null;

            Family? cutFam = null;
            using (var loadTx = new Transaction(hostDoc, "MCP: Cargar perfil corte superior"))
            {
                var lFho = loadTx.GetFailureHandlingOptions();
                lFho.SetFailuresPreprocessor(new BarreraMsrUnifier.RollbackOnErrorFailuresPreprocessor());
                loadTx.SetFailureHandlingOptions(lFho);
                loadTx.Start();
                hostDoc.LoadFamily(tempPath, new SimpleFamilyLoadOptions(), out cutFam);
                loadTx.Commit();
            }

            cutFam ??= new FilteredElementCollector(hostDoc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.Name.Equals(TopCutProfileFamilyName, StringComparison.OrdinalIgnoreCase));
            if (cutFam == null)
                throw new InvalidOperationException($"No se pudo cargar '{TopCutProfileFamilyName}' en '{hostDoc.Title}'.");

            var baseId = cutFam.GetFamilySymbolIds().FirstOrDefault();
            return (baseId != null ? hostDoc.GetElement(baseId) as FamilySymbol : null)
                ?? throw new InvalidOperationException($"'{TopCutProfileFamilyName}' no tiene FamilySymbol.");
        }
        finally
        {
            if (profDoc != null)
            {
                try { profDoc.Close(false); } catch { }
            }
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            catch { }
        }
    }

    private static FamilySymbol EnsureNoToeProfileBaseSymbol(Document hostDoc, Family sourceProfileFamily)
    {
        FamilySymbol? FindExistingValidBaseSymbol()
        {
            var existingFam = new FilteredElementCollector(hostDoc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.Name.Equals(NoToeProfileFamilyName, StringComparison.OrdinalIgnoreCase));
            if (existingFam == null) return null;

            foreach (ElementId sid in existingFam.GetFamilySymbolIds())
            {
                if (hostDoc.GetElement(sid) is FamilySymbol s &&
                    s.LookupParameter("Height") != null &&
                    s.LookupParameter("Base Width") != null &&
                    s.LookupParameter("Top Width") != null &&
                    s.LookupParameter("Thickness") != null &&
                    s.LookupParameter("Toe Depth") == null &&
                    s.LookupParameter("Toe Width") == null)
                {
                    return s;
                }
            }
            return null;
        }

        var alreadyLoaded = FindExistingValidBaseSymbol();
        if (alreadyLoaded != null)
            return alreadyLoaded;

        Document? profDoc = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "RevitMcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempPath = Path.Combine(tempDir, $"{NoToeProfileFamilyName}.rfa");
        try
        {
            profDoc = hostDoc.EditFamily(sourceProfileFamily)
                ?? throw new InvalidOperationException($"EditFamily devolvió null para '{sourceProfileFamily.Name}'.");

            var profFamMgr = profDoc.FamilyManager
                ?? throw new InvalidOperationException("La familia de perfil no contiene FamilyManager.");

            var profPlanView = new FilteredElementCollector(profDoc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate)
                ?? throw new InvalidOperationException("La familia de perfil no contiene vista de planta.");

            // Garantizar geometría activa con puntera no nula para detectar las 2 líneas de la puntera sin ambigüedad
            using (var prepTx = new Transaction(profDoc, "MCP: Preparar perfil con puntera no nula"))
            {
                var pFho = prepTx.GetFailureHandlingOptions();
                pFho.SetFailuresPreprocessor(new BarreraMsrUnifier.RollbackOnErrorFailuresPreprocessor());
                prepTx.SetFailureHandlingOptions(pFho);
                prepTx.Start();

                var pH = FindParam(profFamMgr, "Height");
                var pBw = FindParam(profFamMgr, "Base Width");
                var pTw = FindParam(profFamMgr, "Top Width");
                var pTh = FindParam(profFamMgr, "Thickness");
                var pTd = FindParam(profFamMgr, "Toe Depth");
                var pTwToe = FindParam(profFamMgr, "Toe Width");

                var tBase = profFamMgr.CurrentType
                    ?? profFamMgr.Types.Cast<FamilyType>().FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name))
                    ?? profFamMgr.NewType("Base");
                profFamMgr.CurrentType = tBase;

                if (pBw != null && (tBase.AsDouble(pBw) ?? 0) < UnitConverter.MetersToFeet(0.20))
                    profFamMgr.Set(pBw, UnitConverter.MetersToFeet(1.50));
                if (pTw != null && (tBase.AsDouble(pTw) ?? 0) < UnitConverter.MetersToFeet(0.05))
                    profFamMgr.Set(pTw, UnitConverter.MetersToFeet(0.25));
                if (pTh != null && (tBase.AsDouble(pTh) ?? 0) < UnitConverter.MetersToFeet(0.05))
                    profFamMgr.Set(pTh, UnitConverter.MetersToFeet(0.20));
                if (pH != null && (tBase.AsDouble(pH) ?? 0) < UnitConverter.MetersToFeet(0.20))
                    profFamMgr.Set(pH, UnitConverter.MetersToFeet(1.25));
                if (pTd != null) profFamMgr.Set(pTd, UnitConverter.MetersToFeet(0.20));
                if (pTwToe != null) profFamMgr.Set(pTwToe, UnitConverter.MetersToFeet(0.12));

                profDoc.Regenerate();
                prepTx.Commit();
            }

            bool converted = TryTrimToeInProfileDoc(profDoc, profFamMgr, profPlanView, forceOverrideAndRealign: false)
                          || TryTrimToeInProfileDoc(profDoc, profFamMgr, profPlanView, forceOverrideAndRealign: true);

            if (!converted)
                throw new InvalidOperationException($"No se pudo generar una geometría sin puntera limpia para '{sourceProfileFamily.Name}'.");

            profDoc.SaveAs(tempPath, new SaveAsOptions { OverwriteExistingFile = true });
            profDoc.Close(false);
            profDoc = null;

            long fileBytes = new FileInfo(tempPath).Length;
            Family? noToeFam = null;
            bool loaded = false;

            using (var loadTx = new Transaction(hostDoc, "MCP: Cargar perfil sin puntera"))
            {
                var lFho = loadTx.GetFailureHandlingOptions();
                lFho.SetFailuresPreprocessor(new BarreraMsrUnifier.RollbackOnErrorFailuresPreprocessor());
                loadTx.SetFailureHandlingOptions(lFho);
                loadTx.Start();

                loaded = hostDoc.LoadFamily(tempPath, new SimpleFamilyLoadOptions(), out noToeFam);
                loadTx.Commit();
            }

            RevitExternalEventHandler.LogTrace(
                $"SoporteBaranda LoadFamily(tx): bytes={fileBytes}, loaded={loaded}, fam='{noToeFam?.Name ?? "null"}', symCount={noToeFam?.GetFamilySymbolIds().Count ?? 0}.");

            if (!loaded || noToeFam == null)
            {
                noToeFam = new FilteredElementCollector(hostDoc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.Name.Equals(NoToeProfileFamilyName, StringComparison.OrdinalIgnoreCase));
            }
            if (noToeFam == null)
            {
                // Alternativa: abrir el RFA temporal como Document separado y usar profDoc2.LoadFamily(hostDoc, ...)
                Document? reopened = null;
                try
                {
                    reopened = hostDoc.Application.OpenDocumentFile(tempPath);
                    noToeFam = reopened.LoadFamily(hostDoc, new SimpleFamilyLoadOptions());
                    RevitExternalEventHandler.LogTrace($"SoporteBaranda OpenDocumentFile+LoadFamily: fam='{noToeFam?.Name ?? "null"}'.");
                }
                catch (Exception exAlt)
                {
                    RevitExternalEventHandler.LogTrace($"SoporteBaranda fallback LoadFamily error: {exAlt.Message}");
                }
                finally
                {
                    if (reopened != null)
                    {
                        try { reopened.Close(false); } catch { }
                    }
                }
            }
            if (noToeFam == null)
            {
                noToeFam = new FilteredElementCollector(hostDoc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.Name.Equals(NoToeProfileFamilyName, StringComparison.OrdinalIgnoreCase));
            }
            if (noToeFam == null)
                throw new InvalidOperationException($"No se pudo cargar '{NoToeProfileFamilyName}' tras guardar el archivo temporal.");

            var firstSymId = noToeFam.GetFamilySymbolIds().FirstOrDefault();
            var baseSym = firstSymId != null ? hostDoc.GetElement(firstSymId) as FamilySymbol : null;
            if (baseSym == null)
                throw new InvalidOperationException($"La familia '{NoToeProfileFamilyName}' no contiene símbolos cargados.");

            return baseSym;
        }
        finally
        {
            if (profDoc != null)
            {
                try { profDoc.Close(false); } catch { }
            }
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            catch { }
        }
    }

    private static bool TryTrimToeInProfileDoc(
        Document profDoc,
        FamilyManager profFamMgr,
        ViewPlan profPlanView,
        bool forceOverrideAndRealign)
    {
        using var tgProf = new TransactionGroup(profDoc, $"MCP: Limpiar puntera en perfil (override={forceOverrideAndRealign})");
        tgProf.Start();
        try
        {
            var detailLines = new FilteredElementCollector(profDoc)
                .OfClass(typeof(CurveElement))
                .Cast<CurveElement>()
                .Where(c => c is DetailCurve && c.GeometryCurve is Line line && line.IsBound)
                .ToList();

            double minY = detailLines.Min(c => Math.Min(c.GeometryCurve.GetEndPoint(0).Y, c.GeometryCurve.GetEndPoint(1).Y));
            if (minY > -UnitConverter.MetersToFeet(0.01))
            {
                RevitExternalEventHandler.LogTrace($"SoporteBaranda PerfilSinPuntera: sin vértices < 0 (minY={UnitConverter.FeetToMeters(minY):F4}m).");
                tgProf.RollBack();
                return false;
            }

            var toeBotCurve = detailLines.FirstOrDefault(c =>
                Math.Abs(c.GeometryCurve.GetEndPoint(0).Y - minY) < 1e-4 &&
                Math.Abs(c.GeometryCurve.GetEndPoint(1).Y - minY) < 1e-4);
            if (toeBotCurve == null)
            {
                tgProf.RollBack();
                return false;
            }

            XYZ tb0 = toeBotCurve.GeometryCurve.GetEndPoint(0);
            XYZ tb1 = toeBotCurve.GeometryCurve.GetEndPoint(1);

            bool SamePt(XYZ a, XYZ b) => Math.Abs(a.X - b.X) < 1e-4 && Math.Abs(a.Y - b.Y) < 1e-4;
            XYZ OtherPt(CurveElement ce, XYZ pt) => SamePt(ce.GeometryCurve.GetEndPoint(0), pt)
                ? ce.GeometryCurve.GetEndPoint(1)
                : ce.GeometryCurve.GetEndPoint(0);

            CurveElement? FindConn(XYZ pt, params ElementId[] exclude) =>
                detailLines.FirstOrDefault(c =>
                    !exclude.Contains(c.Id) &&
                    (SamePt(c.GeometryCurve.GetEndPoint(0), pt) || SamePt(c.GeometryCurve.GetEndPoint(1), pt)));

            var conn0 = FindConn(tb0, toeBotCurve.Id);
            var conn1 = FindConn(tb1, toeBotCurve.Id);
            if (conn0 == null || conn1 == null)
            {
                tgProf.RollBack();
                return false;
            }

            XYZ conn0Other = OtherPt(conn0, tb0);
            XYZ conn1Other = OtherPt(conn1, tb1);

            CurveElement cOuterWall, cToeInner;
            XYZ ptOuterBot, ptOuterTop, ptToeInnerBot, ptToeInnerTop;
            if (conn0Other.Y > conn1Other.Y + UnitConverter.MetersToFeet(0.2))
            {
                cOuterWall = conn0; ptOuterBot = tb0; ptOuterTop = conn0Other;
                cToeInner = conn1; ptToeInnerBot = tb1; ptToeInnerTop = conn1Other;
            }
            else if (conn1Other.Y > conn0Other.Y + UnitConverter.MetersToFeet(0.2))
            {
                cOuterWall = conn1; ptOuterBot = tb1; ptOuterTop = conn1Other;
                cToeInner = conn0; ptToeInnerBot = tb0; ptToeInnerTop = conn0Other;
            }
            else
            {
                tgProf.RollBack();
                return false;
            }

            var cBaseBot = FindConn(ptToeInnerTop, toeBotCurve.Id, cToeInner.Id);
            if (cBaseBot == null)
            {
                tgProf.RollBack();
                return false;
            }
            XYZ ptBaseTip = OtherPt(cBaseBot, ptToeInnerTop);

            double xOuter = ptOuterBot.X;
            double xToeInner = ptToeInnerBot.X;
            double yCut = ptToeInnerTop.Y;
            XYZ cornerNew = new XYZ(xOuter, yCut, 0.0);

            RevitExternalEventHandler.LogTrace(
                $"SoporteBaranda PerfilSinPuntera detectado (override={forceOverrideAndRealign}): " +
                $"xOuter={UnitConverter.FeetToMeters(xOuter):F4}m, xToeIn={UnitConverter.FeetToMeters(xToeInner):F4}m, " +
                $"minY={UnitConverter.FeetToMeters(minY):F4}m, yCut={UnitConverter.FeetToMeters(yCut):F4}m, lines={detailLines.Count}.");

            using (var tx = new Transaction(profDoc, "MCP: Suprimir puntera y cerrar esquina perfil"))
            {
                var fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new StrictFlexFailuresPreprocessor());
                fho.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(fho);
                tx.Start();

                var profRefPlanes = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(ReferencePlane))
                    .Cast<ReferencePlane>()
                    .ToList();

                var toePlaneIds = new HashSet<ElementId>();
                foreach (var rp in profRefPlanes)
                {
                    if (rp.Pinned ||
                        rp.Name.Contains("Center", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    bool isHorizMinY = Math.Abs(rp.Normal.Y) > 0.99 && Math.Abs(rp.BubbleEnd.Y - minY) < 1e-4;
                    bool isVertToeIn = Math.Abs(rp.Normal.X) > 0.99 && Math.Abs(rp.BubbleEnd.X - xToeInner) < 1e-4;
                    if (isHorizMinY || isVertToeIn)
                        toePlaneIds.Add(rp.Id);
                }

                // Eliminar cotas asociadas a la puntera antes de borrar líneas/planos
                var dimsToDelete = new List<ElementId>();
                foreach (Dimension d in new FilteredElementCollector(profDoc).OfClass(typeof(Dimension)).Cast<Dimension>())
                {
                    string? lbl = null;
                    try { lbl = d.FamilyLabel?.Definition?.Name; } catch { }
                    bool labelIsToe = string.Equals(lbl, "Toe Depth", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(lbl, "Toe Width", StringComparison.OrdinalIgnoreCase);

                    bool refsToe = false;
                    if (d.References != null)
                    {
                        foreach (Reference r in d.References)
                        {
                            if (r.ElementId == toeBotCurve.Id ||
                                r.ElementId == cToeInner.Id ||
                                toePlaneIds.Contains(r.ElementId))
                            {
                                refsToe = true;
                                break;
                            }
                        }
                    }

                    if (labelIsToe || refsToe)
                        dimsToDelete.Add(d.Id);
                }

                foreach (var did in dimsToDelete)
                {
                    if (profDoc.GetElement(did) is { Pinned: true } de) de.Pinned = false;
                }
                if (dimsToDelete.Count > 0) profDoc.Delete(dimsToDelete);

                // Mantener la orientación original de cOuterWall y cBaseBot al recortar/extender hacia cornerNew
                Line newOuterLine = SamePt(cOuterWall.GeometryCurve.GetEndPoint(0), ptOuterTop)
                    ? Line.CreateBound(ptOuterTop, cornerNew)
                    : Line.CreateBound(cornerNew, ptOuterTop);
                Line newBaseBotLine = SamePt(cBaseBot.GeometryCurve.GetEndPoint(0), ptBaseTip)
                    ? Line.CreateBound(ptBaseTip, cornerNew)
                    : Line.CreateBound(cornerNew, ptBaseTip);

                cOuterWall.SetGeometryCurve(newOuterLine, forceOverrideAndRealign);
                cBaseBot.SetGeometryCurve(newBaseBotLine, forceOverrideAndRealign);

                if (toeBotCurve.Pinned) toeBotCurve.Pinned = false;
                if (cToeInner.Pinned) cToeInner.Pinned = false;
                profDoc.Delete(new List<ElementId> { toeBotCurve.Id, cToeInner.Id });

                foreach (var rpId in toePlaneIds)
                {
                    try { profDoc.Delete(rpId); } catch { }
                }

                if (forceOverrideAndRealign)
                {
                    var rpOuterX = profRefPlanes.FirstOrDefault(r =>
                        !toePlaneIds.Contains(r.Id) &&
                        Math.Abs(r.Normal.X) > 0.99 &&
                        Math.Abs(r.BubbleEnd.X - xOuter) < 1e-3);
                    var rpBaseY = profRefPlanes.FirstOrDefault(r =>
                        !toePlaneIds.Contains(r.Id) &&
                        Math.Abs(r.Normal.Y) > 0.99 &&
                        Math.Abs(r.BubbleEnd.Y - yCut) < 1e-3);

                    if (rpOuterX != null && cOuterWall.GeometryCurve.Reference != null)
                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpOuterX.GetReference(), cOuterWall.GeometryCurve.Reference);
                    if (rpBaseY != null && cBaseBot.GeometryCurve.Reference != null)
                        profDoc.FamilyCreate.NewAlignment(profPlanView, rpBaseY.GetReference(), cBaseBot.GeometryCurve.Reference);

                    int outerCornerEpIdx = SamePt(cOuterWall.GeometryCurve.GetEndPoint(0), cornerNew) ? 0 : 1;
                    int baseCornerEpIdx = SamePt(cBaseBot.GeometryCurve.GetEndPoint(0), cornerNew) ? 0 : 1;
                    var epOuterCorner = cOuterWall.GeometryCurve.GetEndPointReference(outerCornerEpIdx);
                    var epBaseCorner = cBaseBot.GeometryCurve.GetEndPointReference(baseCornerEpIdx);
                    if (rpBaseY != null && epOuterCorner != null)
                    {
                        try { profDoc.FamilyCreate.NewAlignment(profPlanView, rpBaseY.GetReference(), epOuterCorner); } catch { }
                    }
                    if (rpOuterX != null && epBaseCorner != null)
                    {
                        try { profDoc.FamilyCreate.NewAlignment(profPlanView, rpOuterX.GetReference(), epBaseCorner); } catch { }
                    }
                }

                // Dejar 1 único tipo limpio y eliminar parámetros de puntera
                var namedTypes = profFamMgr.Types.Cast<FamilyType>().Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();
                var keepType = namedTypes.FirstOrDefault();
                if (keepType != null)
                {
                    foreach (var ft in namedTypes)
                    {
                        if (ft.Name == keepType.Name) continue;
                        profFamMgr.CurrentType = ft;
                        try { profFamMgr.DeleteCurrentType(); } catch { }
                    }
                    profFamMgr.CurrentType = keepType;
                    try { profFamMgr.RenameCurrentType("SinPuntera"); } catch { }
                }

                foreach (string toeParamName in new[] { "Toe Depth", "Toe Width" })
                {
                    var fp = FindParam(profFamMgr, toeParamName);
                    if (fp == null) continue;
                    try
                    {
                        if (!string.IsNullOrEmpty(fp.Formula)) profFamMgr.SetFormula(fp, null);
                        profFamMgr.RemoveParameter(fp);
                    }
                    catch (Exception ex)
                    {
                        RevitExternalEventHandler.LogTrace($"SoporteBaranda RemoveParameter('{toeParamName}') info: {ex.Message}");
                    }
                }

                profDoc.Regenerate();
                if (tx.Commit() != TransactionStatus.Committed)
                {
                    tgProf.RollBack();
                    return false;
                }
            }

            // Flex-test estricto en profDoc: 0 avisos, 0 errores, lazo cerrado, cotas exactas
            if (!VerifyNoToeProfileFlex(profDoc, profFamMgr))
            {
                tgProf.RollBack();
                return false;
            }

            tgProf.Assimilate();
            return true;
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"SoporteBaranda TryTrimToeInProfileDoc (override={forceOverrideAndRealign}) falló: {ex.Message}");
            try
            {
                if (tgProf.HasStarted()) tgProf.RollBack();
            }
            catch { }
            return false;
        }
    }

    private static bool VerifyNoToeProfileFlex(Document profDoc, FamilyManager profFamMgr)
    {
        var pH = FindParam(profFamMgr, "Height");
        var pBw = FindParam(profFamMgr, "Base Width");
        var pTw = FindParam(profFamMgr, "Top Width");
        var pTh = FindParam(profFamMgr, "Thickness");
        if (pH == null || pBw == null || pTw == null || pTh == null) return false;

        using var tgFlex = new TransactionGroup(profDoc, "MCP: Flex SinPuntera");
        tgFlex.Start();
        try
        {
            var states = new (double HM, double BwM, double TwM, double ThM)[]
            {
                (0.95, 1.25, 0.22, 0.16),
                (1.40, 1.75, 0.30, 0.24),
                (1.05, 1.50, 0.25, 0.20),
                (1.25, 1.50, 0.25, 0.20)
            };

            double tol = UnitConverter.MetersToFeet(0.0015);
            double minEdgeFeet = UnitConverter.MetersToFeet(0.03);

            foreach (var (hM, bwM, twM, thM) in states)
            {
                var pre = new StrictFlexFailuresPreprocessor();
                using var tx = new Transaction(profDoc, "MCP: Flex State");
                var fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(pre);
                fho.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(fho);
                tx.Start();

                double hF = UnitConverter.MetersToFeet(hM);
                double bwF = UnitConverter.MetersToFeet(bwM);
                double twF = UnitConverter.MetersToFeet(twM);
                double thF = UnitConverter.MetersToFeet(thM);

                profFamMgr.Set(pH, hF);
                profFamMgr.Set(pBw, bwF);
                profFamMgr.Set(pTw, twF);
                profFamMgr.Set(pTh, thF);
                profDoc.Regenerate();

                var curves = new FilteredElementCollector(profDoc)
                    .OfClass(typeof(CurveElement))
                    .Cast<CurveElement>()
                    .Where(c => c is DetailCurve && c.GeometryCurve != null && c.GeometryCurve.IsBound)
                    .ToList();

                if (curves.Count < 4)
                {
                    tx.RollBack();
                    return false;
                }

                double cMinX = double.MaxValue, cMaxX = double.MinValue;
                double cMinY = double.MaxValue, cMaxY = double.MinValue;
                var endpoints = new List<XYZ>();
                foreach (var c in curves)
                {
                    if (c.GeometryCurve.Length < minEdgeFeet)
                    {
                        tx.RollBack();
                        return false;
                    }
                    XYZ p0 = c.GeometryCurve.GetEndPoint(0);
                    XYZ p1 = c.GeometryCurve.GetEndPoint(1);
                    endpoints.Add(p0);
                    endpoints.Add(p1);
                    cMinX = Math.Min(cMinX, Math.Min(p0.X, p1.X));
                    cMaxX = Math.Max(cMaxX, Math.Max(p0.X, p1.X));
                    cMinY = Math.Min(cMinY, Math.Min(p0.Y, p1.Y));
                    cMaxY = Math.Max(cMaxY, Math.Max(p0.Y, p1.Y));
                }

                // Verificar lazo cerrado: todo vértice coincide con al menos otro vértice opuesto
                foreach (var pt in endpoints)
                {
                    int matches = endpoints.Count(q => Math.Abs(q.X - pt.X) < 1e-4 && Math.Abs(q.Y - pt.Y) < 1e-4);
                    if (matches < 2)
                    {
                        tx.RollBack();
                        return false;
                    }
                }

                if (Math.Abs(cMinY) > tol ||
                    Math.Abs(cMaxY - hF) > tol ||
                    Math.Abs((cMaxX - cMinX) - bwF) > tol)
                {
                    RevitExternalEventHandler.LogTrace(
                        $"SoporteBaranda PerfilSinPuntera flex mismatch ({hM},{bwM}): " +
                        $"Y=[{UnitConverter.FeetToMeters(cMinY):F4},{UnitConverter.FeetToMeters(cMaxY):F4}], " +
                        $"W={UnitConverter.FeetToMeters(cMaxX - cMinX):F4}m.");
                    tx.RollBack();
                    return false;
                }

                var st = tx.Commit();
                if (st != TransactionStatus.Committed || pre.CapturedErrors.Count > 0 || pre.CapturedWarnings.Count > 0)
                {
                    RevitExternalEventHandler.LogTrace(
                        $"SoporteBaranda PerfilSinPuntera flex errors/warnings: err={pre.CapturedErrors.Count}, warn={pre.CapturedWarnings.Count}.");
                    return false;
                }
            }

            RevitExternalEventHandler.LogTrace("SoporteBaranda PerfilSinPuntera flex verification 4/4 PASSED (0 warnings, 0 errors).");
            return true;
        }
        finally
        {
            if (tgFlex.HasStarted()) tgFlex.RollBack();
        }
    }

    internal sealed class SimpleFamilyLoadOptions : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = true;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = true;
            return true;
        }
    }

    private static void SeparateNonCanonicalCombinations(Document doc, FamilyManager famMgr)
    {
        var allCombs = new FilteredElementCollector(doc)
            .OfClass(typeof(GeomCombination))
            .Cast<GeomCombination>()
            .ToList();

        foreach (var gc in allCombs)
        {
            var members = gc.AllMembers.Cast<CombinableElement>().ToList();
            bool hasNestedComb = members.OfType<GeomCombination>().Any();
            bool hasT2Sym = members.OfType<SweptBlend>().Any(sb =>
            {
                var p1 = sb.BottomProfileSymbol?.Profile;
                var p2 = sb.TopProfileSymbol?.Profile;
                return (p1 != null && (p1.Name.Contains("T2Der", StringComparison.OrdinalIgnoreCase) || p1.Name.Contains("T2Izq", StringComparison.OrdinalIgnoreCase))) ||
                       (p2 != null && (p2.Name.Contains("T2Der", StringComparison.OrdinalIgnoreCase) || p2.Name.Contains("T2Izq", StringComparison.OrdinalIgnoreCase)));
            });
            bool hasTramo2Vis = members.OfType<GenericForm>().Any(gf =>
            {
                var vp = gf.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                var fpName = vp != null ? famMgr.GetAssociatedFamilyParameter(vp)?.Definition?.Name : null;
                return string.Equals(fpName, VisRightParamName, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(fpName, VisLeftParamName, StringComparison.OrdinalIgnoreCase);
            });

            int solidCount = members.OfType<GenericForm>().Count(gf => gf.IsSolid);
            if (hasNestedComb || hasT2Sym || hasTramo2Vis || solidCount > 1)
            {
                var arr = new CombinableElementArray();
                foreach (var m in members)
                    arr.Append(m);
                if (arr.Size > 0)
                    doc.SeparateElements(arr);
            }
        }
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
        double currentBwFeet)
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

        double leftTargetS = 0.5 * currentBwFeet * Math.Sin(currentSkewRad);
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

    private static ProfileMetrics MeasureSliceError(
        Element element,
        XYZ skewNormalXY,
        double targetSFeet,
        double sTolFeet,
        bool allowHiddenFallback,
        Func<double, double> evalExpectedDatumZByX,
        Func<double, double, double> evalExpectedTopZByXY)
    {
        var ptsAtSlice = new List<XYZ>();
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
                            if (Math.Abs(s - targetSFeet) <= sTolFeet)
                                ptsAtSlice.Add(pt);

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
                                    ptsAtSlice.Add(prev + (pt - prev) * t);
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
        if (ptsAtSlice.Count == 0 && allowHiddenFallback)
        {
            opts.IncludeNonVisibleObjects = true;
            ScanGeom(element.get_Geometry(opts));
        }

        if (ptsAtSlice.Count == 0)
            return new ProfileMetrics { Found = false };

        var highest = ptsAtSlice.OrderByDescending(p => p.Z).First();
        var lowest = ptsAtSlice.OrderBy(p => p.Z).First();

        return new ProfileMetrics
        {
            Found = true,
            MinZAtPoint = lowest.Z,
            MaxZErr = Math.Abs(highest.Z - evalExpectedTopZByXY(highest.X, highest.Y)),
            MinZErr = Math.Abs(lowest.Z - evalExpectedDatumZByX(lowest.X)),
            MinZ = lowest.Z,
            MaxZ = highest.Z
        };
    }

    internal static (int CreaseEdgesAboveDatum, double MaxTopStepFeet, string Detail) InspectUpperJunctionCreases(
        Element element,
        XYZ skewNormalXY,
        double juncSFeet,
        double juncSTolFeet,
        Func<double, double> evalDatumZByX,
        Func<double, double> evalTop1ZByX,
        bool includeNonVisible)
    {
        int upperEdges = 0;
        double maxTopStepFeet = 0.0;
        var descList = new List<string>();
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
                    foreach (Edge edge in solid.Edges)
                    {
                        var pts = edge.Tessellate();
                        if (pts.Count < 2) continue;

                        bool allOnJunc = true;
                        double minRelZ = double.MaxValue;
                        double maxRelZ = double.MinValue;
                        double maxTopStepHere = 0.0;
                        foreach (XYZ pt in pts)
                        {
                            double s = pt.X * skewNormalXY.X + pt.Y * skewNormalXY.Y;
                            if (Math.Abs(s - juncSFeet) > juncSTolFeet)
                            {
                                allOnJunc = false;
                                break;
                            }
                            double relZ = pt.Z - evalDatumZByX(pt.X);
                            if (relZ < minRelZ) minRelZ = relZ;
                            if (relZ > maxRelZ) maxRelZ = relZ;

                            if (pt.Z > evalTop1ZByX(pt.X) - UnitConverter.MetersToFeet(0.05))
                            {
                                double step = Math.Abs(pt.Z - evalTop1ZByX(pt.X));
                                if (step > maxTopStepHere) maxTopStepHere = step;
                            }
                        }
                        if (!allOnJunc) continue;

                        if (maxTopStepHere > maxTopStepFeet) maxTopStepFeet = maxTopStepHere;

                        // La puntera colgante termina bajo el plano del ala (relZ <= 0);
                        // sobre ese plano cualquier arista en la junta indicaría una línea visible residual.
                        if (maxRelZ > UnitConverter.MetersToFeet(0.003))
                        {
                            upperEdges++;
                            if (descList.Count < 4)
                            {
                                descList.Add($"relZ=[{UnitConverter.FeetToMeters(minRelZ):F3}..{UnitConverter.FeetToMeters(maxRelZ):F3}]m");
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
        return (upperEdges, maxTopStepFeet, descList.Count == 0 ? "none" : string.Join(",", descList));
    }

    private static string RunFullFlexVerification(
        Document doc,
        FamilyManager famMgr,
        ElementId sbLargeId,
        ElementId sbLargeLeftId,
        ElementId sbRightId,
        ElementId sbLeftId,
        ElementId combRightId,
        ElementId combLeftId,
        FamilyParameter pLength,
        FamilyParameter pL1,
        FamilyParameter pL2,
        FamilyParameter pLen2,
        FamilyParameter pSkewAngle,
        FamilyParameter pBaseWidth,
        FamilyParameter pGapV,
        FamilyParameter pGapV2,
        FamilyParameter pHeightL,
        FamilyParameter pHeightR,
        FamilyParameter pHeight2,
        FamilyParameter pToeDepth,
        FamilyParameter pFlip,
        FamilyParameter pTramo2Izq)
    {
        var logs = new List<string>();

        using var tgFlex = new TransactionGroup(doc, "MCP: Validación flexión Soporte de baranda Unificado");
        tgFlex.Start();

        try
        {
            double sTol = UnitConverter.MetersToFeet(0.003);
            double zTol = UnitConverter.MetersToFeet(0.004);
            double innerOffset = UnitConverter.MetersToFeet(0.012);
            double sliceTol = UnitConverter.MetersToFeet(0.002);

            void VerifyScenario(
                string tag,
                bool tramo2Izq,
                bool flip,
                double lenM,
                double len2M,
                double skewDeg,
                double gapVM,
                double gapV2M,
                double heightLM,
                double heightRM,
                double height2M)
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
                famMgr.Set(pLen2, UnitConverter.MetersToFeet(len2M));
                famMgr.Set(pSkewAngle, skewRad);
                famMgr.Set(pGapV, UnitConverter.MetersToFeet(gapVM));
                famMgr.Set(pGapV2, UnitConverter.MetersToFeet(gapV2M));
                famMgr.Set(pHeightL, UnitConverter.MetersToFeet(heightLM));
                famMgr.Set(pHeightR, UnitConverter.MetersToFeet(heightRM));
                famMgr.Set(pHeight2, UnitConverter.MetersToFeet(height2M));
                famMgr.Set(pFlip, flip ? 1 : 0);
                famMgr.Set(pTramo2Izq, tramo2Izq ? 1 : 0);
                doc.Regenerate();

                var elLargeR = doc.GetElement(sbLargeId) ?? throw new InvalidOperationException("No se encontró sbLarge.");
                var elLargeL = doc.GetElement(sbLargeLeftId) ?? throw new InvalidOperationException("No se encontró sbLargeLeft.");
                var elSmallR = doc.GetElement(sbRightId) ?? throw new InvalidOperationException("No se encontró sbRight.");
                var elSmallL = doc.GetElement(sbLeftId) ?? throw new InvalidOperationException("No se encontró sbLeft.");
                var gcRight = doc.GetElement(combRightId) as GeomCombination ?? throw new InvalidOperationException("No se encontró combRight.");
                var gcLeft = doc.GetElement(combLeftId) as GeomCombination ?? throw new InvalidOperationException("No se encontró combLeft.");

                int expDer = tramo2Izq ? 0 : 1;
                int expIzq = tramo2Izq ? 1 : 0;
                int visLR = elLargeR.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visSR = elSmallR.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visLL = elLargeL.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;
                int visSL = elSmallL.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM)?.AsInteger() ?? -1;

                if (visLR != expDer || visSR != expDer || visLL != expIzq || visSL != expIzq)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: visibilidad incorrecta (LR={visLR}, SR={visSR}, LL={visLL}, SL={visSL}; expDer={expDer}, expIzq={expIzq}).");
                }

                double bwFeet = famMgr.CurrentType?.AsDouble(pBaseWidth) ?? UnitConverter.MetersToFeet(1.50);
                double l1Feet = famMgr.CurrentType?.AsDouble(pL1) ?? throw new InvalidOperationException("Sin valor 'L1'.");
                double l2Feet = famMgr.CurrentType?.AsDouble(pL2) ?? (bwFeet * Math.Tan(skewRad));
                double toeDepthFeet = famMgr.CurrentType?.AsDouble(pToeDepth) ?? UnitConverter.MetersToFeet(0.20);
                double lenFeet = UnitConverter.MetersToFeet(lenM);
                double len2Feet = UnitConverter.MetersToFeet(len2M);
                double gapVFeet = UnitConverter.MetersToFeet(gapVM);
                double heightLFeet = UnitConverter.MetersToFeet(heightLM);
                double heightRFeet = UnitConverter.MetersToFeet(heightRM);

                XYZ skewN = new XYZ(Math.Cos(skewRad), Math.Sin(skewRad), 0.0).Normalize();
                double largeMinS = 0.5 * bwFeet * Math.Sin(skewRad);
                double largeMaxS = largeMinS + lenFeet;
                double expMinS = tramo2Izq ? largeMinS - len2Feet : largeMinS;
                double expMaxS = tramo2Izq ? largeMaxS : largeMaxS + len2Feet;

                GeomCombination activeComb = tramo2Izq ? gcLeft : gcRight;
                bool useHidden = false;
                var activeSolids = InspectElementSolids(activeComb, skewN, includeNonVisible: false, allowCombinationFallback: false);
                var activeHidden = activeSolids.SolidCount == 1
                    ? activeSolids
                    : InspectElementSolids(activeComb, skewN, includeNonVisible: true, allowCombinationFallback: false);
                if (activeSolids.SolidCount == 0 && activeHidden.SolidCount == 1)
                {
                    activeSolids = activeHidden;
                    useHidden = true;
                }

                if (activeSolids.SolidCount != 1)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: sólido activo no es único (vis={activeSolids.SolidCount}, hid={activeHidden.SolidCount}).");
                }

                if (Math.Abs(activeSolids.MinS - expMinS) > sTol ||
                    Math.Abs(activeSolids.MaxS - expMaxS) > sTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: rango S esviado [{UnitConverter.FeetToMeters(activeSolids.MinS):F4}, {UnitConverter.FeetToMeters(activeSolids.MaxS):F4}]m " +
                        $"difiere del esperado [{UnitConverter.FeetToMeters(expMinS):F4}, {UnitConverter.FeetToMeters(expMaxS):F4}]m.");
                }

                // Evaluar cotas analíticas exactas (superficie superior bisagra en S = juncS -> 0.000 mm de desfase)
                double effGv2Feet = famMgr.CurrentType?.AsDouble(FindParam(famMgr, "Eff Gap V2")!) ?? 0.0;
                double reqDtFeet = famMgr.CurrentType?.AsDouble(FindParam(famMgr, tramo2Izq ? "Req DeltaTop Izq" : "Req DeltaTop Der")!) ?? 0.0;

                double xJuncCenter = tramo2Izq ? 0.5 * l2Feet : l1Feet - 0.5 * l2Feet;
                double len2X = len2Feet / Math.Cos(skewRad);
                double xEndCenter = tramo2Izq ? xJuncCenter - len2X : xJuncCenter + len2X;

                double EvalDatum1(double x) => gapVFeet * (1.0 - x / l1Feet);
                double EvalTop1(double x) => (gapVFeet + heightLFeet) + (heightRFeet - heightLFeet - gapVFeet) * (x / l1Feet);
                double EvalDatum2(double x)
                {
                    double u = (x - xJuncCenter) / (xEndCenter - xJuncCenter);
                    return EvalDatum1(x) + effGv2Feet * u;
                }

                double juncS = tramo2Izq ? largeMinS : largeMaxS;
                double endS = tramo2Izq ? expMinS : expMaxS;

                double EvalTop2(double x, double y)
                {
                    double s = x * skewN.X + y * skewN.Y;
                    double uS = (s - juncS) / (endS - juncS);
                    return EvalTop1(x) + reqDtFeet * uS;
                }

                double sT1Junc = tramo2Izq ? juncS + innerOffset : juncS - innerOffset;
                double sT2Junc = tramo2Izq ? juncS - innerOffset : juncS + innerOffset;
                double sT2End = tramo2Izq ? endS + innerOffset : endS - innerOffset;

                var mT1 = MeasureSliceError(activeComb, skewN, sT1Junc, sliceTol, useHidden,
                    x => EvalDatum1(x) - toeDepthFeet, (x, _) => EvalTop1(x));
                var mT2J = MeasureSliceError(activeComb, skewN, sT2Junc, sliceTol, useHidden,
                    EvalDatum2, EvalTop2);
                var mT2E = MeasureSliceError(activeComb, skewN, sT2End, sliceTol, useHidden,
                    EvalDatum2, EvalTop2);

                if (!mT1.Found || !mT2J.Found || !mT2E.Found)
                    throw new InvalidOperationException($"Flex [{tag}]: faltaron secciones de verificación.");

                if (mT1.MaxZErr > zTol || mT1.MinZErr > zTol ||
                    mT2J.MaxZErr > zTol || mT2J.MinZErr > zTol ||
                    mT2E.MaxZErr > zTol || mT2E.MinZErr > zTol)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: error de elevación > 4mm (T1 err=[{UnitConverter.FeetToMeters(mT1.MinZErr)*1000:F1},{UnitConverter.FeetToMeters(mT1.MaxZErr)*1000:F1}]mm, " +
                        $"T2J err=[{UnitConverter.FeetToMeters(mT2J.MinZErr)*1000:F1},{UnitConverter.FeetToMeters(mT2J.MaxZErr)*1000:F1}]mm, " +
                        $"T2E err=[{UnitConverter.FeetToMeters(mT2E.MinZErr)*1000:F1},{UnitConverter.FeetToMeters(mT2E.MaxZErr)*1000:F1}]mm).");
                }

                bool expectSmoothUpper = Math.Abs(effGv2Feet) < 1e-4 && Math.Abs(reqDtFeet) < 1e-4;
                var cr = InspectUpperJunctionCreases(
                    activeComb, skewN, juncS,
                    UnitConverter.MetersToFeet(0.0015),
                    EvalDatum1,
                    EvalTop1,
                    useHidden);
                int creases = cr.CreaseEdgesAboveDatum;
                if (expectSmoothUpper && creases > 0)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: se detectaron {creases} aristas/líneas de costura sobre el ala en junta ({cr.Detail}).");
                }
                if (!expectSmoothUpper && Math.Abs(effGv2Feet) < 1e-4 && cr.MaxTopStepFeet > UnitConverter.MetersToFeet(0.0005))
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: se detectó desfase en la arista superior de junta ({UnitConverter.FeetToMeters(cr.MaxTopStepFeet) * 1000:F2} mm > 0.50 mm).");
                }

                TransactionStatus txStatus = flexTx.Commit();
                if (txStatus != TransactionStatus.Committed ||
                    preproc.CapturedErrors.Count > 0 ||
                    preproc.CapturedWarnings.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Flex [{tag}]: Commit={txStatus}, errores={preproc.CapturedErrors.Count} [{string.Join(" | ", preproc.CapturedErrors)}], " +
                        $"avisos={preproc.CapturedWarnings.Count} [{string.Join(" | ", preproc.CapturedWarnings)}].");
                }

                logs.Add($"{tag}=OK(1sol,step={UnitConverter.FeetToMeters(cr.MaxTopStepFeet)*1000:F2}mm,creases={creases},w=0,e=0)");
            }

            // 4 pares reales (coplanar y con Height 2 inclinado exacto sin desfase en junta) + estrés Flip / Skew / GV2
            VerifyScenario("Real_Pair1_Der_F0_Copl", false, false, 3.35, 0.775, 11.0, -0.1852, 0.0, 1.1924, 1.0522, 0.0);
            VerifyScenario("Real_Pair1_Der_F0_H1013", false, false, 3.35, 0.775, 11.0, -0.1852, 0.0, 1.1924, 1.0522, 1.013);
            VerifyScenario("Real_Pair2_Izq_F0_Copl", true, false, 3.35, 0.775, 11.0, 0.1852, 0.0, 1.0359, 1.1888, 0.0);
            VerifyScenario("Real_Pair2_Izq_F0_H1008", true, false, 3.35, 0.775, 11.0, 0.1852, 0.0, 1.0359, 1.1888, 1.008);
            VerifyScenario("Real_Pair3_Izq_F0_Copl", true, false, 3.35, 0.775, 11.0, 0.1852, 0.0, 1.0338, 1.1940, 0.0);
            VerifyScenario("Real_Pair3_Izq_F0_H1006", true, false, 3.35, 0.775, 11.0, 0.1852, 0.0, 1.0338, 1.1940, 1.006);
            VerifyScenario("Real_Pair4_Izq_F1_Copl", true, true, 3.35, 0.775, 11.0, 0.1852, 0.0, 1.0638, 1.2176, 0.0);
            VerifyScenario("Real_Pair4_Izq_F1_H1026", true, true, 3.35, 0.775, 11.0, 0.1852, 0.0, 1.0638, 1.2176, 1.026);
            VerifyScenario("Stress_Der_GV2_Skew15", false, false, 3.00, 0.900, 15.0, 0.1000, -0.060, 1.2500, 1.1500, 1.100);
            VerifyScenario("Stress_Izq_GV2_F1_Skew8", true, true, 3.50, 0.600, 8.0, -0.1200, 0.050, 1.2000, 1.3000, 1.080);
            VerifyScenario("Def_Der_F0", false, false, 3.00, 0.775, 11.0, 0.1000, 0.0, 1.2500, 1.2500, 0.0);
            VerifyScenario("Def_Der_F1", false, true, 3.00, 0.775, 11.0, 0.1000, 0.0, 1.2500, 1.2500, 0.0);
            VerifyScenario("Def_Izq_F0", true, false, 3.00, 0.775, 11.0, 0.1000, 0.0, 1.2500, 1.2500, 0.0);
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
                    RevitExternalEventHandler.LogTrace($"SoporteBaranda Flex Warning: {desc}");
                    failuresAccessor.DeleteWarning(fmsg);
                }
                else if (sev == FailureSeverity.Error)
                {
                    CapturedErrors.Add(desc);
                    RevitExternalEventHandler.LogTrace($"SoporteBaranda Flex Error: {desc}");
                    hasError = true;
                }
            }
            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}

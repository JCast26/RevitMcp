using System.Globalization;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Gestiona la detección de parámetros y categorías desde una selección de elementos,
/// la extracción de valores únicos en la vista activa, y la creación / limpieza total
/// de filtros de vista temporales (<see cref="ParameterFilterElement"/>) en BIM Suite.
/// </summary>
public static class SelectionFilterHandler
{
    public const string FilterPrefix = "BS_FR_";

    // Registra en memoria las vistas donde esta herramienta activó "Propiedades de Vista Temporales"
    private static readonly HashSet<long> AutoEnabledTempViewIds = new();

    private static readonly (byte R, byte G, byte B)[] CuratedPalette =
    {
        (37, 99, 235),   // Azul cobalto
        (16, 185, 129),  // Esmeralda
        (245, 158, 11),  // Ámbar dorado
        (239, 68, 68),   // Rojo coral
        (139, 92, 246),  // Violeta
        (6, 182, 212),   // Cian
        (249, 115, 22),  // Naranja intenso
        (236, 72, 153),  // Fucsia
        (132, 204, 22),  // Lima
        (14, 165, 233),  // Celeste
        (168, 85, 247),  // Púrpura
        (20, 184, 166),  // Turquesa
        (225, 29, 72),   // Carmesí
        (79, 70, 229),   // Índigo
        (217, 119, 6),   // Ocre
        (5, 150, 105)    // Verde bosque
    };

    public record ViewFilterSupportInfo(
        bool CanOverrideGraphics,
        bool ControlledByTemplate,
        bool CanEnableTempViewProps,
        bool TempViewPropsAlreadyEnabled,
        string? TemplateName,
        string? BlockingReason);

    public record QuickFilterCounts(
        int ActiveViewCount,
        int TotalDocCount,
        int OtherViewsCount);

    public static (byte R, byte G, byte B) GetPaletteColor(int index, int paletteOffset = 0)
    {
        int effectiveIndex = Math.Max(0, index + paletteOffset);
        if (effectiveIndex < CuratedPalette.Length)
        {
            return CuratedPalette[effectiveIndex];
        }

        // Distribución áurea en espacio HSV para garantizar contraste con > 16 valores
        double hue = ((effectiveIndex - CuratedPalette.Length) * 137.507764 + 23.0) % 360.0;
        double sat = (effectiveIndex % 3 == 0) ? 0.68 : ((effectiveIndex % 2 == 0) ? 0.80 : 0.74);
        double val = (effectiveIndex % 4 == 0) ? 0.78 : 0.90;
        return HsvToRgb(hue, sat, val);
    }

    public static ViewFilterSupportInfo GetViewFilterSupportInfo(Document doc, View? view)
    {
        if (view == null)
        {
            return new ViewFilterSupportInfo(false, false, false, false, null,
                "No hay ninguna vista activa abierta en Revit.");
        }

        if (!view.AreGraphicsOverridesAllowed())
        {
            return new ViewFilterSupportInfo(false, false, false, false, null,
                $"La vista activa '{view.Name}' no admite filtros gráficos (ej. planos o tablas de planificación).");
        }

        bool tempEnabled = view.IsTemporaryViewPropertiesModeEnabled();
        if (view.ViewTemplateId != ElementId.InvalidElementId)
        {
            var template = doc.GetElement(view.ViewTemplateId) as View;
            if (template != null)
            {
                var nonControlled = template.GetNonControlledTemplateParameterIds();
                var vgFiltersParamId = new ElementId(BuiltInParameter.VIS_GRAPHICS_FILTERS);
                bool controlledByTemplate = !nonControlled.Contains(vgFiltersParamId);

                if (controlledByTemplate && !tempEnabled)
                {
                    return new ViewFilterSupportInfo(
                        true,
                        true,
                        view.CanEnableTemporaryViewPropertiesMode(),
                        false,
                        template.Name,
                        null);
                }

                return new ViewFilterSupportInfo(true, false, false, tempEnabled, template.Name, null);
            }
        }

        return new ViewFilterSupportInfo(true, false, false, tempEnabled, null, null);
    }

    public static QuickFilterCounts GetQuickFilterCounts(Document doc, View? activeView)
    {
        var allDocQuickFilters = new FilteredElementCollector(doc)
            .OfClass(typeof(ParameterFilterElement))
            .Cast<ParameterFilterElement>()
            .Where(f => f.Name.StartsWith(FilterPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Id.Value)
            .ToHashSet();

        if (allDocQuickFilters.Count == 0)
        {
            return new QuickFilterCounts(0, 0, 0);
        }

        int activeCount = 0;
        if (activeView != null && activeView.AreGraphicsOverridesAllowed())
        {
            activeCount = activeView.GetFilters().Count(id => allDocQuickFilters.Contains(id.Value));
        }

        int otherViewsCount = 0;
        long activeViewIdVal = activeView?.Id.Value ?? -1;
        var allViews = new FilteredElementCollector(doc)
            .OfClass(typeof(View))
            .Cast<View>();

        foreach (var v in allViews)
        {
            if (v.Id.Value == activeViewIdVal) continue;
            if (!v.AreGraphicsOverridesAllowed() && !v.IsTemplate) continue;
            try
            {
                if (v.GetFilters().Any(id => allDocQuickFilters.Contains(id.Value)))
                {
                    otherViewsCount++;
                }
            }
            catch
            {
                // Algunas vistas del sistema no permiten GetFilters()
            }
        }

        return new QuickFilterCounts(activeCount, allDocQuickFilters.Count, otherViewsCount);
    }

    public static bool TryEnableTemporaryViewProperties(Document doc, View view, out string? error)
    {
        error = null;
        try
        {
            if (!view.CanEnableTemporaryViewPropertiesMode())
            {
                error = "Esta vista no permite activar Propiedades de Vista Temporales.";
                return false;
            }

            using var tx = new Transaction(doc, "BIM Suite - Activar propiedades temporales");
            tx.Start();
            bool ok = view.EnableTemporaryViewPropertiesMode(view.Id);
            tx.Commit();

            if (ok)
            {
                AutoEnabledTempViewIds.Add(view.Id.Value);
                return true;
            }

            error = "Revit no pudo activar Propiedades de Vista Temporales en esta vista.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryDisableAutoTemporaryViewProperties(Document doc, View view)
    {
        try
        {
            if (view.IsTemporaryViewPropertiesModeEnabled())
            {
                using var tx = new Transaction(doc, "BIM Suite - Restaurar plantilla de vista");
                tx.Start();
                view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryViewProperties);
                tx.Commit();
                AutoEnabledTempViewIds.Remove(view.Id.Value);
                return true;
            }
        }
        catch
        {
            // Ignorar si la vista no lo admite
        }
        return false;
    }

    /// <summary>
    /// Extrae todos los parámetros filtrables (ejemplar y tipo) presentes en los elementos seleccionados.
    /// </summary>
    public static List<ParameterCandidate> DiscoverParametersFromSelection(
        Document doc,
        IReadOnlyList<Element> selectedElements)
    {
        if (selectedElements == null || selectedElements.Count == 0)
            return new List<ParameterCandidate>();

        var allFilterableCats = ParameterFilterUtilities.GetAllFilterableCategories()
            .Select(id => id.Value)
            .ToHashSet();

        var filterableByCat = new Dictionary<long, HashSet<long>>();
        var typeCache = new Dictionary<long, ElementType?>();

        var candidatesByParamId = new Dictionary<long, ParameterCandidate>();
        var elementIdsPerParam = new Dictionary<long, HashSet<long>>();

        int validSelectedCount = 0;

        foreach (var elem in selectedElements)
        {
            if (elem == null || !elem.IsValidObject || elem.Category == null) continue;

            long catIdVal = elem.Category.Id.Value;
            if (!allFilterableCats.Contains(catIdVal)) continue;

            validSelectedCount++;

            if (!filterableByCat.TryGetValue(catIdVal, out var filterableIds))
            {
                var ids = ParameterFilterUtilities.GetFilterableParametersInCommon(doc, new[] { elem.Category.Id });
                filterableIds = ids.Select(i => i.Value).ToHashSet();
                filterableByCat[catIdVal] = filterableIds;
            }

            ParameterValueHelper.CollectParametersFromElement(
                doc, elem, catIdVal, filterableIds, typeCache, candidatesByParamId, elementIdsPerParam);
        }

        // Consolidar conteos y limpiar sinónimos Built-in duplicados (ej. ALL_MODEL_TYPE_NAME vs SYMBOL_NAME_PARAM)
        var rawList = new List<ParameterCandidate>();
        foreach (var kvp in candidatesByParamId)
        {
            var c = kvp.Value;
            c.SelectedElementsWithParamCount = elementIdsPerParam[kvp.Key].Count;
            c.TotalSelectedElementsCount = validSelectedCount;
            rawList.Add(c);
        }

        var deduplicated = ParameterValueHelper.DeduplicateBuiltInSynonyms(rawList);

        return deduplicated
            .OrderByDescending(c => c.SelectedElementsWithParamCount)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.IsTypeParameter)
            .ToList();
    }

    /// <summary>
    /// Obtiene las categorías compatibles con el parámetro elegido, marcando primero
    /// las de la selección inicial e incluyendo el resto de categorías presentes en la vista.
    /// </summary>
    public static List<CategoryCandidate> DiscoverCompatibleCategories(
        Document doc,
        View activeView,
        ParameterCandidate parameter,
        IReadOnlyList<Element> selectedElements,
        bool includeAllDocCategories)
    {
        if (parameter == null) return new List<CategoryCandidate>();

        var allFilterableCats = ParameterFilterUtilities.GetAllFilterableCategories()
            .Select(id => id.Value)
            .ToHashSet();

        var selectedCatIds = new HashSet<long>();
        foreach (var elem in selectedElements)
        {
            if (elem?.Category != null && allFilterableCats.Contains(elem.Category.Id.Value))
            {
                selectedCatIds.Add(elem.Category.Id.Value);
            }
        }

        // Contar elementos visibles en la vista activa por categoría
        var viewCategoryCounts = new Dictionary<long, (Category Cat, int Count)>();
        var collector = new FilteredElementCollector(doc, activeView.Id)
            .WhereElementIsNotElementType();

        foreach (var elem in collector)
        {
            var cat = elem.Category;
            if (cat == null) continue;

            long catVal = cat.Id.Value;
            if (!allFilterableCats.Contains(catVal)) continue;

            if (viewCategoryCounts.TryGetValue(catVal, out var existing))
            {
                viewCategoryCounts[catVal] = (existing.Cat, existing.Count + 1);
            }
            else
            {
                viewCategoryCounts[catVal] = (cat, 1);
            }
        }

        // Asegurar que las categorías de la selección siempre se evalúen
        foreach (var elem in selectedElements)
        {
            var cat = elem?.Category;
            if (cat == null) continue;
            long catVal = cat.Id.Value;
            if (allFilterableCats.Contains(catVal) && !viewCategoryCounts.ContainsKey(catVal))
            {
                viewCategoryCounts[catVal] = (cat, 0);
            }
        }

        if (includeAllDocCategories)
        {
            foreach (Category cat in doc.Settings.Categories)
            {
                long catVal = cat.Id.Value;
                if (cat.CategoryType != CategoryType.Model) continue;
                if (!allFilterableCats.Contains(catVal)) continue;
                if (!viewCategoryCounts.ContainsKey(catVal))
                {
                    viewCategoryCounts[catVal] = (cat, 0);
                }
            }
        }

        var result = new List<CategoryCandidate>();

        foreach (var kvp in viewCategoryCounts)
        {
            var cat = kvp.Value.Cat;
            int count = kvp.Value.Count;

            if (!IsParameterFilterableForCategory(doc, cat.Id, parameter.ParamId))
                continue;

            bool isFromSelection = selectedCatIds.Contains(cat.Id.Value);
            result.Add(new CategoryCandidate
            {
                CategoryId = cat.Id,
                Name = cat.Name,
                ElementsInViewCount = count,
                IsFromSelection = isFromSelection,
                IsChecked = isFromSelection
            });
        }

        return result
            .OrderByDescending(c => c.IsFromSelection)
            .ThenByDescending(c => c.ElementsInViewCount > 0)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Recolecta todos los valores únicos del parámetro en los elementos de la vista activa
    /// pertenecientes a las categorías seleccionadas, incluyendo una entrada para valores vacíos.
    /// </summary>
    public static List<DistinctValueItem> DiscoverDistinctValues(
        Document doc,
        View activeView,
        ParameterCandidate parameter,
        IReadOnlyList<ElementId> categoryIds,
        IReadOnlyList<Element> selectedElements,
        int paletteOffset = 0)
    {
        if (parameter == null || categoryIds == null || categoryIds.Count == 0)
            return new List<DistinctValueItem>();

        var validCatIds = ParameterFilterUtilities.RemoveUnfilterableCategories(categoryIds.ToList()).ToList();
        if (validCatIds.Count == 0)
            return new List<DistinctValueItem>();

        var catIdSet = validCatIds.Select(c => c.Value).ToHashSet();
        var catFilter = new ElementMulticategoryFilter(validCatIds);
        var elementsInView = new FilteredElementCollector(doc, activeView.Id)
            .WherePasses(catFilter)
            .WhereElementIsNotElementType()
            .ToElements();

        var typeCache = new Dictionary<long, ElementType?>();
        InternalDefinition? paramDef = ParameterValueHelper.GetProjectParameterDefinition(doc, parameter.ParamId);

        // Identificar qué valores aparecen en la selección inicial del usuario
        var selectedKeys = new HashSet<string>(StringComparer.Ordinal);
        bool emptyInSelection = false;
        foreach (var selElem in selectedElements)
        {
            if (selElem == null || !selElem.IsValidObject || selElem.Category == null) continue;
            if (!catIdSet.Contains(selElem.Category.Id.Value)) continue;

            var selParam = ParameterValueHelper.GetElementParameter(doc, selElem, parameter, paramDef, typeCache);
            if (ParameterValueHelper.TryExtractKeyAndValue(doc, selParam, parameter.StorageType, out var selItem))
            {
                selectedKeys.Add(selItem.Key);
            }
            else
            {
                emptyInSelection = true;
            }
        }

        var buckets = new Dictionary<string, DistinctValueItem>(StringComparer.Ordinal);
        int emptyCount = 0;

        foreach (var elem in elementsInView)
        {
            var p = ParameterValueHelper.GetElementParameter(doc, elem, parameter, paramDef, typeCache);
            if (ParameterValueHelper.TryExtractKeyAndValue(doc, p, parameter.StorageType, out var extracted))
            {
                if (buckets.TryGetValue(extracted.Key, out var existing))
                {
                    existing.ElementCount++;
                }
                else
                {
                    extracted.ElementCount = 1;
                    extracted.IsInInitialSelection = selectedKeys.Contains(extracted.Key);
                    extracted.IsChecked = true;
                    buckets[extracted.Key] = extracted;
                }
            }
            else
            {
                emptyCount++;
            }
        }

        var sortedNonEmpty = ParameterValueHelper.SortDistinctValues(buckets.Values, parameter.StorageType);

        for (int i = 0; i < sortedNonEmpty.Count; i++)
        {
            var (r, g, b) = GetPaletteColor(i, paletteOffset);
            sortedNonEmpty[i].ColorR = r;
            sortedNonEmpty[i].ColorG = g;
            sortedNonEmpty[i].ColorB = b;
        }

        if (emptyCount > 0)
        {
            sortedNonEmpty.Add(new DistinctValueItem
            {
                Key = "__EMPTY__",
                DisplayText = "(Valor vacío / Sin asignar)",
                IsEmpty = true,
                IsInInitialSelection = emptyInSelection,
                ElementCount = emptyCount,
                IsChecked = true,
                StorageType = parameter.StorageType,
                ColorR = 220,
                ColorG = 220,
                ColorB = 220
            });
        }

        return sortedNonEmpty;
    }

    /// <summary>
    /// Aplica los filtros rápidos configurados en la vista activa, reemplazando filtros rápidos previos
    /// en la misma vista y limpiando definiciones huérfanas del documento.
    /// </summary>
    public static SelectionFilterResult ApplyFilters(
        Document doc,
        View activeView,
        SelectionFilterRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.Parameter == null) throw new ArgumentException("Debe seleccionar un parámetro.");
        if (request.CategoryIds == null || request.CategoryIds.Count == 0)
            throw new ArgumentException("Debe seleccionar al menos una categoría.");

        var validCats = ParameterFilterUtilities.RemoveUnfilterableCategories(request.CategoryIds).ToList();
        if (validCats.Count == 0)
            throw new InvalidOperationException("Ninguna de las categorías elegidas admite filtros de vista.");

        var catIdSet = validCats.ToHashSet();

        // Validar que el parámetro sea aplicable en común para las categorías elegidas
        var commonParams = ParameterFilterUtilities.GetFilterableParametersInCommon(doc, validCats);
        if (!commonParams.Contains(request.Parameter.ParamId))
        {
            throw new InvalidOperationException(
                $"El parámetro '{request.Parameter.Name}' no es aplicable simultáneamente a todas las categorías marcadas. " +
                "Desmarca las categorías incompatibles e inténtalo de nuevo.");
        }

        if (request.EnableTemporaryViewProperties && !activeView.IsTemporaryViewPropertiesModeEnabled())
        {
            if (!TryEnableTemporaryViewProperties(doc, activeView, out var tempErr))
            {
                throw new InvalidOperationException(tempErr ?? "No se pudieron activar las Propiedades de Vista Temporales.");
            }
        }

        var checkedNonEmpty = request.AllValues.Where(v => !v.IsEmpty && v.IsChecked).ToList();
        var emptyItem = request.AllValues.FirstOrDefault(v => v.IsEmpty);
        bool hasEmptyElements = emptyItem != null;
        bool emptyChecked = emptyItem?.IsChecked ?? false;

        if (request.Mode == SelectionFilterMode.ColorizeByValue && checkedNonEmpty.Count == 0 && !emptyChecked)
        {
            return new SelectionFilterResult(false, 0, 0,
                "Marca al menos un valor (o el valor vacío) para crear filtros.");
        }

        if (request.Mode == SelectionFilterMode.HighlightHalftone && checkedNonEmpty.Count == 0 && !emptyChecked)
        {
            return new SelectionFilterResult(false, 0, 0,
                "Marca al menos un valor para resaltar en la vista.");
        }

        var solidPattern = new FilteredElementCollector(doc)
            .OfClass(typeof(FillPatternElement))
            .Cast<FillPatternElement>()
            .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);

        int emptyTransparency = Math.Clamp(request.EmptyTransparencyPercent, 0, 100);
        int halftoneTransparency = Math.Clamp(request.HalftoneTransparencyPercent, 0, 100);

        int appliedCount = 0;
        int purgedCount = 0;

        using (var tx = new Transaction(doc, "BIM Suite - Aplicar filtro por selección"))
        {
            tx.Start();

            // 1. Limpiar filtros rápidos anteriores de la vista activa y definiciones huérfanas del documento
            (_, purgedCount) = RemoveQuickFiltersInternal(doc, activeView, allViewsInDocument: false);

            var existingFilterNames = new FilteredElementCollector(doc)
                .OfClass(typeof(ParameterFilterElement))
                .Cast<ParameterFilterElement>()
                .Select(f => f.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (request.Mode == SelectionFilterMode.ColorizeByValue)
            {
                foreach (var val in checkedNonEmpty)
                {
                    var elemFilter = BuildEqualsElementFilter(doc, catIdSet, request.Parameter, val);
                    if (elemFilter == null) continue;

                    string filterName = BuildUniqueFilterName(
                        $"{FilterPrefix}{request.Parameter.Name} - {val.DisplayText}",
                        existingFilterNames);

                    var filterElem = ParameterFilterElement.Create(doc, filterName, validCats, elemFilter);
                    existingFilterNames.Add(filterName);

                    var overrides = BuildColorOverrides(val.RevitColor, solidPattern);
                    ApplyFilterToView(activeView, filterElem.Id, overrides);
                    appliedCount++;
                }

                if (hasEmptyElements && emptyChecked)
                {
                    var emptyFilter = BuildEmptyElementFilter(doc, catIdSet, request.Parameter);
                    if (emptyFilter != null)
                    {
                        string filterName = BuildUniqueFilterName(
                            $"{FilterPrefix}{request.Parameter.Name} - (Vacio)",
                            existingFilterNames);

                        var filterElem = ParameterFilterElement.Create(doc, filterName, validCats, emptyFilter);
                        existingFilterNames.Add(filterName);

                        var emptyOverrides = new OverrideGraphicSettings();
                        emptyOverrides.SetSurfaceTransparency(emptyTransparency);
                        ApplyFilterToView(activeView, filterElem.Id, emptyOverrides);
                        appliedCount++;
                    }
                }
            }
            else
            {
                // MODO 2: Resaltar marcados y poner el resto en entramado (Halftone)
                if (checkedNonEmpty.Count > 0)
                {
                    if (request.ColorizeHighlightedInHalftoneMode)
                    {
                        foreach (var val in checkedNonEmpty)
                        {
                            var eqFilter = BuildEqualsElementFilter(doc, catIdSet, request.Parameter, val);
                            if (eqFilter == null) continue;

                            string filterName = BuildUniqueFilterName(
                                $"{FilterPrefix}{request.Parameter.Name} - {val.DisplayText}",
                                existingFilterNames);

                            var filterElem = ParameterFilterElement.Create(doc, filterName, validCats, eqFilter);
                            existingFilterNames.Add(filterName);

                            var overrides = BuildColorOverrides(val.RevitColor, solidPattern);
                            overrides.SetHalftone(false);
                            ApplyFilterToView(activeView, filterElem.Id, overrides);
                            appliedCount++;
                        }
                    }
                    else
                    {
                        var highlightFilter = BuildCombinedEqualsFilter(doc, catIdSet, request.Parameter, checkedNonEmpty);
                        if (highlightFilter != null)
                        {
                            string filterName = BuildUniqueFilterName(
                                $"{FilterPrefix}{request.Parameter.Name} - (Resaltado)",
                                existingFilterNames);

                            var filterElem = ParameterFilterElement.Create(doc, filterName, validCats, highlightFilter);
                            existingFilterNames.Add(filterName);

                            var overrides = new OverrideGraphicSettings();
                            overrides.SetHalftone(false);
                            ApplyFilterToView(activeView, filterElem.Id, overrides);
                            appliedCount++;
                        }
                    }
                }

                var uncheckedNonEmpty = request.AllValues.Where(v => !v.IsEmpty && !v.IsChecked).ToList();
                if (uncheckedNonEmpty.Count > 0)
                {
                    var halftoneFilter = BuildHalftoneNonMatchingFilter(
                        doc, catIdSet, request.Parameter, checkedNonEmpty, uncheckedNonEmpty);

                    if (halftoneFilter != null)
                    {
                        string filterName = BuildUniqueFilterName(
                            $"{FilterPrefix}{request.Parameter.Name} - (Entramado)",
                            existingFilterNames);

                        var filterElem = ParameterFilterElement.Create(doc, filterName, validCats, halftoneFilter);
                        existingFilterNames.Add(filterName);

                        var halftoneOverrides = new OverrideGraphicSettings();
                        halftoneOverrides.SetHalftone(true);
                        if (halftoneTransparency > 0)
                        {
                            halftoneOverrides.SetSurfaceTransparency(halftoneTransparency);
                        }

                        ApplyFilterToView(activeView, filterElem.Id, halftoneOverrides);
                        appliedCount++;
                    }
                }

                // Elementos vacíos: siempre tonalidad transparente sin color;
                // si no están marcados para resaltar, también reciben Halftone para destacar los marcados.
                if (hasEmptyElements)
                {
                    var emptyFilter = BuildEmptyElementFilter(doc, catIdSet, request.Parameter);
                    if (emptyFilter != null)
                    {
                        string filterName = BuildUniqueFilterName(
                            $"{FilterPrefix}{request.Parameter.Name} - (Vacio)",
                            existingFilterNames);

                        var filterElem = ParameterFilterElement.Create(doc, filterName, validCats, emptyFilter);
                        existingFilterNames.Add(filterName);

                        var emptyOverrides = new OverrideGraphicSettings();
                        emptyOverrides.SetSurfaceTransparency(emptyTransparency);
                        if (!emptyChecked)
                        {
                            emptyOverrides.SetHalftone(true);
                        }

                        ApplyFilterToView(activeView, filterElem.Id, emptyOverrides);
                        appliedCount++;
                    }
                }
            }

            tx.Commit();
        }

        string modeLabel = request.Mode == SelectionFilterMode.ColorizeByValue
            ? "Colorear por valor"
            : "Resaltar selección (Entramado / Halftone)";

        return new SelectionFilterResult(
            true,
            appliedCount,
            purgedCount,
            $"Se aplicaron {appliedCount} filtro(s) en la vista '{activeView.Name}' ({modeLabel}).");
    }

    /// <summary>
    /// Elimina de manera limpia los filtros rápidos de la vista activa (o de todo el proyecto)
    /// y borra del documento las definiciones <see cref="ParameterFilterElement"/> correspondientes.
    /// </summary>
    public static SelectionFilterResult RemoveQuickFilters(
        Document doc,
        View? activeView,
        bool allViewsInDocument)
    {
        int removedFromViews = 0;
        int deletedFromDoc = 0;

        using (var tx = new Transaction(doc, "BIM Suite - Eliminar filtros por selección"))
        {
            tx.Start();
            (removedFromViews, deletedFromDoc) = RemoveQuickFiltersInternal(doc, activeView, allViewsInDocument);

            if (!allViewsInDocument &&
                activeView != null &&
                AutoEnabledTempViewIds.Remove(activeView.Id.Value) &&
                activeView.IsTemporaryViewPropertiesModeEnabled())
            {
                try
                {
                    activeView.DisableTemporaryViewMode(TemporaryViewMode.TemporaryViewProperties);
                }
                catch
                {
                    // No crítico si el usuario ya cerró o cambió el modo temporal
                }
            }

            tx.Commit();
        }

        if (removedFromViews == 0 && deletedFromDoc == 0)
        {
            return new SelectionFilterResult(true, 0, 0,
                "No se encontraron filtros rápidos creados por esta herramienta.");
        }

        string scopeText = allViewsInDocument
            ? "en todo el proyecto"
            : $"en la vista '{activeView?.Name ?? "activa"}'";

        return new SelectionFilterResult(
            true,
            removedFromViews,
            deletedFromDoc,
            $"Limpieza completada {scopeText}.\n" +
            $"• Filtros removidos de vista(s): {removedFromViews}\n" +
            $"• Definiciones eliminadas del modelo: {deletedFromDoc}");
    }

    // -------------------------------------------------------------------------
    // Helpers internos
    // -------------------------------------------------------------------------

    private static (int RemovedFromViews, int DeletedFromDoc) RemoveQuickFiltersInternal(
        Document doc,
        View? activeView,
        bool allViewsInDocument)
    {
        var quickFilters = new FilteredElementCollector(doc)
            .OfClass(typeof(ParameterFilterElement))
            .Cast<ParameterFilterElement>()
            .Where(f => f.Name.StartsWith(FilterPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (quickFilters.Count == 0)
            return (0, 0);

        var quickIds = quickFilters.Select(f => f.Id.Value).ToHashSet();
        int removedFromViews = 0;
        int deletedFromDoc = 0;

        if (allViewsInDocument)
        {
            var allViews = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .ToList();

            foreach (var v in allViews)
            {
                if (!v.AreGraphicsOverridesAllowed() && !v.IsTemplate) continue;
                try
                {
                    var applied = v.GetFilters().Where(id => quickIds.Contains(id.Value)).ToList();
                    foreach (var fid in applied)
                    {
                        v.RemoveFilter(fid);
                        removedFromViews++;
                    }
                }
                catch
                {
                    // La vista puede estar bloqueada por plantilla; doc.Delete se encarga abajo
                }
            }

            foreach (var qf in quickFilters)
            {
                try
                {
                    var deleted = doc.Delete(qf.Id);
                    if (deleted.Count > 0) deletedFromDoc++;
                }
                catch
                {
                    // Ignorar si algún filtro no puede borrarse
                }
            }

            AutoEnabledTempViewIds.Clear();
            return (removedFromViews, deletedFromDoc);
        }

        // Modo vista activa: remover de la vista activa y borrar del proyecto los que ya no se usen en ninguna otra vista
        if (activeView != null && activeView.AreGraphicsOverridesAllowed())
        {
            var inActiveView = activeView.GetFilters().Where(id => quickIds.Contains(id.Value)).ToList();
            foreach (var fid in inActiveView)
            {
                activeView.RemoveFilter(fid);
                removedFromViews++;
            }
        }

        var stillUsedInOtherViews = new HashSet<long>();
        long activeViewIdVal = activeView?.Id.Value ?? -1;

        var otherViews = new FilteredElementCollector(doc)
            .OfClass(typeof(View))
            .Cast<View>();

        foreach (var v in otherViews)
        {
            if (v.Id.Value == activeViewIdVal) continue;
            if (!v.AreGraphicsOverridesAllowed() && !v.IsTemplate) continue;
            try
            {
                foreach (var fid in v.GetFilters())
                {
                    if (quickIds.Contains(fid.Value))
                    {
                        stillUsedInOtherViews.Add(fid.Value);
                    }
                }
            }
            catch
            {
                // Ignorar vistas que no admitan GetFilters
            }
        }

        foreach (var qf in quickFilters)
        {
            if (stillUsedInOtherViews.Contains(qf.Id.Value)) continue;

            try
            {
                var deleted = doc.Delete(qf.Id);
                if (deleted.Count > 0) deletedFromDoc++;
            }
            catch
            {
                // Ignorar error puntual
            }
        }

        return (removedFromViews, deletedFromDoc);
    }

    private static void ApplyFilterToView(View view, ElementId filterId, OverrideGraphicSettings overrides)
    {
        if (!view.IsFilterApplied(filterId))
        {
            view.AddFilter(filterId);
        }
        view.SetFilterOverrides(filterId, overrides);
        view.SetFilterVisibility(filterId, true);
    }

    private static OverrideGraphicSettings BuildColorOverrides(Color fillColor, FillPatternElement? solidPattern)
    {
        var overrides = new OverrideGraphicSettings();
        var edgeColor = DarkenColor(fillColor, 0.58);

        overrides.SetProjectionLineColor(edgeColor);
        overrides.SetCutLineColor(edgeColor);

        if (solidPattern != null)
        {
            overrides.SetSurfaceForegroundPatternId(solidPattern.Id);
            overrides.SetSurfaceForegroundPatternColor(fillColor);
            overrides.SetSurfaceForegroundPatternVisible(true);

            overrides.SetCutForegroundPatternId(solidPattern.Id);
            overrides.SetCutForegroundPatternColor(fillColor);
            overrides.SetCutForegroundPatternVisible(true);
        }

        return overrides;
    }

    private static ElementFilter? BuildEqualsElementFilter(
        Document doc,
        ISet<ElementId> catIds,
        ParameterCandidate param,
        DistinctValueItem val)
    {
        FilterRule? rule = param.StorageType switch
        {
            StorageType.String => ParameterFilterRuleFactory.CreateEqualsRule(
                param.ParamId, val.StringValue ?? string.Empty),

            StorageType.Integer => ParameterFilterRuleFactory.CreateEqualsRule(
                param.ParamId, val.IntValue),

            StorageType.Double => ParameterFilterRuleFactory.CreateEqualsRule(
                param.ParamId, val.DoubleValue, Math.Max(1e-5, Math.Abs(val.DoubleValue) * 1e-5)),

            StorageType.ElementId => ParameterFilterRuleFactory.CreateEqualsRule(
                param.ParamId, val.ElementIdValue),

            _ => null
        };

        if (rule == null) return null;

        var filter = new ElementParameterFilter(rule);
        return ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, filter)
            ? filter
            : null;
    }

    private static ElementFilter? BuildCombinedEqualsFilter(
        Document doc,
        ISet<ElementId> catIds,
        ParameterCandidate param,
        IReadOnlyList<DistinctValueItem> values)
    {
        var parts = new List<ElementFilter>();
        foreach (var v in values)
        {
            var f = BuildEqualsElementFilter(doc, catIdSet(catIds), param, v);
            if (f != null) parts.Add(f);
        }

        if (parts.Count == 0) return null;
        if (parts.Count == 1) return parts[0];

        var combined = new LogicalOrFilter(parts);
        return ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, combined)
            ? combined
            : parts[0];

        static ISet<ElementId> catIdSet(ISet<ElementId> s) => s;
    }

    private static ElementFilter? BuildEmptyElementFilter(
        Document doc,
        ISet<ElementId> catIds,
        ParameterCandidate param)
    {
        var hasNoValueFilter = new ElementParameterFilter(
            ParameterFilterRuleFactory.CreateHasNoValueParameterRule(param.ParamId));

        if (param.StorageType == StorageType.String)
        {
            var emptyStrFilter = new ElementParameterFilter(
                ParameterFilterRuleFactory.CreateEqualsRule(param.ParamId, string.Empty));

            var combined = new LogicalOrFilter(hasNoValueFilter, emptyStrFilter);
            if (ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, combined))
                return combined;

            if (ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, emptyStrFilter))
                return emptyStrFilter;
        }
        else if (param.StorageType == StorageType.ElementId)
        {
            var invalidIdFilter = new ElementParameterFilter(
                ParameterFilterRuleFactory.CreateEqualsRule(param.ParamId, ElementId.InvalidElementId));

            var combined = new LogicalOrFilter(hasNoValueFilter, invalidIdFilter);
            if (ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, combined))
                return combined;
        }

        return ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, hasNoValueFilter)
            ? hasNoValueFilter
            : null;
    }

    private static ElementFilter? BuildHalftoneNonMatchingFilter(
        Document doc,
        ISet<ElementId> catIds,
        ParameterCandidate param,
        IReadOnlyList<DistinctValueItem> checkedNonEmpty,
        IReadOnlyList<DistinctValueItem> uncheckedNonEmpty)
    {
        // Intento 1 (dinámico e independiente de valores futuros): HasValue AND NotEquals(cada marcado)
        var andParts = new List<ElementFilter>
        {
            new ElementParameterFilter(ParameterFilterRuleFactory.CreateHasValueParameterRule(param.ParamId))
        };

        if (param.StorageType == StorageType.String)
        {
            andParts.Add(new ElementParameterFilter(
                ParameterFilterRuleFactory.CreateNotEqualsRule(param.ParamId, string.Empty)));
        }
        else if (param.StorageType == StorageType.ElementId)
        {
            andParts.Add(new ElementParameterFilter(
                ParameterFilterRuleFactory.CreateNotEqualsRule(param.ParamId, ElementId.InvalidElementId)));
        }

        foreach (var val in checkedNonEmpty)
        {
            FilterRule? notEq = param.StorageType switch
            {
                StorageType.String => ParameterFilterRuleFactory.CreateNotEqualsRule(
                    param.ParamId, val.StringValue ?? string.Empty),

                StorageType.Integer => ParameterFilterRuleFactory.CreateNotEqualsRule(
                    param.ParamId, val.IntValue),

                StorageType.Double => ParameterFilterRuleFactory.CreateNotEqualsRule(
                    param.ParamId, val.DoubleValue, Math.Max(1e-5, Math.Abs(val.DoubleValue) * 1e-5)),

                StorageType.ElementId => ParameterFilterRuleFactory.CreateNotEqualsRule(
                    param.ParamId, val.ElementIdValue),

                _ => null
            };

            if (notEq != null)
            {
                andParts.Add(new ElementParameterFilter(notEq));
            }
        }

        ElementFilter candidate = andParts.Count == 1 ? andParts[0] : new LogicalAndFilter(andParts);
        if (ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, catIds, candidate))
        {
            return candidate;
        }

        // Intento 2 (respaldo seguro): OR explícito de los valores desmarcados
        return BuildCombinedEqualsFilter(doc, catIds, param, uncheckedNonEmpty);
    }

    private static bool IsParameterFilterableForCategory(Document doc, ElementId categoryId, ElementId paramId)
    {
        try
        {
            var filterable = ParameterFilterUtilities.GetFilterableParametersInCommon(doc, new[] { categoryId });
            return filterable.Contains(paramId);
        }
        catch
        {
            return false;
        }
    }

    private static string BuildUniqueFilterName(string rawName, HashSet<string> existingNames)
    {
        string sanitized = SanitizeRevitName(rawName);
        if (sanitized.Length > 92)
        {
            sanitized = sanitized.Substring(0, 92).TrimEnd();
        }

        string candidate = sanitized;
        int counter = 2;
        while (existingNames.Contains(candidate) || !NamingUtils.IsValidName(candidate))
        {
            string suffix = $" ({counter++})";
            int maxBase = Math.Max(1, 96 - suffix.Length);
            string basePart = sanitized.Length > maxBase ? sanitized.Substring(0, maxBase).TrimEnd() : sanitized;
            candidate = $"{basePart}{suffix}";
        }

        return candidate;
    }

    private static string SanitizeRevitName(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return $"{FilterPrefix}Filtro";

        // Caracteres prohibidos por Autodesk Revit en Element.Name: \ : { } [ ] | ; < > ? ` ~
        const string forbidden = "\\:{}[]|;<>?`~";
        var sb = new StringBuilder(input.Length);

        foreach (char ch in input)
        {
            if (char.IsControl(ch) || forbidden.IndexOf(ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        string cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) ? $"{FilterPrefix}Filtro" : cleaned;
    }

    private static Color DarkenColor(Color c, double factor)
    {
        byte r = (byte)Math.Clamp((int)Math.Round(c.Red * factor), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(c.Green * factor), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(c.Blue * factor), 0, 255);
        return new Color(r, g, b);
    }

    private static (byte R, byte G, byte B) HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = v - c;

        double r1, g1, b1;
        if (h < 60) { r1 = c; g1 = x; b1 = 0; }
        else if (h < 120) { r1 = x; g1 = c; b1 = 0; }
        else if (h < 180) { r1 = 0; g1 = c; b1 = x; }
        else if (h < 240) { r1 = 0; g1 = x; b1 = c; }
        else if (h < 300) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }

        return (
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255)
        );
    }
}

using Autodesk.Revit.DB;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Motor de consulta para "Seleccionar por parámetro":
/// descubre categorías por ámbito (vista activa, todo el proyecto o selección actual),
/// parámetros de ejemplar y de tipo, y valores únicos con sus ElementId exactos.
/// </summary>
public static class SelectByParameterHandler
{
    public static bool IsActiveViewScopeSupported(View? view)
    {
        if (view == null) return false;
        if (view is ViewSchedule) return false;
        if (view.ViewType == ViewType.DrawingSheet) return false;
        if (view.ViewType == ViewType.ProjectBrowser || view.ViewType == ViewType.SystemBrowser) return false;
        return true;
    }

    public static List<ScopeCategoryCandidate> DiscoverCategoriesInScope(
        Document doc,
        View? activeView,
        SelectionScope scope,
        IReadOnlyCollection<ElementId> initialSelectedIds,
        HashSet<long>? preservedCheckedCategoryIds = null)
    {
        var selectedCatIds = new HashSet<long>();
        foreach (var id in initialSelectedIds)
        {
            var elem = doc.GetElement(id);
            if (elem != null && IsSelectableModelOrAnnotationElement(elem))
            {
                selectedCatIds.Add(elem.Category!.Id.Value);
            }
        }

        var countsByCat = new Dictionary<long, (Category Cat, int Count)>();

        foreach (var elem in EnumerateElementsInScope(doc, activeView, scope, initialSelectedIds, categoryIds: null))
        {
            if (!IsSelectableModelOrAnnotationElement(elem)) continue;

            var cat = elem.Category!;
            long catVal = cat.Id.Value;

            if (countsByCat.TryGetValue(catVal, out var existing))
            {
                countsByCat[catVal] = (existing.Cat, existing.Count + 1);
            }
            else
            {
                countsByCat[catVal] = (cat, 1);
            }
        }

        var list = new List<ScopeCategoryCandidate>();
        foreach (var kvp in countsByCat)
        {
            bool isFromSelection = selectedCatIds.Contains(kvp.Key);
            bool isChecked = preservedCheckedCategoryIds != null
                ? preservedCheckedCategoryIds.Contains(kvp.Key)
                : isFromSelection;

            list.Add(new ScopeCategoryCandidate
            {
                CategoryId = kvp.Value.Cat.Id,
                Name = kvp.Value.Cat.Name,
                ElementCount = kvp.Value.Count,
                IsFromSelection = isFromSelection,
                IsChecked = isChecked
            });
        }

        if (preservedCheckedCategoryIds == null && selectedCatIds.Count == 0 && list.Count == 1)
        {
            list[0].IsChecked = true;
        }

        return list
            .OrderByDescending(c => c.IsFromSelection)
            .ThenByDescending(c => c.IsChecked)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static List<ParameterCandidate> DiscoverParametersForCategories(
        Document doc,
        View? activeView,
        SelectionScope scope,
        IReadOnlyList<ElementId> categoryIds,
        IReadOnlyCollection<ElementId> initialSelectedIds)
    {
        if (categoryIds == null || categoryIds.Count == 0)
            return new List<ParameterCandidate>();

        var catIdSet = categoryIds.Select(c => c.Value).ToHashSet();
        var typeCache = new Dictionary<long, ElementType?>();
        var candidatesByParamId = new Dictionary<long, ParameterCandidate>();
        var elementIdsPerParam = new Dictionary<long, HashSet<long>>();

        var seenCatTypePairs = new HashSet<(long CatId, long TypeId)>();
        var noTypeSampleCounts = new Dictionary<long, int>();

        // Priorizar elementos de la selección inicial para muestras de valor representativas
        foreach (var id in initialSelectedIds)
        {
            var selElem = doc.GetElement(id);
            if (selElem == null || !IsSelectableModelOrAnnotationElement(selElem)) continue;
            long catVal = selElem.Category!.Id.Value;
            if (!catIdSet.Contains(catVal)) continue;

            var typeId = selElem.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                seenCatTypePairs.Add((catVal, typeId.Value));
            }

            ParameterValueHelper.CollectParametersFromElement(
                doc, selElem, catVal, allowedParamIds: null, typeCache, candidatesByParamId, elementIdsPerParam);
        }

        foreach (var elem in EnumerateElementsInScope(doc, activeView, scope, initialSelectedIds, categoryIds))
        {
            if (!IsSelectableModelOrAnnotationElement(elem)) continue;
            long catVal = elem.Category!.Id.Value;

            var typeId = elem.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                if (!seenCatTypePairs.Add((catVal, typeId.Value)))
                    continue;
            }
            else
            {
                noTypeSampleCounts.TryGetValue(catVal, out int cnt);
                if (cnt >= 15) continue;
                noTypeSampleCounts[catVal] = cnt + 1;
            }

            ParameterValueHelper.CollectParametersFromElement(
                doc, elem, catVal, allowedParamIds: null, typeCache, candidatesByParamId, elementIdsPerParam);
        }

        var rawList = new List<ParameterCandidate>();
        foreach (var kvp in candidatesByParamId)
        {
            var c = kvp.Value;
            c.SelectedElementsWithParamCount = c.SupportedSelectedCategoryIds.Count;
            c.TotalSelectedElementsCount = categoryIds.Count;
            rawList.Add(c);
        }

        var deduplicated = ParameterValueHelper.DeduplicateBuiltInSynonyms(rawList);

        return deduplicated
            .OrderByDescending(c => c.SupportedSelectedCategoryIds.Count)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.IsTypeParameter)
            .ToList();
    }

    public static List<SelectableValueBucket> DiscoverDistinctValuesForSelection(
        Document doc,
        View? activeView,
        SelectionScope scope,
        IReadOnlyList<ElementId> categoryIds,
        IReadOnlyCollection<ElementId> initialSelectedIds,
        ParameterCandidate parameter)
    {
        if (parameter == null || categoryIds == null || categoryIds.Count == 0)
            return new List<SelectableValueBucket>();

        var typeCache = new Dictionary<long, ElementType?>();
        InternalDefinition? projectDef = ParameterValueHelper.GetProjectParameterDefinition(doc, parameter.ParamId);

        var selectedKeys = new HashSet<string>(StringComparer.Ordinal);
        bool emptyInSelection = false;
        var catIdSet = categoryIds.Select(c => c.Value).ToHashSet();

        foreach (var id in initialSelectedIds)
        {
            var selElem = doc.GetElement(id);
            if (selElem == null || !IsSelectableModelOrAnnotationElement(selElem)) continue;
            if (!catIdSet.Contains(selElem.Category!.Id.Value)) continue;

            var selParam = ParameterValueHelper.GetElementParameter(doc, selElem, parameter, projectDef, typeCache);
            if (ParameterValueHelper.TryExtractKeyAndValue(doc, selParam, parameter.StorageType, out var selVal))
            {
                selectedKeys.Add(selVal.Key);
            }
            else
            {
                emptyInSelection = true;
            }
        }

        var bucketsByKey = new Dictionary<string, SelectableValueBucket>(StringComparer.Ordinal);
        var emptyIds = new List<ElementId>();

        foreach (var elem in EnumerateElementsInScope(doc, activeView, scope, initialSelectedIds, categoryIds))
        {
            if (!IsSelectableModelOrAnnotationElement(elem)) continue;

            var p = ParameterValueHelper.GetElementParameter(doc, elem, parameter, projectDef, typeCache);
            if (ParameterValueHelper.TryExtractKeyAndValue(doc, p, parameter.StorageType, out var extracted))
            {
                if (bucketsByKey.TryGetValue(extracted.Key, out var bucket))
                {
                    bucket.Value.ElementCount++;
                    bucket.MatchingElementIds.Add(elem.Id);
                }
                else
                {
                    extracted.ElementCount = 1;
                    extracted.IsInInitialSelection = selectedKeys.Contains(extracted.Key);
                    bucketsByKey[extracted.Key] = new SelectableValueBucket
                    {
                        Value = extracted,
                        MatchingElementIds = new List<ElementId> { elem.Id },
                        IsChecked = false
                    };
                }
            }
            else
            {
                emptyIds.Add(elem.Id);
            }
        }

        var sortedItems = ParameterValueHelper.SortDistinctValues(
            bucketsByKey.Values.Select(b => b.Value),
            parameter.StorageType);

        var result = sortedItems
            .Select(v => bucketsByKey[v.Key])
            .ToList();

        if (emptyIds.Count > 0)
        {
            result.Add(new SelectableValueBucket
            {
                Value = new DistinctValueItem
                {
                    Key = "__EMPTY__",
                    DisplayText = "(Valor vacío / Sin asignar)",
                    IsEmpty = true,
                    IsInInitialSelection = emptyInSelection,
                    ElementCount = emptyIds.Count,
                    StorageType = parameter.StorageType
                },
                MatchingElementIds = emptyIds,
                IsChecked = false
            });
        }

        if (result.Count == 1)
        {
            result[0].IsChecked = true;
        }

        return result;
    }

    public static List<ElementId> ComputeFinalSelection(
        SelectionCombineMode combineMode,
        IReadOnlyCollection<ElementId> initialSelectedIds,
        IReadOnlyCollection<ElementId> matchedIds)
    {
        switch (combineMode)
        {
            case SelectionCombineMode.Add:
            {
                var seen = new HashSet<long>();
                var combined = new List<ElementId>();
                foreach (var id in initialSelectedIds)
                {
                    if (seen.Add(id.Value)) combined.Add(id);
                }
                foreach (var id in matchedIds)
                {
                    if (seen.Add(id.Value)) combined.Add(id);
                }
                return combined;
            }

            case SelectionCombineMode.Subtract:
            {
                var toRemove = matchedIds.Select(id => id.Value).ToHashSet();
                var seen = new HashSet<long>();
                var remaining = new List<ElementId>();
                foreach (var id in initialSelectedIds)
                {
                    if (!toRemove.Contains(id.Value) && seen.Add(id.Value))
                    {
                        remaining.Add(id);
                    }
                }
                return remaining;
            }

            case SelectionCombineMode.Replace:
            default:
            {
                var seen = new HashSet<long>();
                var unique = new List<ElementId>();
                foreach (var id in matchedIds)
                {
                    if (seen.Add(id.Value)) unique.Add(id);
                }
                return unique;
            }
        }
    }

    private static IEnumerable<Element> EnumerateElementsInScope(
        Document doc,
        View? activeView,
        SelectionScope scope,
        IReadOnlyCollection<ElementId> initialSelectedIds,
        IReadOnlyList<ElementId>? categoryIds)
    {
        if (scope == SelectionScope.CurrentSelection)
        {
            var catSet = categoryIds?.Select(c => c.Value).ToHashSet();
            foreach (var id in initialSelectedIds)
            {
                var elem = doc.GetElement(id);
                if (elem == null || !elem.IsValidObject) continue;
                if (catSet != null && (elem.Category == null || !catSet.Contains(elem.Category.Id.Value)))
                    continue;
                yield return elem;
            }
            yield break;
        }

        FilteredElementCollector collector;
        if (scope == SelectionScope.ActiveView && IsActiveViewScopeSupported(activeView))
        {
            collector = new FilteredElementCollector(doc, activeView!.Id);
        }
        else
        {
            collector = new FilteredElementCollector(doc);
        }

        collector = collector.WhereElementIsNotElementType();

        if (categoryIds != null && categoryIds.Count > 0)
        {
            collector = collector.WherePasses(new ElementMulticategoryFilter(categoryIds.ToList()));
        }

        foreach (var elem in collector)
        {
            yield return elem;
        }
    }

    private static bool IsSelectableModelOrAnnotationElement(Element elem)
    {
        try
        {
            if (elem == null || !elem.IsValidObject || elem is View) return false;
            var cat = elem.Category;
            if (cat == null) return false;
            return cat.CategoryType != CategoryType.Internal;
        }
        catch
        {
            return false;
        }
    }
}

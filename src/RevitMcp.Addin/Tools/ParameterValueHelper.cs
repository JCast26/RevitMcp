using System.Globalization;
using Autodesk.Revit.DB;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Utilidades compartidas para inspección de parámetros de ejemplar y tipo,
/// extracción tipificada de valores y ordenamiento de valores únicos en Revit.
/// </summary>
internal static class ParameterValueHelper
{
    internal static readonly BuiltInParameter[] ExtraCommonBuiltInParams =
    {
        BuiltInParameter.ALL_MODEL_TYPE_NAME,
        BuiltInParameter.ALL_MODEL_FAMILY_NAME,
        BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
        BuiltInParameter.ELEM_TYPE_PARAM,
        BuiltInParameter.SYMBOL_NAME_PARAM,
        BuiltInParameter.SYMBOL_FAMILY_NAME_PARAM
    };

    internal static ElementType? GetCachedElementType(
        Document doc,
        Element elem,
        Dictionary<long, ElementType?> typeCache)
    {
        var typeId = elem.GetTypeId();
        if (typeId == null || typeId == ElementId.InvalidElementId)
            return null;

        if (!typeCache.TryGetValue(typeId.Value, out var elemType))
        {
            elemType = doc.GetElement(typeId) as ElementType;
            typeCache[typeId.Value] = elemType;
        }
        return elemType;
    }

    internal static InternalDefinition? GetProjectParameterDefinition(Document doc, ElementId paramId)
    {
        if (paramId.Value < 0) return null;
        return (doc.GetElement(paramId) as ParameterElement)?.GetDefinition();
    }

    internal static void CollectParametersFromElement(
        Document doc,
        Element elem,
        long catIdVal,
        HashSet<long>? allowedParamIds,
        Dictionary<long, ElementType?> typeCache,
        Dictionary<long, ParameterCandidate> candidatesByParamId,
        Dictionary<long, HashSet<long>> elementIdsPerParam)
    {
        var elemType = GetCachedElementType(doc, elem, typeCache);

        foreach (Parameter p in elem.Parameters)
        {
            TryRegisterParameter(p, isTypeParam: false, elem, catIdVal, allowedParamIds,
                candidatesByParamId, elementIdsPerParam);
        }

        if (elemType != null)
        {
            foreach (Parameter p in elemType.Parameters)
            {
                TryRegisterParameter(p, isTypeParam: true, elem, catIdVal, allowedParamIds,
                    candidatesByParamId, elementIdsPerParam);
            }
        }

        foreach (var bip in ExtraCommonBuiltInParams)
        {
            long bipVal = (long)bip;
            if (allowedParamIds != null && !allowedParamIds.Contains(bipVal)) continue;

            var instP = elem.get_Parameter(bip);
            if (instP != null)
            {
                TryRegisterParameter(instP, isTypeParam: false, elem, catIdVal, allowedParamIds,
                    candidatesByParamId, elementIdsPerParam);
            }
            else if (elemType != null)
            {
                var typeP = elemType.get_Parameter(bip);
                if (typeP != null)
                {
                    TryRegisterParameter(typeP, isTypeParam: true, elem, catIdVal, allowedParamIds,
                        candidatesByParamId, elementIdsPerParam);
                }
            }
        }
    }

    internal static void TryRegisterParameter(
        Parameter p,
        bool isTypeParam,
        Element elem,
        long catIdVal,
        HashSet<long>? allowedParamIds,
        Dictionary<long, ParameterCandidate> candidatesByParamId,
        Dictionary<long, HashSet<long>> elementIdsPerParam)
    {
        try
        {
            if (p?.Definition == null) return;
            if (p.StorageType == StorageType.None) return;

            long pidVal = p.Id.Value;
            if (allowedParamIds != null && !allowedParamIds.Contains(pidVal)) return;

            if (!candidatesByParamId.TryGetValue(pidVal, out var candidate))
            {
                candidate = new ParameterCandidate
                {
                    ParamId = p.Id,
                    Name = p.Definition.Name,
                    StorageType = p.StorageType,
                    IsTypeParameter = isTypeParam,
                    IsBuiltIn = pidVal < 0,
                    SharedGuid = p.IsShared ? p.GUID : null
                };
                candidatesByParamId[pidVal] = candidate;
                elementIdsPerParam[pidVal] = new HashSet<long>();
            }

            elementIdsPerParam[pidVal].Add(elem.Id.Value);
            candidate.SupportedSelectedCategoryIds.Add(catIdVal);

            if (string.IsNullOrEmpty(candidate.SampleValue))
            {
                string? sample = FormatSampleValue(elem.Document, p);
                if (!string.IsNullOrEmpty(sample))
                {
                    candidate.SampleValue = sample;
                }
            }
        }
        catch
        {
            // Ignorar parámetros corruptos o inaccesibles en elementos especiales
        }
    }

    internal static List<ParameterCandidate> DeduplicateBuiltInSynonyms(List<ParameterCandidate> rawList)
    {
        var result = new List<ParameterCandidate>();
        var byKey = new Dictionary<string, ParameterCandidate>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in rawList)
        {
            string key = $"{item.Name}|{item.IsTypeParameter}|{item.IsBuiltIn}";
            if (!byKey.TryGetValue(key, out var existing))
            {
                byKey[key] = item;
                result.Add(item);
                continue;
            }

            // Fusionar conteos y categorías cuando son sinónimos
            bool itemPreferred = item.ParamId.Value == (long)BuiltInParameter.ALL_MODEL_TYPE_NAME ||
                                 item.ParamId.Value == (long)BuiltInParameter.ALL_MODEL_FAMILY_NAME ||
                                 item.ParamId.Value == (long)BuiltInParameter.ELEM_TYPE_PARAM;

            bool existingPreferred = existing.ParamId.Value == (long)BuiltInParameter.ALL_MODEL_TYPE_NAME ||
                                     existing.ParamId.Value == (long)BuiltInParameter.ALL_MODEL_FAMILY_NAME ||
                                     existing.ParamId.Value == (long)BuiltInParameter.ELEM_TYPE_PARAM;

            if (itemPreferred && !existingPreferred)
            {
                foreach (var cid in existing.SupportedSelectedCategoryIds)
                    item.SupportedSelectedCategoryIds.Add(cid);
                result.Remove(existing);
                result.Add(item);
                byKey[key] = item;
            }
            else
            {
                foreach (var cid in item.SupportedSelectedCategoryIds)
                    existing.SupportedSelectedCategoryIds.Add(cid);
            }
        }

        return result;
    }

    internal static Parameter? GetElementParameter(
        Document doc,
        Element elem,
        ParameterCandidate paramInfo,
        InternalDefinition? projectDef,
        Dictionary<long, ElementType?> typeCache)
    {
        var elemType = GetCachedElementType(doc, elem, typeCache);

        if (paramInfo.ParamId.Value < 0)
        {
            var bip = (BuiltInParameter)paramInfo.ParamId.Value;
            return elem.get_Parameter(bip) ?? elemType?.get_Parameter(bip);
        }

        if (paramInfo.SharedGuid.HasValue)
        {
            return elem.get_Parameter(paramInfo.SharedGuid.Value)
                   ?? elemType?.get_Parameter(paramInfo.SharedGuid.Value);
        }

        if (projectDef != null)
        {
            var direct = elem.get_Parameter(projectDef) ?? elemType?.get_Parameter(projectDef);
            if (direct != null) return direct;
        }

        foreach (Parameter p in elem.Parameters)
        {
            if (p.Id == paramInfo.ParamId) return p;
        }

        if (elemType != null)
        {
            foreach (Parameter p in elemType.Parameters)
            {
                if (p.Id == paramInfo.ParamId) return p;
            }
        }

        // Respaldo para parámetros propios de familia con mismo nombre en distintas familias
        if (projectDef == null)
        {
            return paramInfo.IsTypeParameter
                ? elemType?.LookupParameter(paramInfo.Name)
                : elem.LookupParameter(paramInfo.Name);
        }

        return null;
    }

    internal static bool TryExtractKeyAndValue(
        Document doc,
        Parameter? p,
        StorageType expectedType,
        out DistinctValueItem item)
    {
        item = null!;
        try
        {
            if (p == null || !p.HasValue) return false;

            var st = p.StorageType != StorageType.None ? p.StorageType : expectedType;

            switch (st)
            {
                case StorageType.String:
                {
                    string raw = p.AsString() ?? string.Empty;
                    if (string.IsNullOrEmpty(raw)) return false;

                    item = new DistinctValueItem
                    {
                        Key = $"S:{raw}",
                        DisplayText = raw,
                        StorageType = StorageType.String,
                        StringValue = raw
                    };
                    return true;
                }

                case StorageType.Integer:
                {
                    int val = p.AsInteger();
                    string? vs = p.AsValueString();
                    string disp = !string.IsNullOrWhiteSpace(vs) ? vs : val.ToString(CultureInfo.CurrentCulture);

                    item = new DistinctValueItem
                    {
                        Key = $"I:{val.ToString(CultureInfo.InvariantCulture)}",
                        DisplayText = disp,
                        StorageType = StorageType.Integer,
                        IntValue = val
                    };
                    return true;
                }

                case StorageType.Double:
                {
                    double val = p.AsDouble();
                    double rounded = Math.Round(val, 5);
                    string? vs = p.AsValueString();
                    string disp = !string.IsNullOrWhiteSpace(vs)
                        ? vs
                        : val.ToString("0.####", CultureInfo.CurrentCulture);

                    item = new DistinctValueItem
                    {
                        Key = $"D:{rounded.ToString("R", CultureInfo.InvariantCulture)}",
                        DisplayText = disp,
                        StorageType = StorageType.Double,
                        DoubleValue = val
                    };
                    return true;
                }

                case StorageType.ElementId:
                {
                    var idVal = p.AsElementId();
                    if (idVal == null || idVal == ElementId.InvalidElementId) return false;

                    string? vs = p.AsValueString();
                    string? elemName = doc.GetElement(idVal)?.Name;
                    string disp = !string.IsNullOrWhiteSpace(vs)
                        ? vs
                        : (!string.IsNullOrWhiteSpace(elemName) ? elemName : $"ID {idVal.Value}");

                    item = new DistinctValueItem
                    {
                        Key = $"E:{idVal.Value.ToString(CultureInfo.InvariantCulture)}",
                        DisplayText = disp,
                        StorageType = StorageType.ElementId,
                        ElementIdValue = idVal
                    };
                    return true;
                }

                default:
                    return false;
            }
        }
        catch
        {
            item = null!;
            return false;
        }
    }

    internal static string? FormatSampleValue(Document doc, Parameter? p)
    {
        try
        {
            if (p == null || !p.HasValue) return null;

            return p.StorageType switch
            {
                StorageType.String => string.IsNullOrEmpty(p.AsString()) ? null : p.AsString(),
                StorageType.Integer => !string.IsNullOrWhiteSpace(p.AsValueString())
                    ? p.AsValueString()
                    : p.AsInteger().ToString(CultureInfo.CurrentCulture),
                StorageType.Double => !string.IsNullOrWhiteSpace(p.AsValueString())
                    ? p.AsValueString()
                    : p.AsDouble().ToString("0.###", CultureInfo.CurrentCulture),
                StorageType.ElementId => p.AsElementId() is ElementId eid && eid != ElementId.InvalidElementId
                    ? (!string.IsNullOrWhiteSpace(p.AsValueString()) ? p.AsValueString() : doc.GetElement(eid)?.Name)
                    : null,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    internal static List<DistinctValueItem> SortDistinctValues(IEnumerable<DistinctValueItem> items, StorageType storageType)
    {
        return storageType switch
        {
            StorageType.Integer => items.OrderBy(i => i.IntValue).ThenBy(i => i.DisplayText).ToList(),
            StorageType.Double => items.OrderBy(i => i.DoubleValue).ThenBy(i => i.DisplayText).ToList(),
            _ => items.OrderBy(i => i.DisplayText, StringComparer.CurrentCultureIgnoreCase).ToList()
        };
    }
}

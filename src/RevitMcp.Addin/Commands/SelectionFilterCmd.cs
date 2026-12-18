using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using RevitMcp.Addin.Tools;
using RevitMcp.Addin.UI;

namespace RevitMcp.Addin.Commands;

/// <summary>
/// Filtro de selección interactiva para aceptar únicamente elementos con categoría filtrable en vistas.
/// </summary>
public sealed class FilterableElementSelectionFilter : ISelectionFilter
{
    private readonly HashSet<long> _filterableCategoryIds;

    public FilterableElementSelectionFilter()
    {
        _filterableCategoryIds = ParameterFilterUtilities.GetAllFilterableCategories()
            .Select(id => id.Value)
            .ToHashSet();
    }

    public bool AllowElement(Element elem)
    {
        return elem?.Category != null && _filterableCategoryIds.Contains(elem.Category.Id.Value);
    }

    public bool AllowReference(Reference reference, XYZ position) => false;
}

/// <summary>
/// Comando de la cinta de opciones (BIM Suite > Visualización > Filtro por selección).
/// Permite crear filtros rápidos por parámetro y categorías desde elementos seleccionados,
/// con modos de color por valor o entramado (Halftone) y limpieza completa de filtros y definiciones.
/// </summary>
[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public class SelectionFilterCmd : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiApp = commandData.Application;
        var uidoc = uiApp.ActiveUIDocument;
        if (uidoc == null)
        {
            TaskDialog.Show("BIM Suite - Filtro por selección", "No hay ningún documento activo en Revit.");
            return Result.Cancelled;
        }

        var doc = uidoc.Document;
        var activeView = uidoc.ActiveView;

        var supportInfo = SelectionFilterHandler.GetViewFilterSupportInfo(doc, activeView);
        if (!supportInfo.CanOverrideGraphics)
        {
            var docCounts = SelectionFilterHandler.GetQuickFilterCounts(doc, null);
            if (docCounts.TotalDocCount > 0)
            {
                var td = new TaskDialog("BIM Suite - Filtro por selección")
                {
                    MainInstruction = "Vista no compatible con filtros gráficos",
                    MainContent = $"{supportInfo.BlockingReason}\n\n" +
                                  $"Sin embargo, existen {docCounts.TotalDocCount} filtro(s) rápido(s) creados en el proyecto. " +
                                  "¿Deseas eliminarlos de manera limpia?",
                    MainIcon = TaskDialogIcon.TaskDialogIconWarning,
                    CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
                    DefaultButton = TaskDialogResult.No
                };

                if (td.Show() == TaskDialogResult.Yes)
                {
                    var cleanResp = SelectionFilterHandler.RemoveQuickFilters(doc, null, allViewsInDocument: true);
                    TaskDialog.Show("BIM Suite - Filtro por selección", cleanResp.Message);
                    return Result.Succeeded;
                }
            }
            else
            {
                TaskDialog.Show("BIM Suite - Filtro por selección",
                    supportInfo.BlockingReason ?? "La vista activa no admite filtros de modificación gráfica.");
            }
            return Result.Cancelled;
        }

        // Capturar selección inicial si ya existe en Revit
        var filterableCats = ParameterFilterUtilities.GetAllFilterableCategories()
            .Select(id => id.Value)
            .ToHashSet();

        var selectedElements = uidoc.Selection.GetElementIds()
            .Select(id => doc.GetElement(id))
            .Where(e => e != null && e.Category != null && filterableCats.Contains(e.Category.Id.Value))
            .ToList();

        var uiState = new SelectionFilterUiState();

        while (true)
        {
            var window = new SelectionFilterWindow(uidoc, selectedElements, uiState);
            new WindowInteropHelper(window).Owner = uiApp.MainWindowHandle;

            bool? dialogResult = window.ShowDialog();

            if (window.Action == SelectionFilterWindowAction.PickElements)
            {
                try
                {
                    var refs = uidoc.Selection.PickObjects(
                        ObjectType.Element,
                        new FilterableElementSelectionFilter(),
                        "Seleccione uno o varios elementos de referencia y pulse Finalizar en la barra superior.");

                    if (refs != null && refs.Count > 0)
                    {
                        var picked = refs
                            .Select(r => doc.GetElement(r.ElementId))
                            .Where(e => e != null && e.Category != null && filterableCats.Contains(e.Category.Id.Value))
                            .GroupBy(e => e.Id.Value)
                            .Select(g => g.First())
                            .ToList();

                        if (picked.Count > 0)
                        {
                            selectedElements = picked;
                            uiState.CheckedCategoryIds = null;
                            uiState.ValueCheckOverrides = null;
                        }
                    }
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    // El usuario canceló con ESC; conservar la selección previa
                }
                continue;
            }

            if (window.Action == SelectionFilterWindowAction.RemoveFilters)
            {
                var counts = SelectionFilterHandler.GetQuickFilterCounts(doc, activeView);
                bool allViews = false;

                if (counts.OtherViewsCount > 0 && counts.ActiveViewCount > 0)
                {
                    var scopeDialog = new TaskDialog("BIM Suite - Eliminar filtros")
                    {
                        MainInstruction = "Existen filtros rápidos en más de una vista",
                        MainContent = $"Hay {counts.ActiveViewCount} filtro(s) en la vista actual ('{activeView.Name}') " +
                                      $"y filtros activos en otras {counts.OtherViewsCount} vista(s) del proyecto.",
                        MainIcon = TaskDialogIcon.TaskDialogIconInformation,
                        CommonButtons = TaskDialogCommonButtons.Cancel
                    };
                    scopeDialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                        $"Eliminar solo de la vista actual ('{activeView.Name}')",
                        "Quita los filtros de esta vista y borra del proyecto los que ya no se usen en otras vistas.");
                    scopeDialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2,
                        $"Eliminar de todo el proyecto ({counts.TotalDocCount} definiciones)",
                        "Quita todos los filtros rápidos de todas las vistas y borra todas sus definiciones del modelo.");

                    var choice = scopeDialog.Show();
                    if (choice == TaskDialogResult.CommandLink1)
                    {
                        allViews = false;
                    }
                    else if (choice == TaskDialogResult.CommandLink2)
                    {
                        allViews = true;
                    }
                    else
                    {
                        continue;
                    }
                }
                else if (counts.ActiveViewCount == 0 && counts.TotalDocCount > 0)
                {
                    allViews = true;
                }

                try
                {
                    var cleanResp = SelectionFilterHandler.RemoveQuickFilters(doc, activeView, allViews);
                    TaskDialog.Show("BIM Suite - Filtro por selección", cleanResp.Message);
                    return Result.Succeeded;
                }
                catch (Exception ex)
                {
                    TaskDialog.Show("BIM Suite - Error al eliminar filtros",
                        $"No se pudieron eliminar los filtros:\n{ex.Message}");
                    continue;
                }
            }

            if (dialogResult == true &&
                window.Action == SelectionFilterWindowAction.ApplyFilters &&
                window.BuiltRequest != null)
            {
                var request = window.BuiltRequest;
                var currentSupport = SelectionFilterHandler.GetViewFilterSupportInfo(doc, activeView);

                if (currentSupport.ControlledByTemplate)
                {
                    if (currentSupport.CanEnableTempViewProps)
                    {
                        var templateDialog = new TaskDialog("BIM Suite - Plantilla de vista activa")
                        {
                            MainInstruction = $"La plantilla '{currentSupport.TemplateName}' controla los filtros de esta vista",
                            MainContent = "Revit no permite añadir o modificar filtros mientras la plantilla controle 'Modificaciones de V/G (Filtros)'.\n\n" +
                                          "¿Deseas activar 'Propiedades de Vista Temporales' en esta vista para aplicar los filtros sin modificar la plantilla?",
                            MainIcon = TaskDialogIcon.TaskDialogIconWarning,
                            CommonButtons = TaskDialogCommonButtons.Cancel
                        };
                        templateDialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                            "Activar Propiedades de Vista Temporales y aplicar filtros",
                            $"Aplica los filtros temporalmente sobre '{activeView.Name}' sin alterar la plantilla '{currentSupport.TemplateName}'.");
                        templateDialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2,
                            "Volver a la ventana de configuración",
                            "Cancela la aplicación para revisar la vista o cambiar de vista.");

                        var res = templateDialog.Show();
                        if (res == TaskDialogResult.CommandLink1)
                        {
                            request.EnableTemporaryViewProperties = true;
                        }
                        else
                        {
                            continue;
                        }
                    }
                    else
                    {
                        TaskDialog.Show("BIM Suite - Plantilla de vista activa",
                            $"La plantilla '{currentSupport.TemplateName}' bloquea los filtros V/G y esta vista no permite activar Propiedades de Vista Temporales.\n\n" +
                            "Desactiva el control de 'Modificaciones de V/G (Filtros)' en la plantilla o cambia a otra vista.");
                        continue;
                    }
                }

                try
                {
                    var applyResp = SelectionFilterHandler.ApplyFilters(doc, activeView, request);
                    if (!applyResp.Success)
                    {
                        TaskDialog.Show("BIM Suite - Filtro por selección", applyResp.Message);
                        continue;
                    }

                    return Result.Succeeded;
                }
                catch (Exception ex)
                {
                    TaskDialog.Show("BIM Suite - Error al aplicar filtros",
                        $"No se pudieron aplicar los filtros:\n{ex.Message}");
                    continue;
                }
            }

            return Result.Cancelled;
        }
    }
}

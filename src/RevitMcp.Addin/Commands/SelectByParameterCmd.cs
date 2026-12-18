using System.Windows;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitMcp.Addin.UI;

namespace RevitMcp.Addin.Commands;

/// <summary>
/// Comando de la cinta de opciones (BIM Suite > Visualización > Seleccionar por parámetro).
/// Abre una ventana no modal (Modeless) sincronizada en vivo con la selección de Revit
/// usando un único ExternalEvent y suscripciones de sesión seguras en el contexto de la API.
/// </summary>
[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public class SelectByParameterCmd : IExternalCommand
{
    private static SelectByParameterWindow? _activeWindow;
    private static SelectByParameterExternalHandler? _externalHandler;
    private static ExternalEvent? _externalEvent;
    private static bool _eventsSubscribed;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiApp = commandData.Application;
        var uidoc = uiApp.ActiveUIDocument;
        if (uidoc == null)
        {
            TaskDialog.Show("BIM Suite - Seleccionar por parámetro", "No hay ningún documento activo en Revit.");
            return Result.Cancelled;
        }

        // Crear ExternalEvent y suscribir eventos una única vez dentro de un contexto válido de la API de Revit
        if (_externalHandler == null || _externalEvent == null)
        {
            _externalHandler = new SelectByParameterExternalHandler();
            _externalEvent = ExternalEvent.Create(_externalHandler);
        }

        if (!_eventsSubscribed)
        {
            uiApp.SelectionChanged += OnRevitSelectionChanged;
            uiApp.ViewActivated += OnRevitViewActivated;
            _eventsSubscribed = true;
        }

        if (_activeWindow != null && _activeWindow.IsLoaded && !_activeWindow.IsClosed)
        {
            if (_activeWindow.WindowState == WindowState.Minimized)
            {
                _activeWindow.WindowState = WindowState.Normal;
            }
            _activeWindow.Activate();
            return Result.Succeeded;
        }

        var window = new SelectByParameterWindow(uidoc, _externalHandler, _externalEvent);
        new WindowInteropHelper(window).Owner = uiApp.MainWindowHandle;

        window.Closed += (_, _) =>
        {
            if (_externalHandler != null && ReferenceEquals(_externalHandler.TargetWindow, window))
            {
                _externalHandler.TargetWindow = null;
            }
            if (ReferenceEquals(_activeWindow, window))
            {
                _activeWindow = null;
            }
        };

        _activeWindow = window;
        window.Show();
        return Result.Succeeded;
    }

    private static void OnRevitSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        try
        {
            var window = _activeWindow;
            if (window == null || !window.IsLoaded || window.IsClosed) return;
            if (sender is not UIApplication uiApp) return;

            var uidoc = uiApp.ActiveUIDocument;
            if (uidoc == null) return;

            window.HandleRevitSelectionChanged(uidoc, e);
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"SelectByParameter OnRevitSelectionChanged ERROR: {ex}");
        }
    }

    private static void OnRevitViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        try
        {
            var window = _activeWindow;
            if (window == null || !window.IsLoaded || window.IsClosed) return;
            if (sender is not UIApplication uiApp) return;

            var uidoc = uiApp.ActiveUIDocument;
            if (uidoc == null) return;

            window.HandleRevitViewActivated(uidoc, e);
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"SelectByParameter OnRevitViewActivated ERROR: {ex}");
        }
    }
}

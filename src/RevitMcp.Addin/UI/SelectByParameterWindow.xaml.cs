using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitMcp.Addin.Tools;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontWeight = System.Windows.FontWeight;
using WpfMessageBox = System.Windows.MessageBox;
using WpfSolidBrush = System.Windows.Media.SolidColorBrush;

namespace RevitMcp.Addin.UI;

public enum PendingRefreshOp
{
    None = 0,
    ValuesOnly = 1,
    ParametersAndValues = 2,
    CategoriesAll = 3
}

public sealed class SelectByParameterExternalHandler : IExternalEventHandler
{
    private readonly object _lock = new();
    private PendingRefreshOp _pendingRefresh = PendingRefreshOp.None;
    private HashSet<long>? _preservedCategoryIds;
    private bool _hasPendingSelection;
    private List<ElementId>? _pendingSelectionIds;
    private bool _closeAfterSelection;

    public SelectByParameterWindow? TargetWindow { get; set; }

    public void RequestRefresh(ExternalEvent extEvent, PendingRefreshOp op, HashSet<long>? preservedCategoryIds = null)
    {
        try
        {
            var window = TargetWindow;
            if (window == null || window.IsClosed) return;

            lock (_lock)
            {
                if (op > _pendingRefresh)
                {
                    _pendingRefresh = op;
                    _preservedCategoryIds = preservedCategoryIds;
                }
                else if (op == PendingRefreshOp.CategoriesAll && preservedCategoryIds != null)
                {
                    _preservedCategoryIds = preservedCategoryIds;
                }
            }
            extEvent.Raise();
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"SelectByParameter RequestRefresh ERROR: {ex}");
        }
    }

    public void RequestApplySelection(ExternalEvent extEvent, List<ElementId> selectionIds, bool closeAfter)
    {
        try
        {
            var window = TargetWindow;
            if (window == null || window.IsClosed) return;

            lock (_lock)
            {
                _hasPendingSelection = true;
                _pendingSelectionIds = selectionIds;
                _closeAfterSelection = closeAfter;
            }
            extEvent.Raise();
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"SelectByParameter RequestApplySelection ERROR: {ex}");
        }
    }

    public void Execute(UIApplication app)
    {
        try
        {
            var window = TargetWindow;
            if (window == null || !window.IsLoaded || window.IsClosed) return;

            PendingRefreshOp refreshOp;
            HashSet<long>? preservedCats;
            bool applySelection;
            List<ElementId>? selectionIds;
            bool closeAfter;

            lock (_lock)
            {
                refreshOp = _pendingRefresh;
                preservedCats = _preservedCategoryIds;
                _pendingRefresh = PendingRefreshOp.None;
                _preservedCategoryIds = null;

                applySelection = _hasPendingSelection;
                selectionIds = _pendingSelectionIds;
                closeAfter = _closeAfterSelection;
                _hasPendingSelection = false;
                _pendingSelectionIds = null;
            }

            var uidoc = app.ActiveUIDocument;
            if (uidoc == null) return;

            if (refreshOp != PendingRefreshOp.None)
            {
                window.ExecuteRefreshOnRevitThread(uidoc, refreshOp, preservedCats);
            }

            if (applySelection && selectionIds != null)
            {
                window.ExecuteApplySelectionOnRevitThread(uidoc, selectionIds, closeAfter);
            }
        }
        catch (Exception ex)
        {
            RevitExternalEventHandler.LogTrace($"SelectByParameter ERROR: {ex}");
        }
    }

    public string GetName() => "BIMSuite.SelectByParameterExternalHandler";
}

public sealed class ScopeCategoryItemVm : INotifyPropertyChanged
{
    private bool _isChecked;

    public ScopeCategoryCandidate Model { get; }
    public string Name => Model.Name;
    public string DisplayCount => Model.DisplayCount;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            Model.IsChecked = value;
            OnPropertyChanged();
        }
    }

    public ScopeCategoryItemVm(ScopeCategoryCandidate model)
    {
        Model = model;
        _isChecked = model.IsChecked;
    }

    public void NotifyDisplayUpdated()
    {
        OnPropertyChanged(nameof(DisplayCount));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed class SelectableValueItemVm : INotifyPropertyChanged
{
    private bool _isChecked;

    public SelectableValueBucket Bucket { get; }
    public string DisplayText => Bucket.Value.DisplayText;
    public bool IsEmpty => Bucket.Value.IsEmpty;
    public bool IsInInitialSelection => Bucket.Value.IsInInitialSelection;
    public string ElementCountText => $"{Bucket.Value.ElementCount} elem.";
    public WpfFontWeight TextFontWeight => IsEmpty ? FontWeights.Normal : FontWeights.SemiBold;
    public WpfBrush TextForeground => IsEmpty
        ? WpfBrushes.SlateGray
        : new WpfSolidBrush(WpfColor.FromRgb(17, 24, 39));

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            Bucket.IsChecked = value;
            OnPropertyChanged();
        }
    }

    public SelectableValueItemVm(SelectableValueBucket bucket)
    {
        Bucket = bucket;
        _isChecked = bucket.IsChecked;
    }

    public void NotifySelectionTagUpdated()
    {
        OnPropertyChanged(nameof(IsInInitialSelection));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

/// <summary>
/// Ventana no modal (Modeless) para seleccionar elementos en Revit por ámbito, categoría, parámetro y valor(es),
/// manteniendo libre la interacción con el modelo y la paleta de Propiedades mientras está abierta.
/// No almacena referencias a objetos nativos de Revit (Document/View) ni llama a la API de Revit fuera de contexto.
/// </summary>
public partial class SelectByParameterWindow : Window
{
    private readonly SelectByParameterExternalHandler _externalHandler;
    private readonly ExternalEvent _externalEvent;

    private string _docIdKey = string.Empty;
    private long _activeViewId = -1;
    private string _activeViewName = "(ninguna)";
    private bool _activeViewSupported;
    private List<ElementId> _liveSelectedIds = new();

    private readonly ObservableCollection<ScopeCategoryItemVm> _filteredCategories = new();
    private readonly ObservableCollection<ParameterItemVm> _filteredParameters = new();
    private readonly ObservableCollection<SelectableValueItemVm> _filteredValues = new();

    private List<ScopeCategoryItemVm> _allCategories = new();
    private List<ParameterItemVm> _allParameters = new();
    private List<SelectableValueItemVm> _allValues = new();

    private bool _isInitializing = true;
    private bool _suppressCategoryRefresh = false;
    private bool _suppressParameterRefresh = false;
    private bool _suppressNextSelectionChangedRefresh = false;

    public bool IsClosed { get; private set; }

    public SelectByParameterWindow(
        UIDocument uidoc,
        SelectByParameterExternalHandler externalHandler,
        ExternalEvent externalEvent)
    {
        InitializeComponent();

        _externalHandler = externalHandler;
        _externalEvent = externalEvent;
        _externalHandler.TargetWindow = this;

        CaptureContextMetadata(uidoc);

        lstCategories.ItemsSource = _filteredCategories;
        lstParameters.ItemsSource = _filteredParameters;
        lstValues.ItemsSource = _filteredValues;

        InitializeHeaderAndControls();

        // Carga inicial directa (estamos dentro del contexto válido de IExternalCommand.Execute)
        RefreshCategoriesOnRevitThread(uidoc, preservedCategoryIds: null);

        _isInitializing = false;
        UpdateSelectionSummary();
    }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        _externalHandler.TargetWindow = null;

        try
        {
            SaveSettings();
        }
        catch
        {
            // No propagar excepciones en WM_CLOSE
        }

        base.OnClosed(e);
    }

    internal void ExecuteRefreshOnRevitThread(
        UIDocument uidoc,
        PendingRefreshOp op,
        HashSet<long>? preservedCategoryIds)
    {
        if (IsClosed) return;

        CaptureContextMetadata(uidoc);
        UpdateHeaderSelectionAndViewBadges();

        switch (op)
        {
            case PendingRefreshOp.CategoriesAll:
                RefreshCategoriesOnRevitThread(uidoc, preservedCategoryIds);
                break;

            case PendingRefreshOp.ParametersAndValues:
                RefreshParametersOnRevitThread(uidoc);
                break;

            case PendingRefreshOp.ValuesOnly:
                RefreshValuesOnRevitThread(uidoc);
                break;
        }
    }

    internal void ExecuteApplySelectionOnRevitThread(
        UIDocument uidoc,
        List<ElementId> requestedIds,
        bool closeAfter)
    {
        if (IsClosed) return;

        var doc = uidoc.Document;
        var validIds = requestedIds
            .Where(id => id != null && id != ElementId.InvalidElementId && doc.GetElement(id) != null)
            .ToList();

        _suppressNextSelectionChangedRefresh = true;
        try
        {
            uidoc.Selection.SetElementIds(validIds);
        }
        catch (Exception ex)
        {
            _suppressNextSelectionChangedRefresh = false;
            WpfMessageBox.Show(this,
                $"No se pudo aplicar la selección en Revit:\n{ex.Message}",
                "BIM Suite - Seleccionar por parámetro",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        CaptureContextMetadata(uidoc, validIds);
        UpdateHeaderSelectionAndViewBadges();
        UpdateCategoryAndValueSelectionTags(doc);
        SaveSettings();

        if (closeAfter)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (!IsClosed) Close();
                }
                catch
                {
                    // Ignorar si la ventana ya se cerró
                }
            }));
            return;
        }

        lblSelectionSummary.Text = $"✓ {validIds.Count} elemento(s) seleccionado(s) en Revit";
        lblSelectionSummary.Foreground = WpfBrushes.DarkGreen;
    }

    // -------------------------------------------------------------------------
    // Eventos en tiempo real desde Autodesk Revit (invocados desde SelectByParameterCmd)
    // -------------------------------------------------------------------------

    internal void HandleRevitSelectionChanged(UIDocument uidoc, Autodesk.Revit.UI.Events.SelectionChangedEventArgs e)
    {
        if (IsClosed) return;

        try
        {
            var eventDoc = e.GetDocument();
            if (eventDoc == null || !string.Equals(BuildDocIdKey(eventDoc), _docIdKey, StringComparison.Ordinal))
                return;

            bool wasCurrentSelScope = rbScopeCurrentSel.IsChecked == true;
            var newSelection = e.GetSelectedElements()?.ToList() ?? new List<ElementId>();
            CaptureContextMetadata(uidoc, newSelection);
            UpdateHeaderSelectionAndViewBadges();
            UpdateCategoryAndValueSelectionTags(eventDoc);

            if (_suppressNextSelectionChangedRefresh)
            {
                _suppressNextSelectionChangedRefresh = false;
                return;
            }

            if (wasCurrentSelScope)
            {
                RefreshCategoriesOnRevitThread(uidoc, preservedCategoryIds: null);
            }
            else
            {
                UpdateSelectionSummary();
            }
        }
        catch
        {
            _suppressNextSelectionChangedRefresh = false;
        }
    }

    internal void HandleRevitViewActivated(UIDocument uidoc, ViewActivatedEventArgs e)
    {
        if (IsClosed) return;

        try
        {
            var newView = e.CurrentActiveView;
            if (newView == null) return;

            string newDocKey = BuildDocIdKey(newView.Document);
            bool docChanged = !string.Equals(newDocKey, _docIdKey, StringComparison.Ordinal);
            bool viewChanged = _activeViewId != newView.Id.Value;

            if (!docChanged && !viewChanged) return;

            CaptureContextMetadata(uidoc);
            UpdateHeaderSelectionAndViewBadges();

            if (docChanged)
            {
                if (!_activeViewSupported && rbScopeActiveView.IsChecked == true)
                {
                    _isInitializing = true;
                    rbScopeEntireDoc.IsChecked = true;
                    _isInitializing = false;
                }
                RefreshCategoriesOnRevitThread(uidoc, preservedCategoryIds: null);
            }
            else if (GetCurrentScope() == SelectionScope.ActiveView)
            {
                if (!_activeViewSupported)
                {
                    _isInitializing = true;
                    rbScopeEntireDoc.IsChecked = true;
                    _isInitializing = false;
                }

                var preserved = _allCategories.Any(c => c.IsChecked)
                    ? _allCategories.Where(c => c.IsChecked).Select(c => c.Model.CategoryId.Value).ToHashSet()
                    : null;
                RefreshCategoriesOnRevitThread(uidoc, preserved);
            }
        }
        catch
        {
            // Evitar interrupciones durante transiciones de vista en Revit
        }
    }

    // -------------------------------------------------------------------------
    // Captura segura de metadatos e inicialización en contexto de API de Revit
    // -------------------------------------------------------------------------

    private void CaptureContextMetadata(UIDocument uidoc, List<ElementId>? overrideSelectedIds = null)
    {
        var doc = uidoc.Document;
        var view = uidoc.ActiveView;

        _docIdKey = BuildDocIdKey(doc);
        _activeViewId = view?.Id.Value ?? -1;
        _activeViewName = view?.Name ?? "(ninguna)";
        _activeViewSupported = SelectByParameterHandler.IsActiveViewScopeSupported(view);
        _liveSelectedIds = overrideSelectedIds ?? (uidoc.Selection.GetElementIds()?.ToList() ?? new List<ElementId>());
    }

    private static string BuildDocIdKey(Document doc)
    {
        return string.IsNullOrEmpty(doc.PathName)
            ? doc.Title
            : $"{doc.PathName}|{doc.Title}";
    }

    private void InitializeHeaderAndControls()
    {
        var settings = SelectByParameterSettingsStore.Load();
        bool hasSel = _liveSelectedIds.Count > 0;

        SelectionScope effectiveScope = settings.Scope;
        if (effectiveScope == SelectionScope.ActiveView && !_activeViewSupported)
        {
            effectiveScope = SelectionScope.EntireDocument;
        }
        else if (effectiveScope == SelectionScope.CurrentSelection && !hasSel)
        {
            effectiveScope = _activeViewSupported ? SelectionScope.ActiveView : SelectionScope.EntireDocument;
        }

        switch (effectiveScope)
        {
            case SelectionScope.EntireDocument:
                rbScopeEntireDoc.IsChecked = true;
                break;
            case SelectionScope.CurrentSelection:
                rbScopeCurrentSel.IsChecked = true;
                break;
            default:
                rbScopeActiveView.IsChecked = true;
                break;
        }

        SelectionCombineMode effectiveCombine = settings.CombineMode;
        if (!hasSel && effectiveCombine != SelectionCombineMode.Replace)
        {
            effectiveCombine = SelectionCombineMode.Replace;
        }

        switch (effectiveCombine)
        {
            case SelectionCombineMode.Add:
                rbCombineAdd.IsChecked = true;
                break;
            case SelectionCombineMode.Subtract:
                rbCombineSubtract.IsChecked = true;
                break;
            default:
                rbCombineReplace.IsChecked = true;
                break;
        }

        chkCloseOnSelect.IsChecked = settings.CloseOnSelect;
        UpdateHeaderSelectionAndViewBadges();
    }

    private void UpdateHeaderSelectionAndViewBadges()
    {
        lblActiveView.Text = $"Vista: {_activeViewName}";
        lblInitialSelectionBadge.Text = $"Selección en Revit: {_liveSelectedIds.Count} elem.";

        bool hasSel = _liveSelectedIds.Count > 0;
        rbScopeCurrentSel.Content = $"Dentro de la selección actual ({_liveSelectedIds.Count})";
        rbScopeCurrentSel.IsEnabled = hasSel;
        btnCatsSelectionOnly.IsEnabled = hasSel;
        rbCombineAdd.IsEnabled = hasSel;
        rbCombineSubtract.IsEnabled = hasSel;

        rbScopeActiveView.IsEnabled = _activeViewSupported;
        rbScopeActiveView.ToolTip = _activeViewSupported
            ? null
            : "La vista activa (plano o tabla) no admite recolección directa por vista.";

        if (!hasSel)
        {
            bool prevInit = _isInitializing;
            _isInitializing = true;
            if (rbScopeCurrentSel.IsChecked == true)
            {
                if (_activeViewSupported) rbScopeActiveView.IsChecked = true;
                else rbScopeEntireDoc.IsChecked = true;
            }
            if (rbCombineAdd.IsChecked == true || rbCombineSubtract.IsChecked == true)
            {
                rbCombineReplace.IsChecked = true;
            }
            _isInitializing = prevInit;
        }
    }

    private void UpdateCategoryAndValueSelectionTags(Document doc)
    {
        var selectedCatIds = new HashSet<long>();
        var selectedElemIdValues = _liveSelectedIds.Select(id => id.Value).ToHashSet();

        foreach (var id in _liveSelectedIds)
        {
            var elem = doc.GetElement(id);
            if (elem?.Category != null)
            {
                selectedCatIds.Add(elem.Category.Id.Value);
            }
        }

        foreach (var c in _allCategories)
        {
            bool isFromSel = selectedCatIds.Contains(c.Model.CategoryId.Value);
            if (c.Model.IsFromSelection != isFromSel)
            {
                c.Model.IsFromSelection = isFromSel;
                c.NotifyDisplayUpdated();
            }
        }

        foreach (var v in _allValues)
        {
            bool inSel = v.Bucket.MatchingElementIds.Any(id => selectedElemIdValues.Contains(id.Value));
            if (v.Bucket.Value.IsInInitialSelection != inSel)
            {
                v.Bucket.Value.IsInInitialSelection = inSel;
                v.NotifySelectionTagUpdated();
            }
        }
    }

    private void RefreshCategoriesOnRevitThread(UIDocument uidoc, HashSet<long>? preservedCategoryIds)
    {
        var doc = uidoc.Document;
        var view = uidoc.ActiveView;
        var scope = GetCurrentScope();

        var discovered = SelectByParameterHandler.DiscoverCategoriesInScope(
            doc, view, scope, _liveSelectedIds, preservedCategoryIds);

        _suppressCategoryRefresh = true;
        _allCategories = discovered.Select(c => new ScopeCategoryItemVm(c)).ToList();
        ApplyCategorySearchFilter();
        _suppressCategoryRefresh = false;

        RefreshParametersOnRevitThread(uidoc);
    }

    private void RefreshParametersOnRevitThread(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var view = uidoc.ActiveView;

        var prevParam = lstParameters.SelectedItem as ParameterItemVm;
        long? prevParamId = prevParam?.Model.ParamId.Value;
        string? prevParamName = prevParam?.Name ?? SelectByParameterSettingsStore.Load().LastParameterName;

        _allParameters.Clear();
        _filteredParameters.Clear();
        _allValues.Clear();
        _filteredValues.Clear();

        var checkedCatIds = _allCategories
            .Where(c => c.IsChecked)
            .Select(c => c.Model.CategoryId)
            .ToList();

        if (checkedCatIds.Count == 0)
        {
            lblParamCount.Text = "0 parámetros";
            UpdateSelectionSummary();
            return;
        }

        var scope = GetCurrentScope();
        var discoveredParams = SelectByParameterHandler.DiscoverParametersForCategories(
            doc, view, scope, checkedCatIds, _liveSelectedIds);

        _allParameters = discoveredParams.Select(p => new ParameterItemVm(p)).ToList();

        _suppressParameterRefresh = true;
        ApplyParameterSearchFilter();

        ParameterItemVm? toSelect = null;
        if (prevParamId.HasValue)
        {
            toSelect = _filteredParameters.FirstOrDefault(p => p.Model.ParamId.Value == prevParamId.Value);
        }
        if (toSelect == null && !string.IsNullOrWhiteSpace(prevParamName))
        {
            toSelect = _filteredParameters.FirstOrDefault(p =>
                p.Name.Equals(prevParamName, StringComparison.OrdinalIgnoreCase));
        }
        if (toSelect == null && _filteredParameters.Count > 0)
        {
            toSelect = _filteredParameters[0];
        }

        if (toSelect != null)
        {
            lstParameters.SelectedItem = toSelect;
            lstParameters.ScrollIntoView(toSelect);
        }
        _suppressParameterRefresh = false;

        RefreshValuesOnRevitThread(uidoc);
    }

    private void RefreshValuesOnRevitThread(UIDocument uidoc)
    {
        _allValues.Clear();
        _filteredValues.Clear();

        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        var checkedCatIds = _allCategories
            .Where(c => c.IsChecked)
            .Select(c => c.Model.CategoryId)
            .ToList();

        if (selectedParam == null || checkedCatIds.Count == 0)
        {
            UpdateSelectionSummary();
            return;
        }

        var scope = GetCurrentScope();
        var buckets = SelectByParameterHandler.DiscoverDistinctValuesForSelection(
            uidoc.Document, uidoc.ActiveView, scope, checkedCatIds, _liveSelectedIds, selectedParam);

        _allValues = buckets.Select(b => new SelectableValueItemVm(b)).ToList();
        ApplyValueSearchFilter();
        UpdateSelectionSummary();
    }

    // -------------------------------------------------------------------------
    // Filtros en memoria y estado UI
    // -------------------------------------------------------------------------

    private SelectionScope GetCurrentScope()
    {
        if (rbScopeEntireDoc.IsChecked == true) return SelectionScope.EntireDocument;
        if (rbScopeCurrentSel.IsChecked == true && _liveSelectedIds.Count > 0) return SelectionScope.CurrentSelection;
        return _activeViewSupported ? SelectionScope.ActiveView : SelectionScope.EntireDocument;
    }

    private SelectionCombineMode GetCurrentCombineMode()
    {
        if (rbCombineAdd.IsChecked == true && _liveSelectedIds.Count > 0) return SelectionCombineMode.Add;
        if (rbCombineSubtract.IsChecked == true && _liveSelectedIds.Count > 0) return SelectionCombineMode.Subtract;
        return SelectionCombineMode.Replace;
    }

    private void ApplyCategorySearchFilter()
    {
        string search = (txtCategorySearch.Text ?? string.Empty).Trim();
        _filteredCategories.Clear();

        foreach (var c in _allCategories)
        {
            if (string.IsNullOrEmpty(search) ||
                c.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            {
                _filteredCategories.Add(c);
            }
        }
    }

    private void ApplyParameterSearchFilter()
    {
        string search = (txtParamSearch.Text ?? string.Empty).Trim();
        var prevSelectedId = (lstParameters.SelectedItem as ParameterItemVm)?.Model.ParamId.Value;

        _filteredParameters.Clear();
        foreach (var item in _allParameters)
        {
            if (string.IsNullOrEmpty(search) ||
                item.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            {
                _filteredParameters.Add(item);
            }
        }

        lblParamCount.Text = $"{_filteredParameters.Count} parámetro(s)";

        if (prevSelectedId.HasValue)
        {
            var match = _filteredParameters.FirstOrDefault(p => p.Model.ParamId.Value == prevSelectedId.Value);
            if (match != null)
            {
                lstParameters.SelectedItem = match;
            }
        }

        if (!_isInitializing && !_suppressParameterRefresh &&
            lstParameters.SelectedItem == null && _filteredParameters.Count == 1)
        {
            lstParameters.SelectedItem = _filteredParameters[0];
        }
    }

    private void ApplyValueSearchFilter()
    {
        string search = (txtValueSearch.Text ?? string.Empty).Trim();
        _filteredValues.Clear();

        foreach (var v in _allValues)
        {
            if (string.IsNullOrEmpty(search) ||
                v.DisplayText.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            {
                _filteredValues.Add(v);
            }
        }
    }

    private List<ElementId> GetMatchedIdsFromCheckedValues()
    {
        var matched = new List<ElementId>();
        foreach (var v in _allValues)
        {
            if (!v.IsChecked) continue;
            matched.AddRange(v.Bucket.MatchingElementIds);
        }
        return matched;
    }

    private void UpdateSelectionSummary()
    {
        var checkedCats = _allCategories.Count(c => c.IsChecked);
        if (checkedCats == 0)
        {
            lblSelectionSummary.Text = "Marca al menos una categoría";
            lblSelectionSummary.Foreground = WpfBrushes.Crimson;
            btnSelect.Content = "Seleccionar (0)";
            btnSelect.IsEnabled = false;
            return;
        }

        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        if (selectedParam == null)
        {
            lblSelectionSummary.Text = "Selecciona un parámetro";
            lblSelectionSummary.Foreground = WpfBrushes.Gray;
            btnSelect.Content = "Seleccionar (0)";
            btnSelect.IsEnabled = false;
            return;
        }

        var matchedIds = GetMatchedIdsFromCheckedValues();
        var combineMode = GetCurrentCombineMode();
        var finalIds = SelectByParameterHandler.ComputeFinalSelection(combineMode, _liveSelectedIds, matchedIds);

        if (matchedIds.Count == 0)
        {
            lblSelectionSummary.Text = $"0 de {_allValues.Count} valor(es) marcado(s)";
            lblSelectionSummary.Foreground = WpfBrushes.Gray;
            btnSelect.Content = "Seleccionar (0)";
            btnSelect.IsEnabled = false;
            return;
        }

        lblSelectionSummary.Foreground = new WpfSolidBrush(WpfColor.FromRgb(17, 24, 39));
        lblSelectionSummary.Text = combineMode switch
        {
            SelectionCombineMode.Add =>
                $"Coinciden {matchedIds.Count} elem. → Selección final: {finalIds.Count}",
            SelectionCombineMode.Subtract =>
                $"Se restan {matchedIds.Count} coincidencia(s) → Quedan: {finalIds.Count}",
            _ =>
                $"{finalIds.Count} elemento(s) coinciden con lo marcado"
        };

        btnSelect.Content = $"Seleccionar ({finalIds.Count})";
        btnSelect.IsEnabled = finalIds.Count > 0 || combineMode == SelectionCombineMode.Subtract;
    }

    private void SaveSettings()
    {
        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        SelectByParameterSettingsStore.Save(new SelectByParameterSettings
        {
            Scope = GetCurrentScope(),
            CombineMode = GetCurrentCombineMode(),
            CloseOnSelect = chkCloseOnSelect.IsChecked == true,
            LastParameterName = selectedParam?.Name ?? SelectByParameterSettingsStore.Load().LastParameterName
        });
    }

    // -------------------------------------------------------------------------
    // Eventos de UI (delegan trabajo Revit API a ExternalEvent)
    // -------------------------------------------------------------------------

    private void Scope_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isInitializing || IsClosed) return;

            HashSet<long>? preservedCats = (GetCurrentScope() != SelectionScope.CurrentSelection && _allCategories.Any(c => c.IsChecked))
                ? _allCategories.Where(c => c.IsChecked).Select(c => c.Model.CategoryId.Value).ToHashSet()
                : null;

            _externalHandler.RequestRefresh(_externalEvent, PendingRefreshOp.CategoriesAll, preservedCats);
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void TxtCategorySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            lblCategorySearchHint.Visibility = string.IsNullOrEmpty(txtCategorySearch.Text)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

            if (_isInitializing || IsClosed) return;
            ApplyCategorySearchFilter();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void CategoryCheck_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isInitializing || _suppressCategoryRefresh || IsClosed) return;
            _externalHandler.RequestRefresh(_externalEvent, PendingRefreshOp.ParametersAndValues);
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void BtnCatsAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;
            _suppressCategoryRefresh = true;
            foreach (var c in _filteredCategories) c.IsChecked = true;
            _suppressCategoryRefresh = false;
            _externalHandler.RequestRefresh(_externalEvent, PendingRefreshOp.ParametersAndValues);
        }
        catch
        {
            _suppressCategoryRefresh = false;
        }
    }

    private void BtnCatsNone_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;
            _suppressCategoryRefresh = true;
            foreach (var c in _allCategories) c.IsChecked = false;
            _suppressCategoryRefresh = false;
            _externalHandler.RequestRefresh(_externalEvent, PendingRefreshOp.ParametersAndValues);
        }
        catch
        {
            _suppressCategoryRefresh = false;
        }
    }

    private void BtnCatsSelectionOnly_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;
            _suppressCategoryRefresh = true;
            foreach (var c in _allCategories) c.IsChecked = c.Model.IsFromSelection;
            _suppressCategoryRefresh = false;
            _externalHandler.RequestRefresh(_externalEvent, PendingRefreshOp.ParametersAndValues);
        }
        catch
        {
            _suppressCategoryRefresh = false;
        }
    }

    private void TxtParamSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            lblParamSearchHint.Visibility = string.IsNullOrEmpty(txtParamSearch.Text)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

            if (_isInitializing || IsClosed) return;
            ApplyParameterSearchFilter();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void LstParameters_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        try
        {
            if (_isInitializing || _suppressParameterRefresh || IsClosed) return;
            _externalHandler.RequestRefresh(_externalEvent, PendingRefreshOp.ValuesOnly);
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void TxtValueSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            lblValueSearchHint.Visibility = string.IsNullOrEmpty(txtValueSearch.Text)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

            if (_isInitializing || IsClosed) return;
            ApplyValueSearchFilter();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void ValueCheck_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isInitializing || IsClosed) return;
            UpdateSelectionSummary();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void BtnValsAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;
            foreach (var v in _filteredValues) v.IsChecked = true;
            UpdateSelectionSummary();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void BtnValsNone_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;
            foreach (var v in _filteredValues) v.IsChecked = false;
            UpdateSelectionSummary();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void BtnValsInvert_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;
            foreach (var v in _filteredValues) v.IsChecked = !v.IsChecked;
            UpdateSelectionSummary();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void CombineMode_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isInitializing || IsClosed) return;
            UpdateSelectionSummary();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void BtnSelect_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsClosed) return;

            var matchedIds = GetMatchedIdsFromCheckedValues();
            if (matchedIds.Count == 0)
            {
                WpfMessageBox.Show(
                    this,
                    "Marca al menos un valor de la lista.",
                    "BIM Suite - Seleccionar por parámetro",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var finalIds = SelectByParameterHandler.ComputeFinalSelection(
                GetCurrentCombineMode(),
                _liveSelectedIds,
                matchedIds);

            bool closeAfter = chkCloseOnSelect.IsChecked == true;
            _externalHandler.RequestApplySelection(_externalEvent, finalIds, closeAfter);
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!IsClosed) Close();
        }
        catch
        {
            // Evitar excepciones no controladas en eventos WPF modeless
        }
    }
}

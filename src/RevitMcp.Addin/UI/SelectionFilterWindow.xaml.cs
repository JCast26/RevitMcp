using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcp.Addin.Tools;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontWeight = System.Windows.FontWeight;
using WpfSolidBrush = System.Windows.Media.SolidColorBrush;

namespace RevitMcp.Addin.UI;

public enum SelectionFilterWindowAction
{
    Cancel = 0,
    PickElements = 1,
    ApplyFilters = 2,
    RemoveFilters = 3
}

public class SelectionFilterUiState
{
    public long? LastSelectedParamId { get; set; }
    public string ParamSearchText { get; set; } = string.Empty;
    public string ValueSearchText { get; set; } = string.Empty;
    public int PaletteOffset { get; set; }
    public HashSet<long>? CheckedCategoryIds { get; set; }
    public Dictionary<string, bool>? ValueCheckOverrides { get; set; }
}

public sealed class ParameterItemVm
{
    public ParameterCandidate Model { get; }
    public string Name => Model.Name;
    public string ScopeLabel => Model.ScopeLabel;
    public string SampleDisplay => string.IsNullOrWhiteSpace(Model.SampleValue)
        ? "(sin valor en selección)"
        : $"Ej: {Model.SampleValue}";

    public ParameterItemVm(ParameterCandidate model)
    {
        Model = model;
    }
}

public sealed class CategoryItemVm : INotifyPropertyChanged
{
    private bool _isChecked;

    public CategoryCandidate Model { get; }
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

    public CategoryItemVm(CategoryCandidate model)
    {
        Model = model;
        _isChecked = model.IsChecked;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed class ValueItemVm : INotifyPropertyChanged
{
    private bool _isChecked;
    private bool _showColorsInMode;
    private int _colorClickCycle;

    public DistinctValueItem Model { get; }
    public string DisplayText => Model.DisplayText;
    public bool IsEmpty => Model.IsEmpty;
    public bool IsInInitialSelection => Model.IsInInitialSelection;
    public string ElementCountText => $"{Model.ElementCount} elem.";
    public bool ShowEmptyTag => Model.IsEmpty;

    public bool ShowColorSwatch => !Model.IsEmpty && _showColorsInMode;

    public WpfFontWeight TextFontWeight => Model.IsEmpty ? FontWeights.Normal : FontWeights.SemiBold;
    public WpfBrush TextForeground => Model.IsEmpty ? WpfBrushes.SlateGray : new WpfSolidBrush(WpfColor.FromRgb(17, 24, 39));

    public WpfBrush SwatchBrush => new WpfSolidBrush(WpfColor.FromRgb(Model.ColorR, Model.ColorG, Model.ColorB));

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

    public ValueItemVm(DistinctValueItem model, bool showColorsInMode)
    {
        Model = model;
        _isChecked = model.IsChecked;
        _showColorsInMode = showColorsInMode;
    }

    public void SetShowColorsInMode(bool showColors)
    {
        if (_showColorsInMode == showColors) return;
        _showColorsInMode = showColors;
        OnPropertyChanged(nameof(ShowColorSwatch));
    }

    public void CycleColor()
    {
        if (Model.IsEmpty) return;
        _colorClickCycle++;
        var (r, g, b) = SelectionFilterHandler.GetPaletteColor(_colorClickCycle * 3 + 5, 0);
        Model.ColorR = r;
        Model.ColorG = g;
        Model.ColorB = b;
        OnPropertyChanged(nameof(SwatchBrush));
    }

    public void ApplyColor(byte r, byte g, byte b)
    {
        Model.ColorR = r;
        Model.ColorG = g;
        Model.ColorB = b;
        OnPropertyChanged(nameof(SwatchBrush));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

/// <summary>
/// Ventana interactiva WPF para configurar y limpiar filtros rápidos por selección.
/// </summary>
public partial class SelectionFilterWindow : Window
{
    private readonly UIDocument _uidoc;
    private readonly Document _doc;
    private readonly View _activeView;
    private readonly List<Element> _selectedElements;
    private readonly SelectionFilterHandler.ViewFilterSupportInfo _viewSupport;
    private readonly SelectionFilterHandler.QuickFilterCounts _filterCounts;
    private readonly SelectionFilterUiState _uiState;

    private readonly ObservableCollection<ParameterItemVm> _filteredParameters = new();
    private readonly ObservableCollection<CategoryItemVm> _categories = new();
    private readonly ObservableCollection<ValueItemVm> _filteredValues = new();

    private List<ParameterItemVm> _allParameters = new();
    private List<ValueItemVm> _allValues = new();

    private bool _isInitializing = true;
    private bool _suppressCategoryRefresh = false;

    public SelectionFilterWindowAction Action { get; private set; } = SelectionFilterWindowAction.Cancel;
    public SelectionFilterRequest? BuiltRequest { get; private set; }

    public SelectionFilterWindow(
        UIDocument uidoc,
        List<Element> selectedElements,
        SelectionFilterUiState uiState)
    {
        InitializeComponent();

        _uidoc = uidoc;
        _doc = uidoc.Document;
        _activeView = uidoc.ActiveView;
        _selectedElements = selectedElements ?? new List<Element>();
        _uiState = uiState ?? new SelectionFilterUiState();

        _viewSupport = SelectionFilterHandler.GetViewFilterSupportInfo(_doc, _activeView);
        _filterCounts = SelectionFilterHandler.GetQuickFilterCounts(_doc, _activeView);

        lstParameters.ItemsSource = _filteredParameters;
        lstCategories.ItemsSource = _categories;
        lstValues.ItemsSource = _filteredValues;

        RestorePersistedSettings();
        InitializeHeaderAndTemplateBanner();
        InitializeSelectionAndParameters();

        _isInitializing = false;
        UpdateActionButtonsState();
    }

    private void RestorePersistedSettings()
    {
        var settings = SelectionFilterSettingsStore.Load();

        if (settings.Mode == SelectionFilterMode.HighlightHalftone)
        {
            rbModeHalftone.IsChecked = true;
        }
        else
        {
            rbModeColorize.IsChecked = true;
        }

        chkColorizeHighlighted.IsChecked = settings.ColorizeHighlightedInHalftoneMode;
        chkIncludeAllCategories.IsChecked = settings.IncludeAllModelCategories;

        SelectComboItemByTag(cbEmptyTransparency, settings.EmptyTransparencyPercent, 80);
        SelectComboItemByTag(cbHalftoneTransparency, settings.HalftoneTransparencyPercent, 0);

        UpdateModeSubOptionsVisibility();

        if (!string.IsNullOrEmpty(_uiState.ParamSearchText))
        {
            txtParamSearch.Text = _uiState.ParamSearchText;
        }
        if (!string.IsNullOrEmpty(_uiState.ValueSearchText))
        {
            txtValueSearch.Text = _uiState.ValueSearchText;
        }

        lblParamSearchHint.Visibility = string.IsNullOrEmpty(txtParamSearch.Text)
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
        lblValueSearchHint.Visibility = string.IsNullOrEmpty(txtValueSearch.Text)
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
    }

    private void InitializeHeaderAndTemplateBanner()
    {
        lblActiveView.Text = $"Vista: {_activeView?.Name ?? "(ninguna)"}";

        if (_filterCounts.ActiveViewCount > 0 && _filterCounts.OtherViewsCount > 0)
        {
            lblExistingFiltersBadge.Text =
                $"{_filterCounts.ActiveViewCount} filtro(s) en esta vista • {_filterCounts.TotalDocCount} en proyecto";
            btnRemoveFilters.Content = $"Eliminar filtros ({_filterCounts.ActiveViewCount} / {_filterCounts.TotalDocCount})";
            btnRemoveFilters.IsEnabled = true;
        }
        else if (_filterCounts.ActiveViewCount > 0)
        {
            lblExistingFiltersBadge.Text = $"{_filterCounts.ActiveViewCount} filtro(s) rápido(s) activos";
            btnRemoveFilters.Content = $"Eliminar filtros ({_filterCounts.ActiveViewCount})";
            btnRemoveFilters.IsEnabled = true;
        }
        else if (_filterCounts.TotalDocCount > 0)
        {
            lblExistingFiltersBadge.Text = $"{_filterCounts.TotalDocCount} filtro(s) rápido(s) en el proyecto";
            btnRemoveFilters.Content = $"Eliminar filtros ({_filterCounts.TotalDocCount} proy.)";
            btnRemoveFilters.IsEnabled = true;
        }
        else
        {
            lblExistingFiltersBadge.Text = "Sin filtros rápidos activos";
            btnRemoveFilters.Content = "Eliminar filtros (0)";
            btnRemoveFilters.IsEnabled = false;
        }

        if (_viewSupport.ControlledByTemplate)
        {
            pnlTemplateWarning.Visibility = System.Windows.Visibility.Visible;
            lblTemplateWarning.Text =
                $"Aviso: La plantilla de vista '{_viewSupport.TemplateName}' controla los filtros V/G de esta vista. " +
                "Al pulsar 'Aplicar filtros', podrás elegir activar Propiedades de Vista Temporales sin modificar la plantilla.";
        }
        else if (_viewSupport.TempViewPropsAlreadyEnabled)
        {
            pnlTemplateWarning.Visibility = System.Windows.Visibility.Visible;
            pnlTemplateWarning.Background = new WpfSolidBrush(WpfColor.FromRgb(224, 242, 254));
            pnlTemplateWarning.BorderBrush = new WpfSolidBrush(WpfColor.FromRgb(56, 189, 248));
            lblTemplateWarning.Foreground = new WpfSolidBrush(WpfColor.FromRgb(7, 89, 133));
            lblTemplateWarning.Text =
                "Propiedades de Vista Temporales activas en esta vista. Al eliminar filtros podrás restaurar la plantilla automáticamente.";
        }
        else
        {
            pnlTemplateWarning.Visibility = System.Windows.Visibility.Collapsed;
        }
    }

    private void InitializeSelectionAndParameters()
    {
        if (_selectedElements.Count == 0)
        {
            lblSelectionStatus.Text = "0 elementos seleccionados — pulsa 'Seleccionar en Revit' para detectar parámetros";
            lblSelectionStatus.Foreground = WpfBrushes.Crimson;
            _allParameters = new List<ParameterItemVm>();
            ApplyParameterFilter();
            return;
        }

        var catNames = _selectedElements
            .Where(e => e.Category != null)
            .Select(e => e.Category.Name)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(n => n)
            .ToList();

        string catsSummary = catNames.Count <= 3
            ? string.Join(", ", catNames)
            : $"{string.Join(", ", catNames.Take(2))} y {catNames.Count - 2} más";

        lblSelectionStatus.Text = $"✓ {_selectedElements.Count} elemento(s) ({catsSummary})";
        lblSelectionStatus.Foreground = WpfBrushes.DarkGreen;

        var discovered = SelectionFilterHandler.DiscoverParametersFromSelection(_doc, _selectedElements);
        _allParameters = discovered.Select(p => new ParameterItemVm(p)).ToList();

        ApplyParameterFilter();

        // Intentar restaurar último parámetro seleccionado en la sesión o en Settings
        var settings = SelectionFilterSettingsStore.Load();
        ParameterItemVm? toSelect = null;

        if (_uiState.LastSelectedParamId.HasValue)
        {
            toSelect = _filteredParameters.FirstOrDefault(p => p.Model.ParamId.Value == _uiState.LastSelectedParamId.Value);
        }
        if (toSelect == null && !string.IsNullOrWhiteSpace(settings.LastParameterName))
        {
            toSelect = _filteredParameters.FirstOrDefault(p =>
                p.Name.Equals(settings.LastParameterName, StringComparison.OrdinalIgnoreCase));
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
    }

    private void ApplyParameterFilter()
    {
        string search = (txtParamSearch.Text ?? string.Empty).Trim();
        _uiState.ParamSearchText = search;

        var previousSelected = (lstParameters.SelectedItem as ParameterItemVm)?.Model.ParamId.Value;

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

        if (previousSelected.HasValue)
        {
            var match = _filteredParameters.FirstOrDefault(p => p.Model.ParamId.Value == previousSelected.Value);
            if (match != null)
            {
                lstParameters.SelectedItem = match;
            }
        }
    }

    private void RefreshCategoriesForSelectedParameter()
    {
        _categories.Clear();
        _allValues.Clear();
        _filteredValues.Clear();

        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        if (selectedParam == null || _activeView == null)
        {
            UpdateActionButtonsState();
            return;
        }

        _uiState.LastSelectedParamId = selectedParam.ParamId.Value;

        bool includeAll = chkIncludeAllCategories.IsChecked == true;
        var cats = SelectionFilterHandler.DiscoverCompatibleCategories(
            _doc, _activeView, selectedParam, _selectedElements, includeAll);

        _suppressCategoryRefresh = true;
        foreach (var c in cats)
        {
            if (_uiState.CheckedCategoryIds != null)
            {
                c.IsChecked = _uiState.CheckedCategoryIds.Contains(c.CategoryId.Value);
            }
            _categories.Add(new CategoryItemVm(c));
        }
        _suppressCategoryRefresh = false;

        RefreshValuesForSelectedCategories();
    }

    private void RefreshValuesForSelectedCategories()
    {
        _allValues.Clear();
        _filteredValues.Clear();

        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        if (selectedParam == null || _activeView == null)
        {
            UpdateActionButtonsState();
            return;
        }

        var checkedCatIds = _categories
            .Where(c => c.IsChecked)
            .Select(c => c.Model.CategoryId)
            .ToList();

        if (checkedCatIds.Count == 0)
        {
            UpdateActionButtonsState();
            return;
        }

        var values = SelectionFilterHandler.DiscoverDistinctValues(
            _doc,
            _activeView,
            selectedParam,
            checkedCatIds,
            _selectedElements,
            _uiState.PaletteOffset);

        bool showColors = ShouldShowValueColors();
        _allValues = values.Select(v =>
        {
            if (_uiState.ValueCheckOverrides != null &&
                _uiState.ValueCheckOverrides.TryGetValue(v.Key, out bool wasChecked))
            {
                v.IsChecked = wasChecked;
            }
            return new ValueItemVm(v, showColors);
        }).ToList();

        ApplyValuesSearchFilter();
        UpdateActionButtonsState();
    }

    private void ApplyValuesSearchFilter()
    {
        string search = (txtValueSearch.Text ?? string.Empty).Trim();
        _uiState.ValueSearchText = search;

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

    private bool ShouldShowValueColors()
    {
        if (rbModeColorize.IsChecked == true) return true;
        return chkColorizeHighlighted.IsChecked == true;
    }

    private void UpdateModeSubOptionsVisibility()
    {
        if (pnlHalftoneOptions == null || btnShuffleColors == null) return;

        bool isHalftone = rbModeHalftone.IsChecked == true;
        pnlHalftoneOptions.Visibility = isHalftone ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        bool showColors = ShouldShowValueColors();
        btnShuffleColors.IsEnabled = showColors;

        foreach (var v in _allValues)
        {
            v.SetShowColorsInMode(showColors);
        }
    }

    private void UpdateActionButtonsState()
    {
        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        bool hasCheckedCategories = _categories.Any(c => c.IsChecked);
        int checkedTotal = _allValues.Count(v => v.IsChecked);
        int totalValues = _allValues.Count;

        if (selectedParam == null)
        {
            lblValuesSummary.Text = "Selecciona elementos y un parámetro";
            lblValuesSummary.Foreground = WpfBrushes.Gray;
            btnApply.IsEnabled = false;
            return;
        }

        if (!hasCheckedCategories)
        {
            lblValuesSummary.Text = "Marca al menos una categoría";
            lblValuesSummary.Foreground = WpfBrushes.Crimson;
            btnApply.IsEnabled = false;
            return;
        }

        if (totalValues == 0)
        {
            lblValuesSummary.Text = "0 elementos en la vista para estas categorías";
            lblValuesSummary.Foreground = WpfBrushes.Gray;
            btnApply.IsEnabled = false;
            return;
        }

        if (rbModeHalftone.IsChecked == true)
        {
            int nonEmptyUnchecked = _allValues.Count(v => !v.IsEmpty && !v.IsChecked);
            if (checkedTotal == 0)
            {
                lblValuesSummary.Text = "Marca los valores a resaltar";
                lblValuesSummary.Foreground = WpfBrushes.Crimson;
                btnApply.IsEnabled = false;
                return;
            }

            if (nonEmptyUnchecked == 0 && _allValues.Any(v => !v.IsEmpty))
            {
                lblValuesSummary.Text = $"{checkedTotal} resaltado(s) • 0 en entramado (desmarca algunos o usa 'Solo selección')";
                lblValuesSummary.Foreground = new WpfSolidBrush(WpfColor.FromRgb(180, 83, 9));
            }
            else
            {
                lblValuesSummary.Text = $"{checkedTotal} resaltado(s) • {nonEmptyUnchecked} valor(es) en entramado";
                lblValuesSummary.Foreground = new WpfSolidBrush(WpfColor.FromRgb(55, 65, 81));
            }

            btnApply.IsEnabled = true;
        }
        else
        {
            lblValuesSummary.Text = $"{checkedTotal} de {totalValues} valor(es) marcado(s)";
            lblValuesSummary.Foreground = checkedTotal > 0
                ? new WpfSolidBrush(WpfColor.FromRgb(55, 65, 81))
                : WpfBrushes.Crimson;
            btnApply.IsEnabled = checkedTotal > 0;
        }
    }

    private void SaveUiSelectionState()
    {
        if (_categories.Count > 0)
        {
            _uiState.CheckedCategoryIds = _categories
                .Where(c => c.IsChecked)
                .Select(c => c.Model.CategoryId.Value)
                .ToHashSet();
        }
        if (_allValues.Count > 0)
        {
            _uiState.ValueCheckOverrides = _allValues.ToDictionary(
                v => v.Model.Key,
                v => v.IsChecked,
                StringComparer.Ordinal);
        }
    }

    private void SaveCurrentSettings()
    {
        SaveUiSelectionState();
        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;

        var settings = new SelectionFilterSettings
        {
            Mode = rbModeHalftone.IsChecked == true
                ? SelectionFilterMode.HighlightHalftone
                : SelectionFilterMode.ColorizeByValue,
            EmptyTransparencyPercent = GetSelectedComboInt(cbEmptyTransparency, 80),
            ColorizeHighlightedInHalftoneMode = chkColorizeHighlighted.IsChecked == true,
            HalftoneTransparencyPercent = GetSelectedComboInt(cbHalftoneTransparency, 0),
            IncludeAllModelCategories = chkIncludeAllCategories.IsChecked == true,
            LastParameterName = selectedParam?.Name ?? SelectionFilterSettingsStore.Load().LastParameterName
        };

        SelectionFilterSettingsStore.Save(settings);
    }

    // -------------------------------------------------------------------------
    // Eventos de UI
    // -------------------------------------------------------------------------

    private void BtnPickElements_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        Action = SelectionFilterWindowAction.PickElements;
        DialogResult = false;
        Close();
    }

    private void TxtParamSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        lblParamSearchHint.Visibility = string.IsNullOrEmpty(txtParamSearch.Text)
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;

        if (_isInitializing) return;
        ApplyParameterFilter();
    }

    private void LstParameters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _uiState.CheckedCategoryIds = null;
        _uiState.ValueCheckOverrides = null;
        RefreshCategoriesForSelectedParameter();
    }

    private void ChkIncludeAllCategories_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SaveUiSelectionState();
        RefreshCategoriesForSelectedParameter();
    }

    private void CategoryCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressCategoryRefresh) return;
        SaveUiSelectionState();
        RefreshValuesForSelectedCategories();
    }

    private void BtnCatsAll_Click(object sender, RoutedEventArgs e)
    {
        _suppressCategoryRefresh = true;
        foreach (var c in _categories) c.IsChecked = true;
        _suppressCategoryRefresh = false;
        RefreshValuesForSelectedCategories();
    }

    private void BtnCatsNone_Click(object sender, RoutedEventArgs e)
    {
        _suppressCategoryRefresh = true;
        foreach (var c in _categories) c.IsChecked = false;
        _suppressCategoryRefresh = false;
        RefreshValuesForSelectedCategories();
    }

    private void BtnCatsSelectionOnly_Click(object sender, RoutedEventArgs e)
    {
        _suppressCategoryRefresh = true;
        foreach (var c in _categories) c.IsChecked = c.Model.IsFromSelection;
        _suppressCategoryRefresh = false;
        RefreshValuesForSelectedCategories();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        UpdateModeSubOptionsVisibility();
        UpdateActionButtonsState();
    }

    private void ChkColorizeHighlighted_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        UpdateModeSubOptionsVisibility();
        UpdateActionButtonsState();
    }

    private void TxtValueSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        lblValueSearchHint.Visibility = string.IsNullOrEmpty(txtValueSearch.Text)
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;

        if (_isInitializing) return;
        ApplyValuesSearchFilter();
    }

    private void ValueCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        UpdateActionButtonsState();
    }

    private void BtnValsAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var v in _filteredValues) v.IsChecked = true;
        UpdateActionButtonsState();
    }

    private void BtnValsNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var v in _filteredValues) v.IsChecked = false;
        UpdateActionButtonsState();
    }

    private void BtnValsSelectionOnly_Click(object sender, RoutedEventArgs e)
    {
        foreach (var v in _allValues)
        {
            v.IsChecked = v.IsInInitialSelection;
        }
        UpdateActionButtonsState();
    }

    private void BtnShuffleColors_Click(object sender, RoutedEventArgs e)
    {
        _uiState.PaletteOffset += 7;
        int idx = 0;
        foreach (var v in _allValues)
        {
            if (v.IsEmpty) continue;
            var (r, g, b) = SelectionFilterHandler.GetPaletteColor(idx++, _uiState.PaletteOffset);
            v.ApplyColor(r, g, b);
        }
    }

    private void BtnCycleValueColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ValueItemVm vm)
        {
            vm.CycleColor();
        }
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        var selectedParam = (lstParameters.SelectedItem as ParameterItemVm)?.Model;
        if (selectedParam == null)
        {
            TaskDialog.Show("BIM Suite - Filtro por selección", "Selecciona primero un parámetro.");
            return;
        }

        var checkedCats = _categories.Where(c => c.IsChecked).Select(c => c.Model.CategoryId).ToList();
        if (checkedCats.Count == 0)
        {
            TaskDialog.Show("BIM Suite - Filtro por selección", "Marca al menos una categoría.");
            return;
        }

        SaveCurrentSettings();

        BuiltRequest = new SelectionFilterRequest
        {
            Parameter = selectedParam,
            CategoryIds = checkedCats,
            AllValues = _allValues.Select(v => v.Model).ToList(),
            Mode = rbModeHalftone.IsChecked == true
                ? SelectionFilterMode.HighlightHalftone
                : SelectionFilterMode.ColorizeByValue,
            EmptyTransparencyPercent = GetSelectedComboInt(cbEmptyTransparency, 80),
            ColorizeHighlightedInHalftoneMode = chkColorizeHighlighted.IsChecked == true,
            HalftoneTransparencyPercent = GetSelectedComboInt(cbHalftoneTransparency, 0),
            EnableTemporaryViewProperties = false
        };

        Action = SelectionFilterWindowAction.ApplyFilters;
        DialogResult = true;
        Close();
    }

    private void BtnRemoveFilters_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        Action = SelectionFilterWindowAction.RemoveFilters;
        DialogResult = false;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        Action = SelectionFilterWindowAction.Cancel;
        DialogResult = false;
        Close();
    }

    private static void SelectComboItemByTag(System.Windows.Controls.ComboBox cb, int targetValue, int fallbackValue)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int val) && val == targetValue)
            {
                cb.SelectedItem = item;
                return;
            }
        }
        foreach (ComboBoxItem item in cb.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int val) && val == fallbackValue)
            {
                cb.SelectedItem = item;
                return;
            }
        }
    }

    private static int GetSelectedComboInt(System.Windows.Controls.ComboBox cb, int fallback)
    {
        if (cb.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int val))
        {
            return val;
        }
        return fallback;
    }
}

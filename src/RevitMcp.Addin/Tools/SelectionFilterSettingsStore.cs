using System;
using System.IO;
using System.Text.Json;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Almacena y recupera la última configuración usada en "Filtro por selección"
/// en memoria de sesión y en AppData\RevitMcp\SelectionFilterSettings.json.
/// </summary>
public static class SelectionFilterSettingsStore
{
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RevitMcp");

    private static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "SelectionFilterSettings.json");

    private static SelectionFilterSettings? _sessionSettings;

    public static void Save(SelectionFilterSettings settings)
    {
        if (settings == null) return;

        _sessionSettings = new SelectionFilterSettings
        {
            Mode = settings.Mode,
            EmptyTransparencyPercent = Math.Clamp(settings.EmptyTransparencyPercent, 0, 100),
            ColorizeHighlightedInHalftoneMode = settings.ColorizeHighlightedInHalftoneMode,
            HalftoneTransparencyPercent = Math.Clamp(settings.HalftoneTransparencyPercent, 0, 100),
            IncludeAllModelCategories = settings.IncludeAllModelCategories,
            LastParameterName = settings.LastParameterName
        };

        try
        {
            if (!Directory.Exists(SettingsDirectory))
            {
                Directory.CreateDirectory(SettingsDirectory);
            }

            var json = JsonSerializer.Serialize(_sessionSettings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Fallback silencioso
        }
    }

    public static SelectionFilterSettings Load()
    {
        if (_sessionSettings != null)
        {
            return _sessionSettings;
        }

        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<SelectionFilterSettings>(json);
                if (loaded != null)
                {
                    loaded.EmptyTransparencyPercent = Math.Clamp(loaded.EmptyTransparencyPercent, 0, 100);
                    loaded.HalftoneTransparencyPercent = Math.Clamp(loaded.HalftoneTransparencyPercent, 0, 100);
                    _sessionSettings = loaded;
                    return _sessionSettings;
                }
            }
        }
        catch
        {
            // Ignorar archivo corrupto
        }

        _sessionSettings = new SelectionFilterSettings();
        return _sessionSettings;
    }
}

using System;
using System.IO;
using System.Text.Json;

namespace RevitMcp.Addin.Tools;

/// <summary>
/// Persiste la última configuración usada en "Seleccionar por parámetro"
/// en sesión y en AppData\RevitMcp\SelectByParameterSettings.json.
/// </summary>
public static class SelectByParameterSettingsStore
{
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RevitMcp");

    private static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "SelectByParameterSettings.json");

    private static SelectByParameterSettings? _sessionSettings;

    public static void Save(SelectByParameterSettings settings)
    {
        if (settings == null) return;

        _sessionSettings = new SelectByParameterSettings
        {
            Scope = settings.Scope,
            CombineMode = settings.CombineMode,
            CloseOnSelect = settings.CloseOnSelect,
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

    public static SelectByParameterSettings Load()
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
                var loaded = JsonSerializer.Deserialize<SelectByParameterSettings>(json);
                if (loaded != null)
                {
                    _sessionSettings = loaded;
                    return _sessionSettings;
                }
            }
        }
        catch
        {
            // Ignorar archivo corrupto
        }

        _sessionSettings = new SelectByParameterSettings();
        return _sessionSettings;
    }
}

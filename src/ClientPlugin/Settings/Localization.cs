using System;
using System.Collections.Generic;
using VRage;
using VRage.Game.Localization;
using VRage.Utils;

namespace SeXray.Settings;

/// <summary>
/// Localizes the plugin's own settings dialog through the game's .resx loader.
/// Pulsar has no localization API, so the plugin registers its own strings in
/// <see cref="MyTexts"/> and reloads them whenever the dialog is opened.
/// </summary>
public static class Localization
{
    private const string SettingsTitleKey = "Sexray_Settings_Title";

    private static readonly Dictionary<string, string> Fallback =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SettingsTitleKey] = "SeXray Settings",
            ["Sexray_Overlay_Toggle_Label"] = "Toggle overlay",
            ["Sexray_Overlay_Toggle_Description"] =
                "Key combination that turns the SeXray ore overlay on and off. "
                + "Right-click the button to unbind it.",
            ["Sexray_Unbind_Title"] = "UNBIND CONTROL",
            ["Sexray_Unbind_Message"] = "Are you sure?",
            ["Sexray_Unbind_Confirm"] = "Confirm",
            ["Sexray_Unbind_Cancel"] = "Cancel",
        };

    private static string folder;
    private static bool loaded;
    private static MyLanguagesEnum loadedLanguage;

    /// <summary>Remembers the resolved asset folder, usually called by Pulsar.</summary>
    public static void SetFolder(string path)
    {
        folder = string.IsNullOrEmpty(path) ? null : path;
        loaded = false;

        if (folder == null)
            MyLog.Default.Warning($"{Plugin.Name}: localization asset folder is missing");
        else
            MyLog.Default.WriteLine($"{Plugin.Name}: localization folder: {folder}");
    }

    /// <summary>Loads the plugin's .resx strings for the current game language.</summary>
    public static void Reload()
    {
        loaded = false;
        EnsureLoaded();
    }

    /// <summary>Returns the translated text, or the key itself when nothing matches.</summary>
    public static string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
            return key;

        EnsureLoaded();

        var id = MyStringId.GetOrCompute(key);
        if (MyTexts.Exists(id))
            return MyTexts.GetString(id);

        return Fallback.TryGetValue(key, out var text) ? text : key;
    }

    private static void EnsureLoaded()
    {
        var language = MyLanguage.Instance.CurrentLanguage;

        // MyTexts.Clear() runs when the game language changes and drops our keys,
        // so a missing sentinel means the strings must be loaded again.
        if (loaded
            && language == loadedLanguage
            && MyTexts.Exists(MyStringId.GetOrCompute(SettingsTitleKey)))
            return;

        Load(language);
    }

    private static void Load(MyLanguagesEnum language)
    {
        loaded = true;
        loadedLanguage = language;

        if (folder == null)
            return;

        try
        {
            var description = MyTexts.Languages[language];
            MyTexts.LoadTexts(folder, description.CultureName, description.SubcultureName);
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: localization loaded for {description.FullCultureName}"
            );
        }
        catch (Exception e)
        {
            MyLog.Default.Error($"{Plugin.Name}: failed to load localization: {e}");
        }
    }
}

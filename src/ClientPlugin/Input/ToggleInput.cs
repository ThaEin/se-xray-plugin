using Sandbox.Game.Gui;
using Sandbox.Graphics.GUI;
using VRage.Input;
using VRage.Utils;

namespace SeXray.Input;

/// <summary>
/// The configured key combination toggles only the overlay drawn by this plugin.
/// Vanilla HUD labels are untouched.
/// </summary>
public static class ToggleInput
{
    /// <summary>Whether the plugin's own overlay is currently enabled.</summary>
    public static bool Enabled { get; private set; } = true;

    public static void HandleInput()
    {
        var input = MyInput.Static;
        if (input == null || !GameplayHasFocus())
            return;

        if (!Config.Current.ToggleOverlay.HasPressed(input))
            return;

        Enabled = !Enabled;
        MyLog.Default.WriteLine(
            $"{Plugin.Name}: overlay {(Enabled ? "on" : "off")} "
            + $"({Config.Current.ToggleOverlay})"
        );
    }

    // Do not toggle from dialog screens, the chat, or the main menu.
    private static bool GameplayHasFocus()
    {
        var focused = MyScreenManager.LastScreenWithFocus;
        return focused == null || focused == MyGuiScreenGamePlay.Static;
    }
}

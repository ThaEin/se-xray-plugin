using VRage.Input;
using VRage.Utils;

namespace SeXray.Input;

/// <summary>
/// Ctrl+X toggles only the overlay drawn by this plugin. Vanilla HUD labels are untouched.
/// </summary>
public static class ToggleInput
{
    /// <summary>Whether the plugin's own overlay is currently enabled.</summary>
    public static bool Enabled { get; private set; } = true;

    public static void HandleInput()
    {
        var input = MyInput.Static;
        if (input == null)
            return;

        if (!input.IsAnyCtrlKeyPressed() || !input.IsNewKeyPressed(MyKeys.X))
            return;

        Enabled = !Enabled;
        MyLog.Default.WriteLine($"{Plugin.Name}: overlay {(Enabled ? "on" : "off")}");
    }
}

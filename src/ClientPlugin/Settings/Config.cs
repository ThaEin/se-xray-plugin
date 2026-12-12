using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SeXray.Settings;
using SeXray.Settings.Elements;
using SeXray.Settings.Tools;
using VRage.Input;

namespace SeXray;

public class Config : INotifyPropertyChanged
{
    // Alt+X: Ctrl+X is the game's own CUT_OBJECT binding, so the default must
    // not use it. Vanilla bindings only ever use one modifier.
    private Binding toggleOverlay = new Binding(MyKeys.X, alt: true);

    // Attribute arguments must be constants, so these are .resx keys. They are
    // translated by KeybindAttribute when the dialog is built.
    [Keybind("Sexray_Overlay_Toggle_Label", "Sexray_Overlay_Toggle_Description")]
    public Binding ToggleOverlay
    {
        get => toggleOverlay;
        set => SetField(ref toggleOverlay, value);
    }

    public static readonly Config Default = new Config();
    public static readonly Config Current = ConfigStorage.Load();

    public event PropertyChangedEventHandler PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Sandbox.Game.Gui;
using Sandbox.Graphics.GUI;
using SeXray.Settings.Tools;
using VRage;
using VRage.Game;
using VRage.Input;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace SeXray.Settings.Elements;

internal class KeybindAttribute : Attribute, IElement
{
    public readonly string Label;
    public readonly string Description;
    public string EnabledBy { get; }

    private Func<Binding> propertyGetter;
    private Action<Binding> propertySetter;
    private MyGuiControlCheckbox ctrlCheckbox;
    private MyGuiControlCheckbox altCheckbox;
    private MyGuiControlCheckbox shiftCheckbox;

    public KeybindAttribute(string label = null, string description = null, string enabledBy = null)
    {
        Label = label;
        Description = description;
        EnabledBy = enabledBy;
    }

    public List<Control> GetControls(
        string name,
        Func<object> propertyGetter,
        Action<object> propertySetter
    )
    {
        this.propertyGetter = () => (Binding)propertyGetter();
        this.propertySetter = b => propertySetter(b);

        var binding = this.propertyGetter();

        var labelText =
            Label != null ? Localization.Get(Label) : Tools.Tools.GetLabelOrDefault(name);
        var description = Description != null ? Localization.Get(Description) : null;

        var label = new MyGuiControlLabel(text: labelText);

        var ctrl = new MyGuiControlCheckbox(isChecked: binding.Ctrl, toolTip: "Ctrl");
        var alt = new MyGuiControlCheckbox(isChecked: binding.Alt, toolTip: "Alt");
        var shift = new MyGuiControlCheckbox(isChecked: binding.Shift, toolTip: "Shift");

        ctrlCheckbox = ctrl;
        altCheckbox = alt;
        shiftCheckbox = shift;

        ctrl.IsCheckedChanged += (cb) =>
        {
            var b = this.propertyGetter();
            b.Ctrl = cb.IsChecked;
            this.propertySetter(b);
        };

        alt.IsCheckedChanged += (cb) =>
        {
            var b = this.propertyGetter();
            b.Alt = cb.IsChecked;
            this.propertySetter(b);
        };

        shift.IsCheckedChanged += (cb) =>
        {
            var b = this.propertyGetter();
            b.Shift = cb.IsChecked;
            this.propertySetter(b);
        };

        var control = new MyControl(
            MyStringId.GetOrCompute($"{name.Replace(" ", "")}Keybind"),
            MyStringId.GetOrCompute(name),
            MyGuiControlTypeEnum.General,
            null,
            binding.Key,
            keyModifiers: ToModifiers(binding)
        );

        StringBuilder output = null;
        control.AppendBoundButtonNames(ref output, MyGuiInputDeviceEnum.Keyboard);
        MyControl.AppendUnknownTextIfNeeded(
            ref output,
            MyTexts.GetString(MyCommonTexts.UnknownControl_None)
        );

        var button = new MyGuiControlButton(
            text: output,
            onButtonClick: OnRebindClick,
            onSecondaryButtonClick: OnUnbindClick,
            toolTip: description
        )
        {
            VisualStyle = MyGuiControlButtonStyleEnum.ControlSetting,
            UserData = new ControlButtonData(control, MyGuiInputDeviceEnum.Keyboard),
        };

        return new List<Control>()
        {
            new Control(label, minWidth: Control.LabelMinWidth),
            new Control(button),
            new Control(ctrl, offset: new Vector2(0f, -0.0025f)),
            new Control(alt, offset: new Vector2(0f, -0.0025f)),
            new Control(shift, offset: new Vector2(0f, -0.0025f)),
        };
    }

    public List<Type> SupportedTypes { get; } = new List<Type>() { typeof(Binding) };

    private class ControlButtonData
    {
        public readonly MyControl Control;
        public readonly MyGuiInputDeviceEnum Device;

        public ControlButtonData(MyControl control, MyGuiInputDeviceEnum device)
        {
            Control = control;
            Device = device;
        }
    }

    private void OnRebindClick(MyGuiControlButton button)
    {
        var userData = (ControlButtonData)button.UserData;
        var messageText = MyCommonTexts.AssignControlKeyboard;
        if (userData.Device == MyGuiInputDeviceEnum.Mouse)
            messageText = MyCommonTexts.AssignControlMouse;

        // KEEN!!! MyGuiScreenOptionsMouseKeyboard.MyGuiControlAssignKeyMessageBox is PRIVATE!
        var screenClass = typeof(MyGuiScreenOptionsMouseKeyboard).GetNestedType(
            "MyGuiControlAssignKeyMessageBox",
            System.Reflection.BindingFlags.NonPublic
        );

        var editBindingDialog = (MyGuiScreenBase)
            Activator.CreateInstance(
                screenClass,
                System.Reflection.BindingFlags.CreateInstance,
                null,
                new object[] { userData.Device, userData.Control, messageText },
                null
            );

        editBindingDialog.Closed += (s, isUnloading) => StoreControl(button);
        MyGuiSandbox.AddScreen(editBindingDialog);
    }

    private void OnUnbindClick(MyGuiControlButton button)
    {
        void Callback(MyGuiScreenMessageBox.ResultEnum result)
        {
            if (result == MyGuiScreenMessageBox.ResultEnum.NO)
                return;

            var userData = (ControlButtonData)button.UserData;
            userData.Control.SetControl(userData.Device, MyKeys.None);

            StoreControl(button);
        }

        MyGuiScreenBase alert = MyGuiSandbox.CreateMessageBox(
            MyMessageBoxStyleEnum.Info,
            buttonType: MyMessageBoxButtonsType.YES_NO,
            messageText: new StringBuilder(Localization.Get("Sexray_Unbind_Message")),
            messageCaption: new StringBuilder(Localization.Get("Sexray_Unbind_Title")),
            yesButtonText: MyStringId.GetOrCompute(Localization.Get("Sexray_Unbind_Confirm")),
            noButtonText: MyStringId.GetOrCompute(Localization.Get("Sexray_Unbind_Cancel")),
            callback: Callback
        );

        MyGuiSandbox.AddScreen(alert);
    }

    private void StoreControl(MyGuiControlButton button)
    {
        StringBuilder output = null;
        var userData = (ControlButtonData)button.UserData;
        userData.Control.AppendBoundButtonNames(ref output, userData.Device);

        // The vanilla assign-key dialog stores the key and the pressed modifiers separately.
        // Reading only the key would silently drop Ctrl/Alt/Shift chosen while assigning.
        var modifiers = userData.Control.GetKeyboardModifier();

        var binding = propertyGetter();
        binding.Key = userData.Control.GetKeyboardControl();
        binding.Ctrl = HasCtrl(modifiers);
        binding.Alt = HasAlt(modifiers);
        binding.Shift = HasShift(modifiers);
        propertySetter(binding);

        SetChecked(ctrlCheckbox, binding.Ctrl);
        SetChecked(altCheckbox, binding.Alt);
        SetChecked(shiftCheckbox, binding.Shift);

        MyControl.AppendUnknownTextIfNeeded(
            ref output,
            MyTexts.GetString(MyCommonTexts.UnknownControl_None)
        );
        button.Text = output.ToString();
        output.Clear();
    }

    private static void SetChecked(MyGuiControlCheckbox checkbox, bool value)
    {
        if (checkbox != null && checkbox.IsChecked != value)
            checkbox.IsChecked = value;
    }

    private static MyKeyboardModifiers ToModifiers(Binding binding)
    {
        var modifiers = MyKeyboardModifiers.None;
        if (binding.Ctrl)
            modifiers |= MyKeyboardModifiers.Control;
        if (binding.Alt)
            modifiers |= MyKeyboardModifiers.Alt;
        if (binding.Shift)
            modifiers |= MyKeyboardModifiers.Shift;
        return modifiers;
    }

    private static bool HasCtrl(MyKeyboardModifiers modifiers) =>
        (modifiers
            & (
                MyKeyboardModifiers.Control
                | MyKeyboardModifiers.LeftControl
                | MyKeyboardModifiers.RightControl
            )
        ) != 0;

    private static bool HasAlt(MyKeyboardModifiers modifiers) =>
        (modifiers
            & (MyKeyboardModifiers.Alt | MyKeyboardModifiers.LeftAlt | MyKeyboardModifiers.RightAlt)
        ) != 0;

    private static bool HasShift(MyKeyboardModifiers modifiers) =>
        (modifiers
            & (
                MyKeyboardModifiers.Shift
                | MyKeyboardModifiers.LeftShift
                | MyKeyboardModifiers.RightShift
            )
        ) != 0;
}

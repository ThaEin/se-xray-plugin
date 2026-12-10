using System;
using System.Collections.Generic;
using Sandbox;
using Sandbox.Graphics.GUI;
using VRageMath;

namespace SeXray.Settings;

internal class SettingsScreen : MyGuiScreenBase
{
    private readonly Func<string> getFriendlyName;
    public Func<List<MyGuiControlBase>> GetControls;
    public Action UpdateControls;

    // Resolved at every call, so the caption follows the current game language.
    public override string GetFriendlyName() => getFriendlyName();

    public SettingsScreen(
        Func<string> getFriendlyName,
        Func<List<MyGuiControlBase>> getControls,
        Action updateControls,
        Vector2? position = null,
        Vector2? size = null
    )
        : base(
            position ?? new Vector2(0.5f, 0.5f),
            MyGuiConstants.SCREEN_BACKGROUND_COLOR,
            size ?? new Vector2(0.3f, 0.42f),
            false,
            null,
            MySandboxGame.Config.UIBkOpacity,
            MySandboxGame.Config.UIOpacity
        )
    {
        this.getFriendlyName = getFriendlyName;
        GetControls = getControls;
        UpdateControls = updateControls;

        EnabledBackgroundFade = true;
        m_closeOnEsc = true;
        m_drawEvenWithoutFocus = true;
        CanHideOthers = true;
        CanBeHidden = true;
        CloseButtonEnabled = true;
    }

    public void UpdateSize(Vector2 screenSize)
    {
        Size = screenSize;
        CloseButtonEnabled = CloseButtonEnabled; // Force close button to update
    }

    public override void LoadContent()
    {
        base.LoadContent();
        RecreateControls(true);
    }

    public override bool Update(bool hasFocus)
    {
        UpdateControls();
        return base.Update(hasFocus);
    }

    public override void OnRemoved()
    {
        ConfigStorage.Save(Config.Current);
        base.OnRemoved();
    }

    public override void RecreateControls(bool constructor)
    {
        base.RecreateControls(constructor);
        AddCaption(Name);

        foreach (var item in GetControls())
        {
            Controls.Add(item);
        }
    }
}

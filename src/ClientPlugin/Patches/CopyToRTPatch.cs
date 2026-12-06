using HarmonyLib;
using SeXray.Rendering;
using VRage.Render11.Resources;
using VRageRender;

namespace SeXray.Patches;

/// <summary>
/// The final LDR copy into the main backbuffer happens inside DrawGameScene,
/// after tonemapping, FXAA and chromatic aberration, and before the sprite pass
/// that draws the vanilla HUD labels. That makes it the natural place for the
/// post-tonemap overlay.
/// </summary>
[HarmonyPatch(typeof(MyCopyToRT), nameof(MyCopyToRT.Run))]
internal static class CopyToRTPatch
{
    [HarmonyPostfix]
    private static void Postfix(IRtvBindable destination)
    {
        if (!ReferenceEquals(destination, MyRender11.Backbuffer))
            return;

        OreVoxelRenderer.Draw(MyRender11.RC, destination);
    }
}

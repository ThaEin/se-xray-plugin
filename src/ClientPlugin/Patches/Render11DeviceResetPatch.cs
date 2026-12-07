using HarmonyLib;
using SeXray.Rendering;
using VRageRender;

namespace SeXray.Patches;

/// <summary>
/// The game's shader registry recompiles our pixel shader after a device reset on its own.
/// Hook kept so future plugin-owned GPU resources can be invalidated here.
/// </summary>
[HarmonyPatch(typeof(MyRender11), "OnDeviceReset")]
public static class Render11DeviceResetPatch
{
    public static void Postfix()
    {
        OreVoxelRenderer.OnDeviceReset();
        TerrainStencil.OnDeviceReset();
    }
}

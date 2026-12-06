using HarmonyLib;
using SeXray.Rendering;
using VRage.Render11.RenderContext;
using VRageRender;

namespace SeXray.Patches;

/// <summary>
/// Draws the ore overlay right after the atmosphere in the transparent stage.
/// RenderGBuffer is called for the main view only; the render context passed in may be a
/// deferred context on a worker thread, so the draw must stay confined to it.
/// </summary>
[HarmonyPatch(typeof(MyAtmosphereRenderer), nameof(MyAtmosphereRenderer.RenderGBuffer))]
public static class AtmosphereRendererPatch
{
    public static void Postfix(MyRenderContext rc)
    {
        OreXrayRenderer.Draw(rc);
    }
}

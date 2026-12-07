using System;
using HarmonyLib;
using SharpDX.Direct3D11;
using SeXray.Rendering;
using VRage.Render11.GeometryStage2.RenderPass;
using VRage.Render11.RenderContext;
using VRage.Render11.RenderContext.Internal;
using VRage.Render11.Resources;
using VRage.Utils;
using VRageRender;
using VRageRender.Import;

namespace SeXray.Patches;

/// <summary>
/// Legacy GeometryStage GBuffer pass: this is where planet and asteroid voxel
/// cells are rasterized. Mark them as terrain, everything else as not terrain.
/// </summary>
[HarmonyPatch(typeof(MyGBufferPass), "RecordCommandsInternal", new[] { typeof(MyRenderableProxy) })]
internal static class TerrainStencilVoxelPatch
{
    private static void Prefix(MyRenderableProxy proxy)
    {
        TerrainStencil.Enter(IsTerrain(proxy.Technique));
    }

    private static void Postfix()
    {
        TerrainStencil.Exit();
    }

    private static bool IsTerrain(MyMeshDrawTechnique technique)
    {
        return technique == MyMeshDrawTechnique.VOXEL_MAP
            || technique == MyMeshDrawTechnique.VOXEL_MAP_SINGLE
            || technique == MyMeshDrawTechnique.VOXEL_MAP_MULTI;
    }
}

/// <summary>
/// GeometryStage2 main GBuffer pass: all opaque models (grids, ships, tools,
/// characters, trees). They must clear the terrain bit where they are visible.
/// </summary>
[HarmonyPatch(typeof(MyGBufferRenderPass), "DrawInstanceLodGroup")]
internal static class TerrainStencilModelPatch
{
    private static void Prefix()
    {
        TerrainStencil.Enter(false);
    }

    private static void Postfix()
    {
        TerrainStencil.Exit();
    }
}

/// <summary>
/// Foliage is rendered into the main GBuffer by its own pass after the
/// GeometryStage draws. It is geometry, not ground, so it clears the bit.
/// </summary>
[HarmonyPatch(typeof(MyFoliageRenderingPass), "Render")]
internal static class TerrainStencilFoliagePatch
{
    private static void Prefix()
    {
        TerrainStencil.Enter(false);
    }

    private static void Postfix()
    {
        TerrainStencil.Exit();
    }
}

/// <summary>
/// Single choke point for depth-stencil state changes. While a GBuffer pass is
/// being recorded, depth-writing states are swapped for a copy that also
/// replaces our stencil bit with 1 (terrain) or 0 (everything else).
///
/// The replacement is applied through the render context's own state cache so
/// later state changes by the game keep working. Calling the original method
/// directly is not safe here: Harmony has already redirected it.
/// </summary>
[HarmonyPatch(typeof(MyRenderContext), nameof(MyRenderContext.SetDepthStencilState))]
internal static class TerrainStencilStatePatch
{
    private static AccessTools.FieldRef<MyRenderContext, MyRenderContextState> s_stateField;
    private static bool s_stateFieldResolved;
    private static bool s_failed;

    private static bool Prefix(MyRenderContext __instance, IDepthStencilState dss)
    {
        if (s_failed || !TerrainStencil.IsActive)
            return true;

        if (!EnsureStateField())
            return true;

        if (
            !TerrainStencil.TryGetSubstitute(
                dss,
                out IDepthStencilState substitute,
                out int stencilRef
            )
        )
            return true;

        DepthStencilState resource = ((IDepthStencilStateInternal)substitute).Resource;
        s_stateField(__instance).SetDepthStencilState(resource, stencilRef);
        return false;
    }

    private static bool EnsureStateField()
    {
        if (s_stateFieldResolved)
            return s_stateField != null;

        s_stateFieldResolved = true;

        try
        {
            s_stateField = AccessTools.FieldRefAccess<MyRenderContext, MyRenderContextState>(
                "m_state"
            );
        }
        catch (Exception e)
        {
            s_failed = true;
            MyLog.Default.Error(
                $"{Plugin.Name}: failed to hook the render context state, "
                    + $"terrain masking is disabled: {e}"
            );
        }

        return s_stateField != null;
    }
}

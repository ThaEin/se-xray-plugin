using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SeXray.Rendering;
using VRage.Render11.GeometryStage2.RenderPass;
using VRage.Render11.RenderContext;
using VRageRender;
using VRageRender.Import;

namespace SeXray.Patches;

/// <summary>
/// Legacy GeometryStage GBuffer pass: this is where planet and asteroid voxel
/// cells are rasterized. Mark them as terrain, everything else as not terrain.
///
/// The depth-stencil state is set inside the pass, and that call site is
/// inlined by the JIT, so patching MyRenderContext.SetDepthStencilState never
/// sees it. A transpiler rewrites the call in this caller instead.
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

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        return ReplaceStateCalls(instructions);
    }

    private static bool IsTerrain(MyMeshDrawTechnique technique)
    {
        return technique == MyMeshDrawTechnique.VOXEL_MAP
            || technique == MyMeshDrawTechnique.VOXEL_MAP_SINGLE
            || technique == MyMeshDrawTechnique.VOXEL_MAP_MULTI;
    }

    internal static IEnumerable<CodeInstruction> ReplaceStateCalls(
        IEnumerable<CodeInstruction> instructions
    )
    {
        MethodInfo setState = AccessTools.Method(
            typeof(MyRenderContext),
            nameof(MyRenderContext.SetDepthStencilState)
        );
        MethodInfo helper = AccessTools.Method(
            typeof(TerrainStencil),
            nameof(TerrainStencil.ApplyDepthStencilState)
        );

        var result = new List<CodeInstruction>(instructions);
        foreach (CodeInstruction instruction in result)
        {
            if (instruction.Calls(setState))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = helper;
            }
        }

        return result;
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

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        return TerrainStencilVoxelPatch.ReplaceStateCalls(instructions);
    }
}

/// <summary>
/// Foliage is rendered into the main GBuffer by its own pass after the
/// GeometryStage draws. It is geometry, not ground, so it clears the bit.
/// The state is set in Begin(), which runs while Render()'s scope is active.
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

[HarmonyPatch(typeof(MyFoliageRenderingPass), "Begin")]
internal static class TerrainStencilFoliageBeginPatch
{
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        return TerrainStencilVoxelPatch.ReplaceStateCalls(instructions);
    }
}

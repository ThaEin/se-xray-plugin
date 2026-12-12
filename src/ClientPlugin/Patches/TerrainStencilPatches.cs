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
/// sees it. A transpiler wraps the call in this caller instead, leaving the
/// call itself in place for other transpilers that look for it.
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
        return WrapStateCalls(instructions, "MyGBufferPass.RecordCommandsInternal");
    }

    private static bool IsTerrain(MyMeshDrawTechnique technique)
    {
        return technique == MyMeshDrawTechnique.VOXEL_MAP
            || technique == MyMeshDrawTechnique.VOXEL_MAP_SINGLE
            || technique == MyMeshDrawTechnique.VOXEL_MAP_MULTI;
    }

    /// <summary>
    /// Wraps the state and the reference arguments of every
    /// <c>SetDepthStencilState(state, 0)</c> call, so the call instruction is
    /// left untouched. Replacing the call would hide it from other transpilers
    /// patching the same method, for example CheezecakeSEVR's lens mask.
    /// </summary>
    internal static IEnumerable<CodeInstruction> WrapStateCalls(
        IEnumerable<CodeInstruction> instructions,
        string site
    )
    {
        MethodInfo setState = AccessTools.Method(
            typeof(MyRenderContext),
            nameof(MyRenderContext.SetDepthStencilState)
        );
        MethodInfo substitute = AccessTools.Method(
            typeof(TerrainStencil),
            nameof(TerrainStencil.SubstituteState)
        );
        MethodInfo adjustRef = AccessTools.Method(
            typeof(TerrainStencil),
            nameof(TerrainStencil.AdjustStencilRef)
        );

        var result = new List<CodeInstruction>();
        int calls = 0;
        int wrapped = 0;

        foreach (CodeInstruction instruction in instructions)
        {
            if (!instruction.Calls(setState))
            {
                result.Add(instruction);
                continue;
            }

            calls++;

            // The arguments are pushed in order: the state, then the reference.
            // Only a constant zero reference can be redirected; any other value
            // means someone else is using the stencil here.
            if (result.Count > 0 && IsZeroReference(result[result.Count - 1]))
            {
                result.Insert(
                    result.Count - 1,
                    new CodeInstruction(OpCodes.Call, substitute)
                );
                result.Add(new CodeInstruction(OpCodes.Call, adjustRef));
                wrapped++;
            }

            result.Add(instruction);
        }

        if (calls == 0 || wrapped < calls)
            TerrainStencil.LogCallSiteNotWrapped(site);

        return result;
    }

    private static bool IsZeroReference(CodeInstruction instruction)
    {
        if (instruction.opcode == OpCodes.Ldc_I4_0)
            return true;

        if (instruction.opcode == OpCodes.Ldc_I4_S && instruction.operand is sbyte small)
            return small == 0;

        return instruction.opcode == OpCodes.Ldc_I4
            && instruction.operand is int value
            && value == 0;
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
        return TerrainStencilVoxelPatch.WrapStateCalls(
            instructions,
            "MyGBufferRenderPass.DrawInstanceLodGroup"
        );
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
        return TerrainStencilVoxelPatch.WrapStateCalls(
            instructions,
            "MyFoliageRenderingPass.Begin"
        );
    }
}

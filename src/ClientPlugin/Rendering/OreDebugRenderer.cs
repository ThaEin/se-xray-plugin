using System;
using SeXray.Data;
using SeXray.Input;
using VRageMath;
using VRageRender;

namespace SeXray.Rendering;

/// <summary>
/// Temporary M3 visualization: draws the deposit volumes with the game's debug renderer.
/// Removed once the shader pass works. depthRead is false so the spheres show through terrain.
/// </summary>
public static class OreDebugRenderer
{
    private const int MaxDraw = 64;

    public static void Draw(OreSnapshot snapshot)
    {
        if (!ToggleInput.Enabled || snapshot == null)
            return;

        int count = Math.Min(snapshot.Count, MaxDraw);
        for (int i = 0; i < count; i++)
        {
            var deposit = snapshot.Deposits[i];
            var color = new Color(deposit.Color.X, deposit.Color.Y, deposit.Color.Z, 1f);
            MyRenderProxy.DebugDrawSphere(
                deposit.WorldPosition,
                deposit.Radius,
                color,
                alpha: 0.25f,
                depthRead: false,
                smooth: false,
                cull: false
            );
        }
    }
}

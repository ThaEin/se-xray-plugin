using VRage.Render11.RenderContext;
using VRage.Render11.Resources;

namespace SeXray.Rendering;

/// <summary>
/// Render-thread side of the voxel overlay.
///
/// Stage 1 only publishes the voxel grids; drawing is intentionally disabled
/// until the fullscreen raymarch pass lands in the next step.
/// </summary>
public static class OreVoxelRenderer
{
    private static volatile string s_shaderPath;

    public static void SetShaderPath(string path)
    {
        s_shaderPath = path;
    }

    public static void OnDeviceReset() { }

    public static void Draw(MyRenderContext rc, IRtvBindable destination) { }
}

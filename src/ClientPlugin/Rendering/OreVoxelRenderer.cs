using System;
using System.Runtime.InteropServices;
using SeXray.Data;
using SeXray.Input;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRage.Render11.RenderContext;
using VRage.Render11.Resources;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace SeXray.Rendering;

/// <summary>
/// Render-thread side of the voxel overlay: one fullscreen pixel shader that
/// marches a camera ray through the voxel texture. Runs after tonemapping,
/// directly over the final LDR backbuffer, so it never touches the game's
/// shared billboard pool or HDR targets.
/// </summary>
public static class OreVoxelRenderer
{
    private const int CbSlot = 8;
    private const int MaxCells = OreVoxelScene.MaxCells;
    private const int CellSize = OreVoxelScene.CellSizeVoxels;
    private const int TextureDepth = MaxCells * CellSize;
    private const int TextureSliceBytes = CellSize * CellSize;
    private const int TileGrid = 32;
    private const int TileCount = TileGrid * TileGrid;

    private const int ConstantsSize =
        16
        + 4 * 16
        + 16
        + 16
        + TileCount * 4 * 2
        + MaxCells * 16
        + MaxCells * 16 * 5
        + OreVoxelScene.PaletteSize * 16;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OreVoxelConstants
    {
        public Vector4 ProjParams;
        public Vector4 InvView0;
        public Vector4 InvView1;
        public Vector4 InvView2;
        public Vector4 InvView3;
        public Vector4 Params; // x = cell count, y = version, z = time, w = alpha
        public Vector4 ScreenRect; // min uv, max uv of all cells on screen
        public fixed uint TileMaskLow[TileCount]; // cells 0..31 per screen tile
        public fixed uint TileMaskHigh[TileCount]; // cells 32..63 per screen tile
        public fixed float Spheres[MaxCells * 4]; // camera-relative center + radius
        public fixed float Cells[MaxCells * 20];
        public fixed float Palette[OreVoxelScene.PaletteSize * 4];
    }

    private static readonly object InitLock = new();

    private static volatile string s_shaderPath;
    private static bool s_failed;
    private static bool s_shaderInitialized;
    private static MyPixelShaders.Id s_pixelShader;

    private static Texture3D s_texture;
    private static ShaderResourceView s_srv;
    private static byte[] s_uploadBuffer;
    private static int s_uploadedVersion = -1;
    private static bool s_loggedFirstDraw;

    public static void SetShaderPath(string path)
    {
        s_shaderPath = path;
    }

    public static void OnDeviceReset()
    {
        DisposeResources();
        s_uploadedVersion = -1;
    }

    public static void Draw(MyRenderContext rc, IRtvBindable destination)
    {
        if (s_failed)
            return;

        try
        {
            DrawInternal(rc, destination);
        }
        catch (Exception e)
        {
            s_failed = true;
            MyLog.Default.Error(
                $"{Plugin.Name}: voxel renderer failed, disabling for this session: {e}"
            );
        }
    }

    private static void DrawInternal(MyRenderContext rc, IRtvBindable destination)
    {
        if (!ToggleInput.Enabled)
            return;

        var scene = OreVoxelPublisher.Current;
        if (scene == null || scene.IsEmpty || scene.Cells.Length > MaxCells)
            return;

        var matrices = MyRender11.Environment.Matrices;

        // If no cell is in front of the camera, skip the pass entirely. When
        // only part of the screen is covered, the shader rejects the rest with
        // the same rectangle before touching the voxel data.
        if (!ComputeScreenRect(matrices, scene, out Vector4 screenRect))
            return;

        if (!EnsureShader())
            return;

        EnsureTexture();
        UploadVoxels(rc, scene);

        var constants = BuildConstants(matrices, scene, screenRect);

        rc.SetRtv(destination);
        rc.SetRasterizerState(MyRasterizerStateManager.NocullRasterizerState);
        rc.SetBlendState(MyBlendStateManager.BlendGui);
        rc.SetDepthStencilState(MyDepthStencilStateManager.IgnoreDepthStencil);

        IConstantBuffer cb = rc.GetObjectCB(ConstantsSize);
        var mapping = MyMapping.MapDiscard(rc, cb);
        mapping.WriteAndPosition(ref constants);
        mapping.Unmap();

        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, cb.Buffer);
        rc.DeviceContext.PixelShader.SetShaderResource(0, s_srv);
        rc.PixelShader.Set(s_pixelShader);

        if (!s_loggedFirstDraw)
        {
            s_loggedFirstDraw = true;
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: raymarch drawing {scene.Cells.Length} cells, "
                    + $"{scene.TotalVoxels} voxels, rect "
                    + $"({screenRect.X:F2},{screenRect.Y:F2})-({screenRect.Z:F2},{screenRect.W:F2})"
            );
        }

        MyScreenPass.DrawFullscreenQuad(rc);

        rc.DeviceContext.PixelShader.SetShaderResource(0, null);
        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, null);
        rc.SetRtvNull();
        rc.SetDepthStencilState(null);
        rc.SetBlendState(null);
        rc.SetRasterizerState(null);
    }

    private static bool ComputeScreenRect(
        MyEnvironmentMatrices matrices,
        OreVoxelScene scene,
        out Vector4 rect
    )
    {
        Matrix viewProjection = matrices.ViewProjectionAt0;
        float minU = float.MaxValue;
        float minV = float.MaxValue;
        float maxU = float.MinValue;
        float maxV = float.MinValue;
        bool anyFront = false;

        for (int i = 0; i < scene.Cells.Length; i++)
        {
            OreVoxelCell cell = scene.Cells[i];
            bool cellBehind = false;
            bool cellFront = false;

            for (int corner = 0; corner < 8; corner++)
            {
                float x = (corner & 1) != 0 ? CellSize : 0f;
                float y = (corner & 2) != 0 ? CellSize : 0f;
                float z = (corner & 4) != 0 ? CellSize : 0f;

                // Vector3D.Transform applies the perspective divide and returns
                // NDC, exactly like the game's own debug projection code.
                // ViewProjectionAt0 is camera-relative (its translation row is
                // zeroed), so subtract the camera before transforming.
                Vector3D world =
                    cell.WorldOrigin
                    + (Vector3D)cell.BasisX * x
                    + (Vector3D)cell.BasisY * y
                    + (Vector3D)cell.BasisZ * z;

                Vector3D relative = world - matrices.CameraPosition;
                Vector3D ndc = Vector3D.Transform(relative, viewProjection);
                if (ndc.Z <= 0.0 || ndc.Z >= 1.0)
                {
                    cellBehind = true;
                    continue;
                }

                cellFront = true;
                float u = (float)(ndc.X * 0.5 + 0.5);
                float v = (float)(ndc.Y * -0.5 + 0.5);
                minU = Math.Min(minU, u);
                minV = Math.Min(minV, v);
                maxU = Math.Max(maxU, u);
                maxV = Math.Max(maxV, v);
            }

            // A cell cut by the near plane can cover an arbitrary screen area.
            if (cellBehind && cellFront)
            {
                rect = new Vector4(0f, 0f, 1f, 1f);
                return true;
            }

            if (cellFront)
                anyFront = true;
        }

        if (!anyFront)
        {
            rect = default;
            return false;
        }

        const float margin = 0.01f;
        minU -= margin;
        minV -= margin;
        maxU += margin;
        maxV += margin;

        if (maxU < 0f || maxV < 0f || minU > 1f || minV > 1f)
        {
            rect = default;
            return false;
        }

        rect = new Vector4(minU, minV, maxU, maxV);
        return true;
    }

    private static unsafe void BuildTileMasks(
        ref OreVoxelConstants constants,
        MyEnvironmentMatrices matrices,
        OreVoxelScene scene
    )
    {
        Matrix viewProjection = matrices.ViewProjectionAt0;
        Vector3D camera = matrices.CameraPosition;

        fixed (uint* low = constants.TileMaskLow)
        fixed (uint* high = constants.TileMaskHigh)
        {
        for (int i = 0; i < scene.Cells.Length; i++)
        {
            OreVoxelCell cell = scene.Cells[i];
            float minU = float.MaxValue;
            float minV = float.MaxValue;
            float maxU = float.MinValue;
            float maxV = float.MinValue;
            bool anyFront = false;
            bool anyBehind = false;

            for (int corner = 0; corner < 8; corner++)
            {
                float x = (corner & 1) != 0 ? CellSize : 0f;
                float y = (corner & 2) != 0 ? CellSize : 0f;
                float z = (corner & 4) != 0 ? CellSize : 0f;

                Vector3D world =
                    cell.WorldOrigin
                    + (Vector3D)cell.BasisX * x
                    + (Vector3D)cell.BasisY * y
                    + (Vector3D)cell.BasisZ * z;

                Vector3D ndc = Vector3D.Transform(world - camera, viewProjection);
                if (ndc.Z <= 0.0 || ndc.Z >= 1.0)
                {
                    anyBehind = true;
                    continue;
                }

                anyFront = true;
                float u = (float)(ndc.X * 0.5 + 0.5);
                float v = (float)(ndc.Y * -0.5 + 0.5);
                minU = Math.Min(minU, u);
                minV = Math.Min(minV, v);
                maxU = Math.Max(maxU, u);
                maxV = Math.Max(maxV, v);
            }

            if (!anyFront)
                continue;

            uint bit = 1u << (i & 31);
            uint* mask = i < 32 ? low : high;

            if (anyBehind)
            {
                // Near-plane straddler: mark every tile, the sphere test in the
                // shader still rejects most pixels.
                for (int tile = 0; tile < TileCount; tile++)
                    mask[tile] |= bit;
                continue;
            }

            int tileX0 = Math.Clamp((int)Math.Floor(minU * TileGrid) - 1, 0, TileGrid - 1);
            int tileY0 = Math.Clamp((int)Math.Floor(minV * TileGrid) - 1, 0, TileGrid - 1);
            int tileX1 = Math.Clamp((int)Math.Floor(maxU * TileGrid) + 1, 0, TileGrid - 1);
            int tileY1 = Math.Clamp((int)Math.Floor(maxV * TileGrid) + 1, 0, TileGrid - 1);

            for (int ty = tileY0; ty <= tileY1; ty++)
            {
                uint* row = mask + ty * TileGrid;
                for (int tx = tileX0; tx <= tileX1; tx++)
                    row[tx] |= bit;
            }
        }
        }
    }

    private static unsafe OreVoxelConstants BuildConstants(
        MyEnvironmentMatrices matrices,
        OreVoxelScene scene,
        Vector4 screenRect
    )
    {
        Matrix proj = matrices.Projection;
        Matrix invView = matrices.InvViewAt0;
        Vector3D camera = matrices.CameraPosition;

        var constants = new OreVoxelConstants
        {
            ProjParams = new Vector4(
                1f / proj.M11,
                1f / proj.M22,
                proj.M13 / proj.M11,
                proj.M23 / proj.M22
            ),
            InvView0 = new Vector4(invView.M11, invView.M21, invView.M31, invView.M41),
            InvView1 = new Vector4(invView.M12, invView.M22, invView.M32, invView.M42),
            InvView2 = new Vector4(invView.M13, invView.M23, invView.M33, invView.M43),
            InvView3 = new Vector4(invView.M14, invView.M24, invView.M34, invView.M44),
            Params = new Vector4(
                scene.Cells.Length,
                scene.Version,
                (float)MyCommon.FrameTime.Seconds,
                0.9f
            ),
            ScreenRect = screenRect,
        };

        float* spheres = constants.Spheres;
        float* cells = constants.Cells;
        for (int i = 0; i < scene.Cells.Length; i++)
        {
            OreVoxelCell cell = scene.Cells[i];
            Vector3 origin = (Vector3)(cell.WorldOrigin - camera);

            float scaleX = cell.BasisX.LengthSquared();
            float scaleY = cell.BasisY.LengthSquared();
            float scaleZ = cell.BasisZ.LengthSquared();
            float inverseX = scaleX > 0f ? 1f / scaleX : 0f;
            float inverseY = scaleY > 0f ? 1f / scaleY : 0f;
            float inverseZ = scaleZ > 0f ? 1f / scaleZ : 0f;

            Vector3 center =
                origin + (cell.BasisX + cell.BasisY + cell.BasisZ) * (CellSize * 0.5f);
            float radius = CellSize * 0.5f * (float)Math.Sqrt(scaleX + scaleY + scaleZ);

            float* sphere = spheres + i * 4;
            sphere[0] = center.X;
            sphere[1] = center.Y;
            sphere[2] = center.Z;
            sphere[3] = radius;

            float* p = cells + i * 20;
            p[0] = origin.X;
            p[1] = origin.Y;
            p[2] = origin.Z;
            p[3] = 0f;
            p[4] = cell.BasisX.X;
            p[5] = cell.BasisX.Y;
            p[6] = cell.BasisX.Z;
            p[7] = inverseX;
            p[8] = cell.BasisY.X;
            p[9] = cell.BasisY.Y;
            p[10] = cell.BasisY.Z;
            p[11] = inverseY;
            p[12] = cell.BasisZ.X;
            p[13] = cell.BasisZ.Y;
            p[14] = cell.BasisZ.Z;
            p[15] = inverseZ;
            p[16] = -Vector3.Dot(origin, cell.BasisX) * inverseX;
            p[17] = -Vector3.Dot(origin, cell.BasisY) * inverseY;
            p[18] = -Vector3.Dot(origin, cell.BasisZ) * inverseZ;
            p[19] = 0f;
        }

        float* palette = constants.Palette;
        for (int i = 0; i < OreVoxelScene.PaletteSize; i++)
        {
            Vector4 color = scene.Palette[i];
            palette[i * 4] = color.X;
            palette[i * 4 + 1] = color.Y;
            palette[i * 4 + 2] = color.Z;
            palette[i * 4 + 3] = color.W;
        }

        BuildTileMasks(ref constants, matrices, scene);

        return constants;
    }

    private static bool EnsureShader()
    {
        if (s_shaderInitialized)
            return s_pixelShader != MyPixelShaders.Id.NULL;

        lock (InitLock)
        {
            if (s_shaderInitialized)
                return s_pixelShader != MyPixelShaders.Id.NULL;

            string path = s_shaderPath;
            if (path == null)
            {
                s_shaderInitialized = true;
                MyLog.Default.Error(
                    $"{Plugin.Name}: no voxel shader file, the effect will not render"
                );
                return false;
            }

            try
            {
                s_pixelShader = MyPixelShaders.Create(path);
                if (s_pixelShader != MyPixelShaders.Id.NULL)
                    MyLog.Default.WriteLine($"{Plugin.Name}: voxel shaders compiled from {path}");
            }
            catch (Exception e)
            {
                s_pixelShader = MyPixelShaders.Id.NULL;
                MyLog.Default.Error($"{Plugin.Name}: failed to compile {path}: {e.Message}");
            }

            s_shaderInitialized = true;
            return s_pixelShader != MyPixelShaders.Id.NULL;
        }
    }

    private static void EnsureTexture()
    {
        if (s_texture != null)
            return;

        var description = new Texture3DDescription
        {
            Width = CellSize,
            Height = CellSize,
            Depth = TextureDepth,
            MipLevels = 1,
            Format = Format.R8_UInt,
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
        };

        s_texture = new Texture3D(MyRender11.DeviceInstance, description);

        var srvDescription = new ShaderResourceViewDescription
        {
            Format = Format.R8_UInt,
            Dimension = ShaderResourceViewDimension.Texture3D,
            Texture3D = new ShaderResourceViewDescription.Texture3DResource
            {
                MostDetailedMip = 0,
                MipLevels = 1,
            },
        };

        s_srv = new ShaderResourceView(MyRender11.DeviceInstance, s_texture, srvDescription);
        s_uploadBuffer = new byte[TextureDepth * TextureSliceBytes];
    }

    private static void UploadVoxels(MyRenderContext rc, OreVoxelScene scene)
    {
        if (s_uploadedVersion == scene.Version)
            return;

        byte[] destination = s_uploadBuffer;
        Array.Clear(destination, 0, destination.Length);

        int copy = Math.Min(scene.Voxels.Length, destination.Length);
        Array.Copy(scene.Voxels, 0, destination, 0, copy);

        var handle = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            var box = new DataBox(handle.AddrOfPinnedObject(), CellSize, TextureSliceBytes);
            rc.DeviceContext.UpdateSubresource(box, s_texture, 0);
        }
        finally
        {
            handle.Free();
        }

        s_uploadedVersion = scene.Version;

        MyLog.Default.WriteLine(
            $"{Plugin.Name}: voxel texture upload {scene.Cells.Length} cells, "
                + $"{scene.TotalVoxels} voxels, version {scene.Version}"
        );
    }

    private static void DisposeResources()
    {
        s_srv?.Dispose();
        s_srv = null;
        s_texture?.Dispose();
        s_texture = null;
        s_uploadBuffer = null;
    }
}

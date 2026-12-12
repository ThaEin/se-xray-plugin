using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SeXray.Data;
using SeXray.Input;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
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
    // Raw voxel bytes. Four voxels are packed into one uint element.
    private const int VoxelBytes = MaxCells * OreVoxelScene.VoxelsPerCell;
    private const int TileGrid = 32;
    private const int TileCount = TileGrid * TileGrid;

    // Bits of one uint each: the per-tile culling mask needs one word per 32
    // cells, so widening the cell limit adds words instead of a new scheme.
    private const int WordsPerTile = MaxCells / 32;

    private const int ConstantsSize =
        16
        + 4 * 16
        + 16
        + 16
        + 16
        + 16
        + OreVoxelScene.MaxDetectors * 16
        + TileCount * 4 * WordsPerTile
        + MaxCells * 16
        + MaxCells * 16 * 5
        + OreVoxelScene.PaletteSize * 16
        + 16;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OreVoxelConstants
    {
        public Vector4 ProjParams;
        public Vector4 InvView0;
        public Vector4 InvView1;
        public Vector4 InvView2;
        public Vector4 InvView3;
        public Vector4 Params; // x = cell count, y = version, z = time, w = alpha
        public Vector4 CameraPosition; // absolute position for world-locked effects
        public Vector4 ScreenRect; // min uv, max uv of all cells on screen
        public Vector4 WaveParams; // x = source count, y = period, z = speed, w = width
        public fixed float Sources[OreVoxelScene.MaxDetectors * 4]; // absolute positions
        public fixed uint TileMasks[TileCount * WordsPerTile]; // WordsPerTile words per tile
        public fixed float Spheres[MaxCells * 4]; // camera-relative center + radius
        public fixed float Cells[MaxCells * 20];
        public fixed float Palette[OreVoxelScene.PaletteSize * 4];
        public Vector4 MaskSize; // x,y = stencil size, z = 1 when the mask is active
    }

    private static readonly object InitLock = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static volatile string s_shaderPath;
    private static volatile string s_compositeShaderPath;
    private static volatile string s_blurShaderPath;
    private static bool s_failed;
    private static bool s_shaderInitialized;
    private static bool s_compositeInitialized;
    private static bool s_blurInitialized;
    private static MyPixelShaders.Id s_pixelShader;
    private static MyPixelShaders.Id s_compositeShader;
    private static MyPixelShaders.Id s_blurShader;

    private static D3DBuffer s_voxelBuffer;
    private static ShaderResourceView s_srv;
    private static byte[] s_uploadBuffer;
    private static int s_uploadedVersion = -1;
    private static int s_uploadedCells;
    private static int s_uploadedStructureVersion = -1;
    private static bool s_loggedPartialUpload;
    private static bool s_loggedFirstDraw;
    private static bool s_loggedMask;
    private static bool s_loggedMaskUnavailable;

    private static Texture2D s_overlayTexture;
    private static RenderTargetView s_overlayRtv;
    private static ShaderResourceView s_overlaySrv;
    private static Texture2D s_blurTextureA;
    private static RenderTargetView s_blurRtvA;
    private static ShaderResourceView s_blurSrvA;
    private static Texture2D s_blurTextureB;
    private static RenderTargetView s_blurRtvB;
    private static ShaderResourceView s_blurSrvB;
    private static SamplerState s_overlaySampler;
    private static readonly RenderTargetView[] s_overlayRtvs = new RenderTargetView[1];
    private static readonly RenderTargetView[] s_blurRtvs = new RenderTargetView[1];
    private static int s_overlayWidth;
    private static int s_overlayHeight;

    [StructLayout(LayoutKind.Sequential)]
    private struct OreBlurConstants
    {
        public Vector4 Params; // xy = uv step
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OreCompositeConstants
    {
        public Vector4 TexelAndMaskSize; // xy = 1 / overlay size, zw = stencil size
        public Vector4 MaskFlags; // x = 1 when stencil masking is active
    }

    public static void SetShaderPath(string path)
    {
        s_shaderPath = path;
    }

    public static void SetCompositeShaderPath(string path)
    {
        s_compositeShaderPath = path;
    }

    public static void SetBlurShaderPath(string path)
    {
        s_blurShaderPath = path;
    }

    public static void OnDeviceReset()
    {
        DisposeResources();
        s_uploadedVersion = -1;
        s_uploadedCells = 0;
        s_uploadedStructureVersion = -1;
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

        if (!EnsureShader() || !EnsureCompositeShader() || !EnsureBlurShader())
            return;

        EnsureVoxelBuffer();
        UploadVoxels(rc, scene);

        int overlayWidth = Math.Max(1, destination.Size.X / 2);
        int overlayHeight = Math.Max(1, destination.Size.Y / 2);
        EnsureOverlay(overlayWidth, overlayHeight);

        bool maskEnabled = TryGetStencilMask(out ShaderResourceView maskSrv, out Vector2 maskSize);
        var constants = BuildConstants(matrices, scene, screenRect, maskSize, maskEnabled);

        IConstantBuffer cb = rc.GetObjectCB(ConstantsSize);
        var mapping = MyMapping.MapDiscard(rc, cb);
        mapping.WriteAndPosition(ref constants);
        mapping.Unmap();

        // Pass 1: raymarch into the reduced-resolution premultiplied target.
        s_overlayRtvs[0] = s_overlayRtv;
        rc.SetRtvs(s_overlayRtvs);
        rc.SetRasterizerState(MyRasterizerStateManager.NocullRasterizerState);
        rc.SetBlendState(null);
        rc.SetDepthStencilState(MyDepthStencilStateManager.IgnoreDepthStencil);
        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, cb.Buffer);
        rc.DeviceContext.PixelShader.SetShaderResource(0, s_srv);
        rc.DeviceContext.PixelShader.SetShaderResource(1, maskEnabled ? maskSrv : null);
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

        MyScreenPass.DrawFullscreenQuad(rc, new MyViewport(overlayWidth, overlayHeight));

        // Pass 2: separable Gaussian blur for the bloom halo.
        const float blurRadius = 3.0f;
        BlurPass(rc, s_overlaySrv, s_blurRtvA, new Vector2(blurRadius / overlayWidth, 0f));
        BlurPass(rc, s_blurSrvA, s_blurRtvB, new Vector2(0f, blurRadius / overlayHeight));

        // Pass 3: distance-weighted sharp/blur composite over the backbuffer.
        rc.SetRtv(destination);
        rc.SetRasterizerState(MyRasterizerStateManager.NocullRasterizerState);
        rc.SetBlendState(MyBlendStateManager.BlendAdditive);
        rc.SetDepthStencilState(MyDepthStencilStateManager.IgnoreDepthStencil);

        IConstantBuffer compositeCb = rc.GetObjectCB(32);
        var compositeConstants = new OreCompositeConstants
        {
            TexelAndMaskSize = new Vector4(
                1f / overlayWidth,
                1f / overlayHeight,
                maskSize.X,
                maskSize.Y
            ),
            MaskFlags = new Vector4(maskEnabled ? 1f : 0f, 0f, 0f, 0f),
        };
        var compositeMapping = MyMapping.MapDiscard(rc, compositeCb);
        compositeMapping.WriteAndPosition(ref compositeConstants);
        compositeMapping.Unmap();

        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, compositeCb.Buffer);
        rc.DeviceContext.PixelShader.SetShaderResource(0, s_overlaySrv);
        rc.DeviceContext.PixelShader.SetShaderResource(1, s_blurSrvB);
        rc.DeviceContext.PixelShader.SetShaderResource(2, maskEnabled ? maskSrv : null);
        rc.DeviceContext.PixelShader.SetSampler(0, s_overlaySampler);
        rc.PixelShader.Set(s_compositeShader);

        MyScreenPass.DrawFullscreenQuad(rc);

        rc.DeviceContext.PixelShader.SetSampler(0, null);
        rc.DeviceContext.PixelShader.SetShaderResource(2, null);
        rc.DeviceContext.PixelShader.SetShaderResource(1, null);
        rc.DeviceContext.PixelShader.SetShaderResource(0, null);
        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, null);
        rc.SetRtvNull();
        rc.SetDepthStencilState(null);
        rc.SetBlendState(null);
        rc.SetRasterizerState(null);
    }

    private static void BlurPass(
        MyRenderContext rc,
        ShaderResourceView source,
        RenderTargetView target,
        Vector2 step
    )
    {
        s_blurRtvs[0] = target;
        rc.SetRtvs(s_blurRtvs);
        rc.SetRasterizerState(MyRasterizerStateManager.NocullRasterizerState);
        rc.SetBlendState(null);
        rc.SetDepthStencilState(MyDepthStencilStateManager.IgnoreDepthStencil);

        IConstantBuffer cb = rc.GetObjectCB(16);
        var constants = new OreBlurConstants { Params = new Vector4(step.X, step.Y, 0f, 0f) };
        var mapping = MyMapping.MapDiscard(rc, cb);
        mapping.WriteAndPosition(ref constants);
        mapping.Unmap();

        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, cb.Buffer);
        rc.DeviceContext.PixelShader.SetShaderResource(0, source);
        rc.DeviceContext.PixelShader.SetSampler(0, s_overlaySampler);
        rc.PixelShader.Set(s_blurShader);

        MyScreenPass.DrawFullscreenQuad(rc, new MyViewport(s_overlayWidth, s_overlayHeight));

        rc.DeviceContext.PixelShader.SetShaderResource(0, null);
        rc.DeviceContext.PixelShader.SetSampler(0, null);
        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, null);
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

        fixed (uint* masks = constants.TileMasks)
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
            int word = i >> 5;

            if (anyBehind)
            {
                // Near-plane straddler: mark every tile, the sphere test in the
                // shader still rejects most pixels.
                for (int tile = 0; tile < TileCount; tile++)
                    masks[tile * WordsPerTile + word] |= bit;
                continue;
            }

            int tileX0 = Math.Clamp((int)Math.Floor(minU * TileGrid) - 1, 0, TileGrid - 1);
            int tileY0 = Math.Clamp((int)Math.Floor(minV * TileGrid) - 1, 0, TileGrid - 1);
            int tileX1 = Math.Clamp((int)Math.Floor(maxU * TileGrid) + 1, 0, TileGrid - 1);
            int tileY1 = Math.Clamp((int)Math.Floor(maxV * TileGrid) + 1, 0, TileGrid - 1);

            for (int ty = tileY0; ty <= tileY1; ty++)
            {
                for (int tx = tileX0; tx <= tileX1; tx++)
                {
                    int tile = ty * TileGrid + tx;
                    masks[tile * WordsPerTile + word] |= bit;
                }
            }
        }
        }
    }

    /// <summary>
    /// The stencil of the main depth buffer contains bit 5 on every pixel whose
    /// closest opaque surface is voxel terrain. It is read directly as an SRV;
    /// no resolve or copy is needed because the game never uses MSAA here.
    /// </summary>
    private static bool TryGetStencilMask(
        out ShaderResourceView maskSrv,
        out Vector2 maskSize
    )
    {
        maskSrv = null;
        maskSize = default;

        if (!TerrainStencil.Supported)
        {
            if (!s_loggedMaskUnavailable)
            {
                s_loggedMaskUnavailable = true;
                MyLog.Default.WriteLine(
                    $"{Plugin.Name}: terrain stencil unavailable "
                        + $"(multisampling={MyRender11.MultisamplingEnabled}, "
                        + $"stereo={MyStereoRender.Enable})"
                );
            }

            return false;
        }

        if (!TerrainStencil.MarkingApplied)
        {
            if (!s_loggedMaskUnavailable)
            {
                s_loggedMaskUnavailable = true;
                MyLog.Default.WriteLine(
                    $"{Plugin.Name}: terrain stencil not marked yet, overlay is not masked"
                );
            }

            return false;
        }

        IDepthStencil depthStencil = MyGBuffer.Main?.ResolvedDepthStencil;
        if (depthStencil == null)
            return false;

        ISrvBindable stencil = depthStencil.SrvStencil;
        if (stencil?.Srv == null)
            return false;

        Vector2I size = stencil.Size;
        if (size.X <= 0 || size.Y <= 0)
            return false;

        maskSrv = stencil.Srv;
        maskSize = new Vector2(size.X, size.Y);

        if (!s_loggedMask)
        {
            s_loggedMask = true;
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: terrain stencil mask active at {size.X}x{size.Y}"
            );
        }

        return true;
    }

    private static unsafe OreVoxelConstants BuildConstants(
        MyEnvironmentMatrices matrices,
        OreVoxelScene scene,
        Vector4 screenRect,
        Vector2 maskSize,
        bool maskEnabled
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
                (float)Clock.Elapsed.TotalSeconds,
                0.85f
            ),
            CameraPosition = new Vector4((float)camera.X, (float)camera.Y, (float)camera.Z, 0f),
            ScreenRect = screenRect,
        };

        constants.MaskSize = new Vector4(
            maskSize.X,
            maskSize.Y,
            maskEnabled ? 1f : 0f,
            0f
        );

        float* sources = constants.Sources;
        Vector3D[] detectors = scene.Detectors;
        int detectorCount = Math.Min(detectors.Length, OreVoxelScene.MaxDetectors);
        constants.WaveParams = new Vector4(detectorCount, 11f, 60f, 180f);

        for (int i = 0; i < detectorCount; i++)
        {
            Vector3D position = detectors[i];
            sources[i * 4] = (float)position.X;
            sources[i * 4 + 1] = (float)position.Y;
            sources[i * 4 + 2] = (float)position.Z;
            sources[i * 4 + 3] = 0f;
        }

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

    private static bool EnsureCompositeShader()
    {
        if (s_compositeInitialized)
            return s_compositeShader != MyPixelShaders.Id.NULL;

        lock (InitLock)
        {
            if (s_compositeInitialized)
                return s_compositeShader != MyPixelShaders.Id.NULL;

            string path = s_compositeShaderPath;
            if (path == null)
            {
                s_compositeInitialized = true;
                MyLog.Default.Error(
                    $"{Plugin.Name}: no composite shader file, the effect will not render"
                );
                return false;
            }

            try
            {
                s_compositeShader = MyPixelShaders.Create(path);
                if (s_compositeShader != MyPixelShaders.Id.NULL)
                    MyLog.Default.WriteLine(
                        $"{Plugin.Name}: composite shader compiled from {path}"
                    );
            }
            catch (Exception e)
            {
                s_compositeShader = MyPixelShaders.Id.NULL;
                MyLog.Default.Error($"{Plugin.Name}: failed to compile {path}: {e.Message}");
            }

            s_compositeInitialized = true;
            return s_compositeShader != MyPixelShaders.Id.NULL;
        }
    }

    private static bool EnsureBlurShader()
    {
        if (s_blurInitialized)
            return s_blurShader != MyPixelShaders.Id.NULL;

        lock (InitLock)
        {
            if (s_blurInitialized)
                return s_blurShader != MyPixelShaders.Id.NULL;

            string path = s_blurShaderPath;
            if (path == null)
            {
                s_blurInitialized = true;
                MyLog.Default.Error(
                    $"{Plugin.Name}: no blur shader file, the effect will not render"
                );
                return false;
            }

            try
            {
                s_blurShader = MyPixelShaders.Create(path);
                if (s_blurShader != MyPixelShaders.Id.NULL)
                    MyLog.Default.WriteLine($"{Plugin.Name}: blur shader compiled from {path}");
            }
            catch (Exception e)
            {
                s_blurShader = MyPixelShaders.Id.NULL;
                MyLog.Default.Error($"{Plugin.Name}: failed to compile {path}: {e.Message}");
            }

            s_blurInitialized = true;
            return s_blurShader != MyPixelShaders.Id.NULL;
        }
    }

    private static void EnsureVoxelBuffer()
    {
        if (s_voxelBuffer != null)
            return;

        // A flat typed buffer instead of a Texture3D: the 3D texture would cap
        // the cell count at 2048 / CellSize, while a buffer has no such limit.
        var description = new BufferDescription
        {
            SizeInBytes = VoxelBytes,
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
            StructureByteStride = 0,
        };

        s_voxelBuffer = new D3DBuffer(MyRender11.DeviceInstance, description);

        var srvDescription = new ShaderResourceViewDescription
        {
            Format = Format.R32_UInt,
            Dimension = ShaderResourceViewDimension.Buffer,
            Buffer = new ShaderResourceViewDescription.BufferResource
            {
                FirstElement = 0,
                ElementCount = VoxelBytes / 4,
            },
        };

        s_srv = new ShaderResourceView(
            MyRender11.DeviceInstance,
            s_voxelBuffer,
            srvDescription
        );
        s_uploadBuffer = new byte[VoxelBytes];
    }

    private static void EnsureOverlay(int width, int height)
    {
        if (s_overlayTexture != null && s_overlayWidth == width && s_overlayHeight == height)
            return;

        DisposeOverlay();

        var description = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm_SRgb,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
        };

        s_overlayTexture = new Texture2D(MyRender11.DeviceInstance, description);
        s_overlayRtv = new RenderTargetView(MyRender11.DeviceInstance, s_overlayTexture);
        s_overlaySrv = new ShaderResourceView(MyRender11.DeviceInstance, s_overlayTexture);

        s_blurTextureA = new Texture2D(MyRender11.DeviceInstance, description);
        s_blurRtvA = new RenderTargetView(MyRender11.DeviceInstance, s_blurTextureA);
        s_blurSrvA = new ShaderResourceView(MyRender11.DeviceInstance, s_blurTextureA);

        s_blurTextureB = new Texture2D(MyRender11.DeviceInstance, description);
        s_blurRtvB = new RenderTargetView(MyRender11.DeviceInstance, s_blurTextureB);
        s_blurSrvB = new ShaderResourceView(MyRender11.DeviceInstance, s_blurTextureB);

        s_overlayWidth = width;
        s_overlayHeight = height;

        if (s_overlaySampler == null)
        {
            var samplerDescription = new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = Comparison.Never,
                MinimumLod = 0f,
                MaximumLod = float.MaxValue,
            };

            s_overlaySampler = new SamplerState(MyRender11.DeviceInstance, samplerDescription);
        }
    }

    private static void UploadVoxels(MyRenderContext rc, OreVoxelScene scene)
    {
        if (s_uploadedVersion == scene.Version)
            return;

        // A terrain edit changes a few cells of an otherwise unchanged scene:
        // upload those cells only. Anything structural falls back to the whole
        // buffer, as does a failed partial upload.
        if (
            scene.ChangedIndices != null
            && s_uploadedStructureVersion == scene.StructureVersion
            && s_uploadedCells == scene.Cells.Length
            && UploadChangedCells(rc, scene)
        )
        {
            s_uploadedVersion = scene.Version;
            return;
        }

        byte[] destination = s_uploadBuffer;
        Array.Clear(destination, 0, destination.Length);

        int copy = Math.Min(scene.Voxels.Length, destination.Length);
        Array.Copy(scene.Voxels, 0, destination, 0, copy);

        var handle = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            // Pitches are ignored for buffers; the whole buffer is one box.
            var box = new DataBox(handle.AddrOfPinnedObject(), 0, 0);
            rc.DeviceContext.UpdateSubresource(box, s_voxelBuffer, 0);
        }
        finally
        {
            handle.Free();
        }

        s_uploadedVersion = scene.Version;
        s_uploadedCells = scene.Cells.Length;
        s_uploadedStructureVersion = scene.StructureVersion;

        MyLog.Default.WriteLine(
            $"{Plugin.Name}: voxel buffer upload {scene.Cells.Length} cells, "
                + $"{scene.TotalVoxels} voxels, version {scene.Version}"
        );
    }

    private static bool UploadChangedCells(MyRenderContext rc, OreVoxelScene scene)
    {
        var handle = GCHandle.Alloc(scene.Voxels, GCHandleType.Pinned);
        try
        {
            IntPtr data = handle.AddrOfPinnedObject();

            foreach (int index in scene.ChangedIndices)
            {
                if (index < 0 || index >= scene.Cells.Length)
                    return false;

                // For a buffer the region bounds are byte offsets into it.
                int offset = index * OreVoxelScene.VoxelsPerCell;
                var box = new DataBox(IntPtr.Add(data, offset), 0, 0);
                var region = new ResourceRegion(
                    offset,
                    0,
                    0,
                    offset + OreVoxelScene.VoxelsPerCell,
                    1,
                    1
                );

                rc.DeviceContext.UpdateSubresource(box, s_voxelBuffer, 0, region);
            }

            return true;
        }
        catch (Exception e)
        {
            if (!s_loggedPartialUpload)
            {
                s_loggedPartialUpload = true;
                MyLog.Default.Warning(
                    $"{Plugin.Name}: partial voxel upload failed, using full uploads: {e.Message}"
                );
            }

            return false;
        }
        finally
        {
            handle.Free();
        }
    }

    private static void DisposeResources()
    {
        s_srv?.Dispose();
        s_srv = null;
        s_voxelBuffer?.Dispose();
        s_voxelBuffer = null;
        s_uploadBuffer = null;

        DisposeOverlay();
        s_overlaySampler?.Dispose();
        s_overlaySampler = null;
    }

    private static void DisposeOverlay()
    {
        s_overlaySrv?.Dispose();
        s_overlaySrv = null;
        s_overlayRtv?.Dispose();
        s_overlayRtv = null;
        s_overlayTexture?.Dispose();
        s_overlayTexture = null;

        s_blurSrvA?.Dispose();
        s_blurSrvA = null;
        s_blurRtvA?.Dispose();
        s_blurRtvA = null;
        s_blurTextureA?.Dispose();
        s_blurTextureA = null;

        s_blurSrvB?.Dispose();
        s_blurSrvB = null;
        s_blurRtvB?.Dispose();
        s_blurRtvB = null;
        s_blurTextureB?.Dispose();
        s_blurTextureB = null;

        s_overlayWidth = 0;
        s_overlayHeight = 0;
    }
}

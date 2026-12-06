using System;
using System.Runtime.InteropServices;
using SeXray.Data;
using SeXray.Input;
using VRage.Render11.RenderContext;
using VRage.Render11.Resources;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace SeXray.Rendering;

/// <summary>
/// Render-thread side of the effect. Called from the Harmony postfix on
/// MyAtmosphereRenderer.RenderGBuffer, which runs in the transparent stage for the main
/// view only. Only the render context passed in is touched, so this is safe on a deferred
/// context. Never throws: on the first error the effect disables itself for the session.
/// </summary>
public static class OreXrayRenderer
{
    private const int MaxVolumes = 64;
    private const int CbSlot = 8;
    private const float Intensity = 1f;

    [StructLayout(LayoutKind.Sequential)]
    private struct OreVolume
    {
        public Vector4 PosRadius; // xyz = camera-relative center, w = radius
        public Vector4 ColorSeed; // rgb = color, w = seed
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OreXrayConstants
    {
        public Vector4 ProjParams; // 1/Proj.M11, 1/Proj.M22, Proj.M31/Proj.M11, Proj.M32/Proj.M22
        public Vector4 InvView0;
        public Vector4 InvView1;
        public Vector4 InvView2;
        public Vector4 InvView3;
        public Vector4 CameraParams; // x = intensity, y = time, zw unused
        public Vector4 CountParams;  // x = count, yzw unused
        public unsafe fixed float Volumes[MaxVolumes * 8];
    }

    // ProjParams, InvView rows 0-3, CameraParams, CountParams = 7 float4 registers,
    // followed by MaxVolumes * two float4 per volume.
    private const int ConstantsSize = 7 * 16 + MaxVolumes * 32;
    private static readonly object InitLock = new object();
    private static readonly OreDepositView[] Nearest = new OreDepositView[MaxVolumes];

    private static volatile string s_shaderPath;
    private static bool s_failed;
    private static bool s_shaderInitialized;
    private static MyPixelShaders.Id s_pixelShader;

    public static void SetShaderPath(string path)
    {
        s_shaderPath = path;
    }

    public static void OnDeviceReset()
    {
        // The game's shader registry recompiles the shader by itself.
    }

    /// <summary>Entry point from the render patch.</summary>
    public static void Draw(MyRenderContext rc)
    {
        if (s_failed)
            return;

        try
        {
            DrawInternal(rc);
        }
        catch (Exception e)
        {
            s_failed = true;
            MyLog.Default.Error($"{Plugin.Name}: renderer failed, disabling for this session: {e}");
        }
    }

    private static void DrawInternal(MyRenderContext rc)
    {
        if (!ToggleInput.Enabled)
            return;

        var snapshot = OreSnapshotPublisher.Current;
        if (snapshot == null || snapshot.Count == 0)
            return;

        if (!EnsureShader())
            return;

        var matrices = MyRender11.Environment.Matrices;
        Vector3D camera = matrices.CameraPosition;
        int count = SelectNearest(snapshot, camera);
        if (count == 0)
            return;

        var constants = BuildConstants(matrices, camera, count);

        rc.SetScreenViewport();
        rc.SetRasterizerState(MyRasterizerStateManager.NocullRasterizerState);
        // Premultiplied alpha, not additive: additive ore color vanishes against bright
        // terrain, while a tinted overlay stays readable in daylight and at night.
        rc.SetBlendState(MyBlendStateManager.BlendAlphaPremult);
        rc.SetDepthStencilState(MyDepthStencilStateManager.IgnoreDepthStencil);
        rc.SetRtv(MyGBuffer.Main.DepthStencil.DsvRo, MyGBuffer.Main.LBuffer);

        // b0-b7 belong to the game, so the effect lives in b8. Binding straight on the
        // device context bypasses MyCommonStage's cache, which only covers slots 0-7.
        IConstantBuffer cb = rc.GetObjectCB(ConstantsSize);
        var mapping = MyMapping.MapDiscard(rc, cb);
        mapping.WriteAndPosition(ref constants);
        mapping.Unmap();
        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, cb.Buffer);

        rc.PixelShader.Set(s_pixelShader);
        MyScreenPass.DrawFullscreenQuad(rc);

        rc.DeviceContext.PixelShader.SetConstantBuffer(CbSlot, null);
        rc.SetDepthStencilState(null);
        rc.SetBlendState(null);
        rc.SetRasterizerState(null);
        rc.SetRtvNull();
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
                MyLog.Default.Error($"{Plugin.Name}: no shader file, the effect will not render");
                return false;
            }

            try
            {
                // The shader is self-contained (no game includes), so the asset path can be
                // passed to the game's registry directly.
                s_pixelShader = MyPixelShaders.Create(path);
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

    private static int SelectNearest(OreSnapshot snapshot, Vector3D camera)
    {
        var deposits = snapshot.Deposits;
        int found = 0;

        for (int i = 0; i < deposits.Length; i++)
        {
            var candidate = deposits[i];
            float distanceSq = (float)(candidate.WorldPosition - camera).LengthSquared();

            if (found < MaxVolumes)
            {
                int slot = found++;
                while (slot > 0 && DistanceSq(Nearest[slot - 1], camera) > distanceSq)
                {
                    Nearest[slot] = Nearest[slot - 1];
                    slot--;
                }

                Nearest[slot] = candidate;
                continue;
            }

            if (distanceSq >= DistanceSq(Nearest[MaxVolumes - 1], camera))
                continue;

            int insert = MaxVolumes - 1;
            while (insert > 0 && DistanceSq(Nearest[insert - 1], camera) > distanceSq)
            {
                Nearest[insert] = Nearest[insert - 1];
                insert--;
            }

            Nearest[insert] = candidate;
        }

        return found;
    }

    private static float DistanceSq(OreDepositView deposit, Vector3D camera) =>
        (float)(deposit.WorldPosition - camera).LengthSquared();

    private static unsafe OreXrayConstants BuildConstants(
        MyEnvironmentMatrices matrices,
        Vector3D camera,
        int count
    )
    {
        // The game uploads frame matrices transposed (see MyCommon: Matrix.Transpose).
        // HLSL cbuffer rows must therefore be built from the columns of the VRage matrix,
        // and the projection offsets come from M13/M23, not M31/M32.
        Matrix proj = matrices.Projection;
        Matrix invView = matrices.InvViewAt0;

        var constants = new OreXrayConstants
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
            CameraParams = new Vector4(
                Intensity,
                (float)MyCommon.FrameTime.Seconds,
                0f,
                0f
            ),
            CountParams = new Vector4(count, 0f, 0f, 0f),
        };

        var destination = (OreVolume*)constants.Volumes;
        for (int i = 0; i < count; i++)
        {
            var deposit = Nearest[i];
            var relative = (Vector3)(deposit.WorldPosition - camera);
            destination[i] = new OreVolume
            {
                PosRadius = new Vector4(relative, deposit.Radius),
                ColorSeed = new Vector4(
                    deposit.Color.X,
                    deposit.Color.Y,
                    deposit.Color.Z,
                    deposit.Seed
                ),
            };
        }

        return constants;
    }

}

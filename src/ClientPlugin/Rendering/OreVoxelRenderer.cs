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
using D3DBuffer = SharpDX.Direct3D11.Buffer;

namespace SeXray.Rendering;

/// <summary>
/// Render-thread side of the voxel overlay. Draws the extracted ore faces after
/// tonemapping, directly over the final LDR backbuffer. Runs from the postfix on
/// MyCopyToRT.Run when the copy target is the main backbuffer.
/// </summary>
public static class OreVoxelRenderer
{
    private const int CbSlot = 8;
    private const int MaxFaces = 400_000;
    private const int FaceStride = 8; // uint2: packed word + packed color
    private const int VertexCountPerFace = 6;
    private const int MaxCells = OreVoxelScene.MaxCells;
    private const int ConstantsSize = 5 * 16 + MaxCells * 16 * 4;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OreVoxelConstants
    {
        public Vector4 ViewProj0;
        public Vector4 ViewProj1;
        public Vector4 ViewProj2;
        public Vector4 ViewProj3;
        public Vector4 Params; // x = cell count, y = face count
        public fixed float Cells[MaxCells * 16];
    }

    private static readonly object InitLock = new();

    private static volatile string s_shaderPath;
    private static bool s_failed;
    private static bool s_shaderInitialized;
    private static MyVertexShaders.Id s_vertexShader;
    private static MyPixelShaders.Id s_pixelShader;

    private static D3DBuffer s_faceBuffer;
    private static ShaderResourceView s_faceSrv;
    private static InputLayout s_inputLayout;
    private static D3DBuffer s_dummyVertexBuffer;
    private static uint[] s_uploadData = Array.Empty<uint>();
    private static Texture2D s_depthTexture;
    private static DepthStencilView s_depthView;
    private static int s_depthWidth;
    private static int s_depthHeight;
    private static int s_uploadedVersion = -1;
    private static bool s_loggedFirstDraw;
    private static bool s_loggedPixel;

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

        if (!EnsureShaders())
            return;

        int faceCount = Math.Min(scene.Faces.Length, MaxFaces);
        if (faceCount == 0)
            return;

        var matrices = MyRender11.Environment.Matrices;
        Vector3D camera = matrices.CameraPosition;

        EnsureInputLayout();
        EnsureFaceBuffer();
        EnsureDepth(destination.Size.X, destination.Size.Y);
        UploadFaces(rc, scene, faceCount);

        var constants = BuildConstants(matrices, camera, scene, faceCount);

        rc.SetViewport(0, 0, destination.Size.X, destination.Size.Y);
        rc.SetRasterizerState(MyRasterizerStateManager.NocullRasterizerState);
        rc.SetBlendState(null);
        rc.SetDepthStencilState(MyDepthStencilStateManager.DepthTestWrite);
        rc.SetPrimitiveTopology(PrimitiveTopology.TriangleList);
        rc.SetInputLayout(s_inputLayout);
        rc.DeviceContext.InputAssembler.SetVertexBuffers(
            0,
            new VertexBufferBinding(s_dummyVertexBuffer, 12, 0)
        );
        rc.SetRtv(destination);
        rc.DeviceContext.OutputMerger.SetTargets(s_depthView, destination.Rtv);
        rc.DeviceContext.ClearDepthStencilView(
            s_depthView,
            DepthStencilClearFlags.Depth,
            MyRender11.DepthClearValue,
            0
        );

        IConstantBuffer cb = rc.GetObjectCB(ConstantsSize);
        var mapping = MyMapping.MapDiscard(rc, cb);
        mapping.WriteAndPosition(ref constants);
        mapping.Unmap();

        rc.DeviceContext.VertexShader.SetConstantBuffer(CbSlot, cb.Buffer);
        rc.DeviceContext.VertexShader.SetShaderResource(0, s_faceSrv);
        rc.DeviceContext.PixelShader.SetShaderResource(0, s_faceSrv);

        // The hook runs after particle/billboard work; make sure no stale
        // geometry/hull/domain shader sits between our VS and PS.
        rc.DeviceContext.GeometryShader.Set(null);
        rc.DeviceContext.HullShader.Set(null);
        rc.DeviceContext.DomainShader.Set(null);

        rc.VertexShader.Set(s_vertexShader);
        rc.PixelShader.Set(s_pixelShader);

        if (!s_loggedFirstDraw)
        {
            s_loggedFirstDraw = true;
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: voxel pass drawing {faceCount} faces from "
                    + $"{scene.Cells.Length} cells"
            );
        }

        rc.DrawInstanced(VertexCountPerFace, faceCount, 0, 0);

        if (!s_loggedPixel)
        {
            s_loggedPixel = true;
            DebugReadPixel(rc, destination);
        }

        rc.DeviceContext.VertexShader.SetShaderResource(0, null);
        rc.DeviceContext.PixelShader.SetShaderResource(0, null);
        rc.DeviceContext.VertexShader.SetConstantBuffer(CbSlot, null);
        rc.SetRtvNull();
        rc.SetDepthStencilState(null);
        rc.SetBlendState(null);
        rc.SetRasterizerState(null);
    }

    private static unsafe OreVoxelConstants BuildConstants(
        MyEnvironmentMatrices matrices,
        Vector3D camera,
        OreVoxelScene scene,
        int faceCount
    )
    {
        // MyCommon uploads frame matrices transposed; mirror that for ViewProjection.
        Matrix viewProjection = Matrix.Transpose(matrices.ViewProjectionAt0);

        var constants = new OreVoxelConstants
        {
            ViewProj0 = new Vector4(
                viewProjection.M11,
                viewProjection.M12,
                viewProjection.M13,
                viewProjection.M14
            ),
            ViewProj1 = new Vector4(
                viewProjection.M21,
                viewProjection.M22,
                viewProjection.M23,
                viewProjection.M24
            ),
            ViewProj2 = new Vector4(
                viewProjection.M31,
                viewProjection.M32,
                viewProjection.M33,
                viewProjection.M34
            ),
            ViewProj3 = new Vector4(
                viewProjection.M41,
                viewProjection.M42,
                viewProjection.M43,
                viewProjection.M44
            ),
            Params = new Vector4(scene.Cells.Length, faceCount, 0f, 0f),
        };

        float* cells = constants.Cells;
        for (int i = 0; i < scene.Cells.Length; i++)
        {
            OreVoxelCell cell = scene.Cells[i];
            Vector3 origin = (Vector3)(cell.WorldOrigin - camera);
            float* p = cells + i * 16;
            p[0] = origin.X;
            p[1] = origin.Y;
            p[2] = origin.Z;
            p[3] = 0f;
            p[4] = cell.BasisX.X;
            p[5] = cell.BasisX.Y;
            p[6] = cell.BasisX.Z;
            p[7] = 0f;
            p[8] = cell.BasisY.X;
            p[9] = cell.BasisY.Y;
            p[10] = cell.BasisY.Z;
            p[11] = 0f;
            p[12] = cell.BasisZ.X;
            p[13] = cell.BasisZ.Y;
            p[14] = cell.BasisZ.Z;
            p[15] = 0f;
        }

        return constants;
    }

    private static bool EnsureShaders()
    {
        if (s_shaderInitialized)
            return s_vertexShader != MyVertexShaders.Id.NULL
                && s_pixelShader != MyPixelShaders.Id.NULL;

        lock (InitLock)
        {
            if (s_shaderInitialized)
                return s_vertexShader != MyVertexShaders.Id.NULL
                    && s_pixelShader != MyPixelShaders.Id.NULL;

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
                s_vertexShader = MyVertexShaders.Create(path);
                s_pixelShader = MyPixelShaders.Create(path);
                if (
                    s_vertexShader != MyVertexShaders.Id.NULL
                    && s_pixelShader != MyPixelShaders.Id.NULL
                )
                    MyLog.Default.WriteLine($"{Plugin.Name}: voxel shaders compiled from {path}");
            }
            catch (Exception e)
            {
                s_vertexShader = MyVertexShaders.Id.NULL;
                s_pixelShader = MyPixelShaders.Id.NULL;
                MyLog.Default.Error($"{Plugin.Name}: failed to compile {path}: {e.Message}");
            }

            s_shaderInitialized = true;
            return s_vertexShader != MyVertexShaders.Id.NULL
                && s_pixelShader != MyPixelShaders.Id.NULL;
        }
    }

    private static void EnsureInputLayout()
    {
        if (s_inputLayout != null)
            return;

        byte[] bytecode = MyShaders.GetByteCode(s_vertexShader.InfoId);
        var elements = new[]
        {
            new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
        };
        s_inputLayout = new InputLayout(MyRender11.DeviceInstance, bytecode, elements);

        using (var stream = new DataStream(6 * 12, true, true))
        {
            stream.WriteRange(new Vector3[6]);
            stream.Position = 0;

            var description = new BufferDescription
            {
                SizeInBytes = 6 * 12,
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.VertexBuffer,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.None,
                StructureByteStride = 0,
            };

            s_dummyVertexBuffer = new D3DBuffer(
                MyRender11.DeviceInstance,
                stream,
                description
            );
        }
    }

    private static void EnsureFaceBuffer()
    {
        if (s_faceBuffer != null)
            return;

        var description = new BufferDescription
        {
            SizeInBytes = MaxFaces * FaceStride,
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CpuAccessFlags = CpuAccessFlags.Write,
            OptionFlags = ResourceOptionFlags.BufferStructured,
            StructureByteStride = FaceStride,
        };

        s_faceBuffer = new D3DBuffer(MyRender11.DeviceInstance, description);

        var srvDescription = new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            Dimension = ShaderResourceViewDimension.Buffer,
            Buffer = new ShaderResourceViewDescription.BufferResource
            {
                FirstElement = 0,
                ElementCount = MaxFaces,
            },
        };

        s_faceSrv = new ShaderResourceView(
            MyRender11.DeviceInstance,
            s_faceBuffer,
            srvDescription
        );

        s_uploadData = new uint[MaxFaces * 2];
    }

    private static void EnsureDepth(int width, int height)
    {
        if (s_depthView != null && s_depthWidth == width && s_depthHeight == height)
            return;

        DisposeDepth();

        var description = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
        };

        s_depthTexture = new Texture2D(MyRender11.DeviceInstance, description);
        s_depthView = new DepthStencilView(MyRender11.DeviceInstance, s_depthTexture);
        s_depthWidth = width;
        s_depthHeight = height;
    }

    private static void UploadFaces(MyRenderContext rc, OreVoxelScene scene, int faceCount)
    {
        if (s_uploadedVersion == scene.FacesVersion)
            return;

        uint[] data = s_uploadData;
        Vector4[] palette = scene.Palette;

        for (int i = 0; i < faceCount; i++)
        {
            uint word = scene.Faces[i];
            uint material = (word >> 24) & 255u;
            Vector4 color = palette[material];

            uint r = ToByte(color.X) << 16;
            uint g = ToByte(color.Y) << 8;
            uint b = ToByte(color.Z);

            data[i * 2] = word;
            data[i * 2 + 1] = r | g | b;
        }

        rc.DeviceContext.MapSubresource(
            s_faceBuffer,
            MapMode.WriteDiscard,
            SharpDX.Direct3D11.MapFlags.None,
            out DataStream stream
        );
        stream.WriteRange(data, 0, faceCount * 2);
        rc.DeviceContext.UnmapSubresource(s_faceBuffer, 0);
        stream.Dispose();

        s_uploadedVersion = scene.FacesVersion;
    }

    private static void DebugReadPixel(MyRenderContext rc, IRtvBindable destination)
    {
        try
        {
            int width = destination.Size.X;
            int height = destination.Size.Y;

            var colorDescription = ((Texture2D)destination.Resource).Description;
            var colorStagingDescription = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = colorDescription.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CpuAccessFlags = CpuAccessFlags.Read,
                OptionFlags = ResourceOptionFlags.None,
            };

            var depthStagingDescription = new Texture2DDescription
            {
                Width = s_depthWidth,
                Height = s_depthHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D32_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CpuAccessFlags = CpuAccessFlags.Read,
                OptionFlags = ResourceOptionFlags.None,
            };

            using (var colorStaging = new Texture2D(MyRender11.DeviceInstance, colorStagingDescription))
            using (var depthStaging = new Texture2D(MyRender11.DeviceInstance, depthStagingDescription))
            {
                rc.DeviceContext.CopyResource(destination.Resource, colorStaging);
                rc.DeviceContext.CopyResource(s_depthTexture, depthStaging);

                var depthBox = rc.DeviceContext.MapSubresource(
                    depthStaging,
                    0,
                    MapMode.Read,
                    SharpDX.Direct3D11.MapFlags.None,
                    out DataStream depthStream
                );

                int pixelX = -1;
                int pixelY = -1;
                float depthValue = 0f;

                for (int y = 0; y < height && pixelX < 0; y += 8)
                {
                    for (int x = 0; x < width; x += 8)
                    {
                        depthStream.Position = (long)y * depthBox.RowPitch + x * 4;
                        float value = depthStream.Read<float>();
                        if (value > 0.00001f && value <= 1f)
                        {
                            pixelX = x;
                            pixelY = y;
                            depthValue = value;
                            break;
                        }
                    }
                }

                rc.DeviceContext.UnmapSubresource(depthStaging, 0);
                depthStream.Dispose();

                if (pixelX < 0)
                {
                    MyLog.Default.WriteLine($"{Plugin.Name}: voxel debug no drawn pixel found");
                    return;
                }

                var colorBox = rc.DeviceContext.MapSubresource(
                    colorStaging,
                    0,
                    MapMode.Read,
                    SharpDX.Direct3D11.MapFlags.None,
                    out DataStream colorStream
                );

                colorStream.Position = (long)pixelY * colorBox.RowPitch + pixelX * 4;
                byte b0 = colorStream.Read<byte>();
                byte b1 = colorStream.Read<byte>();
                byte b2 = colorStream.Read<byte>();
                byte b3 = colorStream.Read<byte>();

                rc.DeviceContext.UnmapSubresource(colorStaging, 0);
                colorStream.Dispose();

                MyLog.Default.WriteLine(
                    $"{Plugin.Name}: voxel debug pixel ({pixelX},{pixelY}) "
                        + $"depth={depthValue:F4} format={colorDescription.Format} "
                        + $"bytes={b0},{b1},{b2},{b3}"
                );
            }
        }
        catch (Exception e)
        {
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: voxel debug pixel readback failed: {e.Message}"
            );
        }
    }

    private static uint ToByte(float value)
    {
        float clamped = value < 0f ? 0f : (value > 1f ? 1f : value);
        return (uint)(clamped * 255f);
    }

    private static void DisposeResources()
    {
        s_inputLayout?.Dispose();
        s_inputLayout = null;
        s_dummyVertexBuffer?.Dispose();
        s_dummyVertexBuffer = null;
        s_faceSrv?.Dispose();
        s_faceSrv = null;
        s_faceBuffer?.Dispose();
        s_faceBuffer = null;
        s_uploadData = Array.Empty<uint>();
        DisposeDepth();
    }

    private static void DisposeDepth()
    {
        s_depthView?.Dispose();
        s_depthView = null;
        s_depthTexture?.Dispose();
        s_depthTexture = null;
        s_depthWidth = 0;
        s_depthHeight = 0;
    }
}

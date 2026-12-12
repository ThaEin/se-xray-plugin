using System;
using System.Collections.Generic;
using SharpDX.Direct3D11;
using VRage.Render11.RenderContext;
using VRage.Render11.Resources;
using VRage.Utils;
using VRageRender;

namespace SeXray.Rendering;

/// <summary>
/// Marks the first visible surface of each pixel as terrain or not terrain in
/// bit 5 of the game's main depth-stencil buffer.
///
/// The bit is written while the opaque GBuffer geometry is rasterized: a
/// terrain fragment that passes the depth test replaces it with 1 and any
/// other opaque fragment replaces it with 0. Because the depth test decides
/// which fragment wins, the final value always describes the closest surface,
/// regardless of the draw order, and no extra passes or draw calls are needed.
///
/// <see cref="MyRenderContext.SetDepthStencilState"/> is inlined by the JIT, so
/// the call sites in the GBuffer passes are wrapped by a transpiler instead:
/// it leaves the call in place and substitutes its two arguments, so other
/// transpilers patching the same methods still find that call.
/// </summary>
internal static class TerrainStencil
{
    public const int TerrainBit = 0x20;

    private const int TerrainRef = TerrainBit;

    [ThreadStatic]
    private static int t_scopeDepth;

    [ThreadStatic]
    private static bool t_terrain;

    // Set by SubstituteState and consumed by AdjustStencilRef, which the
    // transpiler emits immediately after it: the two must agree on whether the
    // call is being redirected.
    [ThreadStatic]
    private static bool t_stateSubstituted;

    private static readonly object s_lock = new();
    private static readonly Dictionary<(IDepthStencilState State, bool Terrain), StencilState> s_states =
        new();

    private static volatile bool s_markingApplied;
    private static volatile bool s_failed;

    /// <summary>True while an opaque GBuffer pass is being recorded on this thread.</summary>
    public static bool IsActive => t_scopeDepth > 0;

    /// <summary>
    /// True once at least one terrain draw has actually been marked. The
    /// overlay shader applies the mask only after that, so a missing hook or a
    /// scene without terrain keeps the old unmasked look.
    /// </summary>
    public static bool MarkingApplied => s_markingApplied;

    /// <summary>
    /// The stencil mask needs a single-sampled main depth-stencil and a
    /// non-stereo view; MSAA would require resolving stencil, which D3D11 does
    /// not support, and stereo owns another stencil bit and its own views.
    /// </summary>
    public static bool Supported
    {
        get
        {
            try
            {
                return !MyRender11.MultisamplingEnabled && !MyStereoRender.Enable;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void Enter(bool terrain)
    {
        if (s_failed)
            return;

        if (t_scopeDepth++ == 0)
            t_terrain = terrain;
    }

    public static void Exit()
    {
        if (t_scopeDepth > 0 && --t_scopeDepth == 0)
            t_terrain = false;
    }

    /// <summary>
    /// First half of a wrapped <c>MyRenderContext.SetDepthStencilState</c> call:
    /// returns a stencil-enabled copy of the state while a GBuffer pass is being
    /// recorded, or the original state when the call must be left alone.
    /// </summary>
    public static IDepthStencilState SubstituteState(IDepthStencilState original)
    {
        t_stateSubstituted = false;

        // Multisampled and stereo views cannot use the mask anyway, and other
        // stencil users (the game's stereo states, other plugins) must keep
        // their own bit and comparison. Leave the call alone in both cases.
        if (!Supported || !IsActive || s_failed)
            return original;

        DepthStencilStateDescription description =
            original != null ? original.Description : DefaultDescription();

        if (description.IsStencilEnabled)
            return original;

        // Decals and transparent geometry only read depth. They must not
        // overwrite the first-surface classification.
        if (!description.IsDepthEnabled || description.DepthWriteMask != DepthWriteMask.All)
            return original;

        bool terrain = t_terrain;
        IDepthStencilState substitute = GetOrCreateState(original, description, terrain);

        if (substitute == null)
            return original;

        t_stateSubstituted = true;

        if (terrain)
            s_markingApplied = true;

        return substitute;
    }

    /// <summary>
    /// Second half of a wrapped call: the stencil reference that goes with the
    /// state returned by <see cref="SubstituteState"/>. Non-terrain draws keep
    /// whatever reference the original call passed.
    /// </summary>
    public static int AdjustStencilRef(int stencilRef)
    {
        if (!t_stateSubstituted)
            return stencilRef;

        t_stateSubstituted = false;
        return t_terrain ? TerrainRef : stencilRef;
    }

    /// <summary>
    /// Called by the transpiler when a call site could not be wrapped, for
    /// example because the game passed a non-zero stencil reference there. The
    /// overlay keeps its unmasked look instead of breaking the caller.
    /// </summary>
    public static void LogCallSiteNotWrapped(string site)
    {
        MyLog.Default.Warning(
            $"{Plugin.Name}: no wrapable depth-stencil call in {site}; "
                + "the terrain mask is not applied there"
        );
    }

    public static void OnDeviceReset()
    {
        lock (s_lock)
        {
            foreach (StencilState state in s_states.Values)
                state.Resource?.Dispose();

            s_states.Clear();
        }

        s_markingApplied = false;
        s_failed = false;
    }

    private static IDepthStencilState GetOrCreateState(
        IDepthStencilState original,
        DepthStencilStateDescription description,
        bool terrain
    )
    {
        var key = (original, terrain);

        lock (s_lock)
        {
            if (s_states.TryGetValue(key, out StencilState cached))
                return cached;

            try
            {
                DepthStencilStateDescription stencilDescription = WithStencil(description);
                var resource = new DepthStencilState(MyRender11.DeviceInstance, stencilDescription);

                var state = new StencilState(
                    terrain ? "SeXray.TerrainStencilOn" : "SeXray.TerrainStencilOff",
                    stencilDescription,
                    resource
                );

                s_states[key] = state;
                return state;
            }
            catch (Exception e)
            {
                s_failed = true;
                MyLog.Default.Error(
                    $"{Plugin.Name}: failed to create terrain stencil state: {e}"
                );
                return null;
            }
        }
    }

    private static DepthStencilStateDescription WithStencil(
        DepthStencilStateDescription description
    )
    {
        var result = description;
        result.IsStencilEnabled = true;
        result.StencilReadMask = (byte)TerrainBit;
        result.StencilWriteMask = (byte)TerrainBit;

        DepthStencilOperationDescription front = result.FrontFace;
        front.Comparison = Comparison.Always;
        front.FailOperation = StencilOperation.Keep;
        front.DepthFailOperation = StencilOperation.Keep;
        front.PassOperation = StencilOperation.Replace;
        result.FrontFace = front;

        DepthStencilOperationDescription back = result.BackFace;
        back.Comparison = Comparison.Always;
        back.FailOperation = StencilOperation.Keep;
        back.DepthFailOperation = StencilOperation.Keep;
        back.PassOperation = StencilOperation.Replace;
        result.BackFace = back;

        return result;
    }

    /// <summary>
    /// Mirrors the D3D11 default depth-stencil state, which is what the game
    /// uses when it binds a null state in the GBuffer pass.
    /// </summary>
    private static DepthStencilStateDescription DefaultDescription()
    {
        return new DepthStencilStateDescription
        {
            IsDepthEnabled = true,
            DepthComparison = MyRender11.UseComplementaryDepthBuffer
                ? Comparison.Greater
                : Comparison.Less,
            DepthWriteMask = DepthWriteMask.All,
        };
    }

    private sealed class StencilState : IDepthStencilStateInternal
    {
        public StencilState(
            string name,
            DepthStencilStateDescription description,
            DepthStencilState resource
        )
        {
            Name = name;
            Description = description;
            Resource = resource;
        }

        public string Name { get; }

        public DepthStencilStateDescription Description { get; }

        public DepthStencilState Resource { get; }

        public void ChangeDescription(ref DepthStencilStateDescription description)
        {
            // Our states are immutable for the lifetime of the device.
        }
    }
}

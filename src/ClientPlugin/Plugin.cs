using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeXray.Data;
using SeXray.Input;
using VRage.Plugins;
using VRage.Utils;

#if !LOCAL_BUILD
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]
#endif

namespace SeXray;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin, IHandleInputPlugin
{
    public const string Name = "SeXray";

    public static Plugin Instance { get; private set; }

    /// <summary>Absolute path to the HLSL file, set by Pulsar through LoadAssets.</summary>
    public static string ShaderFilePath { get; private set; }

    private bool updateFailed;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Init(object gameInstance)
    {
        Instance = this;

        try
        {
            var harmony = new Harmony(Name);
            harmony.PatchAll(Assembly.GetExecutingAssembly());
        }
        catch (Exception e)
        {
            MyLog.Default.Error($"{Name}: failed to apply patches: {e}");
        }

        MyLog.Default.WriteLine($"{Name}: initialized");
    }

    public void Dispose()
    {
        // Do not call harmony.UnpatchAll() here: it may break other plugins.
        OreVoxelPublisher.Clear();
        Instance = null;
    }

    public void Update()
    {
        if (updateFailed)
            return;

        try
        {
            OreVoxelPublisher.Update();
        }
        catch (Exception e)
        {
            updateFailed = true;
            MyLog.Default.Error($"{Name}: update failed, disabling for this session: {e}");
        }
    }

    public void HandleInput()
    {
        try
        {
            ToggleInput.HandleInput();
        }
        catch (Exception e)
        {
            MyLog.Default.Error($"{Name}: input handling failed: {e}");
        }
    }

    // Called by Pulsar with the folder the plugin's asset files were copied into.
    // ReSharper disable once UnusedMember.Global
    public void LoadAssets(string folder)
    {
        try
        {
            var path = Path.Combine(folder, "OreVoxel.hlsl");
            if (File.Exists(path))
            {
                ShaderFilePath = path;
                Rendering.OreVoxelRenderer.SetShaderPath(path);
                MyLog.Default.WriteLine($"{Name}: shader found at {path}");
            }
            else
            {
                MyLog.Default.Warning($"{Name}: shader not found in asset folder: {path}");
            }

            var compositePath = Path.Combine(folder, "OreVoxelComposite.hlsl");
            if (File.Exists(compositePath))
            {
                Rendering.OreVoxelRenderer.SetCompositeShaderPath(compositePath);
                MyLog.Default.WriteLine($"{Name}: composite shader found at {compositePath}");
            }
            else
            {
                MyLog.Default.Warning(
                    $"{Name}: composite shader not found in asset folder: {compositePath}"
                );
            }

            var blurPath = Path.Combine(folder, "OreVoxelBlur.hlsl");
            if (File.Exists(blurPath))
            {
                Rendering.OreVoxelRenderer.SetBlurShaderPath(blurPath);
                MyLog.Default.WriteLine($"{Name}: blur shader found at {blurPath}");
            }
            else
            {
                MyLog.Default.Warning(
                    $"{Name}: blur shader not found in asset folder: {blurPath}"
                );
            }
        }
        catch (Exception e)
        {
            MyLog.Default.Error($"{Name}: failed to load assets from {folder}: {e}");
        }
    }
}

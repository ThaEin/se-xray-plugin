using System;
using System.Collections.Generic;
using VRage.Game;
using VRageMath;

namespace SeXray.Data;

/// <summary>
/// Palette used for the ore voxel mesh. Colors are sRGB (as written in the table);
/// the shader converts them to linear before the sRGB backbuffer encodes them again.
/// </summary>
internal static class OreColors
{
    public static readonly Vector4 Fallback = Parse("#888888");

    private static readonly Dictionary<string, Vector4> ByOre = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Iron"] = Parse("#C0703C"),
        ["Cobalt"] = Parse("#2D5BD0"),
        ["Nickel"] = Parse("#9BBF4A"),
        ["Silicon"] = Parse("#B9C2C9"),
        ["Gold"] = Parse("#D4AF37"),
        ["Silver"] = Parse("#C8C8C8"),
        ["Platinum"] = Parse("#B9A7C9"),
        ["Uranium"] = Parse("#3FBF5F"),
        ["Magnesium"] = Parse("#D0D0D0"),
        ["Ice"] = Parse("#9FD8F0"),
        ["Stone"] = Parse("#888888"),
    };

    public static Vector4 For(MyVoxelMaterialDefinition material)
    {
        if (material == null)
            return Fallback;

        if (ByOre.TryGetValue(material.MinedOre ?? string.Empty, out var color))
            return color;

        if (ByOre.TryGetValue(material.MaterialTypeName ?? string.Empty, out color))
            return color;

        return Fallback;
    }

    private static Vector4 Parse(string hex)
    {
        int rgb = int.Parse(hex.Substring(1), System.Globalization.NumberStyles.HexNumber);
        return new Vector4(
            ((rgb >> 16) & 0xFF) / 255f,
            ((rgb >> 8) & 0xFF) / 255f,
            (rgb & 0xFF) / 255f,
            1f
        );
    }
}

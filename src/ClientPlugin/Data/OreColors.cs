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

    // The metallic ores have no color of their own, so their hues are chosen
    // for separation instead: the additive overlay turns every near-white
    // palette entry into the same pale cloud. Spacing the hues around the
    // wheel, and keeping the neutrals at different brightnesses, is what makes
    // magnesium, silicon, silver, platinum and ice readable next to each other.
    private static readonly Dictionary<string, Vector4> ByOre = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Iron"] = Parse("#C0562B"),
        ["Cobalt"] = Parse("#2F4FD8"),
        ["Nickel"] = Parse("#9DBF2E"),
        ["Silicon"] = Parse("#17A88F"),
        ["Gold"] = Parse("#D8A21E"),
        ["Silver"] = Parse("#8FA3B8"),
        ["Platinum"] = Parse("#8E5CF0"),
        ["Uranium"] = Parse("#3FD24A"),
        ["Magnesium"] = Parse("#E060B0"),
        ["Ice"] = Parse("#52C8F0"),
        ["Stone"] = Parse("#6F6F6F"),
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

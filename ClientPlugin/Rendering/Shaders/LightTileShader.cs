using System;
using System.IO;
using System.Text.RegularExpressions;

namespace ClientPlugin.Rendering.Shaders;

public static class LightTileShader
{
    public const string Variant="f1bcea60cd6e8a9656e38f518e5aa7fb00b1ada6ffbb87dd8ccdb1feb4f7b753";
    public const string Contract="StockDepthTiles-Ordered32768-3";
    // Bits in the group-shared light mask: the most point lights one frame may submit. Matches
    // render_limits::max_point_lights (Native/src/render_limits.h); raising it needs a new package.
    public const int MaskBits=32768;
    public static string DeriveSource(string source)
    {
        string Replace(string text,string pattern,string value)
        {
            var regex=new Regex(pattern,RegexOptions.CultureInvariant);
            if(regex.Matches(text).Count!=1)throw new InvalidDataException("Stock tile source contract changed: "+pattern);
            return regex.Replace(text,value);
        }
        const int words=MaskBits/32;
        source=Replace(source,@"groupshared uint sTileNumLights;","groupshared uint sTileNumLights;\ngroupshared uint sLightMask["+words+"];");
        // Every thread clears part of the mask before the first group barrier; the mask is first written after the second.
        source=Replace(source,@"#ifndef MS_SAMPLE_COUNT","for (uint clearWord = ThreadIndex; clearWord < "+words+"; clearWord += GROUP_THREADS) sLightMask[clearWord] = 0;\n\n#ifndef MS_SAMPLE_COUNT");
        source=Replace(source,@"uint listIndex;\s*InterlockedAdd\(sTileNumLights, 1, listIndex\);\s*TileIndices\[frame_\.Light\.tiles_num \+ tileIndex \* frame_\.Light\.maxTileLights \+ listIndex\] = index;",
            "if (index < "+MaskBits+") InterlockedOr(sLightMask[index / 32], 1u << (index % 32));");
        // Lights in index order (the scene orders them by importance), at most maxTileLights a tile:
        // the total may exceed the per-tile list length.
        source=Replace(source,@"TileIndices\[tileIndex\] = sTileNumLights;",
            "uint maskWords = min((pointlights_num + 31) / 32, "+words+"u);\n"+
            "        for (uint word = 0; word < maskWords && sTileNumLights < frame_.Light.maxTileLights; ++word) {\n"+
            "            uint bits = sLightMask[word];\n"+
            "            while (bits != 0 && sTileNumLights < frame_.Light.maxTileLights) {\n"+
            "                uint bit = firstbitlow(bits);\n"+
            "                bits &= bits - 1;\n"+
            "                TileIndices[frame_.Light.tiles_num + tileIndex * frame_.Light.maxTileLights + sTileNumLights++] = word * 32 + bit;\n"+
            "            }\n"+
            "        }\n"+
            "        TileIndices[tileIndex] = sTileNumLights;");
        const string pixel="frame_.Screen.offset + dispatchThreadID.xy";
        if(source.Split(new[]{pixel},StringSplitOptions.None).Length!=3)throw new InvalidDataException("Stock tile depth load contract changed.");
        source=source.Replace(pixel,"frame_.Screen.offset + min(dispatchThreadID.xy, frame_.Screen.resolution - 1)");
        return source;
    }
}

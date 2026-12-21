// Variable-rate shading image (SE_VULKAN_SHADING_RATE): one texel per shading-rate tile of the next frame's GBuffer pass.
// Each group reads one tile of this frame's opaque-lit HDR scene (plus a one-pixel border) and measures the largest
// neighbour luminance step along each axis, relative to the tile's mean (Weber contrast). Axes whose steps all stay below
// Threshold may be shaded at half rate: 2x2, 2x1, 1x2 or full rate, in the Vulkan rate encoding (log2 width << 2 | log2
// height). Only pipelines that opt in (the voxel GBuffer pipelines) apply the image; everything else keeps full rate.
[[vk::binding(0)]] Texture2D<float4> Scene;
[[vk::binding(1)]] RWTexture2D<uint> Rates;
[[vk::binding(2)]] RWByteAddressBuffer Counts; // tiles per rate: 1x1, 2x1, 1x2, 2x2
struct Constants { uint Width, Height, Tile, Reserved; float Threshold, Pad0, Pad1, Pad2; };
[[vk::push_constant]] Constants c;
#define MAX_SPAN 17
// Wave variant (shading_rate_cs_wave: full subgroups, 64x1 groups, 16-bit luminance in workgroup memory): subgroup
// reductions replace the six-round groupshared tree. Maxima are exact; the per-subgroup sums are added in subgroup order,
// so the mean may differ from the groupshared variant in its last bits.
#ifdef SEVK_WAVE
#define LUMA float16_t
#else
#define LUMA float
#endif
groupshared LUMA Luma[MAX_SPAN * MAX_SPAN];
groupshared uint StepX[64], StepY[64], Sum[64];
#ifdef SEVK_WAVE
groupshared uint Disorder;
#endif
float luminance(int2 p)
{
    p = clamp(p, int2(0, 0), int2(int(c.Width) - 1, int(c.Height) - 1));
    float3 v = Scene.Load(int3(p, 0)).rgb;
    float l = dot(v, float3(0.2126, 0.7152, 0.0722));
    // Non-finite or negative values never make a tile coarser.
    return (l >= 0 && l < 65504) ? l : 65504;
}
#ifdef SEVK_WAVE
[numthreads(64, 1, 1)]
#else
[numthreads(8, 8, 1)]
#endif
void main(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    int tile = int(c.Tile), span = tile + 1;
    int2 origin = int2(group.xy) * tile;
    for (int i = int(lane); i < span * span; i += 64)
        Luma[i] = (LUMA)luminance(origin + int2(i % span, i / span));
#ifdef SEVK_WAVE
    if (lane == 0) Disorder = 0;
#endif
    GroupMemoryBarrierWithGroupSync();
    float stepX = 0, stepY = 0, sum = 0;
    for (int j = int(lane); j < tile * tile; j += 64)
    {
        int x = j % tile, y = j / tile;
        LUMA l = Luma[y * span + x];
        stepX = max(stepX, float(abs(Luma[y * span + x + 1] - l)));
        stepY = max(stepY, float(abs(Luma[(y + 1) * span + x] - l)));
        sum += float(l);
    }
    // Non-negative floats order as their bit patterns.
#ifdef SEVK_WAVE
    {
        uint size = WaveGetLaneCount(), first = WaveReadLaneFirst(lane);
        // Subgroup k must hold group lanes [k*size, (k+1)*size) for the slot below; otherwise the group uses the tree.
        bool ordered = WaveActiveAllTrue(first + WaveGetLaneIndex() == lane && first % size == 0);
        float waveX = WaveActiveMax(stepX), waveY = WaveActiveMax(stepY), waveSum = WaveActiveSum(sum);
        if (!ordered && WaveIsFirstLane()) InterlockedOr(Disorder, 1u);
        if (WaveIsFirstLane()) { StepX[lane / size] = asuint(waveX); StepY[lane / size] = asuint(waveY); Sum[lane / size] = asuint(waveSum); }
        GroupMemoryBarrierWithGroupSync();
        if (!Disorder)
        {
            if (lane != 0) return;
            for (uint w = 1; w < 64 / size; ++w)
            {
                StepX[0] = max(StepX[0], StepX[w]); StepY[0] = max(StepY[0], StepY[w]);
                Sum[0] = asuint(asfloat(Sum[0]) + asfloat(Sum[w]));
            }
        }
        else
        {
            GroupMemoryBarrierWithGroupSync();
#endif
    StepX[lane] = asuint(stepX); StepY[lane] = asuint(stepY); Sum[lane] = asuint(sum);
    GroupMemoryBarrierWithGroupSync();
    for (uint s = 32; s > 0; s >>= 1)
    {
        if (lane < s)
        {
            StepX[lane] = max(StepX[lane], StepX[lane + s]);
            StepY[lane] = max(StepY[lane], StepY[lane + s]);
            Sum[lane] = asuint(asfloat(Sum[lane]) + asfloat(Sum[lane + s]));
        }
        GroupMemoryBarrierWithGroupSync();
    }
#ifdef SEVK_WAVE
        }
    }
#endif
    if (lane != 0) return;
    float mean = asfloat(Sum[0]) / float(tile * tile);
    float limit = c.Threshold * max(mean, 1e-4);
    bool coarseX = asfloat(StepX[0]) < limit, coarseY = asfloat(StepY[0]) < limit;
    uint rate = (coarseX ? 4u : 0u) | (coarseY ? 1u : 0u);
    Rates[group.xy] = rate;
    uint kind = coarseX ? (coarseY ? 3u : 1u) : (coarseY ? 2u : 0u);
    Counts.InterlockedAdd(kind * 4, 1);
}

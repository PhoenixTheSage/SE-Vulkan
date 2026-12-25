using System;

namespace ClientPlugin.Bootstrap;

// User render limits on Vulkan. The defaults match DX11; each may only be raised. The maxima mirror
// Native/src/render_limits.h, where the reason for each is given (memory for particles, the light-tile
// shader's mask for point lights, the GPU scene's 64 view bits for shadowed spotlights).
// BCL only: BackendConfiguration stores these values and is loaded before game types.
public static class RenderLimits
{
    public const int DefaultParticles = 409600, MaxParticles = 4096000, ParticleGroup = 256, ParticleStep = 102400;
    public const int DefaultPointLights = 4096, MaxPointLights = 32768, PointLightStep = 1024;
    // Shadowed spotlights: DX11's 4 nearest by default (16 before 2026-12-23); MaxShadowedSpots is the GPU scene's 64-bit
    // view masks (Native/src/render_limits.h).
    public const int DefaultShadowedSpots = 4, MaxShadowedSpots = 24;

    // Rounded to the stock particle shaders' 256-thread groups.
    public static int Particles(int value) => (int)Math.Round(Clamp(value, DefaultParticles, MaxParticles) / (double)ParticleGroup) * ParticleGroup;
    public static int PointLights(int value) => Clamp(value, DefaultPointLights, MaxPointLights);
    public static int ShadowedSpots(int value) => Clamp(value, DefaultShadowedSpots, MaxShadowedSpots);
    static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
}

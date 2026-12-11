# SE-Vulkan

An experimental **Vulkan 1.4** renderer for Space Engineers 1 (1.211.019), loaded as a Pulsar plugin.

- **Windows:** Pulsar Legacy (.NET Framework 4.8) and Interim (.NET 10)
- **Linux:** Pulsar Interim with LinuxCompat (SDL3); live acceptance still pending

DX11 stays the default renderer. If Vulkan can't start, the game falls back to DX11 and reports why.

## What it renders

SE-Vulkan runs the game's own shaders, compiled to SPIR-V: all 20,736 runtime variants validate for Vulkan 1.4. It renders:

- grids, characters and skinning, with stock materials and lighting
- asteroids and planets, including atmosphere, clouds, fog and foliage
- glass, decals, billboards and GPU particles
- reflections, shadows, ambient occlusion, bloom, tone mapping and FXAA
- intro and menu video

Full visual parity and broad gameplay acceptance are still in progress. See [Rendering Status](https://github.com/PhoenixTheSage/SE-Vulkan/wiki/Rendering-Status).

## Using it

1. Enable **Vulkan** in a Pulsar profile without DX11-only graphics plugins.
2. In game, choose **Display → Renderer → Vulkan**, accept, and restart.
3. Open the plugin config and use **Show Status** to see what is active.

Settings are saved in `Storage/Vulkan.cfg`. After two renderer crashes in a row, the main menu offers to fall back to DX11. More in [Using SE-Vulkan](https://github.com/PhoenixTheSage/SE-Vulkan/wiki/Using-SE-Vulkan).

## Building

Requires the .NET 10 SDK, Visual Studio C++ Build Tools and CMake 3.24+. No Vulkan SDK is needed.

```powershell
python setup.py                                          # find the game and Pulsar
./scripts/build-native.ps1 -Configuration Release -Deploy
dotnet build Vulkan.sln -c Release                       # builds and deploys to Pulsar
```

Media, Linux, shader catalog and path details are in [Building from Source](https://github.com/PhoenixTheSage/SE-Vulkan/wiki/Building-from-Source).

## Documentation

| | |
|---|---|
| [Wiki](https://github.com/PhoenixTheSage/SE-Vulkan/wiki) | Usage, building, [testing](https://github.com/PhoenixTheSage/SE-Vulkan/wiki/Testing) and [release assets](https://github.com/PhoenixTheSage/SE-Vulkan/wiki/Release-Assets) |
| [Docs/Architecture.md](Docs/Architecture.md) | How the renderer is put together |
| [Docs/Acceptance.md](Docs/Acceptance.md) | What has been verified and how |
| [CHANGELOG.md](CHANGELOG.md) | Release history |

## License

See [LICENSE](LICENSE).

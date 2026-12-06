# SE1.BlackwellFix

Drop-in fix for the Space Engineers 1 grass crash on NVIDIA RTX 50 ("Blackwell") cards. There are no settings. Grass and moon rocks look and behave like vanilla, and the game's own grass draw distance and grass density options drive them. Density 0 still means no grass.

## What it fixes

Space Engineers generates grass with a DirectX 11 geometry shader that writes points through stream-output, then draws them with `DrawAuto` (`MyFoliageGeneratingPass` and `MyFoliageRenderingPass`, shader `Foliage/FoliageStreaming.hlsl`). Grass is the only user of that legacy path in the game. Blackwell DX11 drivers fail on it and remove the device, so the game dies with `DXGI_ERROR_DEVICE_REMOVED`. Setting grass density to 0 avoids the crash only because no grass is generated.

The plugin keeps the whole vanilla foliage system and swaps out only the 3 calls that touch stream-output.

1. Generation runs as a compute shader. It reads the voxel cell's vertex and index buffers and writes foliage points into a UAV buffer, counting them into indirect draw arguments.
2. Rendering uses `DrawInstancedIndirect` with a vertex shader that builds each grass billboard or rock dome. The vanilla foliage pixel shader stays bound.
3. No geometry shader, stream-output target or `DrawAuto` call is used anywhere.

## How vanilla behaviour is reproduced

Both new shaders `#include` the game's own `Content/Shaders` files at runtime and compile with the game's `d3dcompiler_47.dll`. The include handler turns the two vanilla geometry shaders into plain functions, so Keen's code runs unchanged. It replaces only the stream types, the `point` and `triangle` input modifiers and `[maxvertexcount]`.

| Vanilla behaviour | How it is kept |
| --- | --- |
| Density, density 0, per-material density | Vanilla CPU code is untouched (`MyFoliageComponent.FillStreams`, `GrassDensityFactor`, `FoliageMultiplier`). Vanilla still fills the foliage constant buffer, which the compute shader reads. With density 0 no stream buffer exists, so nothing is generated or drawn. |
| Placement, spawn count per triangle, seeds | The vanilla `FoliageStreaming.hlsl` generation code runs once per voxel triangle. The compute shader rebuilds its 3 input vertices exactly as the voxel `FOLIAGE_STREAMING_PASS` vertex shader does. Position is `position * voxel_scale`, untranslated like vanilla, the normal is rotated by the object matrix, and the material weights come from `unpack_voxel_weights`. |
| Grass types and textures per material | `MaterialFoliage.Type` selects the grass or rock vertex shader, like vanilla's 2 geometry shaders. The vanilla pixel shader, texture arrays and material table are bound by vanilla code. |
| Draw distance, LOD, distance scaling, thinning | CPU culling (`GrassDrawDistance`, LOD limits) is untouched. The vanilla `Foliage.hlsl` per-point code runs inside the vertex shader, including the far clip, the size bump and the `GetSkip` thinning. |
| Wind and bending | Vanilla `CalculateWindOffset` and the bend code run unchanged, driven by the frame's wind vector and time. |
| Colour and lighting | The vanilla pixel shader writes the same GBuffer, so deferred lighting is the same. |
| Shadows | Vanilla grass is drawn only in the main view and is not drawn into shadow maps. That is unchanged. |
| Moon pebbles and rocks | Vanilla `RockFoliage.hlsli` `SpawnPebble` runs unchanged. It keeps the big and small stone split, the 7.5 m cull of small stones, `CalculateRockScale` and the dome shape. |
| Render state | Vanilla `Begin` and `RecordCommands` still set render targets, no-cull rasterizer, depth and blend state, and constant buffers. The plugin binds only its vertex shader, point buffer and topology. |

The vertex shader runs the vanilla per-point code once per output vertex and keeps the one strip vertex it needs. Triangles are emitted as a list with the strip winding kept.

Parity limits:

- Vanilla writes points in triangle order, while the compute shader writes them in atomic order. Only the draw order of overlapping blades changes.
- The packed point normal is decoded with a float division instead of the hardware UNORM conversion. The two values differ by about 1e-7, which is not visible.
- The vanilla stream-output buffers are still allocated, because their pool owns the buffer lifetime. The plugin keeps a second buffer of the same size.

When a foliage part produces more points than its buffer holds, the compute shader drops the extra points. The vertex shader also turns any instance past the buffer capacity into zero-area triangles, so stray blades never appear at the world origin.

## Install

Install it through Pulsar, the Space Engineers 1 plugin loader, as a local or GitHub plugin. Pulsar supplies `0Harmony`.

To build it yourself:

```
dotnet build -c Release -p:Bin64="<SpaceEngineers>\Bin64"
```

`Bin64` defaults to `C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64`.

## Checking it works

The game log (`%AppData%\SpaceEngineers\SpaceEngineers_*.log`) shows lines starting with `[SE1.BlackwellFix]`:

- `20/20 reflection targets resolved`, then `Shaders compiled`, then `Active`. That means the fix is running.
- A line listing missing targets, or a shader error, means a game update changed something. The plugin then patches nothing and vanilla grass runs as before.
- `Runtime error, falling back to vanilla foliage` means an unexpected error happened while rendering. It also switches back to vanilla.

## Reporting issues

Open an issue with the full game log, your GPU and driver version, and the planet or moon where it happened. A screenshot comparing grass with and without the plugin helps for visual differences.

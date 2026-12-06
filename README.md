# Blackwell Grass Fix

If your Space Engineers crashes with `DXGI_ERROR_DEVICE_REMOVED` on an NVIDIA RTX 50 series card the moment you get near a planet, this is the fix. Install it and play with grass turned back on.

There's nothing to set up. Grass, moon pebbles and rocks look and move the same as in the vanilla game, and the game's own grass density and draw distance options still work.

## Why the game crashes

Space Engineers builds its grass with an old DirectX 11 trick called stream-output, and grass is the only thing in the game that still uses it. The current drivers for RTX 50 cards fail on it, Windows resets the graphics card, and the game dies. Turning grass density down to 0 hides the problem because then no grass is built at all.

## What the plugin changes

The plugin swaps out only the three calls that use stream-output and leaves the rest of the game's grass system alone.

1. Grass placement now runs in a compute shader, using Keen's own placement code.
2. Grass drawing uses a normal indirect draw instead of the old `DrawAuto` call.
3. The game's own shader files are compiled into the new shaders when the game starts, so wind, fading, density and per-planet grass types all come from the game.

## Good to know

- Grass uses about twice as much video memory as before, because the game still sets aside its old buffers. On an RTX 50 card you won't notice it.
- Overlapping blades can draw in a slightly different order than in vanilla. You can't see the difference.
- If a game update changes the grass code, the plugin logs what's missing and steps aside so vanilla grass runs, instead of crashing.

## Install

Enable **Blackwell Grass Fix** in [SE1 Plugin Loader](https://se1pl.dev/plugins/blackwell-grass-fix).

## License

MIT, by yellow51.

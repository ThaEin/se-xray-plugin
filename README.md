![Ore deposits of every type](doc/assets/header.png)

# Xray plugin for Space Engineers

SeXray is a client-side [Pulsar](https://github.com/SpaceGT/Pulsar) plugin that renders the ore
deposits your own ore detectors have already found as translucent coloured volumes inside the
terrain, so you can plan a tunnel instead of guessing where a vein goes.

The plugin does not scan, reveal or remember anything by itself. Every voxel it draws comes from
`MyHud.OreMarkers` — the same markers the vanilla HUD already shows. If no detector of yours has
seen a deposit, SeXray cannot draw it.

## Installation

- Install [Pulsar](https://github.com/SpaceGT/Pulsar) for Space Engineers.
- Add [ThaEin/se-xray-plugin](https://github.com/ThaEin/se-xray-plugin) to Pulsar's plugin list and
  enable **SeXray**.
- Press **Ctrl+X** in game to switch the overlay on and off. The combination can be rebound in the
  plugin's settings dialog, which opens with `Ctrl+Alt+/`.

## Screenshots

On a planet, the vanilla labels are all the information you get until the overlay fills in the
deposit's shape:

| Overlay off | Overlay on |
| --- | --- |
| ![Iron, nickel and cobalt on a planet, overlay off](doc/assets/example-1-off.png) | ![Iron, nickel and cobalt on a planet, overlay on](doc/assets/example-1-on.png) |

Ice on the dark side of an asteroid, where you would otherwise be flying blind:

| Overlay off | Overlay on |
| --- | --- |
| ![Ice deposit, overlay off](doc/assets/example-2-off.png) | ![Ice deposit, overlay on](doc/assets/example-2-on.png) |

## Honest by design

A detector only reports the slice it actually scanned. Where its data ends, the overlay ends too:
SeXray does not extrapolate, expand the radius or fill in the gaps.

![A detector slice ending](doc/assets/totally-fair.png)

## Development

Pulsar compiles plugin sources at game startup, so a restart is enough to pick up changes. Point
Pulsar at a working copy with `-sources`, then add this repository with the Sources button and load
`plugin.xml` with it.

- `src/ClientPlugin/Data` — detector reading, voxel extraction, palettes
- `src/ClientPlugin/Rendering` — fullscreen raymarch and composite passes
- `src/ClientPlugin/Shaders` — HLSL sources, loaded from disk by the game's shader compiler

# CATSEYE

A from-scratch level editor for **Super Mario 3D World + Bowser's Fury** (Nintendo Switch).

CATSEYE reads the game's own files, renders the real 3D levels — with textures, shading, and
skeletal animation — and lets you move, duplicate, and delete objects, then save your edits back
into a form the game can load.

> **You must own the game.** CATSEYE ships **no** Nintendo data. It only reads files **you** have
> legally dumped from your own copy. It is not affiliated with or endorsed by Nintendo. Don't share
> game files, keys, or dumps.

## Features

- Reads the Switch file formats **from scratch** — Yaz0, SARC, BYML v2, BFRES v9, BNTX
- Real-time **OpenGL** viewport with textures and an SM3DW-style shader (baked-AO vertex color,
  half-Lambert, rim light)
- **Skeletal animation** (FSKA) decoded and played live with GPU skinning
- **Object editing** — select, move with a 3D gizmo (grid snapping), duplicate, delete
- **GPU color-picking** for pixel-perfect selection
- **Level picker** with the real in-game course names (all 116 stages)
- WASD fly camera, wireframe/texture/sky toggles, and more

## Requirements

- Windows, **.NET 10**
- A GPU supporting **OpenGL 3.3+**
- Your own dumped RomFS (`StageData` + `ObjectData`)

## Getting started

See **[TUTORIAL.html](TUTORIAL.html)** for the full setup guide (dumping, extracting the RomFS in
Eden, first launch, controls, and getting edits into the game).

Build from source:

```
dotnet run
```

On first launch you'll point CATSEYE at your `StageData` and `ObjectData` folders; the paths are
saved for next time.

## Credits & legal

See **[CREDITS.html](CREDITS.html)**. Licensed under the [MIT License](LICENSE).

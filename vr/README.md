# Micro to macro world

A 3D world to explore in a browser. It shows an idea for drawing large VR worlds quickly: describe objects as compact forms, keep snapshots of them in a grid around the player, and refresh only what has changed.

Download `micro-to-macro-world.html` and open it in Chrome or Edge on a PC. GitHub shows the code instead of running it.

The scale slider travels between five views:

1. **One point:** a ray finds a rock's surface in a few steps, with no triangles.
2. **One form:** 32 numbers describe the rock, and the ground reshapes it.
3. **Hypercube:** snapshots surround the rock, and the avatar's position chooses which ones blend.
4. **Around you:** nested grids follow the avatar, and only the edge tiles are rewritten.
5. **Torus:** the grid's opposite edges join, with the avatar inside.

This is a working model of the idea, not a finished renderer. The page links to the established techniques it builds on and says what is still unproven.

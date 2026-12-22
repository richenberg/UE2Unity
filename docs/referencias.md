# References

- **Reddit r/Unity3D, a material conversion tool** (https://www.reddit.com/r/Unity3D/comments/1hknhxf/)
  - Flip the green channel of the normal map (DirectX to OpenGL).
  - Convert roughness to smoothness with `1-r`.
  - Show comparisons under equivalent lighting. That was the main criticism the author got.
- **Fab, "Unreal To Unity Exporter 2026"** (https://www.fab.com/listings/6acd4c02-aaad-4169-99c4-df5082f64692)
  - A plugin on the Unreal side that writes FBX.
  - Exports the animations compatible with the skeleton, notifies included.
  - Materials through custom shaders, or Standard plus a bake.
  - Limitations: cloth, particles, groom, sequences, light intensity.
- **ArtStation, Thiago Klafke** (https://www.artstation.com/blogs/thiagoklafke/v33Py/). Could not be read, 403.
- **Project Exodus** (Unity to Unreal, BSD): https://github.com/NegInfinity/ProjectExodus
  - Code to look at for axis conversion and for skeletal meshes in the opposite direction.
  - Skeletal was the most fragile part there: characters split across several objects, the state
    machine not recreated, a -90 degree rotation from handedness.

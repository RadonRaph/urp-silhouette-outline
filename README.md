# Silhouette Outline

Blurred silhouette outline for URP. Depth tested, XR compatible.

## How it works

1. Copy the scene depth.
2. Draw outlined objects as flat colors, depth tested against that copy.
3. Blur the mask vertically then horizontally.
4. Subtract the silhouette, leaving a ring.
5. Blend the ring over the camera color.

## Requirements

- Unity 6000.3+
- URP 17.3+ with Render Graph (Compatibility Mode not supported)

## Install

Package Manager > `+` > *Install package from git URL*:

```
https://github.com/RadonRaph/urp-silhouette-outline.git
```

## Usage

1. Add the **Silhouette Outline** Renderer Feature to your Universal Renderer Data.
2. Add the **URP Outline** component to a GameObject, set its color and width.

Its `MeshRenderer` and `SkinnedMeshRenderer` (children included) are outlined while the component is enabled.

```csharp
var outline = go.AddComponent<URPOutline>();
outline.Color = Color.yellow;
outline.Width = 6f;
outline.Strength = 0.5f; // 0..1, renders at Width * Strength
```

Call `RefreshRenderers()` after changing the hierarchy at runtime. With a `LODGroup`, only LOD 0 is outlined.

Or draw meshes directly:

```csharp
using SilhouetteOutline;

// Persistent
int handle = OutlineManager.AddInstruction(new OutlineInstruction(mesh, matrix, Color.cyan, width: 4f));
OutlineManager.UpdateInstruction(handle, new OutlineInstruction(mesh, newMatrix, Color.cyan));
OutlineManager.RemoveInstruction(handle);

// Current frame only
OutlineManager.AddFrameInstruction(new OutlineInstruction(mesh, matrices, colors));
```

## Settings

| Setting | Description |
| --- | --- |
| Render Pass Event | Default `BeforeRenderingPostProcessing`. |
| Depth Bias / Slope Depth Bias | Slack for the silhouette depth test. |
| Occlude Outline | Hide the outline where the scene is in front of the object. Costs extra texture reads and three R32F targets. |
| Occlusion Tolerance | How far (world units) the scene can be in front before the outline fades. Keeps contact edges visible. |
| Multi Width | How outlines of different widths are rendered, see below. |

Width is in pixels. The width rendered is `Width * Strength`.

**Multi Width** only matters when several widths are on screen:

- **Single Blur (Faster)**, default: one blur at the widest width, each narrower outline is thinned in the cut. Cost does not depend on the number of widths, so Strength can be animated freely. Narrow outlines next to a much wider one are less smooth, and neighbouring outlines influence each other's width and color. Uses three extra R16F full screen textures.
- **Blur Per Width (Cleaner)**: each distinct width runs its own blur chain. Exact result, but stick to a few values.

## XR

Supports single pass instanced, multiview and multi pass. Not yet tested on device.

Width is in pixels, so headsets usually need a higher value.

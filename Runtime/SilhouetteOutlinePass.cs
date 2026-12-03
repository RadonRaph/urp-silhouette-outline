using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace SilhouetteOutline
{
    /// <summary>
    /// Silhouette, blur, cut and merge. The silhouettes are depth tested against a copy of the scene depth, so only
    /// the visible part of an outlined object produces an outline.
    /// The blur radius is the outline width. With Blur Per Width, outlines are grouped by width and each group runs its
    /// own chain. With Single Blur, one chain runs at the widest width and the cut thins each outline by its ratio to it.
    /// With occlusion on, the silhouette depth is dilated along with the blur and the cut hides the outline wherever
    /// the scene is in front of it.
    /// </summary>
    internal sealed class SilhouetteOutlinePass : ScriptableRenderPass
    {
        // Pass indices of Hidden/SilhouetteOutline/Composite.
        private const int PASS_COPY_DEPTH = 0;
        private const int PASS_BLUR_VERTICAL = 1;
        private const int PASS_BLUR_HORIZONTAL = 2;
        private const int PASS_CUT = 3;
        private const int PASS_MERGE = 4;
        private const int PASS_BLUR_VERTICAL_RATIO = 5;
        private const int PASS_BLUR_HORIZONTAL_RATIO = 6;
        private const int PASS_CUT_RATIO = 7;

        // Pass indices of Hidden/SilhouetteOutline/Silhouette.
        private const int PASS_SILHOUETTE = 0;
        private const int PASS_SILHOUETTE_RATIO = 1;

        private const string OCCLUSION_KEYWORD = "_SILHOUETTE_OUTLINE_OCCLUSION";

        // DrawMeshInstanced limit.
        private const int MAX_INSTANCES_PER_DRAW = 1023;

        private static readonly int KernelSizeId = Shader.PropertyToID("_KernelSize");
        private static readonly int OcclusionToleranceId = Shader.PropertyToID("_OcclusionTolerance");
        private static readonly int MaskId = Shader.PropertyToID("_SilhouetteOutlineMask");
        private static readonly int DepthId = Shader.PropertyToID("_SilhouetteOutlineDepth");
        private static readonly int SceneDepthId = Shader.PropertyToID("_SilhouetteOutlineSceneDepth");
        private static readonly int RatioId = Shader.PropertyToID("_SilhouetteOutlineRatio");
        private static readonly int ColorsId = Shader.PropertyToID("_SilhouetteOutlineColors");
        private static readonly int ColorOffsetId = Shader.PropertyToID("_SilhouetteOutlineColorOffset");

        private static readonly Vector4 ScaleBias = new Vector4(1f, 1f, 0f, 0f);

        private struct DrawBatch
        {
            public Mesh Mesh;
            public Matrix4x4[] Matrices;
            public Renderer Renderer;
            public int ColorOffset;
        }

        private class SilhouettePassData
        {
            internal List<DrawBatch> Batches;
            internal Material Material;
            internal GraphicsBuffer Colors;
            internal Matrix4x4[] Scratch;
            internal float DepthBias;
            internal float SlopeDepthBias;
            internal int Pass;
        }

        private class BlitPassData
        {
            internal TextureHandle Source;
            internal TextureHandle Mask;
            internal TextureHandle Depth;
            internal TextureHandle SceneDepth;
            internal TextureHandle Ratio;
            internal float KernelSize;
            internal Material Material;
            internal int Pass;
        }

        // Extra inputs and outputs of a full screen pass, all optional.
        private struct BlitTargets
        {
            public TextureHandle Mask;
            public TextureHandle Depth;
            public TextureHandle SceneDepth;
            public TextureHandle DepthDestination;
            public TextureHandle Ratio;
            public TextureHandle RatioDestination;
            public float KernelSize;
        }

        // Shared by every outline chain of a camera.
        private struct FrameTargets
        {
            public TextureDesc ColorDesc;
            public TextureDesc SilhouetteDepthDesc;
            public TextureDesc RatioDesc;
            public TextureHandle Depth;
            public TextureHandle SceneDepth;
            public TextureHandle CameraColor;
            public bool Occlude;
        }

        private readonly Material _silhouetteMaterial;
        private readonly Material _compositeMaterial;

        // One batch list per distinct width, plus every batch for the shared mask when there are several widths.
        // The w of each color is the outline width, divided by the widest one for Single Blur.
        private readonly List<float> _widths = new List<float>(4);
        private readonly List<List<DrawBatch>> _groups = new List<List<DrawBatch>>(4);
        private readonly List<DrawBatch> _allBatches = new List<DrawBatch>(64);
        private readonly List<Vector4> _colors = new List<Vector4>(128);
        private readonly Matrix4x4[] _scratch = new Matrix4x4[MAX_INSTANCES_PER_DRAW];

        private GraphicsBuffer _colorBuffer;
        private SilhouetteOutlineFeature.OutlineSettings _settings;

        public SilhouetteOutlinePass(Material silhouetteMaterial, Material compositeMaterial)
        {
            _silhouetteMaterial = silhouetteMaterial;
            _compositeMaterial = compositeMaterial;

            ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        public void Setup(SilhouetteOutlineFeature.OutlineSettings settings)
        {
            _settings = settings;
            renderPassEvent = settings.RenderPassEvent;

            CoreUtils.SetKeyword(_silhouetteMaterial, OCCLUSION_KEYWORD, settings.OccludeOutline);
            CoreUtils.SetKeyword(_compositeMaterial, OCCLUSION_KEYWORD, settings.OccludeOutline);
        }

        public void Dispose()
        {
            _colorBuffer?.Release();
            _colorBuffer = null;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (!CollectBatches()) return;

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();

            TextureHandle sceneDepth = resourceData.cameraDepthTexture;
            TextureHandle cameraColor = resourceData.activeColorTexture;
            if (!sceneDepth.IsValid() || !cameraColor.IsValid()) return;

            bool singleBlur = _settings.MultiWidth == SilhouetteOutlineFeature.MultiWidthMode.SingleBlur && _widths.Count > 1;
            float maxWidth = 0f;
            foreach (float width in _widths)
            {
                maxWidth = Mathf.Max(maxWidth, width);
            }

            if (singleBlur) NormalizeWidths(maxWidth);
            UploadColors();

            // Built from the camera target so XR keeps its texture array and eye count.
            var colorDesc = new TextureDesc(cameraData.cameraTargetDescriptor)
            {
                msaaSamples = MSAASamples.None,
                bindTextureMS = false,
                useMipMap = false,
                autoGenerateMips = false,
                enableRandomWrite = false,
                isShadowMap = false,
                memoryless = RenderTextureMemoryless.None,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                format = SystemInfo.GetGraphicsFormat(DefaultFormat.LDR),
                clearBuffer = false,
            };

            var depthDesc = colorDesc;
            depthDesc.format = GetDepthFormat();
            depthDesc.name = "SilhouetteOutline_Depth";
            TextureHandle depth = renderGraph.CreateTexture(depthDesc);

            var frame = new FrameTargets
            {
                ColorDesc = colorDesc,
                SilhouetteDepthDesc = colorDesc,
                RatioDesc = colorDesc,
                Depth = depth,
                SceneDepth = sceneDepth,
                CameraColor = cameraColor,
                Occlude = _settings.OccludeOutline,
            };
            frame.SilhouetteDepthDesc.format = GetSilhouetteDepthFormat();
            frame.RatioDesc.format = GetRatioFormat();

            _compositeMaterial.SetFloat(OcclusionToleranceId, Mathf.Max(_settings.OcclusionTolerance, 0.001f));

            AddCopyDepthPass(renderGraph, sceneDepth, depth);

            if (singleBlur)
            {
                AddOutlineChain(renderGraph, frame, _allBatches, maxWidth, TextureHandle.nullHandle, true);
                return;
            }

            // With several widths the cut uses a mask of every outlined object, so no ring is drawn over another one.
            TextureHandle sharedMask = TextureHandle.nullHandle;
            if (_widths.Count > 1)
            {
                sharedMask = CreateMask(renderGraph, colorDesc, "SilhouetteOutline_SharedMask");
                TextureHandle sharedDepthMask = frame.Occlude ? CreateSilhouetteDepth(renderGraph, frame.SilhouetteDepthDesc, "SilhouetteOutline_SharedDepthMask") : TextureHandle.nullHandle;
                AddSilhouettePass(renderGraph, _allBatches, sharedMask, sharedDepthMask, TextureHandle.nullHandle, depth);
            }

            for (int group = 0; group < _widths.Count; group++)
            {
                AddOutlineChain(renderGraph, frame, _groups[group], _widths[group], sharedMask, false);
            }
        }

        // Silhouette, blur, cut and merge of one set of batches. With a ratio, the silhouette also writes the width ratio
        // of each outline, blurred along with the mask, and the cut thins the ring by it.
        private void AddOutlineChain(RenderGraph renderGraph, in FrameTargets frame, List<DrawBatch> batches, float width, TextureHandle sharedMask, bool withRatio)
        {
            TextureHandle mask = CreateMask(renderGraph, frame.ColorDesc, "SilhouetteOutline_Mask");
            TextureHandle blurA = CreateTexture(renderGraph, frame.ColorDesc, "SilhouetteOutline_BlurA");
            TextureHandle blurB = CreateTexture(renderGraph, frame.ColorDesc, "SilhouetteOutline_BlurB");

            TextureHandle depthMask = TextureHandle.nullHandle;
            TextureHandle depthA = TextureHandle.nullHandle;
            TextureHandle depthB = TextureHandle.nullHandle;
            if (frame.Occlude)
            {
                depthMask = CreateSilhouetteDepth(renderGraph, frame.SilhouetteDepthDesc, "SilhouetteOutline_DepthMask");
                depthA = CreateTexture(renderGraph, frame.SilhouetteDepthDesc, "SilhouetteOutline_DepthA");
                depthB = CreateTexture(renderGraph, frame.SilhouetteDepthDesc, "SilhouetteOutline_DepthB");
            }

            TextureHandle ratioMask = TextureHandle.nullHandle;
            TextureHandle ratioA = TextureHandle.nullHandle;
            TextureHandle ratioB = TextureHandle.nullHandle;
            if (withRatio)
            {
                ratioMask = CreateMask(renderGraph, frame.RatioDesc, "SilhouetteOutline_RatioMask");
                ratioA = CreateTexture(renderGraph, frame.RatioDesc, "SilhouetteOutline_RatioA");
                ratioB = CreateTexture(renderGraph, frame.RatioDesc, "SilhouetteOutline_RatioB");
            }

            AddSilhouettePass(renderGraph, batches, mask, depthMask, ratioMask, frame.Depth);

            AddBlitPass(renderGraph, "SilhouetteOutline_BlurVertical", mask, blurA, withRatio ? PASS_BLUR_VERTICAL_RATIO : PASS_BLUR_VERTICAL,
                new BlitTargets { Depth = depthMask, DepthDestination = depthA, Ratio = ratioMask, RatioDestination = ratioA, KernelSize = width });

            AddBlitPass(renderGraph, "SilhouetteOutline_BlurHorizontal", blurA, blurB, withRatio ? PASS_BLUR_HORIZONTAL_RATIO : PASS_BLUR_HORIZONTAL,
                new BlitTargets { Depth = depthA, DepthDestination = depthB, Ratio = ratioA, RatioDestination = ratioB, KernelSize = width });

            AddBlitPass(renderGraph, "SilhouetteOutline_Cut", blurB, blurA, withRatio ? PASS_CUT_RATIO : PASS_CUT,
                new BlitTargets
                {
                    Mask = sharedMask.IsValid() ? sharedMask : mask,
                    Depth = depthB,
                    SceneDepth = frame.Occlude ? frame.SceneDepth : TextureHandle.nullHandle,
                    Ratio = ratioB,
                });

            AddBlitPass(renderGraph, "SilhouetteOutline_Merge", blurA, frame.CameraColor, PASS_MERGE, default);
        }

        private static TextureHandle CreateTexture(RenderGraph renderGraph, TextureDesc desc, string name)
        {
            desc.name = name;
            desc.clearBuffer = false;
            return renderGraph.CreateTexture(desc);
        }

        private static TextureHandle CreateMask(RenderGraph renderGraph, TextureDesc desc, string name)
        {
            desc.name = name;
            desc.clearBuffer = true;
            desc.clearColor = Color.clear;
            return renderGraph.CreateTexture(desc);
        }

        // Raw device depth of the silhouettes, cleared to the far plane where there is none.
        private static TextureHandle CreateSilhouetteDepth(RenderGraph renderGraph, TextureDesc desc, string name)
        {
            float far = SystemInfo.usesReversedZBuffer ? 0f : 1f;

            desc.name = name;
            desc.clearBuffer = true;
            desc.clearColor = new Color(far, far, far, far);
            return renderGraph.CreateTexture(desc);
        }

        private bool CollectBatches()
        {
            foreach (List<DrawBatch> group in _groups)
            {
                group.Clear();
            }

            _widths.Clear();
            _allBatches.Clear();
            _colors.Clear();

            foreach (OutlineInstruction instruction in OutlineManager.PersistentInstructions)
            {
                AddInstruction(instruction);
            }

            foreach (OutlineInstruction instruction in OutlineManager.FrameInstructions)
            {
                AddInstruction(instruction);
            }

            foreach (URPOutline outline in OutlineManager.Targets)
            {
                if (outline == null) continue;

                // ResolveWidth maps 0 to the default width, so a zero width must be skipped here.
                float width = outline.EffectiveWidth;
                if (width <= 0f) continue;
                width = OutlineInstruction.ResolveWidth(width);

                int colorOffset = -1;
                foreach (URPOutline.Entry entry in outline.Entries)
                {
                    if (!entry.IsDrawable || entry.Mesh == null) continue;

                    if (colorOffset < 0)
                    {
                        colorOffset = _colors.Count;
                        _colors.Add(ColorWithWidth(outline.Color, width));
                    }

                    AddBatch(width,
                        new DrawBatch { Mesh = entry.Mesh, Renderer = entry.Renderer, ColorOffset = colorOffset });
                }
            }

            return _allBatches.Count > 0;
        }

        private void AddInstruction(OutlineInstruction instruction)
        {
            if (!instruction.IsDrawable) return;

            float width = instruction.ResolvedWidth;
            int colorOffset = _colors.Count;
            for (int i = 0; i < instruction.Matrices.Length; i++)
            {
                _colors.Add(ColorWithWidth(instruction.GetColor(i), width));
            }

            AddBatch(width,
                new DrawBatch { Mesh = instruction.Mesh, Matrices = instruction.Matrices, ColorOffset = colorOffset });
        }

        private void AddBatch(float width, DrawBatch batch)
        {
            int group = _widths.IndexOf(width);
            if (group < 0)
            {
                group = _widths.Count;
                _widths.Add(width);
                if (_groups.Count <= group) _groups.Add(new List<DrawBatch>(16));
            }

            _groups[group].Add(batch);
            _allBatches.Add(batch);
        }

        private static Vector4 ColorWithWidth(Color color, float width) => new Vector4(color.r, color.g, color.b, width);

        private void NormalizeWidths(float maxWidth)
        {
            for (int i = 0; i < _colors.Count; i++)
            {
                Vector4 color = _colors[i];
                color.w /= maxWidth;
                _colors[i] = color;
            }
        }

        // Every camera of a frame collects the same data, so overwriting the buffer between cameras is harmless.
        private void UploadColors()
        {
            if (_colorBuffer == null || _colorBuffer.count < _colors.Count)
            {
                _colorBuffer?.Release();
                _colorBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Mathf.Max(_colors.Count, 128)), sizeof(float) * 4);
            }

            _colorBuffer.SetData(_colors);
        }

        private void AddCopyDepthPass(RenderGraph renderGraph, TextureHandle sceneDepth, TextureHandle depth)
        {
            using (var builder = renderGraph.AddRasterRenderPass("SilhouetteOutline_CopyDepth", out BlitPassData passData))
            {
                passData.Source = sceneDepth;
                passData.Material = _compositeMaterial;
                passData.Pass = PASS_COPY_DEPTH;

                builder.UseTexture(sceneDepth);
                builder.SetRenderAttachmentDepth(depth, AccessFlags.Write);
                builder.SetRenderFunc(static (BlitPassData data, RasterGraphContext context) =>
                    Blitter.BlitTexture(context.cmd, data.Source, ScaleBias, data.Material, data.Pass));
            }
        }

        private void AddSilhouettePass(RenderGraph renderGraph, List<DrawBatch> batches, TextureHandle mask, TextureHandle depthMask, TextureHandle ratioMask, TextureHandle depth)
        {
            using (var builder = renderGraph.AddRasterRenderPass("SilhouetteOutline_Silhouette", out SilhouettePassData passData))
            {
                passData.Batches = batches;
                passData.Material = _silhouetteMaterial;
                passData.Colors = _colorBuffer;
                passData.Scratch = _scratch;
                passData.DepthBias = _settings.DepthBias;
                passData.SlopeDepthBias = _settings.SlopeDepthBias;
                passData.Pass = ratioMask.IsValid() ? PASS_SILHOUETTE_RATIO : PASS_SILHOUETTE;

                builder.SetRenderAttachment(mask, 0, AccessFlags.Write);
                if (depthMask.IsValid()) builder.SetRenderAttachment(depthMask, 1, AccessFlags.Write);
                if (ratioMask.IsValid()) builder.SetRenderAttachment(ratioMask, depthMask.IsValid() ? 2 : 1, AccessFlags.Write);
                builder.SetRenderAttachmentDepth(depth, AccessFlags.ReadWrite);
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (SilhouettePassData data, RasterGraphContext context) => DrawSilhouettes(data, context.cmd));
            }
        }

        private void AddBlitPass(RenderGraph renderGraph, string name, TextureHandle source, TextureHandle destination, int pass, BlitTargets targets)
        {
            using (var builder = renderGraph.AddRasterRenderPass(name, out BlitPassData passData))
            {
                passData.Source = source;
                passData.Mask = targets.Mask;
                passData.Depth = targets.Depth;
                passData.SceneDepth = targets.SceneDepth;
                passData.Ratio = targets.Ratio;
                passData.KernelSize = targets.KernelSize;
                passData.Material = _compositeMaterial;
                passData.Pass = pass;

                builder.UseTexture(source);
                if (passData.Mask.IsValid()) builder.UseTexture(passData.Mask);
                if (passData.Depth.IsValid()) builder.UseTexture(passData.Depth);
                if (passData.SceneDepth.IsValid()) builder.UseTexture(passData.SceneDepth);
                if (passData.Ratio.IsValid()) builder.UseTexture(passData.Ratio);
                builder.AllowGlobalStateModification(true);

                builder.SetRenderAttachment(destination, 0, AccessFlags.Write);
                if (targets.DepthDestination.IsValid()) builder.SetRenderAttachment(targets.DepthDestination, 1, AccessFlags.Write);
                if (targets.RatioDestination.IsValid())
                    builder.SetRenderAttachment(targets.RatioDestination, targets.DepthDestination.IsValid() ? 2 : 1, AccessFlags.Write);

                builder.SetRenderFunc(static (BlitPassData data, RasterGraphContext context) =>
                {
                    // Set through the command buffer, not the material, so each group, camera and eye keeps its own values.
                    if (data.KernelSize > 0f) context.cmd.SetGlobalFloat(KernelSizeId, data.KernelSize);
                    if (data.Mask.IsValid()) context.cmd.SetGlobalTexture(MaskId, data.Mask);
                    if (data.Depth.IsValid()) context.cmd.SetGlobalTexture(DepthId, data.Depth);
                    if (data.SceneDepth.IsValid()) context.cmd.SetGlobalTexture(SceneDepthId, data.SceneDepth);
                    if (data.Ratio.IsValid()) context.cmd.SetGlobalTexture(RatioId, data.Ratio);

                    Blitter.BlitTexture(context.cmd, data.Source, ScaleBias, data.Material, data.Pass);
                });
            }
        }

        private static void DrawSilhouettes(SilhouettePassData data, RasterCommandBuffer cmd)
        {
            cmd.SetGlobalBuffer(ColorsId, data.Colors);

            // CPU composed matrices are not bit exact with the scene depth, LEqual needs some slack.
            cmd.SetGlobalDepthBias(data.DepthBias, data.SlopeDepthBias);

            foreach (DrawBatch batch in data.Batches)
            {
                int subMeshCount = batch.Mesh.subMeshCount;

                if (batch.Renderer != null)
                {
                    cmd.SetGlobalFloat(ColorOffsetId, batch.ColorOffset);
                    for (int subMesh = 0; subMesh < subMeshCount; subMesh++)
                    {
                        cmd.DrawRenderer(batch.Renderer, data.Material, subMesh, data.Pass);
                    }

                    continue;
                }

                Matrix4x4[] matrices = batch.Matrices;
                for (int start = 0; start < matrices.Length; start += MAX_INSTANCES_PER_DRAW)
                {
                    int count = Mathf.Min(MAX_INSTANCES_PER_DRAW, matrices.Length - start);

                    // The command buffer copies the matrices, so the scratch array can be reused right away.
                    Matrix4x4[] chunk = matrices;
                    if (start > 0)
                    {
                        System.Array.Copy(matrices, start, data.Scratch, 0, count);
                        chunk = data.Scratch;
                    }

                    cmd.SetGlobalFloat(ColorOffsetId, batch.ColorOffset + start);
                    for (int subMesh = 0; subMesh < subMeshCount; subMesh++)
                    {
                        cmd.DrawMeshInstanced(batch.Mesh, subMesh, data.Material, data.Pass, chunk, count);
                    }
                }
            }

            cmd.SetGlobalDepthBias(0f, 0f);
        }

        // D32 matches the scene depth texture so the copy round trip stays exact.
        private static GraphicsFormat GetDepthFormat()
        {
            return SystemInfo.IsFormatSupported(GraphicsFormat.D32_SFloat, GraphicsFormatUsage.Render)
                ? GraphicsFormat.D32_SFloat
                : CoreUtils.GetDefaultDepthOnlyFormat();
        }

        // Raw device depth needs 32 bits, half precision collapses everything past a few meters.
        private static GraphicsFormat GetSilhouetteDepthFormat()
        {
            return SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, GraphicsFormatUsage.Render)
                ? GraphicsFormat.R32_SFloat
                : GraphicsFormat.R16_SFloat;
        }

        // Holds the premultiplied width ratio, half precision keeps it stable where the blurred coverage is low.
        private static GraphicsFormat GetRatioFormat()
        {
            return SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, GraphicsFormatUsage.Render)
                ? GraphicsFormat.R16_SFloat
                : GraphicsFormat.R8_UNorm;
        }
    }
}

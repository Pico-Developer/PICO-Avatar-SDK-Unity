using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using System.Collections.Generic;
#if PICO_AVATAR_URP_RENDER_GRAPH
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
#endif

namespace Pico
{
	namespace Avatar
	{
		/// <summary>
		/// Draws full screen mesh using given material and pass and reading from source target.
		/// </summary>
		internal class PicoAvatarDrawFullscreenPass : ScriptableRenderPass
		{
			public FilterMode filterMode { get; set; }
			public PicoAvatarDrawFullscreenFeature.Settings settings;

			private const string ColorTemperatureShader = "PAV/URP/PavColorTemperature";
			private const string ToonShader = "PAV/Pipeline/PostProcess/ToonSobelFilter";
			private static readonly int LegacySourceProperty = Shader.PropertyToID("_MainTex");
			private readonly string passTag;
			private bool useBlitterShader;
			private bool readDepth;
			private int materialPassIndex;
			private bool loggedInvalidPass;
			private bool loggedMissingCustomSource;

#if PICO_AVATAR_URP_RENDER_GRAPH
			private sealed class CustomTextures : ContextItem
			{
				public readonly Dictionary<int, TextureHandle> textures = new Dictionary<int, TextureHandle>();

				public override void Reset() => textures.Clear();
			}

			private sealed class FullscreenPassData
			{
				public TextureHandle source;
				public TextureHandle destination;
				public Material material;
				public int materialPassIndex;
#if !PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
				public UniversalCameraData cameraData;
#endif
			}
#endif

#if !PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
			private static readonly int BlitScaleBiasProperty = Shader.PropertyToID("_BlitScaleBias");
			private static readonly MaterialPropertyBlock LegacyBlitProperties = new MaterialPropertyBlock();
			private Mesh legacyBlitQuad;
#if !UNITY_6000_0_OR_NEWER
			private readonly Vector2[] legacyUvs = new Vector2[4];
#endif

#if PICO_AVATAR_URP_RENDER_GRAPH
			private sealed class LegacyMaterialPassData
			{
				public TextureHandle source;
				public TextureHandle destination;
				public Material material;
				public int materialPassIndex;
				public Mesh quad;
				public int slices;
				public bool bindXrSlicesTogether;
			}
#endif

			public void Dispose()
			{
				CoreUtils.Destroy(legacyBlitQuad);
				legacyBlitQuad = null;
				intermediateColor?.Release();
				intermediateColor = null;
				customColor?.Release();
				customColor = null;
				cameraColorTarget = null;
				CompatibilityTextures.Remove(cameraId);
			}
#endif

			public PicoAvatarDrawFullscreenPass(string tag)
			{
				passTag = tag;
				profilingSampler = new ProfilingSampler(tag);
			}

			public bool Setup()
			{
				var material = settings.blitMaterial;
				materialPassIndex = settings.blitMaterialPassIndex;
				if (materialPassIndex < -1 || materialPassIndex >= material.passCount || material.passCount == 0)
				{
					if (!loggedInvalidPass)
					{
						Debug.LogWarning($"{passTag}: Pass index {materialPassIndex} is invalid for {material.name}.");
						loggedInvalidPass = true;
					}
					return false;
				}

				loggedInvalidPass = false;
				if (materialPassIndex == -1 && material.passCount == 1)
				{
					materialPassIndex = 0;
				}

				var shaderName = material.shader.name;
#if UNITY_6000_0_OR_NEWER
				useBlitterShader = shaderName == ColorTemperatureShader || shaderName == ToonShader;
#else
				// These shaders still use _MainTex and mesh vertices in Unity 2022.
				useBlitterShader = false;
#endif
				readDepth = shaderName == ToonShader || (settings.featureType & CommonFullscreenFeatureType.ToonLine) != 0;
#if PICO_AVATAR_URP_RENDER_GRAPH
				ConfigureInput(readDepth ? ScriptableRenderPassInput.Depth : ScriptableRenderPassInput.None);
				requiresIntermediateTexture = settings.sourceType == BufferType.CameraColor || readDepth;
#else
				// URP 14 needs a color request to make the camera target sampleable.
				ConfigureInput((readDepth ? ScriptableRenderPassInput.Depth : ScriptableRenderPassInput.None) |
					(settings.sourceType == BufferType.CameraColor ? ScriptableRenderPassInput.Color : ScriptableRenderPassInput.None));
#endif
				return true;
			}

#if PICO_AVATAR_URP_RENDER_GRAPH
			public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
			{
				var resources = frameData.Get<UniversalResourceData>();
				bool sourceIsCamera = settings.sourceType == BufferType.CameraColor;
				bool destinationIsCamera = settings.destinationType == BufferType.CameraColor;
				if (sourceIsCamera && resources.isActiveTargetBackBuffer)
				{
					return;
				}

				var source = resources.activeColorTexture;
				CustomTextures customTextures = null;
				if (!sourceIsCamera || !destinationIsCamera)
				{
					customTextures = frameData.GetOrCreate<CustomTextures>();
				}
				if (!sourceIsCamera &&
				    !customTextures.textures.TryGetValue(Shader.PropertyToID(settings.sourceTextureId), out source))
				{
					if (!loggedMissingCustomSource)
					{
						Debug.LogWarning($"{passTag}: No earlier Avatar fullscreen pass produced {settings.sourceTextureId} for this camera.");
						loggedMissingCustomSource = true;
					}
					return;
				}
				loggedMissingCustomSource = false;

				var cameraColor = resources.activeColorTexture;
				var depth = readDepth ? resources.cameraDepthTexture : TextureHandle.nullHandle;
				if (!source.IsValid() || (destinationIsCamera && !cameraColor.IsValid()) || (readDepth && !depth.IsValid()))
				{
					return;
				}

				bool copyBackToCamera = sourceIsCamera && destinationIsCamera;
				var destination = cameraColor;
				if (copyBackToCamera || !destinationIsCamera)
				{
					var descriptor = renderGraph.GetTextureDesc(source);
					descriptor.name = destinationIsCamera ? passTag + " Color" : settings.destinationTextureId;
					descriptor.depthBufferBits = DepthBits.None;
					descriptor.msaaSamples = MSAASamples.None;
					descriptor.bindTextureMS = false;
					descriptor.memoryless = RenderTextureMemoryless.None;
					descriptor.filterMode = filterMode;
					destination = renderGraph.CreateTexture(descriptor);
				}

				int destinationId = destinationIsCamera ? 0 : Shader.PropertyToID(settings.destinationTextureId);
				if (useBlitterShader)
				{
					AddFullscreenPass(renderGraph, frameData, source, destination, depth, !destinationIsCamera, destinationId);
				}
				else
				{
					// External materials can still use a quad and the legacy source property.
#if PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
					var parameters = new RenderGraphUtils.BlitMaterialParameters(source, destination, settings.blitMaterial,
						materialPassIndex, null, 0, 0, sourceTexturePropertyID: LegacySourceProperty);
					using (var builder = renderGraph.AddBlitPass(parameters, passTag, returnBuilder: true))
					{
						if (depth.IsValid())
						{
							builder.UseTexture(depth, AccessFlags.Read);
						}
						if (!destinationIsCamera)
						{
							builder.SetGlobalTextureAfterPass(destination, destinationId);
						}
					}
#else
					AddLegacyMaterialPass(renderGraph, source, destination, depth, !destinationIsCamera, destinationId);
#endif
				}

				if (copyBackToCamera)
				{
					// The next camera in a stack must see the results on the original color attachment.
					renderGraph.AddBlitPass(destination, cameraColor, Vector2.one, Vector2.zero, passName: passTag + " Copy Back");
				}
				else if (!destinationIsCamera)
				{
					customTextures.textures[destinationId] = destination;
				}
			}

			private void AddFullscreenPass(RenderGraph renderGraph, ContextContainer frameData,
				TextureHandle source, TextureHandle destination, TextureHandle depth, bool publishOutput, int destinationId)
			{
				using (var builder = renderGraph.AddRasterRenderPass<FullscreenPassData>(passTag, out var passData, profilingSampler))
				{
					passData.source = source;
					passData.destination = destination;
					passData.material = settings.blitMaterial;
					passData.materialPassIndex = materialPassIndex;
#if !PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
					passData.cameraData = frameData.Get<UniversalCameraData>();
#endif
					builder.UseTexture(source, AccessFlags.Read);
					if (depth.IsValid())
					{
						builder.UseTexture(depth, AccessFlags.Read);
					}
					builder.SetRenderAttachment(destination, 0, AccessFlags.Write);
					if (publishOutput)
					{
						builder.SetGlobalTextureAfterPass(destination, destinationId);
					}
					builder.SetRenderFunc(static (FullscreenPassData data, RasterGraphContext context) =>
					{
						RTHandle sourceHandle = data.source;
						Vector2 scale = sourceHandle.useScaling ? (Vector2)sourceHandle.rtHandleProperties.rtHandleScale : Vector2.one;
#if PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
						bool flip = context.GetTextureUVOrigin(data.source) != context.GetTextureUVOrigin(data.destination);
#else
						bool flip = data.cameraData.IsHandleYFlipped(sourceHandle) != data.cameraData.IsHandleYFlipped(data.destination);
#endif
						var scaleBias = flip ? new Vector4(scale.x, -scale.y, 0, scale.y) : new Vector4(scale.x, scale.y, 0, 0);
						Blitter.BlitTexture(context.cmd, sourceHandle, scaleBias, data.material, data.materialPassIndex);
					});
				}
			}

#if !PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
			private void AddLegacyMaterialPass(RenderGraph renderGraph, TextureHandle source, TextureHandle destination,
				TextureHandle depth, bool publishOutput, int destinationId)
			{
				// Before Core 17.3 AddBlitPass does not expose a builder to declare depth or publish an output.
				if (legacyBlitQuad == null)
				{
					legacyBlitQuad = CreateLegacyBlitQuad();
				}

				var descriptor = renderGraph.GetTextureDesc(destination);
				using (var builder = renderGraph.AddUnsafePass<LegacyMaterialPassData>(passTag, out var passData, profilingSampler))
				{
					passData.source = source;
					passData.destination = destination;
					passData.material = settings.blitMaterial;
					passData.materialPassIndex = materialPassIndex;
					passData.quad = legacyBlitQuad;
					passData.slices = descriptor.slices;
					passData.bindXrSlicesTogether = TextureXR.useTexArray && descriptor.dimension == TextureDimension.Tex2DArray
						&& descriptor.slices == TextureXR.slices;
					builder.UseTexture(source, AccessFlags.Read);
					builder.UseTexture(destination, AccessFlags.Write);
					if (depth.IsValid())
					{
						builder.UseTexture(depth, AccessFlags.Read);
					}
					if (publishOutput)
					{
						builder.SetGlobalTextureAfterPass(destination, destinationId);
					}
					builder.SetRenderFunc(static (LegacyMaterialPassData data, UnsafeGraphContext context) =>
					{
						LegacyBlitProperties.Clear();
						LegacyBlitProperties.SetTexture(LegacySourceProperty, data.source);
						LegacyBlitProperties.SetVector(BlitScaleBiasProperty, new Vector4(1, 1, 0, 0));

						// An XR array binds all slices at once so stereo instancing can select the eye.
						int firstSlice = data.bindXrSlicesTogether ? -1 : 0;
						int endSlice = data.bindXrSlicesTogether ? 0 : data.slices;
						for (int slice = firstSlice; slice < endSlice; slice++)
						{
							context.cmd.SetRenderTarget(data.destination, 0, CubemapFace.Unknown, slice);
							context.cmd.DrawMesh(data.quad, Matrix4x4.identity, data.material, 0, data.materialPassIndex, LegacyBlitProperties);
						}
					});
				}
			}
#endif
#endif

#if !PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
			private static Mesh CreateLegacyBlitQuad()
			{
				// Match the positions and UVs of the mesh used by the Core blit utility.
				float nearClip = SystemInfo.usesReversedZBuffer ? 1 : -1;
				float top = SystemInfo.graphicsUVStartsAtTop ? 0 : 1;
				float bottom = 1 - top;
				var quad = new Mesh
				{
					name = "Pico Avatar Fullscreen Quad",
					hideFlags = HideFlags.HideAndDontSave,
					vertices = new[]
					{
						new Vector3(0, 1, nearClip), new Vector3(0, 0, nearClip),
						new Vector3(1, 0, nearClip), new Vector3(1, 1, nearClip)
					},
					uv = new[] { new Vector2(0, bottom), new Vector2(0, top), new Vector2(1, top), new Vector2(1, bottom) },
					triangles = new[] { 0, 1, 2, 0, 2, 3 }
				};
#if !UNITY_6000_0_OR_NEWER
				// Legacy UnityObjectToClipPos shaders need clip-space vertices.
				quad.vertices = new[]
				{
					new Vector3(-1, 1, nearClip), new Vector3(-1, -1, nearClip),
					new Vector3(1, -1, nearClip), new Vector3(1, 1, nearClip)
				};
#endif
#if UNITY_6000_0_OR_NEWER
				quad.UploadMeshData(true);
#else
				// Legacy shaders have no scale-bias uniform; update their mesh UVs per camera.
				quad.UploadMeshData(false);
#endif
				return quad;
			}
#endif

#if !PICO_AVATAR_CORE_RENDER_GRAPH_17_3_OR_NEWER
			// URP 14 and URP 17.0-17.2 schedule Execute in Compatibility Mode.
			private RTHandle cameraColorTarget;
			private RTHandle intermediateColor;
			private RTHandle customColor;
			private int cameraId;
			private static readonly Dictionary<int, Dictionary<int, RTHandle>> CompatibilityTextures =
				new Dictionary<int, Dictionary<int, RTHandle>>();

			public void SetCameraColorTarget(RTHandle target) => cameraColorTarget = target;

			public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData renderingData)
			{
				ResetTarget();
				cameraId = renderingData.cameraData.camera.GetInstanceID();
				var descriptor = renderingData.cameraData.cameraTargetDescriptor;
				descriptor.depthBufferBits = 0;
				descriptor.msaaSamples = 1;
				descriptor.bindMS = false;
				descriptor.memoryless = RenderTextureMemoryless.None;
				if (settings.destinationType == BufferType.Custom)
				{
					RenderingUtils.ReAllocateIfNeeded(ref customColor, descriptor, filterMode,
						TextureWrapMode.Clamp, name: settings.destinationTextureId);
				}
				if ((settings.sourceType == BufferType.CameraColor && settings.destinationType == BufferType.CameraColor) ||
					(settings.sourceType == BufferType.Custom && settings.destinationType == BufferType.Custom &&
					 settings.sourceTextureId == settings.destinationTextureId))
				{
					RenderingUtils.ReAllocateIfNeeded(ref intermediateColor, descriptor, filterMode,
						TextureWrapMode.Clamp, name: passTag + " Color");
				}
			}

			public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
			{
				var source = cameraColorTarget;
				CompatibilityTextures.TryGetValue(cameraId, out var textures);
				if (settings.sourceType == BufferType.Custom &&
					(textures == null || !textures.TryGetValue(Shader.PropertyToID(settings.sourceTextureId), out source)))
				{
					if (!loggedMissingCustomSource)
					{
						Debug.LogWarning($"{passTag}: No earlier Avatar fullscreen pass produced {settings.sourceTextureId} for this camera.");
						loggedMissingCustomSource = true;
					}
					return;
				}
				loggedMissingCustomSource = false;
				var destination = settings.destinationType == BufferType.CameraColor ? cameraColorTarget : customColor;
				if (source == null || destination == null)
				{
					return;
				}

				bool sameTarget = source == destination;
				var cmd = CommandBufferPool.Get(passTag);
				try
				{
					using (new ProfilingScope(cmd, profilingSampler))
					{
						DrawCompatibility(cmd, source, sameTarget ? intermediateColor : destination, ref renderingData);
						if (sameTarget)
						{
							Blitter.BlitCameraTexture(cmd, intermediateColor, destination);
						}
						if (settings.destinationType == BufferType.Custom)
						{
							cmd.SetGlobalTexture(Shader.PropertyToID(settings.destinationTextureId), destination.nameID);
						}
					}
					context.ExecuteCommandBuffer(cmd);
				}
				finally
				{
					CommandBufferPool.Release(cmd);
				}
				if (settings.destinationType == BufferType.Custom)
				{
					if (textures == null)
					{
						textures = new Dictionary<int, RTHandle>();
						CompatibilityTextures[cameraId] = textures;
					}
					textures[Shader.PropertyToID(settings.destinationTextureId)] = destination;
				}
			}

			private void DrawCompatibility(CommandBuffer cmd, RTHandle source, RTHandle destination,
				ref RenderingData renderingData)
			{
				CoreUtils.SetRenderTarget(cmd, destination);
				Vector2 scale = source.useScaling ? (Vector2)source.rtHandleProperties.rtHandleScale : Vector2.one;
				bool flip = renderingData.cameraData.IsHandleYFlipped(source) != renderingData.cameraData.IsHandleYFlipped(destination);
				var scaleBias = flip ? new Vector4(scale.x, -scale.y, 0, scale.y) : new Vector4(scale.x, scale.y, 0, 0);
				if (useBlitterShader)
				{
					Blitter.BlitTexture(cmd, source, scaleBias, settings.blitMaterial, materialPassIndex);
					return;
				}

				if (legacyBlitQuad == null)
				{
					legacyBlitQuad = CreateLegacyBlitQuad();
				}
				LegacyBlitProperties.Clear();
				LegacyBlitProperties.SetTexture(LegacySourceProperty, source);
				LegacyBlitProperties.SetVector(BlitScaleBiasProperty, scaleBias);
				if (source.rt != null)
				{
					LegacyBlitProperties.SetVector("_MainTex_TexelSize",
						new Vector4(1f / source.rt.width, 1f / source.rt.height, source.rt.width, source.rt.height));
				}
#if !UNITY_6000_0_OR_NEWER
				float top = SystemInfo.graphicsUVStartsAtTop ? 0 : 1;
				float bottom = 1 - top;
				legacyUvs[0] = new Vector2(scaleBias.z, bottom * scaleBias.y + scaleBias.w);
				legacyUvs[1] = new Vector2(scaleBias.z, top * scaleBias.y + scaleBias.w);
				legacyUvs[2] = new Vector2(scaleBias.x + scaleBias.z, top * scaleBias.y + scaleBias.w);
				legacyUvs[3] = new Vector2(scaleBias.x + scaleBias.z, bottom * scaleBias.y + scaleBias.w);
				legacyBlitQuad.uv = legacyUvs;
				cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
#endif
				cmd.DrawMesh(legacyBlitQuad, Matrix4x4.identity, settings.blitMaterial, 0, materialPassIndex, LegacyBlitProperties);
#if !UNITY_6000_0_OR_NEWER
				cmd.SetViewProjectionMatrices(renderingData.cameraData.GetViewMatrix(), renderingData.cameraData.GetGPUProjectionMatrix());
#endif
			}

			public override void OnCameraCleanup(CommandBuffer cmd)
			{
				// Cleanup runs after all passes, so custom outputs remain available to later passes.
				CompatibilityTextures.Remove(cameraId);
				cameraColorTarget = null;
			}
#endif
		}
	}
}

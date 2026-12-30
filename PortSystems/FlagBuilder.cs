using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Spawns Unity <see cref="Cloth"/> flags driven by live Sailwind wind (<see cref="WindClothSimple"/>)
    /// on every <c>flag_attach_point</c> (inside <c>prop_flagpole_*</c>) and <c>marker_flag*</c>.
    /// Uses Sailwind's double-sided cloth shader (<c>Ciconia Studio/Double Sided/Standard/Diffuse Bump</c>)
    /// and loads the island's banner texture from <c>plugins/TheTartessianIsles/textures/</c>.
    /// </summary>
    public sealed class FlagBuilder : IPortSystemBuilder
    {
        public string Name => "FlagBuilder";
        public int Order => 85;

        // 3:2 proportion (matches flag_monteblanco.jpg) sized grandly for a 7.65m fortress flagpole
        private const float FlagWidth = 2.70f;
        private const float FlagHeight = 1.80f;
        private const int GridCols = 16;
        private const int GridRows = 10;
        private const float AttachHeightOffsetY = 0.12f;

        private static Mesh cachedFlagMesh;
        private static ClothSkinningCoefficient[] cachedCoefficients;
        private static readonly Dictionary<string, Material> CachedMaterials = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            List<Transform> attachPoints = FindFlagAttachPoints(ctx.Root.transform);
            var spawnedFlags = new List<Cloth>(attachPoints.Count);

            // 1. Activate WindClothSimple on any pre-baked Unity Cloth banners (e.g., flag_trade_office_blue)
            Shader liveDoubleSided = Shader.Find("Ciconia Studio/Double Sided/Standard/Diffuse Bump");
            Cloth[] existingCloths = ctx.Root.GetComponentsInChildren<Cloth>(true);
            int bakedCount = 0;
            for (int i = 0; i < existingCloths.Length; i++)
            {
                Cloth c = existingCloths[i];
                if (!c) continue;
                if (liveDoubleSided)
                {
                    Renderer r = c.GetComponent<Renderer>();
                    if (r && r.sharedMaterial && r.sharedMaterial.shader &&
                        r.sharedMaterial.shader.name.IndexOf("Double Sided", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        r.sharedMaterial.shader = liveDoubleSided;
                    }
                }
                if (!c.GetComponent<WindClothSimple>())
                {
                    var wc = c.gameObject.AddComponent<WindClothSimple>();
                    wc.staticMultiplier = 1.5f;
                }
                spawnedFlags.Add(c);
                bakedCount++;
            }

            // 2. Spawn big flagpole Cloth flags on flag_attach_point / marker_flag*
            if (attachPoints.Count > 0)
            {
                Material flagMat = GetOrLoadFlagMaterial(ctx);
                if (!flagMat)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Could not load flag texture — skipping {attachPoints.Count} flagpole(s).");
                }
                else
                {
                    EnsureFlagMeshAndCoefficients();

                    for (int i = 0; i < attachPoints.Count; i++)
                    {
                        Transform attach = attachPoints[i];
                        if (!attach) continue;

                        try
                        {
                            if (attach.name.StartsWith("marker_", StringComparison.OrdinalIgnoreCase))
                                ctx.HideMarkerVisuals(attach.gameObject);

                            // Parent under ctx.Root (world-upright, scale = 1) at attach.position so Z-up flagpole rotation (-90 X)
                            // never tilts gravity or Cloth coordinates sideways!
                            var flagObj = new GameObject($"cloth_flag_{i:D2}");
                            flagObj.transform.SetParent(ctx.Root.transform, false);
                            flagObj.transform.position = attach.position + new Vector3(0f, AttachHeightOffsetY, 0f);
                            flagObj.transform.rotation = Quaternion.identity;
                            flagObj.transform.localScale = Vector3.one;

                            var smr = flagObj.AddComponent<SkinnedMeshRenderer>();
                            smr.sharedMesh = cachedFlagMesh;
                            smr.sharedMaterial = flagMat;
                            smr.updateWhenOffscreen = false;
                            smr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            smr.receiveShadows = true;
                            // Generous local bounds so the flag never frustum-culls as it swings 360 deg around the pole
                            smr.localBounds = new Bounds(new Vector3(0f, -FlagHeight * 0.5f, 0f), new Vector3(FlagWidth * 2.4f, FlagHeight * 2.2f, FlagWidth * 2.4f));

                            var cloth = flagObj.AddComponent<Cloth>();
                            cloth.coefficients = cachedCoefficients;
                            cloth.useGravity = true;
                            cloth.damping = 0.025f;
                            cloth.stretchingStiffness = 0.50f;
                            cloth.bendingStiffness = 0.06f;
                            cloth.friction = 0.1f;
                            cloth.worldVelocityScale = 0.2f;
                            cloth.worldAccelerationScale = 0.3f;
                            cloth.clothSolverFrequency = 60f;
                            cloth.randomAcceleration = new Vector3(3.8f, 1.4f, 3.8f);
                            cloth.externalAcceleration = Wind.currentWind * 2.4f;

                            var windCloth = flagObj.AddComponent<WindClothSimple>();
                            windCloth.staticMultiplier = 2.4f;

                            spawnedFlags.Add(cloth);
                        }
                        catch (Exception ex)
                        {
                            ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to spawn cloth flag at '{attach.name}': {ex.Message}");
                        }
                    }
                }
            }

            if (spawnedFlags.Count > 0)
            {
                TartessianFlagDistanceCuller culler = ctx.Root.GetComponent<TartessianFlagDistanceCuller>();
                if (!culler) culler = ctx.Root.AddComponent<TartessianFlagDistanceCuller>();
                culler.SetFlags(spawnedFlags);

                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Active Unity Cloth flags: {spawnedFlags.Count} ({bakedCount} baked banner(s), {spawnedFlags.Count - bakedCount} flagpole(s)).");
            }
        }

        private static List<Transform> FindFlagAttachPoints(Transform root)
        {
            var results = new List<Transform>();
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (!t || t == root || string.IsNullOrEmpty(t.name)) continue;

                string lower = t.name.Trim().ToLowerInvariant();
                if (lower == "flag_attach_point" || lower.StartsWith("flag_attach_point") || lower.StartsWith("marker_flag"))
                    results.Add(t);
            }
            return results;
        }

        private static void EnsureFlagMeshAndCoefficients()
        {
            if (cachedFlagMesh && cachedCoefficients != null)
                return;

            int vCols = GridCols + 1;
            int vRows = GridRows + 1;
            int vertCount = vCols * vRows;

            var verts = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var coeffs = new ClothSkinningCoefficient[vertCount];

            for (int r = 0; r < vRows; r++)
            {
                float vFrac = (float)r / GridRows; // 0 = top, 1 = bottom
                float y = -vFrac * FlagHeight;
                float uvY = 1f - vFrac;

                for (int c = 0; c < vCols; c++)
                {
                    float uFrac = (float)c / GridCols; // 0 = hoist (pinned to pole), 1 = fly edge
                    float x = uFrac * FlagWidth;

                    int idx = r * vCols + c;
                    verts[idx] = new Vector3(x, y, 0f);
                    normals[idx] = Vector3.back;
                    uvs[idx] = new Vector2(uFrac, uvY);

                    coeffs[idx] = new ClothSkinningCoefficient
                    {
                        // Pin hoist column (c == 0) tightly to the flagpole; let the rest swing freely 360 deg in the wind
                        maxDistance = c == 0 ? 0f : Mathf.Lerp(0.35f, FlagWidth * 1.15f, uFrac),
                        collisionSphereDistance = float.MaxValue
                    };
                }
            }

            var tris = new int[GridCols * GridRows * 6];
            int ti = 0;
            for (int r = 0; r < GridRows; r++)
            {
                for (int c = 0; c < GridCols; c++)
                {
                    int tl = r * vCols + c;
                    int tr = tl + 1;
                    int bl = tl + vCols;
                    int br = bl + 1;

                    tris[ti++] = tl;
                    tris[ti++] = tr;
                    tris[ti++] = bl;

                    tris[ti++] = tr;
                    tris[ti++] = br;
                    tris[ti++] = bl;
                }
            }

            cachedFlagMesh = new Mesh { name = "tartessian_cloth_flag_mesh" };
            cachedFlagMesh.vertices = verts;
            cachedFlagMesh.normals = normals;
            cachedFlagMesh.uv = uvs;
            cachedFlagMesh.triangles = tris;
            cachedFlagMesh.RecalculateBounds();

            cachedCoefficients = coeffs;
        }

        private static Material GetOrLoadFlagMaterial(PortContext ctx)
        {
            string key = ctx.Def.BundlePrefabName ?? "puerto_monteblanco";
            if (CachedMaterials.TryGetValue(key, out Material cached) && cached)
                return cached;

            string pluginDir = Path.GetDirectoryName(Plugin.Instance.Info.Location) ?? Paths.PluginPath;
            string texDir = Path.Combine(pluginDir, "textures");

            // Try island-specific texture first, then default Puerto Monteblanco banner
            string[] candidates =
            {
                Path.Combine(texDir, $"flag_{key}.png"),
                Path.Combine(texDir, $"flag_{key}.jpg"),
                Path.Combine(texDir, "flag_monteblanco.png"),
                Path.Combine(texDir, "flag_monteblanco.jpg")
            };

            string chosenPath = null;
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    chosenPath = candidates[i];
                    break;
                }
            }

            if (string.IsNullOrEmpty(chosenPath))
                return null;

            byte[] bytes = File.ReadAllBytes(chosenPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true)
            {
                name = Path.GetFileNameWithoutExtension(chosenPath),
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 4
            };
            if (!ImageConversion.LoadImage(tex, bytes, markNonReadable: true))
                return null;

            // Prefer Sailwind's built-in double-sided PBR cloth shader so both sides of the flag render with proper lighting
            Shader sh = Shader.Find("Ciconia Studio/Double Sided/Standard/Diffuse Bump")
                        ?? Resources.FindObjectsOfTypeAll<Shader>()
                            .FirstOrDefault(s => s && s.name != null &&
                                                 s.name.IndexOf("Double Sided/Standard/Diffuse", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? Shader.Find("Standard");

            var mat = new Material(sh)
            {
                name = $"tartessian_flag_{key}",
                mainTexture = tex,
                color = Color.white
            };
            if (mat.HasProperty("_SpecularIntensity")) mat.SetFloat("_SpecularIntensity", 0.08f);
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.12f);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.0f);

            CachedMaterials[key] = mat;
            return mat;
        }
    }

    /// <summary>
    /// Disables Unity Cloth physics on distant flags (&gt; 180 m from camera) to preserve FPS while keeping them visible.
    /// </summary>
    public sealed class TartessianFlagDistanceCuller : MonoBehaviour
    {
        private Cloth[] flags = Array.Empty<Cloth>();
        private float nextCheckTime;
        private const float SimDistSqr = 180f * 180f;

        public void SetFlags(List<Cloth> list)
        {
            flags = list != null ? list.ToArray() : Array.Empty<Cloth>();
            nextCheckTime = 0f;
        }

        private void Update()
        {
            if (flags.Length == 0 || Time.time < nextCheckTime)
                return;
            nextCheckTime = Time.time + 0.75f;

            Camera cam = Camera.main;
            if (!cam) return;
            Vector3 camPos = cam.transform.position;

            for (int i = 0; i < flags.Length; i++)
            {
                Cloth c = flags[i];
                if (!c) continue;
                bool active = (c.transform.position - camPos).sqrMagnitude <= SimDistSqr;
                if (c.enabled != active)
                    c.enabled = active;
            }
        }
    }
}

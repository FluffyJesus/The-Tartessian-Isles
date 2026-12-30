using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Brings vanilla stone fountains (<c>mesh_Fountain</c> / <c>pref_Fountain</c>) to life:
    /// <list type="bullet">
    ///   <item>Adds a custom quatrefoil translucent water mesh fitted 1:1 to <c>mesh_Fountain</c>'s 4-lobed basin (Y = 0.96)</item>
    ///   <item>Spawns 4 falling water jet arcs from the exact 4 column spouts (Y = 2.69, R = 0.71, ±X/±Z)</item>
    ///   <item>Plays a seamless 3D running-water loop loaded from <c>plugins/TheTartessianIsles/audio/fountain_water_loop.wav</c></item>
    ///   <item>Attaches <see cref="TartessianFountainButton"/> so players can drink fresh water (empty-handed)
    ///         or refill bottles/mugs/kettles directly from the fountain</item>
    /// </list>
    /// </summary>
    public sealed class FountainBuilder : IPortSystemBuilder
    {
        public string Name => "FountainBuilder";
        public int Order => 82;

        private const int DefaultLayer = 0;

        // Exact local-space coordinates measured from mesh_Fountain.asset (Y-up: bottom=0.20, rim=1.25, spouts=2.69, top=4.40)
        private const float BasinWaterLocalY = 0.96f;
        private const float SpoutLocalY = 2.69f;
        private const float SpoutLocalRadius = 0.71f;

        private static Mesh cachedBasinWaterMesh;
        private static Material cachedWaterMat;
        private static Material cachedDropletMat;
        private static AudioClip cachedWaterLoopClip;
        private static AudioClip cachedDrinkClip;

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            List<Transform> fountains = FindFountains(ctx.Root.transform);
            if (fountains.Count == 0)
                return;

            int built = 0;
            for (int i = 0; i < fountains.Count; i++)
            {
                Transform f = fountains[i];
                if (!f) continue;

                try
                {
                    SetupFountain(ctx, f, i);
                    built++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure fountain '{f.name}': {ex.Message}");
                }
            }

            if (built > 0)
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Activated {built} working fountain(s) (water jets, sound, drink/refill).");
        }

        private static List<Transform> FindFountains(Transform root)
        {
            var results = new List<Transform>();
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (!t || t == root || string.IsNullOrEmpty(t.name)) continue;
                string lower = t.name.ToLowerInvariant();
                if (lower.StartsWith("chk_")) continue; // never match combined static chunks
                if (lower.Contains("mesh_fountain") || lower.Contains("pref_fountain"))
                {
                    // Avoid duplicates if a parent pref_Fountain wraps a child mesh_Fountain
                    bool hasParentFountain = false;
                    for (Transform p = t.parent; p && p != root; p = p.parent)
                    {
                        string pl = p.name.ToLowerInvariant();
                        if (pl.Contains("mesh_fountain") || pl.Contains("pref_fountain"))
                        {
                            hasParentFountain = true;
                            break;
                        }
                    }
                    if (!hasParentFountain)
                        results.Add(t);
                }
            }
            return results;
        }

        private static void SetupFountain(PortContext ctx, Transform fountain, int index)
        {
            // Anchor fxRoot directly to fountain's exact world position, rotation, and scale so the 4-lobed
            // quatrefoil water mesh and 4 spout jets align 1:1 with mesh_Fountain at any rotation/scale.
            var fxRoot = new GameObject($"fountain_fx_{index:D2}");
            fxRoot.transform.SetParent(ctx.Root.transform, false);
            fxRoot.transform.position = fountain.position;
            fxRoot.transform.rotation = fountain.rotation;
            fxRoot.transform.localScale = fountain.lossyScale;

            float worldScale = Mathf.Max(0.1f, (Mathf.Abs(fountain.lossyScale.x) + Mathf.Abs(fountain.lossyScale.y) + Mathf.Abs(fountain.lossyScale.z)) / 3f);

            // 1. Custom 4-lobed quatrefoil translucent water surface inside the basin (local Y = 0.96, below rim 1.25)
            var waterSurface = new GameObject("fountain_water_surface");
            waterSurface.layer = DefaultLayer;
            waterSurface.transform.SetParent(fxRoot.transform, false);
            waterSurface.transform.localPosition = new Vector3(0f, BasinWaterLocalY, 0f);
            waterSurface.transform.localRotation = Quaternion.identity;
            waterSurface.transform.localScale = Vector3.one;

            var mf = waterSurface.AddComponent<MeshFilter>();
            mf.sharedMesh = GetOrCreateQuatrefoilBasinMesh();

            var mr = waterSurface.AddComponent<MeshRenderer>();
            mr.sharedMaterial = GetOrCreateWaterMaterial();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = true;

            // Trigger collider matching the basin interior so GoPointer can click to drink or refill containers
            var box = waterSurface.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(5.4f, 0.95f, 5.4f);
            box.center = new Vector3(0f, 0.20f, 0f);

            var btn = waterSurface.AddComponent<TartessianFountainButton>();
            btn.lookText = "";

            // 2. Four lightweight falling water jets from the 4 exact column spouts (±X, ±Z at Y=2.69, R=0.71)
            float fallHeightWorld = Mathf.Max(0.35f, (SpoutLocalY - BasinWaterLocalY) * worldScale);
            Vector3[] spoutDirs =
            {
                Vector3.right,
                Vector3.left,
                Vector3.forward,
                Vector3.back
            };

            var jetSystems = new ParticleSystem[spoutDirs.Length];
            for (int s = 0; s < spoutDirs.Length; s++)
            {
                Vector3 dir = spoutDirs[s];
                var jetObj = new GameObject($"fountain_spout_jet_{s}");
                jetObj.transform.SetParent(fxRoot.transform, false);
                jetObj.transform.localPosition = new Vector3(dir.x * SpoutLocalRadius, SpoutLocalY, dir.z * SpoutLocalRadius);
                // Aim outward along the spout and slightly downward into the lobe
                jetObj.transform.localRotation = Quaternion.LookRotation(dir + new Vector3(0f, 0.14f, 0f), Vector3.up);
                jetObj.transform.localScale = Vector3.one;

                jetSystems[s] = CreateSpoutJetParticleSystem(jetObj, fallHeightWorld, worldScale);
            }

            // 3. Seamless 3D running water loop (loaded from plugins/TheTartessianIsles/audio/fountain_water_loop.wav)
            AudioSource audio = null;
            AudioClip loopClip = ResolveWaterLoopClip();
            if (loopClip)
            {
                var audioHost = new GameObject("fountain_water_audio");
                audioHost.transform.SetParent(fxRoot.transform, false);
                audioHost.transform.localPosition = new Vector3(0f, BasinWaterLocalY + 0.4f, 0f);

                audio = audioHost.AddComponent<AudioSource>();
                audio.clip = loopClip;
                audio.loop = true;
                audio.spatialBlend = 1f;
                audio.rolloffMode = AudioRolloffMode.Logarithmic;
                audio.minDistance = 2.0f;
                audio.maxDistance = 18.0f;
                audio.volume = 0.24f;
                audio.dopplerLevel = 0f;
                audio.playOnAwake = true;
                audio.Play();
            }

            var culler = fxRoot.AddComponent<TartessianFountainFxCuller>();
            culler.Init(jetSystems, audio);
        }

        /// <summary>
        /// Builds a 36-sector quatrefoil disc mesh matching the exact inner contour of <c>mesh_Fountain.asset</c>
        /// at Y = 0.96 (inner radius 2.91..2.95 on lobes, 2.365 at 45° corners; outer wall 3.24..2.69).
        /// Sampling slightly inside the stone wall thickness (3.00 on lobes, 2.48 at corners) eliminates any gap
        /// while staying strictly inside the exterior stone rim.
        /// </summary>
        private static Mesh GetOrCreateQuatrefoilBasinMesh()
        {
            if (cachedBasinWaterMesh) return cachedBasinWaterMesh;

            const int segments = 72;
            var verts = new Vector3[segments + 1];
            var normals = new Vector3[segments + 1];
            var uvs = new Vector2[segments + 1];
            var tris = new int[segments * 3];

            verts[0] = Vector3.zero;
            normals[0] = Vector3.up;
            uvs[0] = new Vector2(0.5f, 0.5f);

            for (int i = 0; i < segments; i++)
            {
                float rad = (i / (float)segments) * Mathf.PI * 2f;
                float r = EvalQuatrefoilRadius(rad);
                float x = Mathf.Cos(rad) * r;
                float z = Mathf.Sin(rad) * r;

                verts[i + 1] = new Vector3(x, 0f, z);
                normals[i + 1] = Vector3.up;
                uvs[i + 1] = new Vector2(0.5f + x / 6.2f, 0.5f + z / 6.2f);

                int next = (i + 1) % segments;
                // Clockwise in XZ looking from +Y -> upward-facing normal (+Y)
                tris[i * 3 + 0] = 0;
                tris[i * 3 + 1] = next + 1;
                tris[i * 3 + 2] = i + 1;
            }

            cachedBasinWaterMesh = new Mesh { name = "tartessian_fountain_basin_water" };
            cachedBasinWaterMesh.vertices = verts;
            cachedBasinWaterMesh.normals = normals;
            cachedBasinWaterMesh.uv = uvs;
            cachedBasinWaterMesh.triangles = tris;
            cachedBasinWaterMesh.RecalculateBounds();
            return cachedBasinWaterMesh;
        }

        private static float EvalQuatrefoilRadius(float radians)
        {
            // Fold any angle into [0..45] degrees using 4-fold + mirror symmetry of mesh_Fountain
            float deg = Mathf.Abs(radians * Mathf.Rad2Deg) % 90f;
            if (deg > 45f) deg = 90f - deg;

            // Piecewise-linear profile measured from mesh_Fountain.asset at Y ~ 0.96:
            //   0°: 3.00  (inner 2.91, outer 3.24)
            //  10°: 3.01  (inner 2.92, outer 3.24)
            //  20°: 3.04  (inner 2.95, outer 3.27)
            //  30°: 2.74  (inner 2.57, outer 3.31)
            //  40°: 2.48  (inner 2.365, outer 2.69)
            //  45°: 2.47  (inner 2.365, outer 2.69)
            if (deg <= 10f) return Mathf.Lerp(3.00f, 3.01f, deg / 10f);
            if (deg <= 20f) return Mathf.Lerp(3.01f, 3.04f, (deg - 10f) / 10f);
            if (deg <= 30f) return Mathf.Lerp(3.04f, 2.74f, (deg - 20f) / 10f);
            if (deg <= 40f) return Mathf.Lerp(2.74f, 2.48f, (deg - 30f) / 10f);
            return Mathf.Lerp(2.48f, 2.47f, (deg - 40f) / 5f);
        }

        private static ParticleSystem CreateSpoutJetParticleSystem(GameObject host, float fallHeightWorld, float worldScale)
        {
            var ps = host.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.loop = true;
            main.playOnAwake = true;
            float gravity = 9.81f * 0.9f;
            float fallTime = Mathf.Sqrt(2f * fallHeightWorld / gravity);
            main.startLifetime = Mathf.Clamp(fallTime * 1.04f, 0.35f, 1.15f);
            // Horizontal velocity sized so the arc lands ~1.1*worldScale outward into the lobe center
            float outSpeed = Mathf.Clamp((1.15f * worldScale) / Mathf.Max(0.25f, fallTime), 0.75f, 2.8f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(outSpeed * 0.90f, outSpeed * 1.10f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.055f * worldScale, 0.105f * worldScale);
            main.startColor = new Color(0.80f, 0.93f, 0.98f, 0.72f);
            main.gravityModifier = 0.90f;
            main.maxParticles = 45;
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            var emission = ps.emission;
            emission.enabled = true;
            emission.rateOverTime = 30f;

            var shape = ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 6f;
            shape.radius = 0.03f * worldScale;

            var sizeOverLife = ps.sizeOverLifetime;
            sizeOverLife.enabled = true;
            sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.65f, 1f, 1.45f));

            var psr = host.GetComponent<ParticleSystemRenderer>();
            if (psr)
            {
                psr.sharedMaterial = GetOrCreateDropletMaterial();
                psr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                psr.receiveShadows = false;
            }

            ps.Play();
            return ps;
        }

        private static Material GetOrCreateWaterMaterial()
        {
            if (cachedWaterMat) return cachedWaterMat;

            Shader sh = Shader.Find("Standard") ?? Shader.Find("Diffuse");
            cachedWaterMat = new Material(sh)
            {
                name = "tartessian_fountain_water",
                color = new Color(0.24f, 0.62f, 0.72f, 0.72f)
            };
            if (cachedWaterMat.HasProperty("_Mode"))
            {
                cachedWaterMat.SetFloat("_Mode", 3f); // Transparent
                cachedWaterMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                cachedWaterMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                cachedWaterMat.SetInt("_ZWrite", 0);
                cachedWaterMat.DisableKeyword("_ALPHATEST_ON");
                cachedWaterMat.EnableKeyword("_ALPHABLEND_ON");
                cachedWaterMat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                cachedWaterMat.renderQueue = 3000;
            }
            if (cachedWaterMat.HasProperty("_Glossiness")) cachedWaterMat.SetFloat("_Glossiness", 0.92f);
            if (cachedWaterMat.HasProperty("_Metallic")) cachedWaterMat.SetFloat("_Metallic", 0.08f);
            return cachedWaterMat;
        }

        private static Material GetOrCreateDropletMaterial()
        {
            if (cachedDropletMat) return cachedDropletMat;

            const int sz = 32;
            var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            float half = (sz - 1) * 0.5f;
            for (int y = 0; y < sz; y++)
            for (int x = 0; x < sz; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float a = Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy));
                tex.SetPixel(x, y, new Color(0.90f, 0.96f, 1f, a * a * 0.85f));
            }
            tex.Apply(false, true);

            Shader sh = Shader.Find("Particles/Alpha Blended")
                        ?? Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                        ?? Shader.Find("Sprites/Default")
                        ?? Shader.Find("Standard");
            cachedDropletMat = new Material(sh) { name = "tartessian_fountain_droplet", mainTexture = tex };
            return cachedDropletMat;
        }

        private static AudioClip ResolveWaterLoopClip()
        {
            if (cachedWaterLoopClip) return cachedWaterLoopClip;

            // 1. Load bundled seamless running fountain water loop (plugins/TheTartessianIsles/audio/fountain_water_loop.wav)
            try
            {
                string pluginDir = Path.GetDirectoryName(typeof(FountainBuilder).Assembly.Location) ?? Paths.PluginPath;
                string wavPath = Path.Combine(Path.Combine(pluginDir, "audio"), "fountain_water_loop.wav");
                if (File.Exists(wavPath))
                {
                    cachedWaterLoopClip = LoadPcm16Wav(wavPath, "tartessian_fountain_water_loop");
                    if (cachedWaterLoopClip)
                        return cachedWaterLoopClip;
                }
            }
            catch { }

            // 2. Fallback to vanilla gentle rain/water loop (never onsen bath music or short cup-pouring clip)
            foreach (AudioClip c in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (!c || string.IsNullOrEmpty(c.name)) continue;
                string l = c.name.ToLowerInvariant();
                if (l.Contains("rain light loop") || l.Contains("rain medium loop"))
                {
                    cachedWaterLoopClip = c;
                    return cachedWaterLoopClip;
                }
            }
            return null;
        }

        internal static AudioClip LoadPcm16Wav(string path, string clipName)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44) return null;

            int channels = BitConverter.ToInt16(bytes, 22);
            int sampleRate = BitConverter.ToInt32(bytes, 24);
            int bitsPerSample = BitConverter.ToInt16(bytes, 34);
            if (channels <= 0 || sampleRate <= 0 || bitsPerSample != 16) return null;

            // Locate "data" chunk
            int pos = 12;
            int dataOffset = -1;
            int dataSize = 0;
            while (pos + 8 <= bytes.Length)
            {
                int chunkSize = BitConverter.ToInt32(bytes, pos + 4);
                if (bytes[pos] == 'd' && bytes[pos + 1] == 'a' && bytes[pos + 2] == 't' && bytes[pos + 3] == 'a')
                {
                    dataOffset = pos + 8;
                    dataSize = Math.Min(chunkSize, bytes.Length - dataOffset);
                    break;
                }
                pos += 8 + chunkSize;
            }
            if (dataOffset < 0 || dataSize <= 0) return null;

            int sampleCount = dataSize / 2;
            var samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
                samples[i] = BitConverter.ToInt16(bytes, dataOffset + i * 2) / 32768f;

            var clip = AudioClip.Create(clipName, sampleCount / channels, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        internal static AudioClip ResolveDrinkClip()
        {
            if (cachedDrinkClip) return cachedDrinkClip;
            foreach (AudioClip c in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (!c || string.IsNullOrEmpty(c.name)) continue;
                string l = c.name.ToLowerInvariant();
                if (l.Contains("water pour short") || l.Contains("water spill"))
                {
                    cachedDrinkClip = c;
                    return cachedDrinkClip;
                }
            }
            return null;
        }
    }

    public sealed class TartessianFountainButton : GoPointerButton
    {
        public override void OnActivate()
        {
            PlayerNeeds.water = 100f;
            if (PlayerNeedsMinibar.instance)
                PlayerNeedsMinibar.instance.ShowMinibars(2.5f, waterOnly: true);

            AudioClip clip = FountainBuilder.ResolveDrinkClip();
            if (clip)
                AudioSource.PlayClipAtPoint(clip, transform.position, 0.7f);
        }

        public override bool OnItemClick(PickupableItem heldItem)
        {
            if (!heldItem) return false;

            ShipItemBottle bottle = heldItem.GetComponent<ShipItemBottle>();
            if (bottle)
            {
                float cap = bottle.GetCapacity();
                if (cap > 0f)
                {
                    bottle.health = cap;
                    bottle.amount = 1f; // 1 = fresh water in Sailwind bottles/barrels
                    AudioClip clip = FountainBuilder.ResolveDrinkClip();
                    if (clip) AudioSource.PlayClipAtPoint(clip, transform.position, 0.7f);
                    return true;
                }
            }

            ShipItemKettle kettle = heldItem.GetComponent<ShipItemKettle>();
            if (kettle)
            {
                kettle.FillWater(100f);
                AudioClip clip = FountainBuilder.ResolveDrinkClip();
                if (clip) AudioSource.PlayClipAtPoint(clip, transform.position, 0.7f);
                return true;
            }

            return false;
        }
    }

    public sealed class TartessianFountainFxCuller : MonoBehaviour
    {
        private ParticleSystem[] jets;
        private AudioSource audioSrc;
        private float nextCheckTime;
        private const float FxDistSqr = 55f * 55f;

        public void Init(ParticleSystem[] particleSystems, AudioSource audio)
        {
            jets = particleSystems;
            audioSrc = audio;
        }

        private void Update()
        {
            if (Time.time < nextCheckTime) return;
            nextCheckTime = Time.time + 0.75f;

            Camera cam = Camera.main;
            if (!cam) return;

            bool near = (transform.position - cam.transform.position).sqrMagnitude <= FxDistSqr;
            if (jets != null)
            {
                for (int i = 0; i < jets.Length; i++)
                {
                    ParticleSystem ps = jets[i];
                    if (!ps) continue;
                    var em = ps.emission;
                    if (em.enabled != near) em.enabled = near;
                }
            }
            if (audioSrc && audioSrc.enabled != near)
            {
                audioSrc.enabled = near;
                if (near && audioSrc.clip && !audioSrc.isPlaying) audioSrc.Play();
            }
        }
    }
}

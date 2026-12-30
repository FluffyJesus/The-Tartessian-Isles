using System;
using System.Collections.Generic;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Builds night-time Mediterranean port lighting optimized for 68+ FPS:
    /// <list type="bullet">
    ///   <item><see cref="IslandStreetlightsManager"/> on the island root (<c>16:30..07:30</c>, distance vertex-light LOD)</item>
    ///   <item><see cref="Light"/> + <see cref="IslandStreetlight"/> on every <c>marker_light_*</c> (and auto-detected <c>street_lamp_medi</c> glass meshes)</item>
    ///   <item>Long-range lighthouse beacon on <c>marker_lighthouse_beacon*</c> (with fallback to <c>beacon_light</c>) visible from sea</item>
    ///   <item>Zero-<see cref="Light"/> <c>onMat</c> ↔ <c>offMat</c> emissive window switching on <c>marker_window_*</c> and <c>interior_glass</c></item>
    /// </list>
    /// </summary>
    public sealed class LightingBuilder : IPortSystemBuilder
    {
        public string Name => "LightingBuilder";
        public int Order => 70;

        // Warm Mediterranean lighting palette
        private static readonly Color LanternColor = new Color(1.00f, 0.72f, 0.36f);
        private static readonly Color BrazierColor = new Color(1.00f, 0.54f, 0.20f);
        private static readonly Color InteriorColor = new Color(1.00f, 0.79f, 0.48f);
        private static readonly Color BeaconColor = new Color(1.00f, 0.86f, 0.54f);
        private static readonly Color WindowEmissionColor = new Color(1.00f, 0.68f, 0.25f) * 2.1f;

        private const float NightStartHour = 16.5f;
        private const float NightEndHour = 7.5f;

        // Match vanilla Sailwind vertex-light cutoff (44m) so nearby streetlamps always render crisp pixel lighting
        private const float OptimizedVertexLightDistance = 44f;

        // Shared runtime materials cached across all islands (avoid per-light material leaks)
        private static Material cachedLanternOnMat;
        private static Material cachedLanternOffMat;
        private static Material cachedTransparentLampGlassMat;
        private static Material cachedLanternFlameCoreMat;
        private static Material cachedWindowOnMat;
        private static Material cachedWindowOffMat;
        private static Material cachedDummyMat;
        private static Material cachedBeaconFlareMat;
        private static Mesh cachedDoubleSidedQuad;

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            // 0. Strip any accidental baked Directional Light from the Unity scene prefab
            // (otherwise it floods the entire island with flat white daylight at night!).
            int strippedDirLights = DisableBakedDirectionalLights(ctx.Root);

            // 1. Remove/disable vanilla IslandStreetlightsManager if present and use our deterministic
            // TartessianNightLightingController (handles negative/wrapped localTime, ForcePixel LOD,
            // emissive onMat/offMat swaps, LightHalo, and transparent lantern flames cleanly).
            IslandStreetlightsManager vanillaMgr = ctx.Root.GetComponent<IslandStreetlightsManager>();
            if (vanillaMgr) vanillaMgr.enabled = false;

            Material lanternOnMat = GetOrCreateLanternOnMaterial();
            Material lanternOffMat = GetOrCreateLanternOffMaterial();
            var entries = new List<TartessianNightLightingController.LightEntry>();
            var nightFlames = new List<Transform>();

            // 2. Streetlights, braziers & interior lights from marker_light_* + auto-detected street_lamp_medi prefabs
            List<Vector3> manualLightPositions = new List<Vector3>();
            int manualLights = SetupLightMarkers(ctx, entries, lanternOnMat, lanternOffMat, manualLightPositions, nightFlames);
            int autoLampLights = SetupAutoStreetLampPrefabs(ctx, entries, lanternOnMat, lanternOffMat, manualLightPositions, nightFlames);

            // 3. Lighthouse beacon(s)
            int beacons = SetupLighthouseBeacons(ctx, entries, lanternOnMat, lanternOffMat);

            // Attach unified night lighting + flame controller
            TartessianNightLightingController controller = ctx.Root.GetComponent<TartessianNightLightingController>();
            if (!controller) controller = ctx.Root.AddComponent<TartessianNightLightingController>();
            controller.Configure(entries, nightFlames);

            // 4. Lightweight night windows (material onMat <-> offMat swap, ZERO Light components)
            int windows = SetupNightWindows(ctx);

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Lighting ready: {manualLights} marker light(s), {autoLampLights} auto street-lamp(s), " +
                $"{nightFlames.Count} transparent lantern flame(s), {beacons} lighthouse beacon(s), {windows} emissive night window(s)" +
                (strippedDirLights > 0 ? $", stripped {strippedDirLights} baked Directional Light(s)!" : "."));
        }

        private static int DisableBakedDirectionalLights(GameObject root)
        {
            int count = 0;
            foreach (Light l in root.GetComponentsInChildren<Light>(true))
            {
                if (!l || l.type != LightType.Directional) continue;
                l.enabled = false;
                l.intensity = 0f;
                if (l.gameObject != root)
                    l.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(l);
                count++;
            }
            return count;
        }

        // =====================================================================
        // 1. Streetlights & Lanterns (marker_light_* + street_lamp_medi)
        // =====================================================================
        private int SetupLightMarkers(
            PortContext ctx,
            List<TartessianNightLightingController.LightEntry> entries,
            Material lanternOnMat,
            Material lanternOffMat,
            List<Vector3> placedPositions,
            List<Transform> nightFlames)
        {
            List<GameObject> markers = ctx.FindMarkersByPrefix("marker_light_");
            int count = 0;
            // Only deduplicate duplicate markers stacked on the exact same lamp (~3.5m),
            // so every real streetlamp and hanging lantern casts warm light at night.
            const float minMarkerLightSpacingSqr = 3.5f * 3.5f;

            for (int i = 0; i < markers.Count; i++)
            {
                GameObject marker = markers[i];
                if (!marker) continue;

                if (marker.name.StartsWith("marker_lighthouse", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    ctx.HideMarkerVisuals(marker);

                    string lower = marker.name.ToLowerInvariant();
                    bool isBrazier = lower.Contains("brazier") || lower.Contains("torch") || lower.Contains("fire");
                    bool isInterior = lower.Contains("interior") || lower.Contains("indoor") || lower.Contains("awning");

                    Vector3 pos = marker.transform.position;
                    bool hasNearbyPointLight = false;
                    if (!isBrazier)
                    {
                        for (int j = 0; j < placedPositions.Count; j++)
                        {
                            if ((placedPositions[j] - pos).sqrMagnitude <= minMarkerLightSpacingSqr)
                            {
                                hasNearbyPointLight = true;
                                break;
                            }
                        }
                    }

                    Color color = isBrazier ? BrazierColor : (isInterior ? InteriorColor : LanternColor);
                    float intensity = isBrazier ? 2.00f : (isInterior ? 1.40f : 1.85f);
                    float range = isBrazier ? 16f : (isInterior ? 11f : 16f);

                    Renderer glassRenderer = FindAssociatedGlassRenderer(marker, ctx.Root);
                    GameObject lightHost = glassRenderer ? glassRenderer.gameObject : marker;

                    if (lightHost.GetComponent<Light>() != null)
                        lightHost = marker;

                    bool isHangingLantern = IsHangingLantern(marker, glassRenderer);
                    bool swapGlassMat = !isHangingLantern && glassRenderer != null && lightHost == glassRenderer.gameObject;

                    if (isHangingLantern && glassRenderer)
                    {
                        ApplyTransparentGlassAndFlame(glassRenderer, nightFlames);
                    }
                    else if (swapGlassMat && glassRenderer)
                    {
                        glassRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    }

                    if (hasNearbyPointLight)
                    {
                        if (swapGlassMat)
                        {
                            entries.Add(new TartessianNightLightingController.LightEntry
                            {
                                Host = lightHost.transform,
                                GlassRenderer = glassRenderer,
                                OnMat = lanternOnMat,
                                OffMat = lanternOffMat
                            });
                            count++;
                        }
                        continue;
                    }

                    placedPositions.Add(pos);
                    Light light = AttachControlledLight(
                        lightHost,
                        entries,
                        color,
                        intensity,
                        range,
                        swapGlassMat ? glassRenderer : null,
                        swapGlassMat ? lanternOnMat : null,
                        swapGlassMat ? lanternOffMat : null,
                        attachHalo: !isInterior,
                        haloRange: isHangingLantern ? 14f : 21f);

                    if (isBrazier && light && !lightHost.GetComponent<BrazierLightFlicker>())
                    {
                        var flicker = lightHost.AddComponent<BrazierLightFlicker>();
                        flicker.baseIntensity = intensity;
                        flicker.amplitude = 0.14f;
                        flicker.seed = i * 3.17f;
                    }

                    count++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure light '{marker.name}': {ex.Message}");
                }
            }

            return count;
        }

        private int SetupAutoStreetLampPrefabs(
            PortContext ctx,
            List<TartessianNightLightingController.LightEntry> entries,
            Material lanternOnMat,
            Material lanternOffMat,
            List<Vector3> manualLightPositions,
            List<Transform> nightFlames)
        {
            int count = 0;
            const float lightSpacingSqr = 3.5f * 3.5f;

            MeshRenderer[] renderers = ctx.Root.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (!mr || !mr.gameObject) continue;
                if (mr.GetComponent<Light>()) continue;

                if (!IsAutoStreetLampGlass(mr))
                    continue;

                bool isHangingLantern = IsHangingLantern(null, mr);
                if (isHangingLantern)
                    ApplyTransparentGlassAndFlame(mr, nightFlames);
                else
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

                Vector3 pos = mr.transform.position;
                bool hasLightNearby = false;
                for (int j = 0; j < manualLightPositions.Count; j++)
                {
                    if ((manualLightPositions[j] - pos).sqrMagnitude <= lightSpacingSqr)
                    {
                        hasLightNearby = true;
                        break;
                    }
                }

                if (hasLightNearby)
                {
                    if (!isHangingLantern)
                    {
                        entries.Add(new TartessianNightLightingController.LightEntry
                        {
                            Host = mr.transform,
                            GlassRenderer = mr,
                            OnMat = lanternOnMat,
                            OffMat = lanternOffMat
                        });
                        count++;
                    }
                    continue;
                }

                try
                {
                    AttachControlledLight(
                        mr.gameObject,
                        entries,
                        LanternColor,
                        intensity: 1.80f,
                        range: 16f,
                        glassRenderer: isHangingLantern ? null : mr,
                        onMat: isHangingLantern ? null : lanternOnMat,
                        offMat: isHangingLantern ? null : lanternOffMat,
                        attachHalo: true,
                        haloRange: isHangingLantern ? 14f : 21f);
                    manualLightPositions.Add(pos);
                    count++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed auto-lamp setup on '{mr.name}': {ex.Message}");
                }
            }

            return count;
        }

        /// <summary>
        /// Distinguishes hanging world lanterns (<c>lantern_M</c>, <c>lantern_M_big</c> on <c>lamppost_A</c> or walls),
        /// which should have transparent glass and an inner flame at night, from Mediterranean street-lamp posts
        /// (<c>street_lamp_medi</c>), which use vanilla opaque paper glow (<c>lantern paper yellow</c>).
        /// </summary>
        private static bool IsHangingLantern(GameObject marker, Renderer glassRenderer)
        {
            if (glassRenderer)
            {
                if (IsInsideLighthouseHierarchy(glassRenderer.transform))
                    return false;

                MeshFilter mf = glassRenderer.GetComponent<MeshFilter>();
                if (mf && mf.sharedMesh && !string.IsNullOrEmpty(mf.sharedMesh.name))
                {
                    string meshLower = mf.sharedMesh.name.ToLowerInvariant();
                    if (meshLower.Contains("street_lamp"))
                        return false;
                    if (meshLower.Contains("lantern_m"))
                        return true;
                }

                Transform cur = glassRenderer.transform;
                for (int depth = 0; depth < 4 && cur != null; depth++, cur = cur.parent)
                {
                    string nl = cur.name.ToLowerInvariant();
                    if (nl.Contains("street_lamp"))
                        return false;
                    if (nl.Contains("lantern_m"))
                        return true;
                }
            }

            if (marker && !string.IsNullOrEmpty(marker.name))
            {
                string ml = marker.name.ToLowerInvariant();
                if (ml.Contains("marker_light_lantern"))
                    return true;
            }

            return false;
        }

        private static void EnsureStreetLampGlowMaterial(Renderer glassRenderer)
        {
            if (!glassRenderer) return;
            glassRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            Material[] mats = glassRenderer.sharedMaterials;
            if (mats == null || mats.Length == 0 || !mats[0]) return;

            Material onMat = mats[0];
            // Ensure _EMISSION is explicitly active after bundle shader rebind and metallic is not 1.0 (which darkens albedo)
            onMat.EnableKeyword("_EMISSION");
            if (onMat.HasProperty("_EmissionColor"))
                onMat.SetColor("_EmissionColor", new Color(1.55f, 0.92f, 0.36f, 1f));
            if (onMat.HasProperty("_Metallic"))
                onMat.SetFloat("_Metallic", 0.1f);
            if (onMat.HasProperty("_Color"))
                onMat.SetColor("_Color", new Color(1.0f, 0.68f, 0.24f, 1f));
        }

        private static void ApplyTransparentGlassAndFlame(Renderer glassRenderer, List<Transform> nightFlames)
        {
            if (!glassRenderer) return;

            // 1. Replace opaque yellow paper with clean transparent glass
            glassRenderer.sharedMaterial = GetOrCreateTransparentLampGlassMaterial();
            glassRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            glassRenderer.receiveShadows = false;

            // 2. Spawn a cozy inner flame + soft glow inside the glass cylinder (toggled on at night)
            if (glassRenderer.transform.Find("lantern_flame") != null)
                return;

            Vector3 localCenter = Vector3.zero;
            MeshFilter mf = glassRenderer.GetComponent<MeshFilter>();
            if (mf && mf.sharedMesh)
                localCenter = mf.sharedMesh.bounds.center;

            var flameRoot = new GameObject("lantern_flame");
            flameRoot.transform.SetParent(glassRenderer.transform, false);
            flameRoot.transform.localPosition = localCenter;
            flameRoot.transform.localRotation = Quaternion.identity;
            flameRoot.transform.localScale = Vector3.one;

            // Bright warm teardrop flame core
            GameObject core = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            core.name = "flame_core";
            var col = core.GetComponent<Collider>();
            if (col) UnityEngine.Object.Destroy(col);
            core.transform.SetParent(flameRoot.transform, false);
            core.transform.localPosition = Vector3.zero;
            // Counter-rotate if glass itself is Z-up (-90 X) so teardrop stretches vertically in world Y
            core.transform.rotation = Quaternion.identity;
            core.transform.localScale = new Vector3(0.036f, 0.072f, 0.036f);

            var coreMr = core.GetComponent<MeshRenderer>();
            if (coreMr)
            {
                coreMr.sharedMaterial = GetOrCreateLanternFlameCoreMaterial();
                coreMr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                coreMr.receiveShadows = false;
            }

            // Soft additive inner glow quad (billboarded by NightFlameController? Even a crossed pair works from all angles with 0 Update cost!)
            CreateCrossedFlameGlow(flameRoot.transform, size: 0.16f);

            flameRoot.SetActive(IsNightTime());
            nightFlames?.Add(flameRoot.transform);
        }

        private static void CreateCrossedFlameGlow(Transform parent, float size)
        {
            Material glowMat = GetOrCreateBeaconFlareMaterial();
            Mesh quad = GetOrCreateDoubleSidedQuad();

            for (int i = 0; i < 2; i++)
            {
                var q = new GameObject(i == 0 ? "flame_glow_a" : "flame_glow_b");
                q.transform.SetParent(parent, false);
                q.transform.localPosition = Vector3.zero;
                q.transform.rotation = Quaternion.Euler(0f, i * 90f, 0f);
                q.transform.localScale = new Vector3(size, size * 1.15f, size);

                var mf = q.AddComponent<MeshFilter>();
                mf.sharedMesh = quad;
                var mr = q.AddComponent<MeshRenderer>();
                mr.sharedMaterial = glowMat;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
        }

        private static bool IsAutoStreetLampGlass(MeshRenderer mr)
        {
            if (!mr) return false;
            Material[] mats = mr.sharedMaterials;
            if (mats == null || mats.Length == 0 || !mats[0])
                return false;

            string objLower = mr.name.ToLowerInvariant();
            string matLower = mats[0].name.ToLowerInvariant();

            // Skip lighthouse lantern_glass here — handled exclusively by SetupLighthouseBeacons
            if (IsInsideLighthouseHierarchy(mr.transform))
                return false;

            // Direct match for any vanilla 'lantern paper ...' glass material (e.g. 'lantern paper yellow')
            if (matLower.Contains("lantern paper"))
                return true;

            bool nameLooksLikeGlass = objLower == "glass" || objLower.Contains("lantern_glass");
            if (!nameLooksLikeGlass)
                return false;

            // Check parent hierarchy for street_lamp / lantern / lamppost prefab naming
            Transform parent = mr.transform.parent;
            bool insideLampPrefab = false;
            for (int depth = 0; depth < 3 && parent != null; depth++, parent = parent.parent)
            {
                string pLower = parent.name.ToLowerInvariant();
                if (pLower.Contains("street_lamp") || pLower.Contains("lantern_m") || pLower.Contains("lamppost"))
                {
                    insideLampPrefab = true;
                    break;
                }
            }

            if (!insideLampPrefab)
                return false;

            return matLower.Contains("lantern") || matLower.Contains("glass");
        }

        private static bool IsInsideLighthouseHierarchy(Transform t)
        {
            for (Transform cur = t; cur != null; cur = cur.parent)
            {
                if (!string.IsNullOrEmpty(cur.name) &&
                    cur.name.IndexOf("lighthouse", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsLampGlassRenderer(Renderer r)
        {
            if (!r || r.sharedMaterials == null || r.sharedMaterials.Length == 0 || !r.sharedMaterials[0])
                return false;
            string nameLower = r.name.ToLowerInvariant();
            string matLower = r.sharedMaterials[0].name.ToLowerInvariant();
            return matLower.Contains("lantern paper") ||
                   nameLower == "glass" ||
                   nameLower.Contains("lantern_glass") ||
                   nameLower.Contains("bulb");
        }

        private static Renderer FindAssociatedGlassRenderer(GameObject marker, GameObject islandRoot = null)
        {
            // 1. Check direct children of the marker first
            Renderer[] childRenderers = marker.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < childRenderers.Length; i++)
            {
                Renderer r = childRenderers[i];
                if (!r || r.gameObject == marker) continue;
                if (IsLampGlassRenderer(r))
                    return r;
            }

            // 2. Check siblings & parent
            Transform parent = marker.transform.parent;
            if (parent)
            {
                for (int i = 0; i < parent.childCount; i++)
                {
                    Transform sibling = parent.GetChild(i);
                    if (!sibling || sibling.gameObject == marker) continue;
                    Renderer r = sibling.GetComponent<Renderer>();
                    if (IsLampGlassRenderer(r))
                        return r;
                }

                // 3. Check parent itself (e.g. monteblanco_lighthouse_fort/lantern_glass/beacon_light)
                Renderer pr = parent.GetComponent<Renderer>();
                if (IsLampGlassRenderer(pr))
                    return pr;

                // 4. Check ancestor lamp/lighthouse root (e.g. street_lamp_medi/mesh/glass when marker is under street_lamp_medi)
                Transform ancestor = parent;
                for (int depth = 0; depth < 2 && ancestor != null; depth++, ancestor = ancestor.parent)
                {
                    string aLower = ancestor.name.ToLowerInvariant();
                    if (aLower.Contains("street_lamp") || aLower.Contains("lantern") ||
                        aLower.Contains("lamppost") || aLower.Contains("lighthouse"))
                    {
                        Renderer[] sub = ancestor.GetComponentsInChildren<Renderer>(true);
                        for (int i = 0; i < sub.Length; i++)
                        {
                            Renderer r = sub[i];
                            if (!r || r.gameObject == marker || r.GetComponent<IslandStreetlight>()) continue;
                            if (IsLampGlassRenderer(r))
                                return r;
                        }
                        break;
                    }
                }
            }

            // 5. Spatial fallback: find nearest unwired lamp glass within 1.1 m of the marker
            if (islandRoot)
            {
                Vector3 pos = marker.transform.position;
                float bestSqr = 1.1f * 1.1f;
                Renderer best = null;
                MeshRenderer[] all = islandRoot.GetComponentsInChildren<MeshRenderer>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    MeshRenderer mr = all[i];
                    if (!mr || mr.gameObject == marker || mr.GetComponent<IslandStreetlight>()) continue;
                    if (!IsLampGlassRenderer(mr)) continue;
                    float d2 = (mr.transform.position - pos).sqrMagnitude;
                    if (d2 < bestSqr)
                    {
                        bestSqr = d2;
                        best = mr;
                    }
                }
                if (best) return best;
            }

            return null;
        }

        private static Light AttachControlledLight(
            GameObject host,
            List<TartessianNightLightingController.LightEntry> entries,
            Color color,
            float intensity,
            float range,
            Renderer glassRenderer,
            Material onMat,
            Material offMat,
            bool attachHalo = false,
            float haloRange = 21f)
        {
            Light light = host.GetComponent<Light>();
            if (!light) light = host.AddComponent<Light>();
            light.type = LightType.Point;
            light.color = color;
            light.intensity = intensity;
            light.range = range;
            light.shadows = LightShadows.None;
            light.cullingMask = ~0;
            light.renderMode = LightRenderMode.Auto;

            LightHalo halo = null;
            if (attachHalo && LightHaloManager.instance != null)
            {
                LightHalo donorHalo = FindDonorLightHalo();
                if (donorHalo)
                {
                    GameObject haloObj = UnityEngine.Object.Instantiate(donorHalo.gameObject, host.transform, false);
                    haloObj.name = "light_halo";
                    haloObj.transform.localPosition = Vector3.zero;
                    haloObj.transform.localRotation = Quaternion.identity;
                    haloObj.transform.localScale = Vector3.one;

                    Light haloLight = haloObj.GetComponent<Light>();
                    if (haloLight)
                    {
                        haloLight.color = color;
                        haloLight.range = haloRange;
                        haloLight.intensity = 0f;
                        haloLight.shadows = LightShadows.None;
                        haloLight.cullingMask = 0;
                    }

                    halo = haloObj.GetComponent<LightHalo>();
                    if (halo)
                        halo.copyColorLight = light;
                    haloObj.SetActive(true);
                }
            }

            bool isNight = IsNightTime();
            light.enabled = isNight;
            if (glassRenderer && onMat && offMat)
                glassRenderer.sharedMaterial = isNight ? onMat : offMat;
            if (halo)
                halo.ToggleHalo(isNight);

            entries.Add(new TartessianNightLightingController.LightEntry
            {
                Host = host.transform,
                PointLight = light,
                GlassRenderer = glassRenderer,
                OnMat = onMat,
                OffMat = offMat,
                Halo = halo
            });

            return light;
        }

        private static LightHalo cachedDonorHalo;

        private static LightHalo FindDonorLightHalo()
        {
            if (cachedDonorHalo)
                return cachedDonorHalo;

            foreach (LightHalo h in UnityEngine.Object.FindObjectsOfType<LightHalo>())
            {
                if (h && h.GetComponent<Light>())
                {
                    cachedDonorHalo = h;
                    return cachedDonorHalo;
                }
            }

            foreach (LightHalo h in Resources.FindObjectsOfTypeAll<LightHalo>())
            {
                if (h && h.GetComponent<Light>())
                {
                    cachedDonorHalo = h;
                    return cachedDonorHalo;
                }
            }

            return null;
        }

        private static void EnsureSafeStreetlightRenderer(GameObject host)
        {
            Renderer r = host.GetComponent<Renderer>();
            if (!r)
            {
                if (!host.GetComponent<MeshFilter>())
                    host.AddComponent<MeshFilter>();
                var mr = host.AddComponent<MeshRenderer>();
                mr.sharedMaterials = new[] { GetOrCreateDummyMaterial() };
                mr.enabled = false;
                return;
            }

            Material[] mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0 || !mats[0])
            {
                r.sharedMaterials = new[] { GetOrCreateDummyMaterial() };
            }
        }

        // =====================================================================
        // 2. Lighthouse Beacon (marker_lighthouse_beacon* + baked beacon_light / lantern_glass)
        // =====================================================================
        private int SetupLighthouseBeacons(
            PortContext ctx,
            List<TartessianNightLightingController.LightEntry> entries,
            Material lanternOnMat,
            Material lanternOffMat)
        {
            List<GameObject> beacons = ctx.FindMarkersByPrefix("marker_lighthouse_beacon");

            // Always also discover baked 'beacon_light*' objects and lighthouse 'lantern_glass' meshes
            // (e.g. monteblanco_lighthouse_fort) automatically with no manual marker required.
            List<GameObject> bakedBeaconLights = FindAllByPrefix(ctx.Root, "beacon_light");
            for (int i = 0; i < bakedBeaconLights.Count; i++)
            {
                if (bakedBeaconLights[i] && !beacons.Contains(bakedBeaconLights[i]))
                    beacons.Add(bakedBeaconLights[i]);
            }

            // Also auto-discover any lighthouse lantern_glass that has no beacon_light child
            MeshRenderer[] allMrs = ctx.Root.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < allMrs.Length; i++)
            {
                MeshRenderer mr = allMrs[i];
                if (!mr || !string.Equals(mr.name, "lantern_glass", StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsInsideLighthouseHierarchy(mr.transform)) continue;
                bool alreadyCovered = false;
                for (int j = 0; j < beacons.Count; j++)
                {
                    if (beacons[j] && (beacons[j].transform == mr.transform || beacons[j].transform.IsChildOf(mr.transform)))
                    {
                        alreadyCovered = true;
                        break;
                    }
                }
                if (!alreadyCovered)
                    beacons.Add(mr.gameObject);
            }

            int count = 0;
            for (int i = 0; i < beacons.Count; i++)
            {
                GameObject beacon = beacons[i];
                if (!beacon) continue;

                try
                {
                    bool isBeaconGlassItself = string.Equals(beacon.name, "lantern_glass", StringComparison.OrdinalIgnoreCase);
                    if (!isBeaconGlassItself)
                        ctx.HideMarkerVisuals(beacon);

                    Renderer glassRenderer = isBeaconGlassItself
                        ? beacon.GetComponent<Renderer>()
                        : FindAssociatedGlassRenderer(beacon, ctx.Root);
                    if (!glassRenderer)
                        glassRenderer = FindNearestUnwiredLanternGlass(ctx.Root, beacon.transform.position, maxDistance: 8f);

                    if (glassRenderer && glassRenderer.GetComponent<Light>() &&
                        beacon.name.StartsWith("beacon_light", StringComparison.OrdinalIgnoreCase))
                    {
                        Light strayLight = beacon.GetComponent<Light>();
                        if (strayLight) strayLight.enabled = false;
                        continue;
                    }

                    GameObject lightHost = (glassRenderer && !glassRenderer.GetComponent<Light>())
                        ? glassRenderer.gameObject
                        : beacon;

                    if (lightHost != beacon)
                    {
                        Light bakedLight = beacon.GetComponent<Light>();
                        if (bakedLight) bakedLight.enabled = false;
                    }

                    bool swapGlassMat = glassRenderer != null && lightHost == glassRenderer.gameObject;

                    AttachControlledLight(
                        lightHost,
                        entries,
                        BeaconColor,
                        intensity: 2.8f,
                        range: 48f,
                        glassRenderer: swapGlassMat ? glassRenderer : null,
                        onMat: swapGlassMat ? lanternOnMat : null,
                        offMat: swapGlassMat ? lanternOffMat : null,
                        attachHalo: true,
                        haloRange: 65f);

                    // Long-range sea beacon flare (visible up to ~4.5 km across the strait at night, 0 shadow cost)
                    if (!beacon.transform.Find("lighthouse_sea_flare") && !lightHost.transform.Find("lighthouse_sea_flare"))
                    {
                        CreateLighthouseSeaFlare(beacon.transform);
                    }

                    count++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure lighthouse beacon '{beacon.name}': {ex.Message}");
                }
            }

            return count;
        }

        private static List<GameObject> FindAllByPrefix(GameObject root, string prefix)
        {
            var results = new List<GameObject>();
            if (!root || string.IsNullOrEmpty(prefix))
                return results;

            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t && t.gameObject != root && t.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    results.Add(t.gameObject);
            }
            return results;
        }

        private static Renderer FindNearestUnwiredLanternGlass(GameObject root, Vector3 pos, float maxDistance)
        {
            if (!root) return null;
            float bestDistSqr = maxDistance * maxDistance;
            Renderer best = null;

            MeshRenderer[] all = root.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < all.Length; i++)
            {
                MeshRenderer mr = all[i];
                if (!mr || mr.GetComponent<IslandStreetlight>()) continue;
                if (!string.Equals(mr.name, "lantern_glass", StringComparison.OrdinalIgnoreCase)) continue;
                if (mr.sharedMaterials == null || mr.sharedMaterials.Length == 0 || !mr.sharedMaterials[0]) continue;

                float d2 = (mr.transform.position - pos).sqrMagnitude;
                if (d2 < bestDistSqr)
                {
                    bestDistSqr = d2;
                    best = mr;
                }
            }
            return best;
        }

        private static void CreateLighthouseSeaFlare(Transform parent)
        {
            var flareObj = new GameObject("lighthouse_sea_flare");
            flareObj.transform.SetParent(parent, false);
            flareObj.transform.localPosition = Vector3.zero;
            flareObj.transform.localRotation = Quaternion.identity;
            flareObj.transform.localScale = Vector3.one * 2.4f;

            var mf = flareObj.AddComponent<MeshFilter>();
            mf.sharedMesh = GetOrCreateDoubleSidedQuad();

            var mr = flareObj.AddComponent<MeshRenderer>();
            mr.sharedMaterial = GetOrCreateBeaconFlareMaterial();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.enabled = IsNightTime();

            var flare = flareObj.AddComponent<LighthouseSeaFlare>();
            flare.flareRenderer = mr;
            flare.baseColor = BeaconColor;
            flare.minVisibleDist = 45f;
            flare.maxScaleDist = 2600f;
            flare.maxVisibleDist = 5500f;
            flare.nearScale = 1.8f;
            flare.farScale = 22f;
        }

        // =====================================================================
        // 3. Lightweight Emissive Night Windows (marker_window_* + interior_glass)
        // =====================================================================
        private int SetupNightWindows(PortContext ctx)
        {
            var entries = new List<NightWindowController.WindowEntry>();
            var processedRenderers = new HashSet<Renderer>();

            Material defaultOnMat = GetOrCreateWindowOnMaterial();
            Material offMat = GetOrCreateWindowOffMaterial();

            // A. Explicit marker_window_* markers
            List<GameObject> windowMarkers = ctx.FindMarkersByPrefix("marker_window_");
            for (int i = 0; i < windowMarkers.Count; i++)
            {
                GameObject marker = windowMarkers[i];
                if (!marker) continue;

                try
                {
                    // Remove any stray collider so the player never bumps into a window quad
                    Collider col = marker.GetComponent<Collider>();
                    if (col) UnityEngine.Object.Destroy(col);

                    MeshRenderer mr = marker.GetComponent<MeshRenderer>();
                    MeshFilter mf = marker.GetComponent<MeshFilter>();

                    if (!mr || !mf || !mf.sharedMesh)
                    {
                        // Empty marker_window_* -> create a double-sided Quad so orientation never hides the glow
                        if (!mf) mf = marker.AddComponent<MeshFilter>();
                        mf.sharedMesh = GetOrCreateDoubleSidedQuad();
                        if (!mr) mr = marker.AddComponent<MeshRenderer>();
                        mr.sharedMaterial = defaultOnMat;
                    }

                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    mr.enabled = true;

                    Material existingMat = mr.sharedMaterial;
                    bool hasCustomEmissive = existingMat != null &&
                                             !existingMat.name.StartsWith("Default-Material", StringComparison.OrdinalIgnoreCase) &&
                                             (existingMat.IsKeywordEnabled("_EMISSION") ||
                                              existingMat.name.IndexOf("lit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                              existingMat.name.IndexOf("stained", StringComparison.OrdinalIgnoreCase) >= 0);

                    Material onMat = hasCustomEmissive ? existingMat : defaultOnMat;
                    if (!hasCustomEmissive)
                        mr.sharedMaterial = onMat;

                    if (processedRenderers.Add(mr))
                    {
                        entries.Add(new NightWindowController.WindowEntry
                        {
                            Renderer = mr,
                            OnMat = onMat,
                            OffMat = offMat
                        });
                    }
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure window '{marker.name}': {ex.Message}");
                }
            }

            // B. Auto-detected vanilla 'interior_glass' meshes (e.g. ita_building_3_with_interior)
            MeshRenderer[] allRenderers = ctx.Root.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < allRenderers.Length; i++)
            {
                MeshRenderer mr = allRenderers[i];
                if (!mr || processedRenderers.Contains(mr)) continue;

                if (!string.Equals(mr.name, "interior_glass", StringComparison.OrdinalIgnoreCase))
                    continue;

                Material onMat = mr.sharedMaterial ? mr.sharedMaterial : defaultOnMat;
                processedRenderers.Add(mr);
                entries.Add(new NightWindowController.WindowEntry
                {
                    Renderer = mr,
                    OnMat = onMat,
                    OffMat = offMat
                });
            }

            if (entries.Count == 0)
                return 0;

            NightWindowController controller = ctx.Root.GetComponent<NightWindowController>();
            if (!controller) controller = ctx.Root.AddComponent<NightWindowController>();
            controller.SetWindows(entries);

            return entries.Count;
        }

        // =====================================================================
        // Donor Material & Geometry Helpers (strictly type/Resources lookup)
        // =====================================================================
        private static Material GetOrCreateLanternOnMaterial()
        {
            if (cachedLanternOnMat)
                return cachedLanternOnMat;

            Shader std = Shader.Find("Standard") ?? Shader.Find("Diffuse");
            cachedLanternOnMat = new Material(std)
            {
                name = "tartessian_lantern_glass_on",
                color = new Color(1.0f, 0.72f, 0.26f, 1f)
            };
            cachedLanternOnMat.EnableKeyword("_EMISSION");
            cachedLanternOnMat.SetColor("_EmissionColor", new Color(1.85f, 1.05f, 0.36f, 1f));
            cachedLanternOnMat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
            if (cachedLanternOnMat.HasProperty("_Metallic"))
                cachedLanternOnMat.SetFloat("_Metallic", 0.0f);
            if (cachedLanternOnMat.HasProperty("_Glossiness"))
                cachedLanternOnMat.SetFloat("_Glossiness", 0.25f);
            return cachedLanternOnMat;
        }

        private static Material GetOrCreateLanternOffMaterial()
        {
            if (cachedLanternOffMat)
                return cachedLanternOffMat;

            // 1. Prefer exact vanilla "lantern paper yellow off" material from Sailwind's loaded resources
            try
            {
                foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
                {
                    if (!m || string.IsNullOrEmpty(m.name)) continue;
                    if (string.Equals(m.name, "lantern paper yellow off", StringComparison.OrdinalIgnoreCase))
                    {
                        cachedLanternOffMat = m;
                        return cachedLanternOffMat;
                    }
                }
            }
            catch
            {
                // Continue to donor IslandStreetlight lookup
            }

            // 2. Fallback: reuse a donor IslandStreetlight.offMat via type lookup (no hardcoded island names)
            try
            {
                foreach (IslandStreetlight donor in UnityEngine.Object.FindObjectsOfType<IslandStreetlight>())
                {
                    if (donor && donor.offMat)
                    {
                        cachedLanternOffMat = donor.offMat;
                        return cachedLanternOffMat;
                    }
                }

                foreach (IslandStreetlight donor in Resources.FindObjectsOfTypeAll<IslandStreetlight>())
                {
                    if (donor && donor.offMat)
                    {
                        cachedLanternOffMat = donor.offMat;
                        return cachedLanternOffMat;
                    }
                }
            }
            catch
            {
                // Fallback below
            }

            Shader std = Shader.Find("Standard") ?? Shader.Find("Diffuse");
            cachedLanternOffMat = new Material(std)
            {
                name = "tartessian_lantern_glass_off",
                color = new Color(0.28f, 0.26f, 0.22f, 1f)
            };
            cachedLanternOffMat.DisableKeyword("_EMISSION");
            cachedLanternOffMat.SetColor("_EmissionColor", Color.black);
            return cachedLanternOffMat;
        }

        private static Material GetOrCreateTransparentLampGlassMaterial()
        {
            if (cachedTransparentLampGlassMat)
                return cachedTransparentLampGlassMat;

            Shader std = Shader.Find("Standard") ?? Shader.Find("Transparent/Diffuse") ?? Shader.Find("Diffuse");
            cachedTransparentLampGlassMat = new Material(std)
            {
                name = "tartessian_lantern_glass_transparent",
                color = new Color(0.84f, 0.90f, 0.94f, 0.24f)
            };

            if (cachedTransparentLampGlassMat.HasProperty("_Mode"))
            {
                cachedTransparentLampGlassMat.SetFloat("_Mode", 3f); // Standard Transparent
                cachedTransparentLampGlassMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                cachedTransparentLampGlassMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                cachedTransparentLampGlassMat.SetInt("_ZWrite", 0);
                cachedTransparentLampGlassMat.DisableKeyword("_ALPHATEST_ON");
                cachedTransparentLampGlassMat.EnableKeyword("_ALPHABLEND_ON");
                cachedTransparentLampGlassMat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                cachedTransparentLampGlassMat.renderQueue = 3000;
            }
            if (cachedTransparentLampGlassMat.HasProperty("_Glossiness"))
                cachedTransparentLampGlassMat.SetFloat("_Glossiness", 0.88f);
            if (cachedTransparentLampGlassMat.HasProperty("_Metallic"))
                cachedTransparentLampGlassMat.SetFloat("_Metallic", 0.05f);

            cachedTransparentLampGlassMat.DisableKeyword("_EMISSION");
            cachedTransparentLampGlassMat.SetColor("_EmissionColor", Color.black);
            return cachedTransparentLampGlassMat;
        }

        private static Material GetOrCreateLanternFlameCoreMaterial()
        {
            if (cachedLanternFlameCoreMat)
                return cachedLanternFlameCoreMat;

            Shader std = Shader.Find("Standard") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Diffuse");
            cachedLanternFlameCoreMat = new Material(std)
            {
                name = "tartessian_lantern_flame_core",
                color = new Color(1.0f, 0.86f, 0.38f, 1f)
            };
            cachedLanternFlameCoreMat.EnableKeyword("_EMISSION");
            cachedLanternFlameCoreMat.SetColor("_EmissionColor", new Color(1.0f, 0.68f, 0.18f, 1f) * 3.2f);
            if (cachedLanternFlameCoreMat.HasProperty("_Glossiness"))
                cachedLanternFlameCoreMat.SetFloat("_Glossiness", 0.0f);
            return cachedLanternFlameCoreMat;
        }

        private static Material GetOrCreateWindowOnMaterial()
        {
            if (cachedWindowOnMat)
                return cachedWindowOnMat;

            // Prefer vanilla "stained glass lit" from loaded game materials
            try
            {
                foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
                {
                    if (!m || string.IsNullOrEmpty(m.name)) continue;
                    if (string.Equals(m.name, "stained glass lit", StringComparison.OrdinalIgnoreCase))
                    {
                        cachedWindowOnMat = m;
                        return cachedWindowOnMat;
                    }
                }
            }
            catch
            {
                // Fallback below
            }

            Shader std = Shader.Find("Standard") ?? Shader.Find("Diffuse");
            cachedWindowOnMat = new Material(std)
            {
                name = "tartessian_window_on",
                color = new Color(1.0f, 0.78f, 0.38f, 1f)
            };
            cachedWindowOnMat.EnableKeyword("_EMISSION");
            cachedWindowOnMat.SetColor("_EmissionColor", WindowEmissionColor);
            if (cachedWindowOnMat.HasProperty("_Glossiness"))
                cachedWindowOnMat.SetFloat("_Glossiness", 0.35f);
            return cachedWindowOnMat;
        }

        private static Material GetOrCreateWindowOffMaterial()
        {
            if (cachedWindowOffMat)
                return cachedWindowOffMat;

            Shader std = Shader.Find("Standard") ?? Shader.Find("Diffuse");
            cachedWindowOffMat = new Material(std)
            {
                name = "tartessian_window_off",
                color = new Color(0.11f, 0.12f, 0.14f, 1f)
            };
            cachedWindowOffMat.DisableKeyword("_EMISSION");
            cachedWindowOffMat.SetColor("_EmissionColor", Color.black);
            if (cachedWindowOffMat.HasProperty("_Glossiness"))
                cachedWindowOffMat.SetFloat("_Glossiness", 0.55f);
            return cachedWindowOffMat;
        }

        private static Material GetOrCreateDummyMaterial()
        {
            if (cachedDummyMat)
                return cachedDummyMat;

            Shader s = Shader.Find("Standard") ?? Shader.Find("Diffuse");
            cachedDummyMat = new Material(s) { name = "tartessian_light_dummy" };
            return cachedDummyMat;
        }

        private static Material GetOrCreateBeaconFlareMaterial()
        {
            if (cachedBeaconFlareMat)
                return cachedBeaconFlareMat;

            // Build a soft radial glow texture procedurally so the lighthouse flare looks crisp from sea
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "tartessian_lighthouse_flare_tex",
                wrapMode = TextureWrapMode.Clamp
            };

            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float glow = Mathf.Clamp01(1f - dist);
                    float core = Mathf.Pow(glow, 3.2f);
                    float halo = Mathf.Pow(glow, 1.6f) * 0.6f;
                    float alpha = Mathf.Clamp01(core + halo);
                    tex.SetPixel(x, y, new Color(1f, 0.94f, 0.78f, alpha));
                }
            }
            tex.Apply(false, true);

            Shader flareShader = Shader.Find("Particles/Additive")
                                 ?? Shader.Find("Legacy Shaders/Particles/Additive")
                                 ?? Shader.Find("Unlit/Transparent")
                                 ?? Shader.Find("Standard");

            cachedBeaconFlareMat = new Material(flareShader)
            {
                name = "tartessian_lighthouse_flare_mat",
                mainTexture = tex
            };

            if (cachedBeaconFlareMat.HasProperty("_TintColor"))
                cachedBeaconFlareMat.SetColor("_TintColor", BeaconColor);
            else if (cachedBeaconFlareMat.HasProperty("_Color"))
                cachedBeaconFlareMat.SetColor("_Color", BeaconColor);

            return cachedBeaconFlareMat;
        }

        private static Mesh GetOrCreateDoubleSidedQuad()
        {
            if (cachedDoubleSidedQuad)
                return cachedDoubleSidedQuad;

            var mesh = new Mesh { name = "tartessian_double_quad" };
            mesh.vertices = new[]
            {
                // Front face
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3( 0.5f, -0.5f, 0f),
                new Vector3( 0.5f,  0.5f, 0f),
                new Vector3(-0.5f,  0.5f, 0f),
                // Back face
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3( 0.5f, -0.5f, 0f),
                new Vector3( 0.5f,  0.5f, 0f),
                new Vector3(-0.5f,  0.5f, 0f)
            };
            mesh.normals = new[]
            {
                Vector3.back, Vector3.back, Vector3.back, Vector3.back,
                Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f),
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f)
            };
            mesh.triangles = new[]
            {
                0, 2, 1, 0, 3, 2,
                4, 5, 6, 4, 6, 7
            };
            mesh.RecalculateBounds();
            cachedDoubleSidedQuad = mesh;
            return cachedDoubleSidedQuad;
        }

        internal static bool IsNightTime()
        {
            if (!Sun.sun)
                return false;
            float t = Sun.sun.localTime % 24f;
            if (t < 0f) t += 24f;
            return t > NightStartHour || t < NightEndHour || Sun.sun.GetNightLerp() > 0.45f;
        }
    }

    /// <summary>
    /// Deterministic per-island night lighting controller managing all streetlamps, hanging lanterns,
    /// transparent lantern flames, halos, and distance-based Pixel/Vertex LOD with zero NRE risk.
    /// </summary>
    public sealed class TartessianNightLightingController : MonoBehaviour
    {
        public struct LightEntry
        {
            public Transform Host;
            public Light PointLight;
            public Renderer GlassRenderer;
            public Material OnMat;
            public Material OffMat;
            public LightHalo Halo;
        }

        private LightEntry[] entries = Array.Empty<LightEntry>();
        private Transform[] flames = Array.Empty<Transform>();
        private bool? lastNightState;
        private float nextStateCheckTime;
        private int lodIndex;

        private const float PixelLightDistSqr = 36f * 36f;

        public void Configure(List<LightEntry> lightEntries, List<Transform> flameList)
        {
            entries = lightEntries != null ? lightEntries.ToArray() : Array.Empty<LightEntry>();
            flames = flameList != null ? flameList.ToArray() : Array.Empty<Transform>();
            lastNightState = null;
            ApplyNightState(LightingBuilder.IsNightTime());
        }

        private void Start()
        {
            // Re-apply after child LightHalo.Start() runs (vanilla LightHalo.Start() unconditionally sets haloActive = true!)
            ApplyNightState(LightingBuilder.IsNightTime());
        }

        private void Update()
        {
            if (!Sun.sun)
                return;

            if (Time.time >= nextStateCheckTime)
            {
                nextStateCheckTime = Time.time + 0.5f;
                bool isNight = LightingBuilder.IsNightTime();
                if (!lastNightState.HasValue || lastNightState.Value != isNight)
                {
                    ApplyNightState(isNight);
                }
                else if (!isNight)
                {
                    // Guard against LightHalo.Start() flipping haloActive=true after Configure() ran during daytime
                    for (int i = 0; i < entries.Length; i++)
                    {
                        LightHalo h = entries[i].Halo;
                        if (h && (h.HaloActive() || h.gameObject.activeSelf))
                        {
                            h.ToggleHalo(false);
                            h.gameObject.SetActive(false);
                        }
                    }
                }
            }

            if (lastNightState.HasValue && lastNightState.Value)
            {
                // Smoothly update Pixel vs Vertex renderMode for a few lights per frame
                Camera cam = Camera.main;
                if (cam && entries.Length > 0)
                {
                    Vector3 camPos = cam.transform.position;
                    int steps = Mathf.Min(8, entries.Length);
                    for (int s = 0; s < steps; s++)
                    {
                        if (lodIndex >= entries.Length) lodIndex = 0;
                        LightEntry e = entries[lodIndex++];
                        if (!e.PointLight || !e.Host) continue;
                        float d2 = (e.Host.position - camPos).sqrMagnitude;
                        e.PointLight.renderMode = d2 <= PixelLightDistSqr
                            ? LightRenderMode.ForcePixel
                            : LightRenderMode.ForceVertex;
                    }
                }

                // Gentle live flicker on inner lantern flames
                if (flames.Length > 0)
                {
                    float t = Time.time * 6.0f;
                    for (int i = 0; i < flames.Length; i++)
                    {
                        Transform f = flames[i];
                        if (!f) continue;
                        float pulse = 1f + 0.08f * Mathf.Sin(t + i * 1.73f);
                        f.localScale = new Vector3(pulse, pulse * (1f + 0.05f * Mathf.Cos(t * 1.37f + i)), pulse);
                    }
                }
            }
        }

        private void ApplyNightState(bool isNight)
        {
            lastNightState = isNight;

            for (int i = 0; i < entries.Length; i++)
            {
                LightEntry e = entries[i];
                if (e.PointLight)
                    e.PointLight.enabled = isNight;
                if (e.GlassRenderer && e.OnMat && e.OffMat)
                    e.GlassRenderer.sharedMaterial = isNight ? e.OnMat : e.OffMat;
                if (e.Halo)
                {
                    if (e.Halo.gameObject.activeSelf != isNight)
                        e.Halo.gameObject.SetActive(isNight);
                    e.Halo.ToggleHalo(isNight);
                }
            }

            for (int i = 0; i < flames.Length; i++)
            {
                Transform f = flames[i];
                if (f && f.gameObject.activeSelf != isNight)
                    f.gameObject.SetActive(isNight);
            }
        }
    }

    /// <summary>
    /// Single lightweight per-island controller switching all glowing night windows (<c>onMat</c> ↔ <c>offMat</c>)
    /// on <c>Sun.sun.localTime &gt; 16.5f || Sun.sun.localTime &lt; 7.5f</c> with zero <see cref="Light"/> components.
    /// </summary>
    public sealed class NightWindowController : MonoBehaviour
    {
        public struct WindowEntry
        {
            public Renderer Renderer;
            public Material OnMat;
            public Material OffMat;
        }

        private WindowEntry[] windows = Array.Empty<WindowEntry>();
        private bool? lastNightState;
        private float nextCheckTime;

        public void SetWindows(List<WindowEntry> entries)
        {
            windows = entries != null ? entries.ToArray() : Array.Empty<WindowEntry>();
            lastNightState = null;
            ApplyState(LightingBuilder.IsNightTime());
        }

        private void Update()
        {
            if (windows.Length == 0 || !Sun.sun)
                return;

            // Check ~2 times per second; zero per-window overhead between transitions
            if (Time.time < nextCheckTime)
                return;
            nextCheckTime = Time.time + 0.5f;

            bool isNight = LightingBuilder.IsNightTime();
            if (lastNightState.HasValue && lastNightState.Value == isNight)
                return;

            ApplyState(isNight);
        }

        private void ApplyState(bool isNight)
        {
            lastNightState = isNight;
            for (int i = 0; i < windows.Length; i++)
            {
                Renderer r = windows[i].Renderer;
                if (!r) continue;
                Material target = isNight ? windows[i].OnMat : windows[i].OffMat;
                if (target)
                    r.sharedMaterial = target;
            }
        }
    }

    /// <summary>
    /// Subtle warm flame flicker for braziers and torches (<c>marker_light_brazier_*</c> / <c>marker_light_torch_*</c>).
    /// Zero allocations; skips work while light is off during daytime.
    /// </summary>
    public sealed class BrazierLightFlicker : MonoBehaviour
    {
        public float baseIntensity = 1.9f;
        public float amplitude = 0.14f;
        public float seed;

        private Light targetLight;

        private void Awake()
        {
            targetLight = GetComponent<Light>();
        }

        private void Update()
        {
            if (!targetLight || !targetLight.enabled)
                return;

            float t = Time.time * 4.5f + seed;
            float wave = Mathf.Sin(t) * 0.6f + Mathf.Sin(t * 2.31f + 1.1f) * 0.4f;
            targetLight.intensity = baseIntensity + wave * amplitude;
        }
    }

    /// <summary>
    /// Billboarded distance-scaled lighthouse flare visible from miles away at sea during night hours (<c>16:30..07:30</c>).
    /// </summary>
    public sealed class LighthouseSeaFlare : MonoBehaviour
    {
        public Renderer flareRenderer;
        public Color baseColor = new Color(1.00f, 0.86f, 0.54f);
        public float minVisibleDist = 45f;
        public float maxScaleDist = 2600f;
        public float maxVisibleDist = 5500f;
        public float nearScale = 1.8f;
        public float farScale = 22f;

        private void LateUpdate()
        {
            if (!flareRenderer)
                return;

            bool isNight = LightingBuilder.IsNightTime();
            Camera cam = Camera.main;
            if (!isNight || !cam)
            {
                if (flareRenderer.enabled) flareRenderer.enabled = false;
                return;
            }

            Vector3 toCam = cam.transform.position - transform.position;
            float dist = toCam.magnitude;

            if (dist > maxVisibleDist)
            {
                if (flareRenderer.enabled) flareRenderer.enabled = false;
                return;
            }

            if (!flareRenderer.enabled)
                flareRenderer.enabled = true;

            // Face camera cleanly
            if (dist > 0.01f)
                transform.rotation = Quaternion.LookRotation(-toCam / dist, Vector3.up);

            // Scale up gradually with distance so the beacon reads as a bright coastal star from sea
            float t = Mathf.InverseLerp(minVisibleDist, maxScaleDist, dist);
            float pulse = 1f + 0.08f * Mathf.Sin(Time.time * 1.4f);
            float scale = Mathf.Lerp(nearScale, farScale, t) * pulse;
            transform.localScale = new Vector3(scale, scale, scale);
        }
    }
}

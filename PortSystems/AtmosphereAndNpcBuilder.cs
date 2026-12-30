using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using TheTartessianIsles.Framework;
using UnityEngine;
using UnityEngine.Networking;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Brings ports to life with ambient city/harbor/night audio, circling seagulls,
    /// breathing/head-tracking static NPCs, and wind-driven windmill blades (<see cref="WindmillRotator"/>).
    /// All vanilla donors (AudioClips, Seagulls, NPCs) are discovered strictly by component/asset type via
    /// <see cref="UnityEngine.Object.FindObjectsOfType{T}"/> / <see cref="Resources.FindObjectsOfTypeAll{T}"/>.
    /// </summary>
    public sealed class AtmosphereAndNpcBuilder : IPortSystemBuilder
    {
        public string Name => "AtmosphereAndNpcBuilder";
        public int Order => 80;

        private const int IgnoreRaycastLayer = 2;

        private static readonly FieldInfo SeagullsInitialHeightField = AccessTools.Field(typeof(Seagulls), "initialHeight");
        private static readonly FieldInfo SeagullsTopHeightField = AccessTools.Field(typeof(Seagulls), "topHeight");
        private static readonly FieldInfo SeagullsTargetStateField = AccessTools.Field(typeof(Seagulls), "targetState");

        private static AudioClip cachedTownCrowdClip;
        private static bool townCrowdLoadStarted;
        private static readonly List<AudioSource> PendingTownSources = new List<AudioSource>();

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            int ambientCount = SetupAmbientSounds(ctx);
            int seagullCount = SetupSeagulls(ctx);
            int npcCount = SetupStaticNpcs(ctx);
            int windmillCount = SetupWindmills(ctx);
            int churchBellCount = SetupChurchBells(ctx);
            int culledNpcRigs = SetupNpcDistanceCuller(ctx);

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Atmosphere ready: {ambientCount} ambient emitter(s), " +
                $"{seagullCount} seagull flock(s), {npcCount} static NPC(s), {windmillCount} windmill(s), " +
                $"{churchBellCount} church bell(s), {culledNpcRigs} NPC rig(s) wired to distance culler.");
        }

        private static AudioClip cachedChurchBellClip;

        private int SetupChurchBells(PortContext ctx)
        {
            if (!ctx.Root) return 0;

            Transform church = null;
            foreach (Transform t in ctx.Root.GetComponentsInChildren<Transform>(true))
            {
                if (!t || t == ctx.Root.transform || string.IsNullOrEmpty(t.name)) continue;
                string lower = t.name.ToLowerInvariant();
                if (lower.StartsWith("chk_")) continue;
                if (lower.Contains("church") || lower.Contains("marker_church_bell"))
                {
                    church = t;
                    break;
                }
            }

            if (!church)
                return 0;

            if (!cachedChurchBellClip)
            {
                try
                {
                    string pluginDir = Path.GetDirectoryName(typeof(AtmosphereAndNpcBuilder).Assembly.Location) ?? Paths.PluginPath;
                    string wavPath = Path.Combine(Path.Combine(pluginDir, "audio"), "church_bell_strike.wav");
                    if (File.Exists(wavPath))
                        cachedChurchBellClip = FountainBuilder.LoadPcm16Wav(wavPath, "tartessian_church_bell_strike");
                }
                catch { }
            }

            if (!cachedChurchBellClip)
            {
                ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Found church '{church.name}' but 'audio/church_bell_strike.wav' could not be loaded.");
                return 0;
            }

            // Compute top of church belfry so the 3D bell rings from the bell tower itself
            Vector3 bellPos = church.position + new Vector3(0f, 14f, 0f);
            bool hasBounds = false;
            Bounds total = new Bounds(church.position, Vector3.zero);
            foreach (Renderer r in church.GetComponentsInChildren<Renderer>(true))
            {
                if (!r) continue;
                if (!hasBounds) { total = r.bounds; hasBounds = true; }
                else total.Encapsulate(r.bounds);
            }
            if (hasBounds)
                bellPos = new Vector3(total.center.x, total.max.y - 2.0f, total.center.z);

            var bellObj = new GameObject("tartessian_church_bell");
            bellObj.transform.SetParent(ctx.Root.transform, false);
            bellObj.transform.position = bellPos;

            var src = bellObj.AddComponent<AudioSource>();
            src.loop = false;
            src.playOnAwake = false;
            src.spatialBlend = 1f;
            src.rolloffMode = AudioRolloffMode.Logarithmic;
            src.minDistance = 28f;
            src.maxDistance = 320f;
            src.volume = 0.72f;
            src.dopplerLevel = 0f;

            var ctrl = bellObj.AddComponent<TartessianChurchBellController>();
            ctrl.Init(src, cachedChurchBellClip);

            ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Church bell wired on '{church.name}' at {bellPos} (12 strikes at 12:00 & 18:00 local time).");
            return 1;
        }

        private static int SetupNpcDistanceCuller(PortContext ctx)
        {
            if (!ctx.Root) return 0;
            NpcDistanceCuller culler = ctx.Root.GetComponent<NpcDistanceCuller>();
            if (!culler) culler = ctx.Root.AddComponent<NpcDistanceCuller>();
            return culler.RefreshTargets(ctx.Root.transform);
        }

        // =====================================================================
        // 1. Ambient City / Harbor / Tavern / Nature / Night Audio
        // =====================================================================
        private int SetupAmbientSounds(PortContext ctx)
        {
            List<GameObject> markers = ctx.FindMarkersByPrefix("marker_ambient_");
            if (markers.Count == 0)
                return 0;

            List<AmbientClipDonor> donors = CollectAmbientClipDonors(ctx.Root.transform);
            int configured = 0;

            for (int i = 0; i < markers.Count; i++)
            {
                GameObject marker = markers[i];
                if (!marker) continue;

                try
                {
                    ctx.HideMarkerVisuals(marker);

                    AmbientProfile profile = ResolveAmbientProfile(marker.name);
                    AudioClip clip = SelectBestClip(donors, profile);

                    AudioSource src = marker.GetComponent<AudioSource>();
                    if (!src) src = marker.AddComponent<AudioSource>();
                    src.clip = clip;
                    src.loop = true;
                    src.playOnAwake = false;
                    src.spatialBlend = 1f;
                    src.rolloffMode = AudioRolloffMode.Logarithmic;
                    src.minDistance = profile.MinDistance;
                    src.maxDistance = profile.MaxDistance;
                    src.volume = profile.Volume;
                    src.dopplerLevel = 0f;

                    // Use TartessianAmbientSound instead of vanilla AmbientSound to fix the midnight wrap-around bug
                    // and support deferred clip binding if vanilla town/crowd scenes load after island spawn.
                    TartessianAmbientSound ambient = marker.GetComponent<TartessianAmbientSound>();
                    if (!ambient) ambient = marker.AddComponent<TartessianAmbientSound>();
                    ambient.Configure(src, profile.StartHour, profile.EndHour, profile.Volume, seed: i * 1.37f);
                    if (!clip)
                    {
                        if ((profile.Category == "town" || profile.Category == "tavern") && TryBindOrQueueTownCrowdClip(src))
                        {
                            ctx.Log?.LogInfo(
                                $"[{Name}] [{ctx.Def.DisplayName}] Ambient '{marker.name}' ({profile.Category}): loading bundled town crowd clip 'crowd_city_loop.ogg'.");
                        }
                        else
                        {
                            ambient.SetDeferredClipSearch(ctx.Root.transform, profile.Keywords, profile.PreferNight);
                            ctx.Log?.LogInfo(
                                $"[{Name}] [{ctx.Def.DisplayName}] Ambient '{marker.name}' ({profile.Category}): vanilla clip not loaded yet — deferred lookup active (no underwater fallback).");
                        }
                    }
                    else
                    {
                        ctx.Log?.LogInfo(
                            $"[{Name}] [{ctx.Def.DisplayName}] Ambient '{marker.name}' ({profile.Category}) -> clip '{clip.name}'.");
                    }

                    configured++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure ambient '{marker.name}': {ex.Message}");
                }
            }

            return configured;
        }

        private struct AmbientClipDonor
        {
            public AudioClip Clip;
            public string LowerName;
            public bool FromAmbientSound;
            public bool IsNightDonor;
        }

        private struct AmbientProfile
        {
            public string Category;
            public float StartHour;
            public float EndHour;
            public float Volume;
            public float MinDistance;
            public float MaxDistance;
            public bool PreferNight;
            public string[] Keywords;
        }

        private static AmbientProfile ResolveAmbientProfile(string markerName)
        {
            string lower = (markerName ?? string.Empty).ToLowerInvariant();

            if (lower.Contains("night") || lower.Contains("cricket"))
            {
                return new AmbientProfile
                {
                    Category = "night",
                    StartHour = 19.5f,
                    EndHour = 6.0f, // Overnight wrap-around handled cleanly by TartessianAmbientSound
                    Volume = 0.42f,
                    MinDistance = 10f,
                    MaxDistance = 70f,
                    PreferNight = true,
                    Keywords = new[] { "cicada", "cricket", "owl", "insect", "night" }
                };
            }

            if (lower.Contains("tavern") || lower.Contains("inn"))
            {
                return new AmbientProfile
                {
                    Category = "tavern",
                    StartHour = 12.0f,
                    EndHour = 23.5f,
                    Volume = 0.45f,
                    MinDistance = 4f,
                    MaxDistance = 28f,
                    PreferNight = false,
                    Keywords = new[] { "tavern", "inn", "crowd", "city", "chatter", "town", "market" }
                };
            }

            if (lower.Contains("town") || lower.Contains("market") || lower.Contains("city"))
            {
                return new AmbientProfile
                {
                    Category = "town",
                    StartHour = 7.5f,
                    EndHour = 18.5f,
                    Volume = 0.45f,
                    MinDistance = 8f,
                    MaxDistance = 55f,
                    PreferNight = false,
                    Keywords = new[] { "crowd", "city", "town", "market", "chatter", "village" }
                };
            }

            if (lower.Contains("nature") || lower.Contains("bird") || lower.Contains("grove") || lower.Contains("hill"))
            {
                return new AmbientProfile
                {
                    Category = "nature",
                    StartHour = 6.0f,
                    EndHour = 18.5f,
                    Volume = 0.40f,
                    MinDistance = 10f,
                    MaxDistance = 75f,
                    PreferNight = false,
                    Keywords = new[] { "cicada", "bird", "nature", "forest", "meadow", "windchime" }
                };
            }

            // Default: harbor / quay / docks
            return new AmbientProfile
            {
                Category = "harbor",
                StartHour = 6.5f,
                EndHour = 19.5f,
                Volume = 0.45f,
                MinDistance = 8f,
                MaxDistance = 65f,
                PreferNight = false,
                Keywords = new[] { "sea shore", "harbor", "harbour", "port", "dock", "seagull", "gull", "crowd", "city" }
            };
        }

        private static List<AmbientClipDonor> CollectAmbientClipDonors(Transform islandRoot)
        {
            var donors = new List<AmbientClipDonor>();
            var seen = new HashSet<AudioClip>();

            // Pass 1: clips already wired to vanilla AmbientSound components (active & loaded)
            TryAddAmbientSoundDonors(UnityEngine.Object.FindObjectsOfType<AmbientSound>(), islandRoot, donors, seen);
            TryAddAmbientSoundDonors(Resources.FindObjectsOfTypeAll<AmbientSound>(), islandRoot, donors, seen);

            // Pass 2: all loaded AudioClips in Resources (covers clips whose island scene is currently unloaded)
            try
            {
                foreach (AudioClip clip in Resources.FindObjectsOfTypeAll<AudioClip>())
                {
                    if (!clip || !seen.Add(clip)) continue;
                    string lower = (clip.name ?? string.Empty).ToLowerInvariant();
                    // Skip short one-shot UI/SFX clips when scanning global AudioClips
                    if (clip.length < 3f) continue;

                    donors.Add(new AmbientClipDonor
                    {
                        Clip = clip,
                        LowerName = lower,
                        FromAmbientSound = false,
                        IsNightDonor = lower.Contains("night") || lower.Contains("cricket") || lower.Contains("owl")
                    });
                }
            }
            catch
            {
                // Keep whatever donors Pass 1 collected
            }

            return donors;
        }

        private static void TryAddAmbientSoundDonors(
            AmbientSound[] sounds,
            Transform islandRoot,
            List<AmbientClipDonor> donors,
            HashSet<AudioClip> seen)
        {
            if (sounds == null) return;

            for (int i = 0; i < sounds.Length; i++)
            {
                AmbientSound amb = sounds[i];
                if (!amb || (islandRoot && amb.transform.IsChildOf(islandRoot))) continue;

                AudioSource src = amb.GetComponent<AudioSource>();
                if (!src || !src.clip || !seen.Add(src.clip)) continue;

                string lower = (src.clip.name ?? string.Empty).ToLowerInvariant();
                bool isNight = amb.startHour >= 17f || amb.startHour > amb.endHour ||
                               lower.Contains("night") || lower.Contains("cricket");

                donors.Add(new AmbientClipDonor
                {
                    Clip = src.clip,
                    LowerName = lower,
                    FromAmbientSound = true,
                    IsNightDonor = isNight
                });
            }
        }

        private static bool IsBlacklistedAmbientClip(string lowerName)
        {
            if (string.IsNullOrEmpty(lowerName)) return true;
            return lowerName.Contains("underwater") ||
                   lowerName.Contains("swim") ||
                   lowerName.Contains("water pour") ||
                   lowerName.Contains("water pump") ||
                   lowerName.Contains("water boil") ||
                   lowerName.Contains("water spill") ||
                   lowerName.Contains("sinking") ||
                   lowerName.Contains("bottom scrape") ||
                   lowerName.Contains("tunnel") ||
                   lowerName.Contains("spooky") ||
                   lowerName.Contains("disco") ||
                   lowerName.Contains("onsen") ||
                   lowerName.Contains("bath") ||
                   lowerName.Contains("footstep") ||
                   lowerName.Contains("rain") ||
                   lowerName.Contains("thunder") ||
                   lowerName.Contains("storm") ||
                   lowerName.Contains("oceanwave") ||
                   lowerName.Contains("ocean-waves") ||
                   lowerName.Contains("boat bow") ||
                   lowerName.Contains("music") ||
                   lowerName.Contains("theme") ||
                   lowerName.Contains("ukulele") ||
                   lowerName.Contains("cat-purr") ||
                   lowerName.Contains("lantern buzz") ||
                   lowerName.Contains("refrigerator") ||
                   lowerName.Contains("refridgerator");
        }

        private static bool TryBindOrQueueTownCrowdClip(AudioSource src)
        {
            if (!src) return false;
            if (cachedTownCrowdClip)
            {
                src.clip = cachedTownCrowdClip;
                return true;
            }

            string pluginDir = Path.GetDirectoryName(Plugin.Instance.Info.Location) ?? Paths.PluginPath;
            string audioPath = Path.Combine(Path.Combine(pluginDir, "audio"), "crowd_city_loop.ogg");
            if (!File.Exists(audioPath))
                return false;

            PendingTownSources.Add(src);
            if (!townCrowdLoadStarted && Plugin.Instance)
            {
                townCrowdLoadStarted = true;
                Plugin.Instance.StartCoroutine(LoadTownCrowdClipRoutine(audioPath));
            }
            return true;
        }

        private static IEnumerator LoadTownCrowdClipRoutine(string filePath)
        {
            string uri = new Uri(filePath).AbsoluteUri;
            using (UnityWebRequest req = UnityWebRequestMultimedia.GetAudioClip(uri, AudioType.OGGVORBIS))
            {
                yield return req.SendWebRequest();
                if (req.isNetworkError || req.isHttpError)
                {
                    Plugin.Log?.LogWarning($"[AtmosphereAndNpcBuilder] Failed to load '{filePath}': {req.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(req);
                if (!clip) yield break;

                clip.name = "crowd city 2 loop";
                cachedTownCrowdClip = clip;

                int bound = 0;
                for (int i = 0; i < PendingTownSources.Count; i++)
                {
                    AudioSource s = PendingTownSources[i];
                    if (s && !s.clip)
                    {
                        s.clip = clip;
                        bound++;
                    }
                }
                PendingTownSources.Clear();
                Plugin.Log?.LogInfo($"[AtmosphereAndNpcBuilder] Loaded bundled town crowd audio -> bound to {bound} emitter(s).");
            }
        }

        private static AudioClip SelectBestClip(List<AmbientClipDonor> donors, AmbientProfile profile)
        {
            return SelectBestClip(donors, profile.Keywords, profile.PreferNight);
        }

        internal static AudioClip FindClipFromLoadedResources(Transform islandRoot, string[] keywords, bool preferNight)
        {
            List<AmbientClipDonor> donors = CollectAmbientClipDonors(islandRoot);
            return SelectBestClip(donors, keywords, preferNight);
        }

        private static AudioClip SelectBestClip(List<AmbientClipDonor> donors, string[] keywords, bool preferNight)
        {
            if (donors == null || donors.Count == 0)
                return null;

            AudioClip bestClip = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < donors.Count; i++)
            {
                AmbientClipDonor d = donors[i];
                if (!d.Clip || IsBlacklistedAmbientClip(d.LowerName)) continue;

                // Require an explicit keyword match so we NEVER play a random unrelated SFX/underwater clip
                bool keywordMatched = false;
                int score = d.FromAmbientSound ? 30 : 0;

                if (keywords != null)
                {
                    for (int k = 0; k < keywords.Length; k++)
                    {
                        if (d.LowerName.Contains(keywords[k]))
                        {
                            score += 100 - k * 8;
                            keywordMatched = true;
                            break;
                        }
                    }
                }

                if (!keywordMatched)
                    continue;

                // Prefer matching day/night role
                if (d.IsNightDonor == preferNight)
                    score += 20;
                else
                    score -= 15;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestClip = d.Clip;
                }
            }

            return bestScore > 0 ? bestClip : null;
        }

        // =====================================================================
        // 2. Seagulls (marker_seagulls_*)
        // =====================================================================
        private int SetupSeagulls(PortContext ctx)
        {
            List<GameObject> markers = ctx.FindMarkersByPrefix("marker_seagulls_");
            if (markers.Count == 0)
                return 0;

            Seagulls donor = FindDonorSeagulls(ctx.Root.transform);
            if (!donor)
            {
                ctx.Log?.LogWarning(
                    $"[{Name}] [{ctx.Def.DisplayName}] No vanilla Seagulls donor found in loaded objects — skipping {markers.Count} seagull marker(s).");
                return 0;
            }

            int count = 0;
            for (int i = 0; i < markers.Count; i++)
            {
                GameObject marker = markers[i];
                if (!marker) continue;

                try
                {
                    ctx.HideMarkerVisuals(marker);

                    // Parent to ctx.Root (rotation = identity, scale = 1) so Seagulls.Update's
                    // world-Y translation matches localPosition.y == initialHeight accurately!
                    Vector3 localPos = ctx.Root.transform.InverseTransformPoint(marker.transform.position);
                    if (localPos.y < 8f)
                        localPos.y = 28f; // Safety floor if marker was accidentally left at ground/water level

                    GameObject clone = UnityEngine.Object.Instantiate(donor.gameObject, ctx.Root.transform, false);
                    clone.name = $"seagulls_{marker.name}";
                    clone.transform.localPosition = localPos;
                    // CRITICAL: Preserve donor's localRotation (vanilla flock is tilted ~270,240,0 so its local Z is world UP!).
                    // Overwriting with Quaternion.identity tips the entire orbital circle 90 deg vertically like a Ferris wheel!
                    clone.transform.localRotation = donor.transform.localRotation;
                    clone.transform.localScale = donor.transform.localScale;

                    Seagulls gulls = clone.GetComponent<Seagulls>();
                    if (gulls)
                    {
                        // Awake() may have captured donor's old Y during Instantiate; override initialHeight & topHeight explicitly.
                        float targetHeight = clone.transform.localPosition.y;
                        SeagullsInitialHeightField?.SetValue(gulls, targetHeight);
                        SeagullsTopHeightField?.SetValue(gulls, targetHeight + 600f);
                        SeagullsTargetStateField?.SetValue(gulls, true);
                    }

                    ParticleSystem ps = clone.GetComponent<ParticleSystem>();
                    if (ps)
                    {
                        var main = ps.main;
                        if (main.simulationSpace == ParticleSystemSimulationSpace.Custom)
                            main.simulationSpace = ParticleSystemSimulationSpace.Local;
                        main.prewarm = true;
                        // Stand the flock upright (rotating emitter shape & orbital velocity into the upright frame)
                        // and steer each bird mesh to face forward along its flight direction instead of tail-inward!
                        UprightGullFlock(clone.transform, ps);
                        clone.AddComponent<TartessianGullHeading>();
                        var emission = ps.emission;
                        emission.enabled = true;
                        if (!ps.isPlaying) ps.Play();
                    }

                    AudioSource audio = clone.GetComponent<AudioSource>();
                    if (audio)
                    {
                        audio.enabled = true;
                        if (audio.clip && !audio.isPlaying) audio.Play();
                    }

                    clone.SetActive(true);
                    count++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to spawn seagulls at '{marker.name}': {ex.Message}");
                }
            }

            return count;
        }

        private static void UprightGullFlock(Transform g, ParticleSystem ps)
        {
            Quaternion old = g.localRotation;
            g.localRotation = Quaternion.identity;

            var shape = ps.shape;
            shape.rotation = (old * Quaternion.Euler(shape.rotation)).eulerAngles;
            shape.position = old * shape.position;

            var vol = ps.velocityOverLifetime;
            if (!vol.enabled) return;

            Vector3 orb = old * new Vector3(vol.orbitalX.constant, vol.orbitalY.constant, vol.orbitalZ.constant);
            vol.orbitalX = orb.x;
            vol.orbitalY = orb.y;
            vol.orbitalZ = orb.z;

            Vector3 off = old * new Vector3(vol.orbitalOffsetX.constant, vol.orbitalOffsetY.constant, vol.orbitalOffsetZ.constant);
            vol.orbitalOffsetX = off.x;
            vol.orbitalOffsetY = off.y;
            vol.orbitalOffsetZ = off.z;

            if (vol.x.mode == ParticleSystemCurveMode.Constant &&
                vol.y.mode == ParticleSystemCurveMode.Constant &&
                vol.z.mode == ParticleSystemCurveMode.Constant)
            {
                Vector3 lin = old * new Vector3(vol.x.constant, vol.y.constant, vol.z.constant);
                vol.x = lin.x;
                vol.y = lin.y;
                vol.z = lin.z;
            }
        }

        private static Seagulls FindDonorSeagulls(Transform islandRoot)
        {
            // Pass 1: active scene instances
            foreach (Seagulls s in UnityEngine.Object.FindObjectsOfType<Seagulls>())
            {
                if (!s || (islandRoot && s.transform.IsChildOf(islandRoot))) continue;
                if (s.GetComponent<ParticleSystem>())
                    return s;
            }

            // Pass 2: inactive/loaded instances in Resources
            foreach (Seagulls s in Resources.FindObjectsOfTypeAll<Seagulls>())
            {
                if (!s || (islandRoot && s.transform.IsChildOf(islandRoot))) continue;
                if (s.GetComponent<ParticleSystem>())
                    return s;
            }

            return null;
        }

        // =====================================================================
        // 3. Static / Breathing / Head-Tracking NPCs (marker_npc_*)
        // =====================================================================
        private int SetupStaticNpcs(PortContext ctx)
        {
            List<GameObject> markers = ctx.FindMarkersByPrefix("marker_npc_");
            if (markers.Count == 0)
                return 0;

            List<GameObject> npcDonors = CollectVanillaNpcDonors(ctx.Root.transform);
            int configured = 0;

            for (int i = 0; i < markers.Count; i++)
            {
                GameObject marker = markers[i];
                if (!marker) continue;

                try
                {
                    ctx.HideMarkerVisuals(marker);

                    // Vanilla NPCAnimations.Start() looks up parent.GetComponent<NPCPlayerCol>()
                    NPCPlayerCol playerCol = marker.GetComponent<NPCPlayerCol>();
                    if (!playerCol) playerCol = marker.AddComponent<NPCPlayerCol>();

                    GameObject rigHost = null;
                    bool hasAuthoredMesh = HasChildRenderer(marker);

                    if (hasAuthoredMesh)
                    {
                        rigHost = ResolveAuthoredNpcChild(marker);
                    }
                    else
                    {
                        rigHost = TryCloneVanillaNpcVisual(marker, npcDonors, i);
                        if (!rigHost)
                        {
                            ctx.Log?.LogWarning(
                                $"[{Name}] [{ctx.Def.DisplayName}] No vanilla NPC donor found for empty marker '{marker.name}' — attaching NPCPlayerCol/NPCAnimations shell.");
                            rigHost = new GameObject("npc_rig");
                            rigHost.transform.SetParent(marker.transform, false);
                            rigHost.transform.localPosition = Vector3.zero;
                            rigHost.transform.localRotation = Quaternion.identity;
                            rigHost.transform.localScale = Vector3.one;
                        }
                    }

                    ConfigureNpcAnimations(rigHost, i);
                    configured++;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure NPC '{marker.name}': {ex.Message}");
                }
            }

            return configured;
        }

        /// <summary>
        /// Collects vanilla NPC visual donors strictly via <see cref="UnityEngine.Object.FindObjectsOfType{T}"/>
        /// and <see cref="Resources.FindObjectsOfTypeAll{T}"/> (no hardcoded island paths or names).
        /// </summary>
        private static List<GameObject> CollectVanillaNpcDonors(Transform islandRoot)
        {
            var donors = new List<GameObject>();
            var seen = new HashSet<GameObject>();

            // Priority 1: NPCAnimations characters (already rigged with breatheParts & head)
            AddNpcDonorsFromComponent(UnityEngine.Object.FindObjectsOfType<NPCAnimations>(), islandRoot, donors, seen);
            AddNpcDonorsFromComponent(Resources.FindObjectsOfTypeAll<NPCAnimations>(), islandRoot, donors, seen);

            // Priority 2: fallback to ShipyardDocuments.keeper / Shopkeeper / PortDude visuals if no NPCAnimations loaded yet
            if (donors.Count == 0)
            {
                foreach (ShipyardDocuments docs in UnityEngine.Object.FindObjectsOfType<ShipyardDocuments>())
                {
                    if (!docs || !docs.keeper || (islandRoot && docs.keeper.transform.IsChildOf(islandRoot))) continue;
                    if (docs.keeper.GetComponentInChildren<Renderer>(true) && seen.Add(docs.keeper))
                        donors.Add(docs.keeper);
                }

                AddNpcDonorsFromComponent(UnityEngine.Object.FindObjectsOfType<Shopkeeper>(), islandRoot, donors, seen);
                AddNpcDonorsFromComponent(UnityEngine.Object.FindObjectsOfType<PortDude>(), islandRoot, donors, seen);
            }

            return donors;
        }

        private static void AddNpcDonorsFromComponent<T>(
            T[] components,
            Transform islandRoot,
            List<GameObject> donors,
            HashSet<GameObject> seen) where T : Component
        {
            if (components == null) return;

            for (int i = 0; i < components.Length; i++)
            {
                T comp = components[i];
                if (!comp || !comp.gameObject) continue;
                if (islandRoot && comp.transform.IsChildOf(islandRoot)) continue;
                if (comp.GetComponentInChildren<Renderer>(true) == null) continue;
                if (seen.Add(comp.gameObject))
                    donors.Add(comp.gameObject);
            }
        }

        /// <summary>
        /// Clones a base vanilla NPC character into <paramref name="marker"/> when the marker has no custom mesh,
        /// stripping interactive/shop/port scripts and solid colliders while preserving safe visual hierarchy.
        /// </summary>
        public static GameObject TryCloneVanillaNpcVisual(GameObject marker, List<GameObject> donors, int seedIndex)
        {
            if (!marker || donors == null || donors.Count == 0)
                return null;

            string lowerMarker = (marker.name ?? string.Empty).ToLowerInvariant();
            bool wantSit = lowerMarker.Contains("sit");

            GameObject chosen = null;
            if (wantSit)
            {
                for (int i = 0; i < donors.Count; i++)
                {
                    if (donors[i] && donors[i].name.IndexOf("sit", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        chosen = donors[i];
                        break;
                    }
                }
            }

            if (!chosen)
                chosen = donors[Math.Abs(seedIndex) % donors.Count];

            if (!chosen)
                return null;

            GameObject clone = UnityEngine.Object.Instantiate(chosen, marker.transform, false);
            clone.name = "npc_visual";
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            // Strip any scene-bound / interactive scripts so cloned NPCs act strictly as static townsfolk
            foreach (MonoBehaviour mb in clone.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (!mb) continue;
                if (mb is NPCAnimations) continue;
                UnityEngine.Object.Destroy(mb);
            }

            // Strip donor colliders & rigidbodies; ConfigureNpcAnimations adds a clean trigger sphere on IgnoreRaycast
            foreach (Collider col in clone.GetComponentsInChildren<Collider>(true))
            {
                if (col) UnityEngine.Object.Destroy(col);
            }

            foreach (Rigidbody rb in clone.GetComponentsInChildren<Rigidbody>(true))
            {
                if (rb) UnityEngine.Object.Destroy(rb);
            }

            clone.SetActive(true);
            return clone;
        }

        /// <summary>
        /// Public helper usable by <see cref="ShopBuilder"/>, <see cref="EconomyBuilder"/>, <see cref="TavernBuilder"/>,
        /// and <see cref="ShipyardBuilder"/>: if <paramref name="hostMarker"/> contains an authored 3D character rig
        /// (from <c>PortMarkersPaletteWindow</c>), attaches <see cref="NPCPlayerCol"/> + procedural <see cref="NPCAnimations"/>
        /// (chest/neck breathing and player head-tracking) with zero risk of NREs.
        /// </summary>
        public static bool AttachAnimationsToMarkerIfAuthored(GameObject hostMarker, int seedIndex = 0)
        {
            if (!hostMarker || !HasChildRenderer(hostMarker))
                return false;

            try
            {
                NPCPlayerCol playerCol = hostMarker.GetComponent<NPCPlayerCol>();
                if (!playerCol) playerCol = hostMarker.AddComponent<NPCPlayerCol>();

                GameObject rigHost = ResolveAuthoredNpcChild(hostMarker);
                if (!rigHost)
                    return false;

                // Strip any accidental solid colliders on character parts so players never snag on NPC meshes
                foreach (Collider col in rigHost.GetComponentsInChildren<Collider>(true))
                {
                    if (col && col.gameObject != rigHost)
                        UnityEngine.Object.Destroy(col);
                }

                ConfigureNpcAnimations(rigHost, seedIndex);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[AtmosphereAndNpcBuilder] Could not attach NPCAnimations to '{hostMarker.name}': {ex.Message}");
                return false;
            }
        }

        private static GameObject ResolveAuthoredNpcChild(GameObject marker)
        {
            // Prefer an existing direct child that holds the character rig so NPCPlayerCol stays on parent `marker`
            for (int i = 0; i < marker.transform.childCount; i++)
            {
                Transform child = marker.transform.GetChild(i);
                if (child && child.GetComponentInChildren<Renderer>(true) != null)
                    return child.gameObject;
            }

            var wrapper = new GameObject("npc_rig");
            wrapper.transform.SetParent(marker.transform, false);
            return wrapper;
        }

        private static void ConfigureNpcAnimations(GameObject rigHost, int seedIndex)
        {
            if (!rigHost) return;

            // Ensure NPCAnimations sits on a direct child of the marker carrying NPCPlayerCol
            rigHost.layer = IgnoreRaycastLayer;

            // Trigger sphere for NPCAnimations.OnTriggerEnter/Exit ("Player") on IgnoreRaycast layer
            SphereCollider trigger = rigHost.GetComponent<SphereCollider>();
            if (!trigger) trigger = rigHost.AddComponent<SphereCollider>();
            trigger.isTrigger = true;
            trigger.center = new Vector3(0f, 1.2f, 0f);
            trigger.radius = 5.5f;

            NPCAnimations anim = rigHost.GetComponent<NPCAnimations>();
            if (!anim) anim = rigHost.AddComponent<NPCAnimations>();

            // Auto-detect head if missing
            if (!anim.head)
                anim.head = FindTransformByKeyword(rigHost.transform, new[] { "head", "skull", "neck" });

            // Sanitize breatheParts and breatheAngles so Start()/Update() never NRE or index-out-of-range
            var validBreathe = new List<Transform>();
            var validAngles = new List<float>();

            if (anim.breatheParts != null)
            {
                for (int i = 0; i < anim.breatheParts.Length; i++)
                {
                    if (!anim.breatheParts[i]) continue;
                    validBreathe.Add(anim.breatheParts[i]);
                    float ang = (anim.breatheAngles != null && i < anim.breatheAngles.Length)
                        ? anim.breatheAngles[i]
                        : -5.0f;
                    validAngles.Add(ang);
                }
            }

            if (validBreathe.Count == 0)
            {
                // Match vanilla Fort Aestrin / Gold Rock Modular NPC setup: Spine_02 + Neck at -5..-6 deg
                Transform spine2 = FindTransformByExactOrKeyword(rigHost.transform, "Spine_02", new[] { "spine_02", "chest", "spine", "torso" });
                if (spine2)
                {
                    validBreathe.Add(spine2);
                    validAngles.Add(-5.5f);
                }

                Transform neck = FindTransformByExactOrKeyword(rigHost.transform, "Neck", new[] { "neck" });
                if (neck && neck != spine2)
                {
                    validBreathe.Add(neck);
                    validAngles.Add(-4.5f);
                }
            }

            anim.breatheParts = validBreathe.ToArray();
            anim.breatheAngles = validAngles.ToArray();

            // Sanitize lockParts (must never be null)
            var validLock = new List<Transform>();
            if (anim.lockParts != null)
            {
                for (int i = 0; i < anim.lockParts.Length; i++)
                {
                    if (anim.lockParts[i])
                        validLock.Add(anim.lockParts[i]);
                }
            }
            anim.lockParts = validLock.ToArray();

            // Guard against breatheDuration == 0 (division by zero -> NaN rotation in QuadraticInOut!)
            if (anim.breatheDuration < 1.2f)
                anim.breatheDuration = 2.4f + (seedIndex % 5) * 0.22f;

            if (anim.headLookAngle < 15f)
                anim.headLookAngle = 45f;
        }

        private static Transform FindTransformByExactOrKeyword(Transform root, string exactName, string[] keywords)
        {
            if (!root) return null;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            if (!string.IsNullOrEmpty(exactName))
            {
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if (t && t != root && string.Equals(t.name, exactName, StringComparison.OrdinalIgnoreCase))
                        return t;
                }
            }
            return FindTransformByKeyword(root, keywords);
        }

        private static Transform FindTransformByKeyword(Transform root, string[] keywords)
        {
            if (!root || keywords == null) return null;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int k = 0; k < keywords.Length; k++)
            {
                string kw = keywords[k];
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if (!t || t == root || string.IsNullOrEmpty(t.name)) continue;
                    if (t.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                        return t;
                }
            }
            return null;
        }

        private static bool HasChildRenderer(GameObject marker)
        {
            foreach (Renderer r in marker.GetComponentsInChildren<Renderer>(true))
            {
                if (r && r.gameObject != marker)
                    return true;
            }
            return false;
        }

        // =====================================================================
        // 4. Windmill Blades (windmill_blades / marker_windmill_blades*)
        // =====================================================================
        private int SetupWindmills(PortContext ctx)
        {
            Transform[] all = ctx.Root.GetComponentsInChildren<Transform>(true);
            var candidates = new List<Transform>();

            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (!t || t == ctx.Root.transform || string.IsNullOrEmpty(t.name)) continue;
                if (t.name.IndexOf("windmill_blades", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    t.name.IndexOf("windmill_sails", StringComparison.OrdinalIgnoreCase) >= 0)
                    candidates.Add(t);
            }

            if (candidates.Count == 0)
                return 0;

            // If a marker_windmill_blades* wraps a child named windmill_blades, spin only the inner blades
            // (or vice versa) so we never attach two rotators on the same hierarchy branch.
            var targets = new List<Transform>();
            for (int i = 0; i < candidates.Count; i++)
            {
                Transform c = candidates[i];
                bool hasChildCandidate = false;
                for (int j = 0; j < candidates.Count; j++)
                {
                    if (i != j && candidates[j].IsChildOf(c))
                    {
                        hasChildCandidate = true;
                        break;
                    }
                }

                if (!hasChildCandidate)
                    targets.Add(c);
            }

            int attached = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                Transform bladeTransform = targets[i];
                if (!bladeTransform) continue;

                // Hide debug gizmo if this itself is a marker_windmill_blades* wrapper
                if (bladeTransform.name.StartsWith("marker_", StringComparison.OrdinalIgnoreCase))
                    ctx.HideMarkerVisuals(bladeTransform.gameObject);

                WindmillRotator rotator = bladeTransform.GetComponent<WindmillRotator>();
                if (!rotator) rotator = bladeTransform.gameObject.AddComponent<WindmillRotator>();

                rotator.rotationAxis = DetectWindmillShaftAxis(bladeTransform);
                // Distinct per-windmill phase & subtle speed variance so Puerto Monteblanco's two windmills never spin in sync
                rotator.phaseOffset = (i + 1) * 1.91f + UnityEngine.Random.Range(0f, 1.4f);
                rotator.speedVariance = 0.93f + (i % 3) * 0.065f;
                attached++;
            }

            return attached;
        }

        private static Vector3 DetectWindmillShaftAxis(Transform blades)
        {
            MeshFilter mf = blades.GetComponent<MeshFilter>();
            if (!mf || !mf.sharedMesh)
                return Vector3.forward;

            Vector3 size = mf.sharedMesh.bounds.size;
            float maxAxis = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            if (maxAxis <= 0.001f)
                return Vector3.forward;

            // Blades form a wide flat cross/disc; the hub/shaft axis is clearly the thinnest dimension.
            if (size.z < maxAxis * 0.4f && size.z <= size.x && size.z <= size.y)
                return Vector3.forward;
            if (size.y < maxAxis * 0.4f && size.y <= size.x && size.y <= size.z)
                return Vector3.up;
            if (size.x < maxAxis * 0.4f && size.x <= size.y && size.x <= size.z)
                return Vector3.right;

            return Vector3.forward;
        }
    }

    /// <summary>
    /// Steers each circling seagull particle mesh to face forward along its actual flight direction
    /// (fixing vanilla/cloned gulls flying sideways or tails-inward around the orbit).
    /// </summary>
    public sealed class TartessianGullHeading : MonoBehaviour
    {
        private ParticleSystem ps;
        private ParticleSystemRenderer rend;
        private ParticleSystem.Particle[] buf;
        private readonly Dictionary<uint, Vector3> lastPos = new Dictionary<uint, Vector3>();
        private readonly Dictionary<uint, Vector3> lastDir = new Dictionary<uint, Vector3>();
        private bool steer;
        private float tilt;

        private void Start()
        {
            ps = GetComponent<ParticleSystem>();
            rend = GetComponent<ParticleSystemRenderer>();
            if (!ps || !rend) return;

            steer = rend.renderMode == ParticleSystemRenderMode.Mesh;
            if (!steer) return;

            var main = ps.main;
            float sx = main.startRotationX.mode == ParticleSystemCurveMode.TwoConstants
                ? (main.startRotationX.constantMin + main.startRotationX.constantMax) * 0.5f
                : main.startRotationX.constant;
            float vanillaX = sx * Mathf.Rad2Deg;
            Vector3 mb = rend.mesh ? rend.mesh.bounds.size : Vector3.one;

            if (Mathf.Abs(Mathf.Abs(vanillaX) - 90f) < 30f)
                tilt = Mathf.Sign(vanillaX) * 90f;
            else if (mb.z < mb.x && mb.z < mb.y)
                tilt = -90f;
            else
                tilt = 0f;

            rend.alignment = ParticleSystemRenderSpace.Local;
            main.startRotation3D = true;
            var rol = ps.rotationOverLifetime;
            rol.enabled = false;
            var rbs = ps.rotationBySpeed;
            rbs.enabled = false;
        }

        private void LateUpdate()
        {
            if (!steer || !ps || !rend || !rend.isVisible) return;
            int n = ps.particleCount;
            if (n == 0) return;

            if (buf == null || buf.Length < ps.main.maxParticles)
                buf = new ParticleSystem.Particle[ps.main.maxParticles];

            n = ps.GetParticles(buf);
            for (int i = 0; i < n; i++)
            {
                uint id = buf[i].randomSeed;
                Vector3 p = buf[i].position;
                if (lastPos.TryGetValue(id, out Vector3 prev))
                {
                    Vector3 d = transform.TransformDirection(p - prev);
                    d.y = 0f;
                    if (d.sqrMagnitude > 1e-8f)
                    {
                        d.Normalize();
                        Vector3 dir = lastDir.TryGetValue(id, out Vector3 prevDir)
                            ? Vector3.Slerp(prevDir, d, 0.2f)
                            : d;
                        lastDir[id] = dir;
                        float yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                        buf[i].rotation3D = new Vector3(tilt, yaw, 0f);
                    }
                }
                lastPos[id] = p;
            }
            ps.SetParticles(buf, n);

            if (lastPos.Count > 4 * n)
            {
                lastPos.Clear();
                lastDir.Clear();
            }
        }
    }

    /// <summary>
    /// Fixed ambient audio controller supporting both daytime (<c>startHour &lt; endHour</c>)
    /// and overnight wrap-around (<c>startHour &gt; endHour</c>) schedules cleanly, working around
    /// the unreachable <c>else if</c> bug in vanilla <see cref="AmbientSound"/>.
    /// </summary>
    public sealed class TartessianAmbientSound : MonoBehaviour
    {
        public float startHour = 6.5f;
        public float endHour = 19.5f;
        public float targetVolume = 0.45f;

        private AudioSource source;
        private float jitteredStart;
        private float jitteredEnd;
        private bool configured;
        private Transform deferredIslandRoot;
        private string[] deferredKeywords;
        private bool deferredPreferNight;
        private float nextClipRetryTime;

        public void SetDeferredClipSearch(Transform islandRoot, string[] keywords, bool preferNight)
        {
            deferredIslandRoot = islandRoot;
            deferredKeywords = keywords;
            deferredPreferNight = preferNight;
            nextClipRetryTime = Time.time + 3f;
        }

        public void Configure(AudioSource audioSource, float start, float end, float volume, float seed)
        {
            source = audioSource;
            startHour = start;
            endHour = end;
            targetVolume = Mathf.Clamp01(volume);

            // Slight deterministic per-emitter variation so adjacent ambient zones fade naturally
            float jitterA = Mathf.Sin(seed * 3.1f) * 0.25f;
            float jitterB = Mathf.Cos(seed * 2.3f) * 0.15f;
            jitteredStart = WrapHour(startHour + jitterA);
            jitteredEnd = WrapHour(endHour + jitterB);
            configured = true;

            if (source)
            {
                bool activeNow = IsWithinPlayHours();
                source.volume = activeNow ? targetVolume : 0f;
                source.enabled = activeNow;
                if (activeNow && source.clip && !source.isPlaying)
                    source.Play();
            }
        }

        private void Awake()
        {
            if (!source) source = GetComponent<AudioSource>();
            if (!configured)
            {
                jitteredStart = WrapHour(startHour);
                jitteredEnd = WrapHour(endHour);
            }
        }

        private void Update()
        {
            if (!source || !Sun.sun)
                return;

            if (!source.clip)
            {
                if (deferredKeywords != null && Time.time >= nextClipRetryTime)
                {
                    nextClipRetryTime = Time.time + 5f;
                    AudioClip found = AtmosphereAndNpcBuilder.FindClipFromLoadedResources(
                        deferredIslandRoot, deferredKeywords, deferredPreferNight);
                    if (found)
                    {
                        source.clip = found;
                        deferredKeywords = null;
                        Plugin.Log?.LogInfo($"[TartessianAmbientSound] Late-bound ambient '{name}' -> clip '{found.name}'.");
                    }
                }
                return;
            }

            bool withinHours = IsWithinPlayHours();
            float fadeStep = Time.deltaTime * Mathf.Max(targetVolume, 0.1f) * 0.15f;

            if (withinHours)
            {
                if (!source.enabled) source.enabled = true;
                if (!source.isPlaying) source.Play();

                if (source.volume < targetVolume)
                    source.volume = Mathf.Min(targetVolume, source.volume + fadeStep);
            }
            else
            {
                if (source.volume > 0f)
                {
                    source.volume = Mathf.Max(0f, source.volume - fadeStep);
                }
                else if (source.isPlaying || source.enabled)
                {
                    source.Stop();
                    source.enabled = false;
                }
            }
        }

        private bool IsWithinPlayHours()
        {
            if (!Sun.sun) return false;
            float t = WrapHour(Sun.sun.localTime);

            if (Mathf.Approximately(jitteredStart, jitteredEnd))
                return true;

            if (jitteredStart < jitteredEnd)
                return t >= jitteredStart && t < jitteredEnd;

            // Overnight wrap-around (e.g. 19:30 -> 06:00)
            return t >= jitteredStart || t < jitteredEnd;
        }

        private static float WrapHour(float h)
        {
            h %= 24f;
            if (h < 0f) h += 24f;
            return h;
        }
    }

    /// <summary>
    /// Smoothly rotates windmill blades according to live Sailwind wind speed (<see cref="Wind.currentWind"/>),
    /// with per-windmill phase offset and slight speed variance so twin windmills never rotate synchronously.
    /// </summary>
    public sealed class WindmillRotator : MonoBehaviour
    {
        public Vector3 rotationAxis = Vector3.forward;
        public float degreesPerWindUnit = 5.5f;
        public float minSpeedDegPerSec = 8f;
        public float maxSpeedDegPerSec = 110f;
        public float phaseOffset;
        public float speedVariance = 1f;

        private float currentSpeed;

        private void Start()
        {
            // Desynchronize starting blade angle immediately on spawn
            float initialAngle = (phaseOffset * 57.29578f) % 360f;
            transform.Rotate(rotationAxis, initialAngle, Space.Self);
            currentSpeed = minSpeedDegPerSec;
        }

        private void Update()
        {
            float windMag = Wind.currentWind.magnitude;
            float phaseWave = 1f + 0.06f * Mathf.Sin(Time.time * 0.42f + phaseOffset);
            float targetSpeed = Mathf.Clamp(windMag * degreesPerWindUnit, minSpeedDegPerSec, maxSpeedDegPerSec)
                                * speedVariance * phaseWave;

            // Gentle rotational inertia so sudden wind gusts accelerate blades smoothly
            currentSpeed = Mathf.Lerp(currentSpeed, targetSpeed, Time.deltaTime * 1.4f);
            transform.Rotate(rotationAxis, currentSpeed * Time.deltaTime, Space.Self);
        }
    }

    /// <summary>
    /// Lightweight per-island distance culler for all NPC rigs (<see cref="NPCAnimations"/> + <see cref="SkinnedMeshRenderer"/>).
    /// Runs twice per second with zero allocations:
    /// <list type="bullet">
    ///   <item>&lt; 50 m: full animation and rendering</item>
    ///   <item>50..95 m: visible static pose (NPCAnimations paused, zero bone updates)</item>
    ///   <item>&gt; 95 m: SkinnedMeshRenderers disabled (zero CPU skinning and zero draw calls)</item>
    /// </list>
    /// Respects <c>activeInHierarchy</c> so it never interferes with <see cref="Shopkeeper"/> night hiding.
    /// </summary>
    public sealed class NpcDistanceCuller : MonoBehaviour
    {
        private struct NpcRigEntry
        {
            public Transform Root;
            public NPCAnimations Anim;
            public Renderer[] Renderers;
            public byte LastTier; // 0 = unset, 1 = near, 2 = mid, 3 = far
        }

        private const float AnimCutoffSqr = 40f * 40f;
        private const float RenderCutoffSqr = 85f * 85f;

        private NpcRigEntry[] entries = Array.Empty<NpcRigEntry>();
        private float nextCheckTime;

        public int RefreshTargets(Transform islandRoot)
        {
            if (!islandRoot)
            {
                entries = Array.Empty<NpcRigEntry>();
                return 0;
            }

            NPCAnimations[] anims = islandRoot.GetComponentsInChildren<NPCAnimations>(true);
            var list = new List<NpcRigEntry>(anims.Length);
            for (int i = 0; i < anims.Length; i++)
            {
                NPCAnimations a = anims[i];
                if (!a) continue;

                // Collect ALL Renderers on the NPC rig (both SkinnedMeshRenderer body parts AND
                // static MeshRenderer gear like Spanish Guard armor/helmets/halberds!)
                Renderer[] renderers = a.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    Renderer rend = renderers[r];
                    if (!rend) continue;
                    if (rend is SkinnedMeshRenderer smr)
                        smr.updateWhenOffscreen = false;
                }

                list.Add(new NpcRigEntry
                {
                    Root = a.transform,
                    Anim = a,
                    Renderers = renderers,
                    LastTier = 0
                });
            }

            entries = list.ToArray();
            nextCheckTime = 0f;
            return entries.Length;
        }

        private void Update()
        {
            if (entries.Length == 0 || Time.time < nextCheckTime)
                return;
            nextCheckTime = Time.time + 0.5f;

            Camera cam = Camera.main;
            if (!cam) return;
            Vector3 camPos = cam.transform.position;

            for (int i = 0; i < entries.Length; i++)
            {
                NpcRigEntry e = entries[i];
                if (!e.Root || !e.Root.gameObject.activeInHierarchy)
                    continue;

                float d2 = (e.Root.position - camPos).sqrMagnitude;
                byte tier = d2 <= AnimCutoffSqr ? (byte)1 : (d2 <= RenderCutoffSqr ? (byte)2 : (byte)3);
                if (tier == e.LastTier)
                    continue;

                bool animOn = tier == 1;
                bool renderOn = tier <= 2;
                UnityEngine.Rendering.ShadowCastingMode shadowMode =
                    tier == 1 ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off;

                if (e.Anim && e.Anim.enabled != animOn)
                    e.Anim.enabled = animOn;

                if (e.Renderers != null)
                {
                    for (int s = 0; s < e.Renderers.Length; s++)
                    {
                        Renderer rend = e.Renderers[s];
                        if (!rend) continue;
                        if (rend.enabled != renderOn)
                            rend.enabled = renderOn;
                        if (renderOn && rend.shadowCastingMode != shadowMode)
                            rend.shadowCastingMode = shadowMode;
                    }
                }

                e.LastTier = tier;
                entries[i] = e;
            }
        }
    }

    /// <summary>
    /// Rings a church bell 12 times at 12:00 (noon) and 18:00 (vespers) local time (<see cref="Sun.sun"/>).
    /// Distance-culled beyond 350 m and skips triggers when local time jumps by more than 1 hour (e.g. sleeping).
    /// </summary>
    public sealed class TartessianChurchBellController : MonoBehaviour
    {
        private const int StrikeCount = 12;
        private const float StrikeIntervalSeconds = 2.35f;
        private const float AudibleDistSqr = 350f * 350f;

        private AudioSource audioSrc;
        private AudioClip bellClip;
        private float lastHour = -1f;
        private float nextCheckTime;
        private bool isRinging;

        public void Init(AudioSource source, AudioClip clip)
        {
            audioSrc = source;
            bellClip = clip;
        }

        private void Update()
        {
            if (!audioSrc || !bellClip || !Sun.sun)
                return;

            if (Time.time < nextCheckTime)
                return;
            nextCheckTime = Time.time + 0.5f;

            float h = Sun.sun.localTime % 24f;
            if (h < 0f) h += 24f;

            if (lastHour < 0f)
            {
                lastHour = h;
                return;
            }

            float delta = h - lastHour;
            // Only trigger on normal forward progression (< 1 game-hour step), never after sleep/time-skip
            if (!isRinging && delta > 0f && delta < 1.0f)
            {
                bool crossedNoon = lastHour < 12f && h >= 12f;
                bool crossedSixPm = lastHour < 18f && h >= 18f;
                if (crossedNoon || crossedSixPm)
                {
                    Camera cam = Camera.main;
                    if (cam && (transform.position - cam.transform.position).sqrMagnitude <= AudibleDistSqr)
                        StartCoroutine(RingTwelveStrikes());
                }
            }

            lastHour = h;
        }

        private IEnumerator RingTwelveStrikes()
        {
            isRinging = true;
            for (int i = 0; i < StrikeCount; i++)
            {
                if (!audioSrc || !bellClip) break;
                audioSrc.PlayOneShot(bellClip, 1f);
                if (i < StrikeCount - 1)
                    yield return new WaitForSeconds(StrikeIntervalSeconds);
            }
            isRinging = false;
        }
    }
}

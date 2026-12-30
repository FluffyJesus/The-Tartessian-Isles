using System;
using System.Collections.Generic;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Attaches Sailwind dock mooring bollards (<see cref="GPButtonDockMooring"/> + kinematic <see cref="Rigidbody"/>
    /// + <see cref="SpringJoint"/> + interactive <see cref="Collider"/>) to every <c>marker_mooring_*</c> marker.
    /// Also optionally wires <see cref="RecoveryPort"/> when <c>marker_recovery_boat_pos</c> is present.
    /// </summary>
    public sealed class MooringBuilder : IPortSystemBuilder
    {
        public string Name => "MooringBuilder";
        public int Order => 60;

        // Layer 0 (Default) is included in GoPointer.DoRaycast() mask (-604165); Layer 2 (Ignore Raycast) is excluded.
        private const int DefaultLayer = 0;
        private const float DefaultMooringRadius = 0.42f;
        private const float VanillaSpringMaxDistance = 1.5f;

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            List<GameObject> mooringMarkers = ctx.FindMarkersByPrefix("marker_mooring_");
            if (mooringMarkers.Count == 0)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] No 'marker_mooring_*' markers found — skipping dock mooring setup.");
                return;
            }

            // Vanilla dock bollards have NO floating lookText tooltip (only hover Outline highlight!)
            var builtMoorings = new List<GPButtonDockMooring>(mooringMarkers.Count);

            for (int i = 0; i < mooringMarkers.Count; i++)
            {
                GameObject marker = mooringMarkers[i];
                if (!marker) continue;

                try
                {
                    GPButtonDockMooring mooring = ConfigureMooringBollard(ctx, marker);
                    if (mooring)
                        builtMoorings.Add(mooring);
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Failed to configure mooring '{marker.name}': {ex.Message}");
                }
            }

            RegisterMooringsGlobally(ctx, builtMoorings);

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Configured {builtMoorings.Count}/{mooringMarkers.Count} dock mooring bollard(s) on Layer {DefaultLayer} (Default).");

            TrySetupRecoveryPort(ctx, builtMoorings);
        }

        /// <summary>
        /// Appends this island's bollards to Sailwind's global <see cref="Moorings.instance"/>.<c>moorings[]</c>
        /// in a strictly deterministic order and assigns each bollard its unique <see cref="GPButtonDockMooring.mooringIndex"/>.
        /// Without this, <c>mooringIndex</c> stays 0 and loading a save teleports moored ropes to the nearest vanilla island!
        /// </summary>
        private void RegisterMooringsGlobally(PortContext ctx, List<GPButtonDockMooring> builtMoorings)
        {
            if (builtMoorings == null || builtMoorings.Count == 0)
                return;

            Moorings mgr = Moorings.instance ? Moorings.instance : UnityEngine.Object.FindObjectOfType<Moorings>();
            if (!mgr)
            {
                ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Moorings.instance not found — cannot assign global mooringIndex!");
                return;
            }

            // Deterministic ordering by island-local coordinates (mm precision) + object name so mooringIndex is stable across sessions
            Transform rootTf = ctx.Root.transform;
            var ordered = new List<GPButtonDockMooring>(builtMoorings);
            ordered.Sort((a, b) =>
            {
                Vector3 pa = rootTf.InverseTransformPoint(a.transform.position);
                Vector3 pb = rootTf.InverseTransformPoint(b.transform.position);
                int c = Mathf.RoundToInt(pa.x * 100f).CompareTo(Mathf.RoundToInt(pb.x * 100f));
                if (c != 0) return c;
                c = Mathf.RoundToInt(pa.z * 100f).CompareTo(Mathf.RoundToInt(pb.z * 100f));
                if (c != 0) return c;
                c = Mathf.RoundToInt(pa.y * 100f).CompareTo(Mathf.RoundToInt(pb.y * 100f));
                if (c != 0) return c;
                return string.CompareOrdinal(a.gameObject.name, b.gameObject.name);
            });

            GPButtonDockMooring[] existing = mgr.moorings ?? Array.Empty<GPButtonDockMooring>();
            var existingSet = new HashSet<GPButtonDockMooring>(existing);
            var combined = new List<GPButtonDockMooring>(existing.Length + ordered.Count);
            combined.AddRange(existing);

            int firstIndex = -1;
            int lastIndex = -1;
            int added = 0;

            for (int i = 0; i < ordered.Count; i++)
            {
                GPButtonDockMooring bollard = ordered[i];
                if (!bollard) continue;

                int idx;
                if (existingSet.Contains(bollard))
                {
                    idx = combined.IndexOf(bollard);
                }
                else
                {
                    idx = combined.Count;
                    combined.Add(bollard);
                    existingSet.Add(bollard);
                    added++;
                }

                bollard.mooringIndex = idx;
                if (firstIndex < 0) firstIndex = idx;
                lastIndex = idx;
            }

            mgr.moorings = combined.ToArray();

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Registered {added} mooring bollard(s) in Moorings.instance.moorings (indices {firstIndex}..{lastIndex}, total global={mgr.moorings.Length}).");
        }

        private static GPButtonDockMooring ConfigureMooringBollard(PortContext ctx, GameObject marker)
        {
            // Hide debug gizmo visuals if ShowZoneMarkers is disabled, keeping any child 3D bollard mesh visible.
            ctx.HideMarkerVisuals(marker);

            // Attach GPButtonDockMooring directly onto the visible 3D bollard MeshRenderer (if present as a child
            // or immediately adjacent dock_mooring_* prop) so GoPointerButton's cakeslice.Outline highlights the
            // actual bollard mesh when the player looks at it!
            MeshRenderer bollardMr = FindBollardVisualRenderer(ctx.Root, marker);
            GameObject host = bollardMr ? bollardMr.gameObject : marker;

            if (bollardMr && !bollardMr.enabled)
                bollardMr.enabled = true;

            // CRITICAL: GoPointer raycast mask (-604165) ignores Layer 2 (Ignore Raycast) and terrain depth layers.
            // Layer 0 (Default) guarantees both GoPointer raycasting and PickupableBoatMooringRope.OnTriggerEnter work.
            host.layer = DefaultLayer;

            if (!bollardMr)
                EnsureMarkerRenderer(host);

            // 1. Kinematic Rigidbody (required by SpringJoint; kinematic so the dock bollard never falls or moves)
            Rigidbody rb = host.GetComponent<Rigidbody>();
            if (!rb) rb = host.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            rb.detectCollisions = true;

            // 2. SpringJoint (used by PickupableBoatMooringRope.MoorTo / Unmoor)
            SpringJoint spring = host.GetComponent<SpringJoint>();
            if (!spring) spring = host.AddComponent<SpringJoint>();
            spring.autoConfigureConnectedAnchor = false;
            spring.anchor = Vector3.zero;
            spring.connectedBody = null;
            spring.minDistance = 0f;
            spring.maxDistance = VanillaSpringMaxDistance;
            spring.spring = 0f;
            spring.damper = 0f;

            // 3. Interactive trigger Collider (GoPointer hits triggers because Physics.queriesHitTriggers == true,
            //    and PickupableBoatMooringRope.OnTriggerEnter requires at least one trigger collider to catch thrown ropes)
            Collider col = EnsureInteractiveMooringCollider(host);
            col.enabled = true;

            // 4. GPButtonDockMooring (Awake() binds GetComponent<SpringJoint>() and sets spring.maxDistance = 1.5f)
            GPButtonDockMooring mooring = host.GetComponent<GPButtonDockMooring>();
            if (!mooring) mooring = host.AddComponent<GPButtonDockMooring>();
            mooring.spring = spring;
            mooring.spring.maxDistance = VanillaSpringMaxDistance;
            mooring.unclickable = false;
            mooring.lookText = "";

            return mooring;
        }

        private static MeshRenderer FindBollardVisualRenderer(GameObject islandRoot, GameObject marker)
        {
            // 1. Prefer a child 3D bollard mesh (e.g. marker_mooring_01/dock_mooring_medi/mesh)
            foreach (MeshRenderer mr in marker.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (!mr || mr.gameObject == marker) continue;
                if (string.Equals(mr.name, "mooring_fallback", StringComparison.OrdinalIgnoreCase)) continue;
                if (mr.GetComponent<GPButtonDockMooring>()) continue;
                return mr;
            }

            // 2. Spatial fallback: find nearest unwired dock_mooring_* bollard mesh within 0.9 m
            if (!islandRoot) return null;
            Vector3 pos = marker.transform.position;
            float bestSqr = 0.9f * 0.9f;
            MeshRenderer best = null;
            foreach (MeshRenderer mr in islandRoot.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (!mr || mr.gameObject == marker || mr.GetComponent<GPButtonDockMooring>()) continue;
                string pName = mr.transform.parent ? mr.transform.parent.name.ToLowerInvariant() : string.Empty;
                string mName = mr.name.ToLowerInvariant();
                if (!pName.Contains("dock_mooring") && !pName.Contains("mooring_a") && !mName.Contains("mooring"))
                    continue;
                float d2 = (mr.transform.position - pos).sqrMagnitude;
                if (d2 < bestSqr)
                {
                    bestSqr = d2;
                    best = mr;
                }
            }
            return best;
        }

        private static void EnsureMarkerRenderer(GameObject marker)
        {
            if (marker.GetComponent<Renderer>())
                return;

            if (!marker.GetComponent<MeshFilter>())
                marker.AddComponent<MeshFilter>();

            var mr = marker.AddComponent<MeshRenderer>();
            mr.enabled = false;
        }

        private static Collider EnsureInteractiveMooringCollider(GameObject host)
        {
            // CRITICAL: Never try to convert an AssetBundle MeshCollider to convex=true at runtime —
            // non-readable bundle meshes silently fail convex cooking and become zero-size / unclickable!
            // Always replace any MeshCollider with a clean trigger SphereCollider centered on the bollard mesh.
            foreach (Collider c in host.GetComponents<Collider>())
            {
                if (!c) continue;
                if (c is SphereCollider existingSphere)
                {
                    existingSphere.isTrigger = true;
                    existingSphere.enabled = true;
                    return existingSphere;
                }
                UnityEngine.Object.Destroy(c);
            }

            var sphere = host.AddComponent<SphereCollider>();
            sphere.isTrigger = true;

            // Center on the bollard's actual mesh bounds (if present), otherwise local zero
            MeshFilter mf = host.GetComponent<MeshFilter>();
            sphere.center = (mf && mf.sharedMesh) ? mf.sharedMesh.bounds.center : Vector3.zero;

            // Compensate radius if the GameObject was scaled in Unity
            Vector3 lossy = host.transform.lossyScale;
            float maxScale = Mathf.Max(Mathf.Abs(lossy.x), Mathf.Max(Mathf.Abs(lossy.y), Mathf.Abs(lossy.z)));
            sphere.radius = maxScale > 0.001f ? (DefaultMooringRadius / maxScale) : DefaultMooringRadius;
            return sphere;
        }

        /// <summary>
        /// Reads <see cref="GoPointerButton.lookText"/> from any loaded vanilla <see cref="GPButtonDockMooring"/>
        /// strictly via type lookup (no hardcoded island paths/names).
        /// </summary>
        private static string ResolveDonorLookText()
        {
            try
            {
                foreach (GPButtonDockMooring donor in UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>())
                {
                    if (donor && !string.IsNullOrEmpty(donor.lookText))
                        return donor.lookText;
                }

                foreach (GPButtonDockMooring donor in Resources.FindObjectsOfTypeAll<GPButtonDockMooring>())
                {
                    if (donor && !string.IsNullOrEmpty(donor.lookText))
                        return donor.lookText;
                }
            }
            catch
            {
                // Safe fallback below
            }

            return "mooring";
        }

        /// <summary>
        /// Optionally attaches a <see cref="RecoveryPort"/> when <c>marker_recovery_boat_pos</c> is authored,
        /// binding the two nearest dock mooring bollards so player recovery teleports and moors safely.
        /// </summary>
        private void TrySetupRecoveryPort(PortContext ctx, List<GPButtonDockMooring> moorings)
        {
            if (moorings.Count == 0 || !ctx.Port)
                return;

            GameObject boatPosMarker = ctx.FindMarker("marker_recovery_boat_pos");
            if (!boatPosMarker)
                return;

            ctx.HideMarkerVisuals(boatPosMarker);

            GameObject playerPosMarker = ctx.FindMarker("marker_recovery_player_pos");
            if (playerPosMarker)
                ctx.HideMarkerVisuals(playerPosMarker);

            // Pick the two moorings closest to marker_recovery_boat_pos
            Vector3 boatPos = boatPosMarker.transform.position;
            var sorted = new List<GPButtonDockMooring>(moorings);
            sorted.Sort((a, b) =>
            {
                float da = (a.transform.position - boatPos).sqrMagnitude;
                float db = (b.transform.position - boatPos).sqrMagnitude;
                return da.CompareTo(db);
            });

            Transform front = sorted[0].transform;
            Transform back = sorted.Count > 1 ? sorted[1].transform : sorted[0].transform;

            // Order front/back along boatPosMarker's +Z (bow direction) when two distinct bollards exist
            if (sorted.Count > 1)
            {
                float dot0 = Vector3.Dot(sorted[0].transform.position - boatPos, boatPosMarker.transform.forward);
                float dot1 = Vector3.Dot(sorted[1].transform.position - boatPos, boatPosMarker.transform.forward);
                if (dot1 > dot0)
                {
                    front = sorted[1].transform;
                    back = sorted[0].transform;
                }
            }

            var recoveryHost = new GameObject($"recovery_port_{ctx.Def.Id}");
            recoveryHost.SetActive(false);
            recoveryHost.transform.SetParent(ctx.Root.transform, false);
            if (playerPosMarker)
            {
                recoveryHost.transform.position = playerPosMarker.transform.position;
                recoveryHost.transform.rotation = playerPosMarker.transform.rotation;
            }
            else
            {
                recoveryHost.transform.position = front.position + Vector3.up * 0.5f;
                recoveryHost.transform.rotation = boatPosMarker.transform.rotation;
            }

            var recovery = recoveryHost.AddComponent<RecoveryPort>();
            recovery.parentPort = ctx.Port;
            recovery.boatPos = boatPosMarker.transform;
            recovery.mooringFront = front;
            recovery.mooringBack = back;

            recoveryHost.SetActive(true);
            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Configured RecoveryPort (front='{front.name}', back='{back.name}').");
        }
    }
}

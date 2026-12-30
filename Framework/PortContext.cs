using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Shared per-island build context passed through the <see cref="IPortSystemBuilder"/> pipeline.
    /// Exposes the spawned root GameObject, catalog definition, allocated registry indices, core Sailwind components,
    /// and marker lookup/visibility helpers matching <c>PORT_MARKERS_SPEC.md</c>.
    /// </summary>
    public sealed class PortContext
    {
        /// <summary>Instantiated root GameObject of the island under <see cref="Refs.shiftingWorld"/>.</summary>
        public GameObject Root { get; }

        /// <summary>Static catalog definition (coordinates, region, trade goods, shipyard flag, special rumors).</summary>
        public IslandDefinition Def { get; }

        /// <summary><see cref="IslandHorizon"/> component attached to <see cref="Root"/>.</summary>
        public IslandHorizon Horizon { get; set; }

        /// <summary>
        /// <see cref="global::Port"/> component for this island (populated by the core port builder, if marker_port_center exists).
        /// </summary>
        public Port Port { get; set; }

        /// <summary>
        /// <see cref="IslandMarket"/> component for this island (populated by the core port builder, if marker_port_center exists).
        /// </summary>
        public IslandMarket Market { get; set; }

        /// <summary>Safely allocated index in <see cref="Refs.islands"/> (never 0 or a colliding vanilla index).</summary>
        public int IslandIndex { get; }

        /// <summary>Safely allocated index in <see cref="Port.ports"/> (never colliding with vanilla 0..33 or other mods).</summary>
        public int PortIndex { get; }

        /// <summary>BepInEx logger for detailed diagnostic output.</summary>
        public ManualLogSource Log { get; }

        public PortContext(
            GameObject root,
            IslandDefinition def,
            IslandHorizon horizon,
            int islandIndex,
            int portIndex,
            ManualLogSource log)
        {
            Root = root ?? throw new ArgumentNullException(nameof(root));
            Def = def ?? throw new ArgumentNullException(nameof(def));
            Horizon = horizon;
            IslandIndex = islandIndex;
            PortIndex = portIndex;
            Log = log;
        }

        /// <summary>
        /// Recursively searches the entire island hierarchy for a single marker with <paramref name="exactName"/>.
        /// Tries exact ordinal match first, then falls back to case-insensitive trimmed match. Returns null if absent.
        /// </summary>
        public GameObject FindMarker(string exactName)
        {
            return FindChildMarker(Root, exactName);
        }

        /// <summary>
        /// Recursively searches the entire island hierarchy for all objects whose name starts with <paramref name="prefix"/>.
        /// Results are sorted deterministically by name (<see cref="StringComparer.Ordinal"/>).
        /// </summary>
        public List<GameObject> FindMarkersByPrefix(string prefix)
        {
            return FindChildMarkersByPrefix(Root, prefix);
        }

        /// <summary>
        /// Recursively searches inside <paramref name="scope"/> (excluding <paramref name="scope"/> itself)
        /// for a child marker with <paramref name="exactName"/> (e.g. "keeper_pos" inside a shop marker).
        /// </summary>
        public GameObject FindChildMarker(GameObject scope, string exactName)
        {
            if (!scope || string.IsNullOrWhiteSpace(exactName))
                return null;

            string target = exactName.Trim();
            Transform[] all = scope.GetComponentsInChildren<Transform>(true);

            // Pass 1: exact ordinal match
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (!t || t.gameObject == scope) continue;
                if (string.Equals(t.name, target, StringComparison.Ordinal))
                    return t.gameObject;
            }

            // Pass 2: trimmed case-insensitive fallback (guards against accidental Unity capitalization or trailing space)
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (!t || t.gameObject == scope || string.IsNullOrEmpty(t.name)) continue;
                if (string.Equals(t.name.Trim(), target, StringComparison.OrdinalIgnoreCase))
                    return t.gameObject;
            }

            return null;
        }

        /// <summary>
        /// Recursively searches inside <paramref name="scope"/> (excluding <paramref name="scope"/> itself)
        /// for all child markers whose name starts with <paramref name="prefix"/> (e.g. "item_slot_" inside a shop marker).
        /// </summary>
        public List<GameObject> FindChildMarkersByPrefix(GameObject scope, string prefix)
        {
            var results = new List<GameObject>();
            if (!scope || string.IsNullOrWhiteSpace(prefix))
                return results;

            string cleanPrefix = prefix.Trim();
            Transform[] all = scope.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (!t || t.gameObject == scope || string.IsNullOrEmpty(t.name)) continue;
                if (t.name.TrimStart().StartsWith(cleanPrefix, StringComparison.OrdinalIgnoreCase))
                    results.Add(t.gameObject);
            }

            results.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            return results;
        }

        /// <summary>
        /// Hides the debug gizmo <see cref="MeshRenderer"/> on <paramref name="marker"/> itself
        /// when <c>ShowZoneMarkers == false</c> in the BepInEx config.
        /// Child 3D models parented under the marker (such as a door mesh or windmill blades) remain visible.
        /// </summary>
        public void HideMarkerVisuals(GameObject marker)
        {
            if (!marker) return;
            if (Plugin.ShowZoneMarkers != null && Plugin.ShowZoneMarkers.Value)
                return;

            var mr = marker.GetComponent<MeshRenderer>();
            if (mr) mr.enabled = false;

            // Also hide any editor-only fallback primitive child (capsule/cube/sphere) if present
            for (int i = 0; i < marker.transform.childCount; i++)
            {
                Transform ch = marker.transform.GetChild(i);
                if (!ch) continue;
                string cn = ch.name;
                if (string.Equals(cn, "mooring_fallback", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cn, "npc_capsule_fallback", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cn, "prop_fallback", StringComparison.OrdinalIgnoreCase))
                {
                    var cmr = ch.GetComponent<MeshRenderer>();
                    if (cmr) cmr.enabled = false;
                }
            }
        }

        /// <summary>Convenience batch helper calling <see cref="HideMarkerVisuals"/> on every marker in <paramref name="markers"/>.</summary>
        public void HideAllMarkerVisuals(IEnumerable<GameObject> markers)
        {
            if (markers == null) return;
            foreach (var m in markers)
                HideMarkerVisuals(m);
        }
    }
}

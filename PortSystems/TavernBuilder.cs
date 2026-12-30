using System;
using System.Collections.Generic;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Universal tavern builder attaching:
    /// <list type="bullet">
    ///   <item><see cref="PortRumors"/> on the port's <see cref="Port"/>/<see cref="IslandMarket"/> object</item>
    ///   <item><see cref="Tavern"/> + <see cref="GPButtonTavernSleep"/> + floating room price UI on <c>marker_tavern_sleep</c></item>
    ///   <item><see cref="TavernRumorsDude"/> + billboarded <c>speechUI</c> + <c>drinkButton</c> (<see cref="GPButtonInterface"/>)
    ///         on every <c>marker_tavern_rumors*</c></item>
    /// </list>
    /// </summary>
    public sealed class TavernBuilder : IPortSystemBuilder
    {
        public string Name => "TavernBuilder";
        public int Order => 30;

        private const int DefaultLayer = 0;
        private const int IgnoreRaycastLayer = 2;

        // Verified against vanilla island 15 M (Fort).unity: Tavern.rawPrice = 125
        private const float VanillaTavernRawPrice = 125f;

        internal static readonly Color ParchmentColor = new Color(0.87f, 0.80f, 0.64f);
        internal static readonly Color ButtonColor = new Color(0.54f, 0.36f, 0.20f);
        internal static readonly Color InkColor = Color.black;
        private static readonly Color ButtonLabelColor = new Color(0.96f, 0.92f, 0.82f);

        private static Mesh cachedScrollMesh;
        private static Material cachedParchmentMat;
        private static Material cachedButtonMat;
        private static Font cachedVanillaFont;
        private static Material cachedVanillaFontMat;
        private static bool vanillaUiLookedUp;

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            EnsurePortRumors(ctx);
            SetupTavernSleep(ctx);
            SetupTavernRumors(ctx);
        }

        private void EnsurePortRumors(PortContext ctx)
        {
            IslandMarket market = ctx.Market ? ctx.Market : ctx.Root.GetComponentInChildren<IslandMarket>(true);
            if (!market)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] No IslandMarket found on island — skipping PortRumors attachment.");
                return;
            }

            if (!market.GetComponent<PortRumors>())
            {
                market.gameObject.AddComponent<PortRumors>();
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Attached PortRumors to '{market.gameObject.name}' (portIndex={ctx.PortIndex}).");
            }
        }

        private void SetupTavernSleep(PortContext ctx)
        {
            List<GameObject> sleepMarkers = ctx.FindMarkersByPrefix("marker_tavern_sleep");
            if (sleepMarkers.Count == 0)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_tavern_sleep*' not found — skipping tavern sleep setup.");
                return;
            }

            Font uiFont = ResolveVanillaFont();

            for (int i = 0; i < sleepMarkers.Count; i++)
            {
                GameObject marker = sleepMarkers[i];
                if (!marker) continue;

                ctx.HideMarkerVisuals(marker);

                // Create Tavern host inactive under ctx.Root (NOT under marker) so non-unit marker scale
                // (e.g. 0.7 x 1.2 x 0.4) NEVER distorts the trigger collider or floating roomUI.
                var tavernObj = new GameObject($"tavern_sleep_controller_{i}");
                tavernObj.SetActive(false);
                tavernObj.layer = IgnoreRaycastLayer;
                tavernObj.transform.SetParent(ctx.Root.transform, false);
                tavernObj.transform.position = marker.transform.position;
                tavernObj.transform.rotation = marker.transform.rotation;
                tavernObj.transform.localScale = Vector3.one;

                // If marker is a box gizmo placed above the floor (pivot at box center, e.g. scale.y = 1.4 -> ~0.7-0.9m above floor),
                // offset roomUI to eye/door height (~1.45m above floor) instead of adding +1.55m on top (which pushed it to the ceiling!).
                float markerHalfHeight = marker.GetComponent<MeshFilter>() != null
                    ? Mathf.Clamp(marker.transform.lossyScale.y * 0.5f, 0f, 1.2f)
                    : 0f;
                float uiLocalY = Mathf.Clamp(1.25f - markerHalfHeight, 0.25f, 1.35f);
                float triggerLocalY = Mathf.Clamp(1.0f - markerHalfHeight, 0.1f, 1.0f);

                // CRITICAL: Vanilla 'inn trigger' has a kinematic Rigidbody so OnTriggerEnter fires reliably with Player!
                var rb = tavernObj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;

                var trigger = tavernObj.AddComponent<SphereCollider>();
                trigger.isTrigger = true;
                trigger.center = new Vector3(0f, triggerLocalY, 0f);
                trigger.radius = 3.2f;

                var tavern = tavernObj.AddComponent<Tavern>();
                tavern.rawPrice = VanillaTavernRawPrice;
                tavern.region = ctx.Def.Region;

                // Floating room UI facing marker's +Z (toward approaching player; TextMesh front face is -Z so rotate Y by 180 deg)
                var roomUI = new GameObject("room_ui");
                roomUI.transform.SetParent(tavernObj.transform, false);
                roomUI.transform.localPosition = new Vector3(0f, uiLocalY, 0.20f);
                roomUI.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                roomUI.transform.localScale = Vector3.one;

                CreateParchmentScrollPlate(roomUI.transform, "panel_bg", new Vector3(0f, 0.02f, 0.03f), width: 0.84f, height: 0.56f);

                CreateWorldText(
                    roomUI.transform,
                    "header_text",
                    "Rent a room until\nnext morning for",
                    new Vector3(0f, 0.17f, -0.008f),
                    uiFont,
                    fontSize: 44,
                    characterSize: 0.0115f,
                    InkColor);

                TextMesh priceText = CreateWorldText(
                    roomUI.transform,
                    "price_text",
                    "125 Crowns?",
                    new Vector3(0f, 0.02f, -0.008f),
                    uiFont,
                    fontSize: 48,
                    characterSize: 0.0125f,
                    InkColor);

                // Interactive GPButtonTavernSleep button (layer 0 = Default, Renderer + non-trigger BoxCollider)
                GameObject sleepBtnObj = CreateInteractiveButtonPlate(
                    roomUI.transform,
                    "sleep_button",
                    new Vector3(0f, -0.15f, -0.012f),
                    new Vector3(0.56f, 0.14f, 0.025f),
                    ButtonColor,
                    uiFont,
                    "Rest until morning");

                var sleepBtn = sleepBtnObj.AddComponent<GPButtonTavernSleep>();
                sleepBtn.tavern = tavern;
                sleepBtn.lookText = "";

                tavern.roomUI = roomUI;
                tavern.text = priceText;

                tavernObj.SetActive(true);

                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] Tavern sleep configured on '{marker.name}' (rawPrice={VanillaTavernRawPrice}, region={ctx.Def.Region}).");
            }
        }

        private void SetupTavernRumors(PortContext ctx)
        {
            List<GameObject> rumorMarkers = ctx.FindMarkersByPrefix("marker_tavern_rumors");
            if (rumorMarkers.Count == 0)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] No 'marker_tavern_rumors*' markers found — skipping tavern rumors NPC.");
                return;
            }

            Font uiFont = ResolveVanillaFont();
            string[] rumors = ctx.Def.SpecialRumors ?? Array.Empty<string>();

            for (int i = 0; i < rumorMarkers.Count; i++)
            {
                GameObject marker = rumorMarkers[i];
                if (!marker) continue;

                ctx.HideMarkerVisuals(marker);
                AtmosphereAndNpcBuilder.AttachAnimationsToMarkerIfAuthored(marker, seedIndex: 202 + i);
                BuildRumorsDude(ctx, marker, rumors, uiFont);
            }

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Configured {rumorMarkers.Count} TavernRumorsDude NPC(s) (portIndex={ctx.PortIndex}, specialRumors={rumors.Length}).");
        }

        private void BuildRumorsDude(PortContext ctx, GameObject marker, string[] specialRumors, Font uiFont)
        {
            // Create TavernRumorsDude inactive because TavernRumorsDude.Awake() immediately dereferences
            // speechUI.SetActive(false), drinkButton.SetActive(false), and text.text!
            // Parent under ctx.Root with unit scale so marker scaling never distorts the trigger or UI.
            var dudeObj = new GameObject($"tavern_rumors_dude_{marker.name}");
            dudeObj.SetActive(false);
            dudeObj.layer = IgnoreRaycastLayer;
            dudeObj.transform.SetParent(ctx.Root.transform, false);
            dudeObj.transform.position = marker.transform.position;
            dudeObj.transform.rotation = marker.transform.rotation;
            dudeObj.transform.localScale = Vector3.one;

            // Kinematic Rigidbody matches vanilla 'tavern rumor dude' for reliable OnTriggerEnter with Player & bottles
            var rb = dudeObj.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;

            // Trigger collider detecting both "Player" (shows speechUI) and held ShipItemBottle (shows drinkButton)
            // Centered slightly in front (+Z) of the sitting NPC so approaching from the front activates cleanly.
            var trigger = dudeObj.AddComponent<SphereCollider>();
            trigger.isTrigger = true;
            trigger.center = new Vector3(0f, 1.0f, 0.35f);
            trigger.radius = 2.6f;

            // Speech UI billboarded in TavernRumorsDude.Update() via `speechUI.transform.rotation = Refs.observerMirror.transform.rotation`.
            // Placed slightly forward (+Z = 0.40 m) in front of the NPC so it appears in front of them, not behind their chair/back.
            var speechUI = new GameObject("speech_ui");
            speechUI.transform.SetParent(dudeObj.transform, false);
            speechUI.transform.localPosition = new Vector3(0f, 1.62f, 0.40f);
            speechUI.transform.localRotation = Quaternion.identity;
            speechUI.transform.localScale = Vector3.one;

            CreateParchmentScrollPlate(speechUI.transform, "speech_bg", new Vector3(0f, 0.02f, 0.03f), width: 0.88f, height: 0.42f);

            // Matches vanilla island 15 M (Fort).unity TextMesh settings, sized cleanly to fit inside the scroll
            TextMesh speechText = CreateWorldText(
                speechUI.transform,
                "speech_text",
                "Share a drink with\na fellow sailor?",
                new Vector3(0f, 0.05f, -0.008f),
                uiFont,
                fontSize: 44,
                characterSize: 0.0110f,
                InkColor);

            // Drink button (child of speechUI, hidden until player brings a full bought small drink bottle into trigger)
            GameObject drinkButton = CreateInteractiveButtonPlate(
                speechUI.transform,
                "drink_button",
                new Vector3(0f, -0.20f, -0.012f),
                new Vector3(0.40f, 0.11f, 0.025f),
                ButtonColor,
                uiFont,
                "Give drink");

            // Vanilla Sailwind uses GPButtonInterface to forward GoPointer clicks to TavernRumorsDude.Activate() (IGPButton)
            var gpInterface = drinkButton.AddComponent<GPButtonInterface>();
            gpInterface.onActivateInterface = dudeObj;
            gpInterface.lookText = "";

            var dude = dudeObj.AddComponent<TavernRumorsDude>();
            dude.portIndex = ctx.PortIndex;
            dude.specialRumors = specialRumors;
            dude.speechUI = speechUI;
            dude.drinkButton = drinkButton;
            dude.text = speechText;

            dudeObj.SetActive(true);
        }

        private static void EnsureVanillaUiAssets()
        {
            if (vanillaUiLookedUp)
                return;
            vanillaUiLookedUp = true;

            // 1. Try grabbing the exact scroll mesh & parchment/button materials from BuyItemUI.instance first
            if (BuyItemUI.instance && BuyItemUI.instance.menu)
            {
                foreach (MeshFilter mf in BuyItemUI.instance.menu.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (!mf || !mf.sharedMesh) continue;
                    string mn = (mf.sharedMesh.name ?? string.Empty).ToLowerInvariant();
                    if (!cachedScrollMesh && (mn.Contains("mission_list_ui_bg") || mn.Contains("parchment") || mn.Contains("scroll")))
                        cachedScrollMesh = mf.sharedMesh;
                }
                foreach (MeshRenderer mr in BuyItemUI.instance.menu.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (!mr || !mr.sharedMaterial) continue;
                    string mn = (mr.sharedMaterial.name ?? string.Empty).ToLowerInvariant();
                    if (!cachedParchmentMat && mn.Contains("parchment"))
                        cachedParchmentMat = mr.sharedMaterial;
                    if (!cachedButtonMat && mn.Contains("ui background 3"))
                        cachedButtonMat = mr.sharedMaterial;
                }
            }

            // 2. Global Resources fallback (always loaded by MissionListUI / BuyItemUI in Sailwind)
            if (!cachedScrollMesh)
            {
                foreach (Mesh m in Resources.FindObjectsOfTypeAll<Mesh>())
                {
                    if (m && string.Equals(m.name, "mission_list_UI_bg", StringComparison.OrdinalIgnoreCase))
                    {
                        cachedScrollMesh = m;
                        break;
                    }
                }
            }

            if (!cachedParchmentMat || !cachedButtonMat)
            {
                foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
                {
                    if (!m || string.IsNullOrEmpty(m.name)) continue;
                    if (!cachedParchmentMat && string.Equals(m.name, "UI parchment", StringComparison.OrdinalIgnoreCase))
                        cachedParchmentMat = m;
                    else if (!cachedButtonMat && string.Equals(m.name, "ui background 3 (button)", StringComparison.OrdinalIgnoreCase))
                        cachedButtonMat = m;
                    if (cachedParchmentMat && cachedButtonMat)
                        break;
                }
            }
        }

        internal static GameObject CreateParchmentScrollPlate(
            Transform parent,
            string name,
            Vector3 localPos,
            float width,
            float height)
        {
            EnsureVanillaUiAssets();

            if (cachedScrollMesh && cachedParchmentMat)
            {
                var scrollObj = new GameObject(name);
                scrollObj.layer = IgnoreRaycastLayer;
                scrollObj.transform.SetParent(parent, false);
                scrollObj.transform.localPosition = localPos;
                // Vanilla mission_list_UI_bg front face points along +Z while TextMesh faces -Z -> rotate 180 deg Y
                // so the lit parchment front faces the approaching player instead of the dark backface!
                scrollObj.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);

                // Scale vanilla mission_list_UI_bg mesh to the requested world width & height
                Vector3 meshSize = cachedScrollMesh.bounds.size;
                float sx = meshSize.x > 0.001f ? width / meshSize.x : width;
                float sy = meshSize.y > 0.001f ? height / meshSize.y : height;
                float sz = meshSize.z > 0.001f ? 0.025f / meshSize.z : 1f;
                scrollObj.transform.localScale = new Vector3(sx, sy, Mathf.Clamp(sz, 0.5f, 3.0f));

                // Compensate non-zero mesh bounds center accounting for the 180 deg Y rotation (which flips local X -> -X)
                Vector3 c = cachedScrollMesh.bounds.center;
                scrollObj.transform.localPosition = localPos + new Vector3(c.x * sx, -c.y * sy, 0f);

                var mf = scrollObj.AddComponent<MeshFilter>();
                mf.sharedMesh = cachedScrollMesh;
                var mr = scrollObj.AddComponent<MeshRenderer>();
                mr.sharedMaterial = cachedParchmentMat;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                return scrollObj;
            }

            return CreatePanelPlate(parent, name, localPos, new Vector3(width, height, 0.02f), ParchmentColor);
        }

        private static GameObject CreatePanelPlate(
            Transform parent,
            string name,
            Vector3 localPos,
            Vector3 localScale,
            Color color)
        {
            GameObject plate = GameObject.CreatePrimitive(PrimitiveType.Cube);
            plate.name = name;
            plate.layer = IgnoreRaycastLayer;
            plate.transform.SetParent(parent, false);
            plate.transform.localPosition = localPos;
            plate.transform.localRotation = Quaternion.identity;
            plate.transform.localScale = localScale;

            var col = plate.GetComponent<Collider>();
            if (col) UnityEngine.Object.Destroy(col);

            ApplyFlatColorMaterial(plate.GetComponent<MeshRenderer>(), color);
            return plate;
        }

        internal static GameObject CreateInteractiveButtonPlate(
            Transform parent,
            string name,
            Vector3 localPos,
            Vector3 localScale,
            Color color,
            Font font,
            string label)
        {
            EnsureVanillaUiAssets();

            GameObject btn = GameObject.CreatePrimitive(PrimitiveType.Cube);
            btn.name = name;
            btn.layer = DefaultLayer;
            btn.transform.SetParent(parent, false);
            btn.transform.localPosition = localPos;
            btn.transform.localRotation = Quaternion.identity;
            btn.transform.localScale = localScale;

            var box = btn.GetComponent<BoxCollider>();
            if (box) box.isTrigger = false;

            var mr = btn.GetComponent<MeshRenderer>();
            if (mr)
            {
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                if (cachedButtonMat)
                    mr.sharedMaterial = cachedButtonMat;
                else
                    ApplyFlatColorMaterial(mr, color);
            }

            // Place label on a neutral-scaled child so button plate scaling does not stretch text
            var labelPivot = new GameObject("label_pivot");
            labelPivot.layer = IgnoreRaycastLayer;
            labelPivot.transform.SetParent(parent, false);
            labelPivot.transform.localPosition = localPos + new Vector3(0f, 0f, -localScale.z * 0.5f - 0.005f);
            labelPivot.transform.localRotation = Quaternion.identity;
            labelPivot.transform.localScale = Vector3.one;

            // Reparent label under btn so toggling btn.SetActive(false) automatically hides the label too
            labelPivot.transform.SetParent(btn.transform, worldPositionStays: true);

            CreateWorldText(
                labelPivot.transform,
                "label_text",
                label,
                Vector3.zero,
                font,
                fontSize: 44,
                characterSize: 0.0115f,
                cachedButtonMat ? InkColor : ButtonLabelColor);

            return btn;
        }

        internal static TextMesh CreateWorldText(
            Transform parent,
            string name,
            string initialText,
            Vector3 localPos,
            Font font,
            int fontSize,
            float characterSize,
            Color color)
        {
            var textObj = new GameObject(name);
            textObj.layer = IgnoreRaycastLayer;
            textObj.transform.SetParent(parent, false);
            textObj.transform.localPosition = localPos;
            textObj.transform.localRotation = Quaternion.identity;
            textObj.transform.localScale = Vector3.one;

            var tm = textObj.AddComponent<TextMesh>();
            tm.text = initialText;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.fontSize = fontSize;
            tm.characterSize = characterSize;
            tm.lineSpacing = 1.0f;
            tm.color = color;

            if (font)
            {
                tm.font = font;
                var mr = textObj.GetComponent<MeshRenderer>();
                if (mr)
                {
                    if (!cachedVanillaFontMat && font.material)
                    {
                        cachedVanillaFontMat = new Material(font.material);
                        cachedVanillaFontMat.color = Color.white;
                    }
                    if (cachedVanillaFontMat)
                        mr.sharedMaterial = cachedVanillaFontMat;
                    else if (font.material)
                        mr.sharedMaterial = font.material;
                }
            }

            return tm;
        }

        private static void ApplyFlatColorMaterial(MeshRenderer mr, Color color)
        {
            if (!mr) return;
            // Always prefer Standard (guaranteed included in Sailwind's build; Unlit/Color can be stripped -> pink).
            Shader shader = Shader.Find("Standard") ?? Shader.Find("Diffuse") ?? Shader.Find("Unlit/Color");
            if (shader)
            {
                var mat = new Material(shader) { color = color };
                if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.05f);
                if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
                // Soft self-illumination so parchment & buttons remain readable in dimly lit taverns at night
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", color * 0.35f);
                mr.sharedMaterial = mat;
            }
        }

        internal static Font ResolveVanillaFont()
        {
            if (cachedVanillaFont)
                return cachedVanillaFont;

            // Vanilla Sailwind tavern & rumor UIs use IMMORTAL.ttf (black text on parchment)
            Font[] allFonts = Resources.FindObjectsOfTypeAll<Font>();
            for (int i = 0; i < allFonts.Length; i++)
            {
                Font f = allFonts[i];
                if (f && f.name.IndexOf("IMMORTAL", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    cachedVanillaFont = f;
                    return f;
                }
            }

            // Fallback: check existing vanilla TextMeshes for IMMORTAL or any loaded non-Arial font
            TextMesh[] allMeshes = Resources.FindObjectsOfTypeAll<TextMesh>();
            for (int i = 0; i < allMeshes.Length; i++)
            {
                TextMesh tm = allMeshes[i];
                if (tm && tm.font && tm.font.name.IndexOf("IMMORTAL", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    cachedVanillaFont = tm.font;
                    return tm.font;
                }
            }

            if (BuyItemUI.instance && BuyItemUI.instance.buyText && BuyItemUI.instance.buyText.font)
            {
                cachedVanillaFont = BuyItemUI.instance.buyText.font;
                return cachedVanillaFont;
            }

            return Resources.GetBuiltinResource<Font>("Arial.ttf");
        }
    }
}

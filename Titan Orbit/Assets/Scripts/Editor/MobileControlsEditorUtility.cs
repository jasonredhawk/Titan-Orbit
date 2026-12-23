using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using TitanOrbit.UI;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Builds a Screen Space Overlay canvas for phone combat: floating stick,
    /// FIRE hold, and BRAKES / BOOST / ROCKET. Runtime <see cref="MobileControls"/> also
    /// rebuilds missing chrome, so this menu is the authoring path for a fresh scene.
    /// Optional classic HUD canvas is disabled on phones when wired.
    /// </summary>
    public static class MobileControlsEditorUtility
    {
        /// <summary>Root object name looked up by the Add Mobile Touch Canvas menu.</summary>
        public const string MobileTouchRootName = "MobileTouchUI";

        /// <summary>
        /// Adds mobile touch UI as its own overlay canvas. Wire
        /// <see cref="MobileControls"/> classicHudCanvas in the inspector if a desktop-only
        /// HUD should hide on phones.
        /// </summary>
        public static GameObject AddMobileTouchCanvas(Transform parent, bool destroyExistingRoot)
        {
            // --- Replace or keep an existing root ---
            if (parent == null)
                return null;

            Transform existing = parent.Find(MobileTouchRootName);
            if (existing != null)
            {
                if (!destroyExistingRoot)
                    return existing.gameObject;
                Object.DestroyImmediate(existing.gameObject);
            }

            Sprite uiSprite = CreateWhiteSprite();
            Sprite shiftButtonSprite = AssetDatabase.LoadAssetAtPath<Sprite>(
                "Assets/Shift - Complete Sci-Fi UI/Textures/Border/Cut/Cut Frame Filled.png");
            if (shiftButtonSprite == null) shiftButtonSprite = uiSprite;

            GameObject root = new GameObject(MobileTouchRootName);
            root.transform.SetParent(parent, false);

            // --- Overlay canvas (never World Space — that broke rect tests) ---
            Canvas canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;

            CanvasScaler scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 0.5f;
            root.AddComponent<GraphicRaycaster>();

            GameObject panel = new GameObject("MobileTouchPanel");
            panel.transform.SetParent(root.transform, false);
            RectTransform panelRect = panel.AddComponent<RectTransform>();
            panelRect.anchorMin = Vector2.zero;
            panelRect.anchorMax = Vector2.one;
            panelRect.offsetMin = Vector2.zero;
            panelRect.offsetMax = Vector2.zero;
            CanvasGroup panelCg = panel.AddComponent<CanvasGroup>();
            // Panel itself must not swallow HUD clicks; FIRE / cluster buttons raycast.
            panelCg.blocksRaycasts = false;
            panelCg.interactable = true;

            GameObject fireBtn = CreateShiftButton(panel.transform, "FireButton", "FIRE", shiftButtonSprite, new Color(0.08f, 0.04f, 0.05f, 0.90f));
            fireBtn.AddComponent<MobileShootHoldRelay>();
            RectTransform fireRect = fireBtn.GetComponent<RectTransform>();
            fireRect.anchorMin = new Vector2(1f, 0f);
            fireRect.anchorMax = new Vector2(1f, 0f);
            fireRect.pivot = new Vector2(1f, 0f);
            fireRect.anchoredPosition = new Vector2(-28f, 352f);
            fireRect.sizeDelta = new Vector2(168f, 168f);

            GameObject brakesBtn = CreateShiftButton(panel.transform, "AirBrakesToggle", "BRAKES", shiftButtonSprite, new Color(0.012f, 0.016f, 0.028f, 0.88f));
            brakesBtn.AddComponent<MobileSpaceBrakesToggle>();
            RectTransform brakesRect = brakesBtn.GetComponent<RectTransform>();
            brakesRect.anchorMin = new Vector2(1f, 0f);
            brakesRect.anchorMax = new Vector2(1f, 0f);
            brakesRect.pivot = new Vector2(1f, 0f);
            brakesRect.anchoredPosition = new Vector2(-452f, 352f);
            brakesRect.sizeDelta = new Vector2(112f, 72f);

            GameObject boostBtn = CreateShiftButton(panel.transform, "OverdriveHold", "BOOST", shiftButtonSprite, new Color(0.012f, 0.016f, 0.028f, 0.88f));
            boostBtn.AddComponent<MobileOverdriveHoldRelay>();
            RectTransform boostRect = boostBtn.GetComponent<RectTransform>();
            boostRect.anchorMin = new Vector2(1f, 0f);
            boostRect.anchorMax = new Vector2(1f, 0f);
            boostRect.pivot = new Vector2(1f, 0f);
            boostRect.anchoredPosition = new Vector2(-332f, 352f);
            boostRect.sizeDelta = new Vector2(112f, 72f);

            GameObject rocketBtn = CreateShiftButton(panel.transform, "RocketTap", "ROCKET", shiftButtonSprite, new Color(0.012f, 0.016f, 0.028f, 0.88f));
            rocketBtn.AddComponent<MobileRocketTapRelay>();
            RectTransform rocketRect = rocketBtn.GetComponent<RectTransform>();
            rocketRect.anchorMin = new Vector2(1f, 0f);
            rocketRect.anchorMax = new Vector2(1f, 0f);
            rocketRect.pivot = new Vector2(1f, 0f);
            rocketRect.anchoredPosition = new Vector2(-212f, 352f);
            rocketRect.sizeDelta = new Vector2(112f, 72f);

            GameObject fullBtn = CreateShiftButton(panel.transform, "FullscreenTap", "FULL", shiftButtonSprite, new Color(0.012f, 0.016f, 0.028f, 0.88f));
            fullBtn.AddComponent<MobileFullscreenTap>();
            RectTransform fullRect = fullBtn.GetComponent<RectTransform>();
            fullRect.anchorMin = new Vector2(0.5f, 1f);
            fullRect.anchorMax = new Vector2(0.5f, 1f);
            fullRect.pivot = new Vector2(0.5f, 1f);
            fullRect.anchoredPosition = new Vector2(0f, -12f);
            fullRect.sizeDelta = new Vector2(112f, 56f);

            GameObject steerObj = new GameObject("SteerVisual");
            steerObj.transform.SetParent(root.transform, false);
            steerObj.transform.SetAsLastSibling();
            RectTransform steerRt = steerObj.AddComponent<RectTransform>();
            steerRt.anchorMin = Vector2.zero;
            steerRt.anchorMax = Vector2.one;
            steerRt.offsetMin = Vector2.zero;
            steerRt.offsetMax = Vector2.zero;
            steerObj.AddComponent<MobileSteerVisualUI>();

            MobileControls mobileControls = root.AddComponent<MobileControls>();
            SerializedObject mobileControlsSO = new SerializedObject(mobileControls);
            mobileControlsSO.FindProperty("mobileControlsPanel").objectReferenceValue = panel;
            mobileControlsSO.FindProperty("mobileTouchCanvas").objectReferenceValue = canvas;
            mobileControlsSO.FindProperty("classicHudCanvas").objectReferenceValue = null;
            mobileControlsSO.FindProperty("disableClassicHudWhileMobileActive").boolValue = false;
            mobileControlsSO.FindProperty("shootZoneExclusions").ClearArray();
            mobileControlsSO.FindProperty("shootZoneExclusions").arraySize = 5;
            mobileControlsSO.FindProperty("shootZoneExclusions").GetArrayElementAtIndex(0).objectReferenceValue = fireRect;
            mobileControlsSO.FindProperty("shootZoneExclusions").GetArrayElementAtIndex(1).objectReferenceValue = brakesRect;
            mobileControlsSO.FindProperty("shootZoneExclusions").GetArrayElementAtIndex(2).objectReferenceValue = boostRect;
            mobileControlsSO.FindProperty("shootZoneExclusions").GetArrayElementAtIndex(3).objectReferenceValue = rocketRect;
            mobileControlsSO.FindProperty("shootZoneExclusions").GetArrayElementAtIndex(4).objectReferenceValue = fullRect;
            mobileControlsSO.FindProperty("forceMobileControls").boolValue = false;
            mobileControlsSO.ApplyModifiedPropertiesWithoutUndo();

            Undo.RegisterCreatedObjectUndo(root, "Add Mobile Touch Canvas");
            return root;
        }

        /// <summary>Legacy entry: adds mobile touch canvas under the same transform as the main UI.</summary>
        public static GameObject AddMobileControlsToCanvas(Transform canvasTransform, CanvasScaler canvasScaler, bool destroyExistingRoot)
        {
            if (canvasTransform == null)
                return null;
            Transform parent = canvasTransform.parent != null ? canvasTransform.parent : canvasTransform;
            return AddMobileTouchCanvas(parent, destroyExistingRoot);
        }

        /// <summary>[EDITOR] 1×1 white sprite fallback when the Shift frame asset is missing.</summary>
        private static Sprite CreateWhiteSprite()
        {
            Texture2D tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, Color.white);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, 1, 1), new Vector2(0.5f, 0.5f));
        }

        /// <summary>[EDITOR] Dark-glass button with an uppercase TMP label.</summary>
        private static GameObject CreateShiftButton(Transform parent, string name, string label, Sprite sprite, Color? buttonColor = null)
        {
            Color color = buttonColor ?? new Color(0.012f, 0.016f, 0.028f, 0.88f);
            GameObject btnObj = new GameObject(name);
            btnObj.transform.SetParent(parent, false);
            Image img = btnObj.AddComponent<Image>();
            img.color = color;
            img.sprite = sprite;
            img.raycastTarget = true;
            img.type = sprite != null && sprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple;

            GameObject textObj = new GameObject("Text");
            textObj.transform.SetParent(btnObj.transform, false);
            TextMeshProUGUI tmp = textObj.AddComponent<TextMeshProUGUI>();
            tmp.text = label;
            tmp.fontSize = 22;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = new Color(0.88f, 0.92f, 0.98f, 0.95f);
            RectTransform textRect = textObj.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(4, 4);
            textRect.offsetMax = new Vector2(-4, -4);

            return btnObj;
        }
    }
}

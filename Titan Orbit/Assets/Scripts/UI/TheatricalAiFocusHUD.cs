using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.NetCode;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Small AI FOCUS column shown only while idle theatrical autopilot is flying
    /// the local hull. Five toggles: Attack, Mine, Capture, Defend, and Upgrade.
    /// Each click flips that job. The brain then chooses among the ones left on.
    /// All five start on. The last remaining job stays on.
    /// A click writes <see cref="TheatricalAiFocusState"/>, which
    /// <see cref="ShipInputBridge"/> copies onto <see cref="ShipInput.TheatricalFocus"/>
    /// the next frame. This panel does not query ship entities and does not run
    /// on a dedicated server.
    /// <para>
    /// Sits on the left edge, vertically centered, so it stays off the top-left
    /// weapon column, the bottom upgrade bar, and the top-right leaderboard.
    /// Client presentation only.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(66280)]
    public class TheatricalAiFocusHUD : MonoBehaviour
    {
        /// <summary>Glass width. Narrow on purpose — the cinematic should stay the picture.</summary>
        const float PanelWidth = 132f;

        /// <summary>Inset from the glass edge to the caption and the rows.</summary>
        const float Pad = 6f;

        /// <summary>Caption line under the top edge.</summary>
        const float CaptionHeight = 14f;

        /// <summary>One toggle row. Fat enough to tap, short enough that five still fit.</summary>
        const float RowHeight = 22f;

        /// <summary>Air between rows.</summary>
        const float RowGap = 3f;

        /// <summary>The on/off box at the left of each row.</summary>
        const float BoxSize = 10f;

        static readonly string[] RowLabels =
        {
            "ATTACK",
            "MINE",
            "CAPTURE",
            "DEFEND",
            "UPGRADE",
        };

        /// <summary>Same order as <see cref="RowLabels"/>. One bit each.</summary>
        static readonly TheatricalAiFocus[] RowBits =
        {
            TheatricalAiFocus.Attack,
            TheatricalAiFocus.Mine,
            TheatricalAiFocus.Capture,
            TheatricalAiFocus.Defend,
            TheatricalAiFocus.Upgrade,
        };

        static readonly Color FillColor = new Color(0.012f, 0.016f, 0.028f, 0.92f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyColor = new Color(0.94f, 0.97f, 1f, 1f);
        static readonly Color BodyDim = new Color(0.62f, 0.78f, 0.95f, 0.55f);
        static readonly Color RowIdle = new Color(1f, 1f, 1f, 0.03f);
        static readonly Color RowSelected = new Color(0.04f, 0.10f, 0.20f, 0.94f);
        static readonly Color BoxOn = new Color(0.45f, 0.95f, 1f, 1f);
        static readonly Color BoxOff = new Color(0.62f, 0.78f, 0.95f, 0.28f);
        static readonly Color AccentColor = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        static readonly Color LabelOutline = new Color(0.02f, 0.04f, 0.08f, 0.95f);

        Canvas _canvas;
        RectTransform _panel;
        Image[] _plates;
        Image[] _boxes;
        TextMeshProUGUI[] _labels;
        byte _painted = 255;
        bool _built;

        /// <summary>Glass height: pad, caption, five rows, and the gaps between them.</summary>
        static float PanelHeight =>
            Pad + CaptionHeight + 4f + RowBits.Length * RowHeight + (RowBits.Length - 1) * RowGap + Pad;

        /// <summary>[UNITY] Creates the column once after the first scene load. Dedicated servers skip it.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (FindFirstObjectByType<TheatricalAiFocusHUD>() != null)
                return;

            var go = new GameObject(nameof(TheatricalAiFocusHUD));
            DontDestroyOnLoad(go);
            go.AddComponent<TheatricalAiFocusHUD>();
        }

        /// <summary>Builds the column hidden. LateUpdate shows it only during idle theatrical.</summary>
        void Awake()
        {
            BuildUi();
            SetVisible(false);
        }

        /// <summary>
        /// Shows the column only while the living idle cinematic is up. Menus, death,
        /// and an expanded minimap hide it. A click during this mode does not shoot —
        /// <see cref="ShipInputBridge"/> sends no fire while autopilot is on.
        /// </summary>
        void LateUpdate()
        {
            if (!_built)
                return;

            bool show = CameraFollowEcs.Instance != null &&
                        CameraFollowEcs.Instance.IsIdleTheatricalAutopilot &&
                        !HUDController.LocalPlayerDeathHidesHud &&
                        !HUDController.MinimapExpandedObscuresHud &&
                        !MoonOrbitClientState.IsOrbitMenuVisible;
            SetVisible(show);
            if (show)
                Paint(TheatricalAiFocusState.Current);
        }

        /// <summary>Shows or hides the glass. The canvas stays so a later overlay on this object is not switched off.</summary>
        void SetVisible(bool visible)
        {
            if (_canvas != null)
                _canvas.enabled = true;
            if (_panel != null && _panel.gameObject.activeSelf != visible)
                _panel.gameObject.SetActive(visible);
        }

        /// <summary>
        /// Flips one job. <see cref="TheatricalAiFocusState.Toggle"/> keeps the last
        /// job on, and the input bridge copies the mask onto the next command.
        /// </summary>
        void OnToggle(TheatricalAiFocus bit)
        {
            TheatricalAiFocusState.Toggle(bit);
            Paint(TheatricalAiFocusState.Current);
        }

        /// <summary>
        /// Lights each row that is on. Skips the write when the mask did not change,
        /// so a cinematic frame does not rebuild the labels.
        /// </summary>
        void Paint(TheatricalAiFocus mask)
        {
            byte bits = (byte)mask;
            if (_painted == bits || _plates == null)
                return;
            _painted = bits;

            for (int i = 0; i < RowBits.Length; i++)
            {
                bool on = (mask & RowBits[i]) == RowBits[i];
                if (_plates[i] != null)
                    _plates[i].color = on ? RowSelected : RowIdle;
                if (_boxes[i] != null)
                    _boxes[i].color = on ? BoxOn : BoxOff;
                if (_labels[i] != null)
                    _labels[i].color = on ? BodyColor : BodyDim;
            }
        }

        /// <summary>
        /// Dark glass, a thin ice rail, the caption, and five toggle rows. Built in
        /// code so the cinematic does not need a scene object.
        /// </summary>
        void BuildUi()
        {
            _canvas = gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 82;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            var panelGo = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            panelGo.transform.SetParent(transform, false);
            _panel = panelGo.GetComponent<RectTransform>();
            // Left edge, vertical center. Clear of the weapon stack and the upgrade bar.
            _panel.anchorMin = new Vector2(0f, 0.5f);
            _panel.anchorMax = new Vector2(0f, 0.5f);
            _panel.pivot = new Vector2(0f, 0.5f);
            _panel.anchoredPosition = new Vector2(16f, 0f);
            _panel.sizeDelta = new Vector2(PanelWidth, PanelHeight);
            var panelImage = panelGo.GetComponent<Image>();
            panelImage.color = FillColor;
            panelImage.raycastTarget = true;

            var accentGo = new GameObject("Accent", typeof(RectTransform), typeof(Image));
            accentGo.transform.SetParent(_panel, false);
            var accentRt = accentGo.GetComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 0f);
            accentRt.anchorMax = new Vector2(0f, 1f);
            accentRt.pivot = new Vector2(0f, 0.5f);
            accentRt.sizeDelta = new Vector2(3f, 0f);
            accentGo.GetComponent<Image>().color = AccentColor;
            accentGo.GetComponent<Image>().raycastTarget = false;

            var caption = CreateLabel(_panel, "Caption", "AI FOCUS", 9f, CaptionColor, TextAlignmentOptions.Left);
            var captionRt = caption.rectTransform;
            captionRt.anchorMin = new Vector2(0f, 1f);
            captionRt.anchorMax = new Vector2(1f, 1f);
            captionRt.pivot = new Vector2(0.5f, 1f);
            captionRt.anchoredPosition = new Vector2(0f, -Pad);
            captionRt.sizeDelta = new Vector2(-Pad * 2f - 4f, CaptionHeight);
            caption.characterSpacing = 1.1f;

            int count = RowBits.Length;
            _plates = new Image[count];
            _boxes = new Image[count];
            _labels = new TextMeshProUGUI[count];
            float rowWidth = PanelWidth - Pad * 2f;
            float y = -(Pad + CaptionHeight + 4f);
            for (int i = 0; i < count; i++)
            {
                // Local copy so every button keeps its own bit. The loop index would
                // otherwise be shared and every row would flip Upgrade.
                TheatricalAiFocus bit = RowBits[i];
                var rowGo = new GameObject(RowLabels[i], typeof(RectTransform), typeof(Image), typeof(Button));
                rowGo.transform.SetParent(_panel, false);
                var rowRt = rowGo.GetComponent<RectTransform>();
                rowRt.anchorMin = new Vector2(0f, 1f);
                rowRt.anchorMax = new Vector2(0f, 1f);
                rowRt.pivot = new Vector2(0f, 1f);
                rowRt.anchoredPosition = new Vector2(Pad, y);
                rowRt.sizeDelta = new Vector2(rowWidth, RowHeight);
                var plate = rowGo.GetComponent<Image>();
                plate.color = RowIdle;
                _plates[i] = plate;

                var button = rowGo.GetComponent<Button>();
                button.transition = Selectable.Transition.None;
                button.onClick.AddListener(() => OnToggle(bit));

                var boxGo = new GameObject("Box", typeof(RectTransform), typeof(Image));
                boxGo.transform.SetParent(rowRt, false);
                var boxRt = boxGo.GetComponent<RectTransform>();
                boxRt.anchorMin = new Vector2(0f, 0.5f);
                boxRt.anchorMax = new Vector2(0f, 0.5f);
                boxRt.pivot = new Vector2(0f, 0.5f);
                boxRt.anchoredPosition = new Vector2(6f, 0f);
                boxRt.sizeDelta = new Vector2(BoxSize, BoxSize);
                var box = boxGo.GetComponent<Image>();
                box.color = BoxOff;
                box.raycastTarget = false;
                _boxes[i] = box;

                var label = CreateLabel(rowRt, "Label", RowLabels[i], 10f, BodyDim, TextAlignmentOptions.Left);
                var labelRt = label.rectTransform;
                labelRt.anchorMin = Vector2.zero;
                labelRt.anchorMax = Vector2.one;
                labelRt.offsetMin = new Vector2(20f, 0f);
                labelRt.offsetMax = new Vector2(-4f, 0f);
                label.characterSpacing = 0.6f;
                _labels[i] = label;

                y -= RowHeight + RowGap;
            }

            _built = true;
            Paint(TheatricalAiFocusState.Current);
        }

        /// <summary>Creates a TMP label under <paramref name="parent"/> with the shared HUD face.</summary>
        static TextMeshProUGUI CreateLabel(
            Transform parent,
            string name,
            string text,
            float size,
            Color color,
            TextAlignmentOptions align)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.color = color;
            tmp.alignment = align;
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.outlineWidth = 0.18f;
            tmp.outlineColor = LabelOutline;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            return tmp;
        }
    }
}

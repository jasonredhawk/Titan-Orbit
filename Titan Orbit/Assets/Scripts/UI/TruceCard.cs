using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Truces beside the minimap, one short row each: "TRUCE WITH RED" with an END button, or
    /// "BLUE OFFERS A TRUCE" with YES and NO. Truces between other teams are listed too, because
    /// knowing who works together is half of the strategy. The player's own truces with single players
    /// come first, because nobody else can answer those.
    /// Client presentation only. Reads <see cref="TruceFeed"/>; the server decides
    /// (<see cref="TeamTruceSystem"/>).
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TruceCard : MonoBehaviour
    {
        const int MaxRows = 4;
        const float RowWidth = 330f;
        const float RowHeight = 38f;

        static readonly Color PanelFill = new Color(0.012f, 0.016f, 0.028f, 0.92f);
        static readonly Color ButtonFill = new Color(0.10f, 0.16f, 0.24f, 0.98f);
        static readonly Color BodyColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);

        /// <summary>Widgets of one row, plus what it currently means.</summary>
        sealed class Row
        {
            public GameObject Root;
            public Image SwatchA;
            public Image SwatchB;
            public TextMeshProUGUI Label;
            public Button Yes;
            public Button No;
            public TextMeshProUGUI NoLabel;

            /// <summary>Team the buttons are about, or None on a player's row.</summary>
            public TeamId Other;

            /// <summary>Player the buttons are about, or 0 on a team's row.</summary>
            public int OtherPlayer;
        }

        static TruceCard s_Instance;
        readonly Row[] _rows = new Row[MaxRows];
        GameObject _canvas;
        int _shownVersion = -1;
        int _shownSecond = -1;
        bool _shownMayAnswer;

        /// <summary>Clears the static when entering Play without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => s_Instance = null;

        /// <summary>Creates the one card. Dedicated servers skip it: nobody is watching.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInstanceExists()
        {
#if !UNITY_SERVER
            if (s_Instance != null)
                return;
            var go = new GameObject("TruceCard");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<TruceCard>();
#endif
        }

        /// <summary>Repaints when something changed, and once a second while a countdown runs.</summary>
        void Update()
        {
            bool visible = TruceFeed.Entries.Count + TruceFeed.Players.Count > 0 && EcsGameBridge.IsNetworkInGame()
                           && EcsGameBridge.HasLocalPlayerShip()
                           && !PlayerEliminatedScreenController.IsShowing && !MatchEndScreenController.IsShowing;
            if (!visible)
            {
                if (_canvas != null && _canvas.activeSelf)
                    _canvas.SetActive(false);
                return;
            }

            if (_canvas == null)
                Build();
            if (!_canvas.activeSelf)
                _canvas.SetActive(true);

            // Only commanders get the buttons. Everyone else still sees what is going on.
            bool mayAnswer = TeamObjectiveRpcClient.IsCommander();
            int second = (int)Time.unscaledTime;
            if (_shownVersion == TruceFeed.Version && _shownSecond == second && _shownMayAnswer == mayAnswer)
                return;
            _shownVersion = TruceFeed.Version;
            _shownSecond = second;
            _shownMayAnswer = mayAnswer;
            Paint(mayAnswer);
        }

        /// <summary>Fills the rows from the feed.</summary>
        void Paint(bool mayAnswer)
        {
            TeamId mine = EcsGameBridge.TryGetLocalShipState(out ShipState ship) ? ship.Team : TeamId.None;
            int players = TruceFeed.Players.Count;
            for (int i = 0; i < MaxRows; i++)
            {
                Row row = _rows[i];
                bool used = i < players + TruceFeed.Entries.Count;
                if (row.Root.activeSelf != used)
                    row.Root.SetActive(used);
                if (!used)
                    continue;
                if (i < players)
                {
                    PaintPlayer(row, TruceFeed.Players[i]);
                    continue;
                }

                TruceFeed.Entry entry = TruceFeed.Entries[i - players];
                bool involved = entry.Involves(mine);
                TeamId other = involved ? entry.Other(mine) : TeamId.None;
                string name = other.ToColorName().ToUpperInvariant();
                int left = entry.Until > 0f ? Mathf.Max(0, Mathf.CeilToInt(entry.Until - Time.unscaledTime)) : 0;
                bool offeredToMe = involved && entry.Phase == TrucePhase.Offered && entry.By == other;

                row.Other = other;
                row.OtherPlayer = 0;
                row.SwatchA.color = entry.A.ToColor();
                row.SwatchB.color = entry.B.ToColor();
                row.Yes.gameObject.SetActive(offeredToMe && mayAnswer);
                row.No.gameObject.SetActive(mayAnswer && involved && entry.Phase != TrucePhase.Ending);
                row.NoLabel.text = offeredToMe ? "NO" : entry.Phase == TrucePhase.Offered ? "CANCEL" : "END";

                string text;
                if (!involved)
                    text = entry.A.ToColorName().ToUpperInvariant() + " + " + entry.B.ToColorName().ToUpperInvariant() + " TRUCE";
                else if (offeredToMe)
                    text = mayAnswer ? name + " OFFERS TRUCE" : name + " OFFERS A TRUCE. COMMANDER DECIDES";
                else if (entry.Phase == TrucePhase.Offered)
                    text = "TRUCE OFFERED TO " + name + "  " + left;
                else if (entry.Phase == TrucePhase.Ending)
                    text = "TRUCE WITH " + name + " ENDS IN " + left;
                else
                    text = "TRUCE WITH " + name;
                row.Label.text = text;
                FitLabel(row);
            }
        }

        /// <summary>One truce between the local player and another one. No command seat needed.</summary>
        static void PaintPlayer(Row row, TruceFeed.PlayerEntry entry)
        {
            string name = EcsGameBridge.GetCachedPlayerDisplayName(entry.OtherId).ToUpperInvariant();
            int left = entry.Until > 0f ? Mathf.Max(0, Mathf.CeilToInt(entry.Until - Time.unscaledTime)) : 0;
            bool offeredToMe = entry.Phase == TrucePhase.Offered && !entry.ByMe;

            row.Other = TeamId.None;
            row.OtherPlayer = entry.OtherId;
            // Both swatches in their color: this is about one ship, not about two teams.
            row.SwatchA.color = row.SwatchB.color = ShipCommsTargets.ShipTeam(entry.OtherId).ToColor();
            row.Yes.gameObject.SetActive(offeredToMe);
            row.No.gameObject.SetActive(entry.Phase != TrucePhase.Ending);
            row.NoLabel.text = offeredToMe ? "NO" : entry.Phase == TrucePhase.Offered ? "CANCEL" : "END";
            row.Label.text = offeredToMe ? name + " OFFERS TRUCE  " + left
                : entry.Phase == TrucePhase.Offered ? "TRUCE OFFERED TO " + name + "  " + left
                : entry.Phase == TrucePhase.Ending ? "TRUCE WITH " + name + " ENDS IN " + left
                : "TRUCE WITH " + name;
            FitLabel(row);
        }

        /// <summary>The label uses whatever room the buttons leave.</summary>
        static void FitLabel(Row row)
        {
            float buttons = (row.Yes.gameObject.activeSelf ? 58f : 0f) + (row.No.gameObject.activeSelf ? 70f : 0f);
            row.Label.rectTransform.sizeDelta = new Vector2(RowWidth - 50f - buttons, RowHeight);
        }

        /// <summary>Sends the answer for a row: accept, or refuse / cancel / end.</summary>
        void Answer(int index, bool end)
        {
            Row row = _rows[index];
            if (row.OtherPlayer > 0)
                TeamObjectiveRpcClient.TryPlayerTruce(row.OtherPlayer, end);
            else if (row.Other != TeamId.None)
                TeamObjectiveRpcClient.TryTruce(row.Other, end);
        }

        /// <summary>Builds the rows once. They stack upward from beside the minimap.</summary>
        void Build()
        {
            _canvas = new GameObject("TruceCanvas");
            _canvas.transform.SetParent(transform, false);
            var canvas = _canvas.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 234;
            var scaler = _canvas.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            _canvas.AddComponent<GraphicRaycaster>();

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            for (int i = 0; i < MaxRows; i++)
            {
                int index = i; // Each button needs its own copy of the number.
                var row = new Row();
                Image back = Box((RectTransform)_canvas.transform, "Truce" + i, PanelFill, 0f, 0f, RowWidth, RowHeight);
                RectTransform rt = back.rectTransform;
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 0f);
                rt.anchoredPosition = new Vector2(-352f, 136f + i * (RowHeight + 5f));
                back.raycastTarget = false;
                row.Root = back.gameObject;
                row.SwatchA = Box(rt, "TeamA", Color.white, 10f, 11f, 12f, 16f);
                row.SwatchB = Box(rt, "TeamB", Color.white, 24f, 11f, 12f, 16f);
                row.SwatchA.raycastTarget = row.SwatchB.raycastTarget = false;
                row.Label = Text(rt, font, 18f, BodyColor, 44f, RowWidth - 50f);
                row.Label.alignment = TextAlignmentOptions.MidlineLeft;
                row.No = MakeButton(rt, font, "No", RowWidth - 70f, 64f, out row.NoLabel);
                row.Yes = MakeButton(rt, font, "Yes", RowWidth - 128f, 52f, out TextMeshProUGUI yes);
                yes.text = "YES";
                row.No.onClick.AddListener(() => Answer(index, true));
                row.Yes.onClick.AddListener(() => Answer(index, false));
                _rows[i] = row;
            }
        }

        static Button MakeButton(
            RectTransform parent, TMP_FontAsset font, string name, float x, float width, out TextMeshProUGUI label)
        {
            Image face = Box(parent, name, ButtonFill, x, 4f, width, RowHeight - 8f);
            var button = face.gameObject.AddComponent<Button>();
            button.targetGraphic = face;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            label = Text(face.rectTransform, font, 17f, CaptionColor, 0f, width);
            label.rectTransform.sizeDelta = new Vector2(width, RowHeight - 8f);
            label.alignment = TextAlignmentOptions.Center;
            return button;
        }

        static Image Box(RectTransform parent, string name, Color color, float x, float down, float width, float height)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -down);
            rt.sizeDelta = new Vector2(width, height);
            var image = go.AddComponent<Image>();
            image.color = color;
            return image;
        }

        static TextMeshProUGUI Text(RectTransform parent, TMP_FontAsset font, float size, Color color, float x, float width)
        {
            var go = new GameObject("Label", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, 0f);
            rt.sizeDelta = new Vector2(width, RowHeight);
            var text = go.AddComponent<TextMeshProUGUI>();
            if (font != null)
                text.font = font;
            text.enableAutoSizing = true;
            text.fontSizeMin = 11f;
            text.fontSizeMax = size;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.color = color;
            text.raycastTarget = false;
            return text;
        }
    }
}

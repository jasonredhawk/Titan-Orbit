using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Truces beside the minimap, one short row each: "TRUCE WITH RED" with an END button, or
    /// "BLUE OFFERS A TRUCE" with YES and NO. Truces between other teams are listed too, because
    /// knowing who works together is half of the strategy. The player's own truces with single players
    /// come first, because nobody else can answer those.
    /// END must be held down for <see cref="EndHoldSeconds"/>, like the ability RESET chips, so a stray
    /// click never breaks a truce. YES, NO and CANCEL stay plain clicks.
    /// Client presentation only. Reads <see cref="TruceFeed"/>; the server decides
    /// (<see cref="TeamTruceSystem"/>).
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TruceCard : MonoBehaviour
    {
        const int MaxRows = 4;
        const float RowWidth = 330f;
        const float RowHeight = 38f;

        /// <summary>
        /// How long END must be held before the truce starts to end. <see cref="MinimapOrderMenu"/> uses
        /// the same time and colors, so both buttons feel the same.
        /// </summary>
        internal const float EndHoldSeconds = 2f;

        /// <summary>How long the button still says HOLD after a press that was too short.</summary>
        internal const float HintSeconds = 1f;

        static readonly Color PanelFill = new Color(0.012f, 0.016f, 0.028f, 0.92f);
        static readonly Color ButtonFill = new Color(0.10f, 0.16f, 0.24f, 0.98f);
        static readonly Color BodyColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);

        // END looks like the ability RESET chip (ShipAttributeUpgradeHUD), because it works the same way.
        internal static readonly Color HoldFace = new Color(0.18f, 0.05f, 0.07f, 0.98f);
        internal static readonly Color HoldProgress = new Color(0.86f, 0.22f, 0.24f, 0.85f);
        internal static readonly Color HoldCaption = new Color(0.96f, 0.74f, 0.74f, 1f);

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
            public Image NoFace;

            /// <summary>Progress bar inside the No button. It grows to the right while END is held.</summary>
            public RectTransform HoldBar;

            /// <summary>True while the No button says END, so it needs a hold instead of a click.</summary>
            public bool IsEnd;

            /// <summary>
            /// True when the current press began on END. The row can change its meaning before the release,
            /// and that release must not count as a click on NO or CANCEL.
            /// </summary>
            public bool PressedOnEnd;

            /// <summary>The button says HOLD instead of END until this time (unscaled).</summary>
            public float HintUntil;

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

        /// <summary>Row whose END is held down, or -1.</summary>
        int _holdRow = -1;

        /// <summary>Seconds END has been held so far.</summary>
        float _heldFor;

        /// <summary>Who the held truce is with. Rows can move, and the hold must not end another truce.</summary>
        TeamId _holdTeam;
        int _holdPlayer;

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
                StopHold();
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
            if (_shownVersion != TruceFeed.Version || _shownSecond != second || _shownMayAnswer != mayAnswer)
            {
                _shownVersion = TruceFeed.Version;
                _shownSecond = second;
                _shownMayAnswer = mayAnswer;
                Paint(mayAnswer);
            }

            // After painting, so the hold always sees what the row means right now.
            TickHold();
        }

        /// <summary>The release can get lost when the window loses focus, so stop the hold here.</summary>
        void OnApplicationFocus(bool focused)
        {
            if (!focused)
                StopHold();
        }

        /// <summary>The No button was pressed. On END this starts the hold; NO and CANCEL wait for the click.</summary>
        void PressNo(int index)
        {
            StopHold();
            Row row = _rows[index];
            row.PressedOnEnd = row.IsEnd;
            if (!row.IsEnd)
                return;
            _holdRow = index;
            _heldFor = 0f;
            _holdTeam = row.Other;
            _holdPlayer = row.OtherPlayer;
            row.HintUntil = float.MaxValue;
            row.NoLabel.text = "HOLD";
        }

        /// <summary>The No button was clicked. Only NO and CANCEL answer to that; END needs the hold.</summary>
        void ClickNo(int index)
        {
            Row row = _rows[index];
            if (!row.IsEnd && !row.PressedOnEnd)
                Answer(index, true);
        }

        /// <summary>Fills the progress bar and ends the truce once END was held long enough.</summary>
        void TickHold()
        {
            if (_holdRow < 0)
                return;
            int index = _holdRow;
            Row row = _rows[index];
            if (!row.IsEnd || row.Other != _holdTeam || row.OtherPlayer != _holdPlayer)
            {
                StopHold();
                return;
            }

            // Capped per frame: a hitch during a short tap must not count as a long hold.
            _heldFor += Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            if (_heldFor < EndHoldSeconds)
            {
                row.HoldBar.anchorMax = new Vector2(_heldFor / EndHoldSeconds, 1f);
                return;
            }

            StopHold();
            Answer(index, true);
        }

        /// <summary>Stops a hold and empties its bar. HOLD stays readable for a moment as a hint.</summary>
        void StopHold()
        {
            if (_holdRow < 0)
                return;
            Row row = _rows[_holdRow];
            _holdRow = -1;
            row.HoldBar.anchorMax = new Vector2(0f, 1f);
            row.HintUntil = Time.unscaledTime + HintSeconds;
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
                {
                    row.IsEnd = false;
                    continue;
                }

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
                PaintNo(row, mayAnswer && involved && entry.Phase != TrucePhase.Ending, entry.Phase, offeredToMe);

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
            PaintNo(row, entry.Phase != TrucePhase.Ending, entry.Phase, offeredToMe);
            row.Label.text = offeredToMe ? name + " OFFERS TRUCE  " + left
                : entry.Phase == TrucePhase.Offered ? "TRUCE OFFERED TO " + name + "  " + left
                : entry.Phase == TrucePhase.Ending ? "TRUCE WITH " + name + " ENDS IN " + left
                : "TRUCE WITH " + name;
            FitLabel(row);
        }

        /// <summary>The button that says no: NO or CANCEL on a click, END (red) on a hold.</summary>
        static void PaintNo(Row row, bool shown, TrucePhase phase, bool offeredToMe)
        {
            row.No.gameObject.SetActive(shown);
            row.IsEnd = shown && phase == TrucePhase.Active;
            row.NoFace.color = row.IsEnd ? HoldFace : ButtonFill;
            row.NoLabel.color = row.IsEnd ? HoldCaption : CaptionColor;
            row.NoLabel.text = offeredToMe ? "NO"
                : phase == TrucePhase.Offered ? "CANCEL"
                : Time.unscaledTime < row.HintUntil ? "HOLD" : "END";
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
                row.No.onClick.AddListener(() => ClickNo(index));
                row.No.gameObject.AddComponent<HoldRelay>().Bind(() => PressNo(index), StopHold);
                row.NoFace = (Image)row.No.targetGraphic;
                Image bar = Box(row.NoFace.rectTransform, "HoldBar", HoldProgress, 0f, 0f, 0f, 0f);
                bar.raycastTarget = false;
                row.HoldBar = bar.rectTransform;
                row.HoldBar.SetAsFirstSibling(); // Behind the label.
                row.HoldBar.anchorMin = Vector2.zero;
                row.HoldBar.anchorMax = new Vector2(0f, 1f); // X is the progress, 0 to 1.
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

        /// <summary>
        /// Reports press, release and slide-off of one hold button. A Button alone only knows finished clicks.
        /// </summary>
        internal sealed class HoldRelay : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IPointerExitHandler
        {
            System.Action _pressed;
            System.Action _released;

            /// <param name="pressed">Left button or finger went down on the button.</param>
            /// <param name="released">It went up again, or slid off.</param>
            public void Bind(System.Action pressed, System.Action released)
            {
                _pressed = pressed;
                _released = released;
            }

            public void OnPointerDown(PointerEventData eventData)
            {
                if (eventData.button == PointerEventData.InputButton.Left)
                    _pressed();
            }

            public void OnPointerUp(PointerEventData eventData)
            {
                if (eventData.button == PointerEventData.InputButton.Left)
                    _released();
            }

            public void OnPointerExit(PointerEventData eventData) => _released();
        }
    }
}

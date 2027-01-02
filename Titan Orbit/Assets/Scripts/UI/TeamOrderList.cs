using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Shared;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// The team's running orders as a short list beside the health bars, one slim row each:
    /// "1 ATTACK KRYOS +150". Usually one, or one per commander when a team has several.
    /// <para>
    /// [TITAN-ORBIT] New players should be able to answer "what is my team trying to do?" at any
    /// moment. Chat words fade in seconds, so this list is the answer that stays. It must also stay
    /// out of the way: a row opens by itself for a few seconds when the order is new, then shrinks to
    /// one line. A click opens it again, with who is on it, the time left, and the buttons.
    /// </para>
    /// <para>
    /// The number is the same one the minimap shows on that planet's gold ring. It turns solid gold
    /// while you are close enough to be helping. The thin line under a row is the time left.
    /// </para>
    /// Client presentation only. Reads <see cref="TeamObjectiveFeed"/>; the server owns the orders
    /// (<see cref="TeamObjectiveSystem"/>). Same dark cockpit look as <see cref="MatchAlertPresenter"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TeamOrderList : MonoBehaviour
    {
        // --- Place and size, in 1920 x 1080 units ---

        /// <summary>Under the alert banner (240), so a warning is never covered.</summary>
        const int SortingOrder = 235;

        /// <summary>
        /// Right of the health bars and their numbers, left of the alert banner and speed gauges.
        /// The middle of the screen stays free for aiming.
        /// </summary>
        const float ListLeft = 372f;
        const float ListTop = 30f;
        const float RowWidth = 262f;
        const float RowHeight = 28f;
        const float RowGap = 4f;
        const float DetailHeight = 20f;
        const float ButtonHeight = 28f;

        /// <summary>Everything grows by this much on a phone, so a finger can hit a row.</summary>
        const float TouchScale = 1.35f;

        // --- Timing in seconds ---

        /// <summary>How long a new order stays open before it shrinks to one line.</summary>
        const float NewOrderOpenSeconds = 5f;

        /// <summary>How long a row stays open after a click.</summary>
        const float ClickedOpenSeconds = 8f;

        /// <summary>How long "DONE" or "OVER" stays after an order ends.</summary>
        const float ResultSeconds = 5f;

        static readonly Color PanelFill = new Color(0.012f, 0.016f, 0.028f, 0.86f);
        static readonly Color ButtonFill = new Color(0.10f, 0.16f, 0.24f, 0.98f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyColor = new Color(0.88f, 0.92f, 0.98f, 1f);

        /// <summary>Order gold. The minimap rings use the same color so the two read as one thing.</summary>
        public static readonly Color GoalColor = new Color(1f, 0.80f, 0.32f, 1f);

        static readonly Color DoneColor = new Color(0.45f, 0.95f, 0.70f, 1f);
        static readonly Color OverColor = new Color(0.60f, 0.66f, 0.74f, 1f);

        /// <summary>One order's widgets, plus what it is showing.</summary>
        sealed class Row
        {
            public RectTransform Root;
            public Image Chip;
            public TextMeshProUGUI Number;
            public TextMeshProUGUI Headline;
            public TextMeshProUGUI Reward;
            public Image TimeLine;
            public TextMeshProUGUI Who;
            public TextMeshProUGUI Status;
            public Button Pay;
            public TextMeshProUGUI PayLabel;
            public Button Cancel;

            /// <summary>
            /// The order on this row. Differs from the feed while a new order is held back by jamming.
            /// </summary>
            public TeamObjectiveRpc Shown;
            public float ReceivedAt;
            public int SeenVersion = -1;
            public float OpenUntil;
            public float HideAt;
            public int PaintedSecond = -1;
            public bool PaintedOpen;
        }

        static TeamOrderList s_Instance;

        readonly Row[] _rows = new Row[TeamObjectiveRules.MaxOrders];
        GameObject _canvas;
        PlanetShipFamilyConfig _names;

        /// <summary>Clears the static when entering Play without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => s_Instance = null;

        /// <summary>Creates the one list. Dedicated servers skip it: nobody is watching.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInstanceExists()
        {
#if !UNITY_SERVER
            if (s_Instance != null)
                return;
            var go = new GameObject("TeamOrderList");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<TeamOrderList>();
#endif
        }

        /// <summary>Takes in news, then keeps the countdowns and the stacking current.</summary>
        void Update()
        {
            bool inMatch = EcsGameBridge.IsNetworkInGame() && EcsGameBridge.HasLocalPlayerShip()
                           && !PlayerEliminatedScreenController.IsShowing
                           && !MatchEndScreenController.IsShowing;
            if (!inMatch)
            {
                if (_canvas != null && _canvas.activeSelf)
                    Forget();
                return;
            }

            // Nothing is built until the first order of the match arrives.
            if (_canvas == null)
            {
                bool any = false;
                for (int slot = 0; slot < _rows.Length; slot++)
                    any |= TeamObjectiveFeed.IsActive(slot);
                if (!any)
                    return;
                Build();
            }

            for (int slot = 0; slot < _rows.Length; slot++)
            {
                if (TeamObjectiveFeed.Version(slot) != _rows[slot].SeenVersion)
                    TakeNews(slot);
            }

            // The respawn countdown and the "keep your gear" card come first, and a dead pilot
            // cannot help. The list comes back with the new ship.
            bool show = !DeathScreenController.IsShowing;
            if (_canvas.activeSelf != show)
                _canvas.SetActive(show);
            if (show)
                Stack();
        }

        /// <summary>Hides the list and forgets what it showed, for the next match.</summary>
        void Forget()
        {
            _canvas.SetActive(false);
            for (int slot = 0; slot < _rows.Length; slot++)
            {
                _rows[slot].Shown = default;
                _rows[slot].SeenVersion = -1;
            }
        }

        /// <summary>Places the visible rows under each other and repaints the ones that changed.</summary>
        void Stack()
        {
            float now = Time.unscaledTime;
            float down = 0f;
            for (int slot = 0; slot < _rows.Length; slot++)
            {
                Row row = _rows[slot];
                var status = (TeamObjectiveStatus)row.Shown.Status;
                bool active = status == TeamObjectiveStatus.Active;
                bool result = (status == TeamObjectiveStatus.Done || status == TeamObjectiveStatus.Ended) && now < row.HideAt;
                // A held-back order means the feed is ahead of the row, so only a caught-up row can go stale.
                if (active && row.SeenVersion == TeamObjectiveFeed.Version(slot) && !TeamObjectiveFeed.IsActive(slot))
                    active = false;

                bool visible = active || result;
                if (row.Root.gameObject.activeSelf != visible)
                    row.Root.gameObject.SetActive(visible);
                if (!visible)
                    continue;

                // The countdown shows whole seconds, so the text is rebuilt once a second at most.
                bool open = now < row.OpenUntil;
                if (Mathf.CeilToInt(SecondsLeft(row)) != row.PaintedSecond || open != row.PaintedOpen)
                    Paint(row, open);

                row.Root.anchoredPosition = new Vector2(0f, -down);
                down += row.Root.sizeDelta.y + RowGap;
            }
        }

        /// <summary>
        /// Moves the newest message onto its row. A brand new order waits while the pilot is inside
        /// enemy territory: jamming stops new words, but never hides the orders they already have.
        /// </summary>
        void TakeNews(int slot)
        {
            Row row = _rows[slot];
            TeamObjectiveRpc news = TeamObjectiveFeed.Get(slot);
            bool isNewOrder = news.Status == (byte)TeamObjectiveStatus.Active && news.OrderId != row.Shown.OrderId;
            if (isNewOrder && ShipCommsRpcClient.IsLocalShipJammed())
                return;

            row.SeenVersion = TeamObjectiveFeed.Version(slot);
            bool finishedNow = row.Shown.Status == (byte)TeamObjectiveStatus.Active
                               && (news.Status == (byte)TeamObjectiveStatus.Done
                                   || news.Status == (byte)TeamObjectiveStatus.Ended);
            int pledgedBefore = row.Shown.Reward;
            row.Shown = news;
            row.ReceivedAt = TeamObjectiveFeed.ReceivedAt(slot);

            if (finishedNow)
            {
                row.HideAt = Time.unscaledTime + ResultSeconds;
                // Open only when there is something to say: gems came in, or a reward went back.
                bool gemsMoved = news.YourShare > 0 || (news.Status == (byte)TeamObjectiveStatus.Ended && pledgedBefore > 0);
                row.OpenUntil = gemsMoved ? row.HideAt : 0f;
                if (news.YourShare > 0)
                    PlayGemNote(news.YourShare);
            }
            else if (isNewOrder)
            {
                row.OpenUntil = Time.unscaledTime + NewOrderOpenSeconds;
            }

            // Gems may have moved in or out of this player's bank, so refresh the number the menus show.
            if (finishedNow || isNewOrder || news.Status == (byte)TeamObjectiveStatus.None)
                MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);

            row.PaintedSecond = -1;
        }

        /// <summary>Plays the pickup note for a reward of this size, so a big payout sounds big.</summary>
        static void PlayGemNote(int gems)
        {
            var audio = Audio.AudioManager.GetOrFind();
            if (audio != null)
                audio.PlayGemCollectSound(gems);
        }

        static float SecondsLeft(Row row) =>
            Mathf.Max(0f, row.Shown.SecondsLeft - (Time.unscaledTime - row.ReceivedAt));

        /// <summary>Rewrites one row and sizes it for one line or for the open view.</summary>
        void Paint(Row row, bool open)
        {
            TeamObjectiveRpc order = row.Shown;
            var status = (TeamObjectiveStatus)order.Status;
            bool active = status == TeamObjectiveStatus.Active;
            float left = SecondsLeft(row);
            row.PaintedSecond = Mathf.CeilToInt(left);
            row.PaintedOpen = open;

            // --- The one line everyone sees ---
            Color accent = active ? GoalColor : status == TeamObjectiveStatus.Done ? DoneColor : OverColor;
            bool solid = !active || order.YouHelp != 0;
            row.Chip.color = solid ? accent : ButtonFill;
            row.Number.color = solid ? PanelFill : accent;
            row.Number.text = order.Number.ToString();
            row.Headline.color = active ? BodyColor : accent;
            string goal = GoalText(order);
            row.Headline.text = active ? goal : status == TeamObjectiveStatus.Done ? "DONE: " + goal : "OVER: " + goal;
            bool pays = active && order.Reward > 0;
            row.Reward.text = pays ? "+" + order.Reward : string.Empty;
            row.Headline.rectTransform.sizeDelta = new Vector2(RowWidth - 38f - (pays ? 48f : 0f), RowHeight);
            row.TimeLine.enabled = active;
            float share = Mathf.Clamp01(left / BotShipOrderLogic.OrderLifetimeSeconds);
            row.TimeLine.rectTransform.sizeDelta = new Vector2(RowWidth * share, 2f);

            // --- Open view ---
            bool canPay = open && active && order.PlanetId != 0 && order.Reward < TeamObjectiveRules.MaxReward;
            bool canCancel = open && active && order.CommanderNetworkId == EcsGameBridge.GetLocalNetworkId();
            row.Who.gameObject.SetActive(open);
            row.Status.gameObject.SetActive(open && active);
            row.Pay.gameObject.SetActive(canPay);
            row.Cancel.gameObject.SetActive(canCancel);
            float height = RowHeight;
            if (open)
            {
                height += DetailHeight + 4f;
                if (active)
                {
                    row.Who.text = canCancel
                        ? "Your order"
                        : "From " + EcsGameBridge.GetCachedPlayerDisplayName(order.CommanderNetworkId);
                    string near = order.PlanetId != 0 ? order.Helping + " of " + order.TeamSize + " there   " : string.Empty;
                    string ai = order.AiShips == 1 ? "1 AI ship   " : order.AiShips + " AI ships   ";
                    row.Status.text = near + ai + (row.PaintedSecond / 60) + ":" + (row.PaintedSecond % 60).ToString("00");
                    height += DetailHeight;
                }
                else
                {
                    row.Who.text = order.YourShare > 0
                        ? "You helped. +" + order.YourShare + " gems in your bank"
                        : "The reward went back to whoever paid it";
                }
            }

            if (canPay || canCancel)
            {
                // --- Buttons share the last line ---
                float y = -(height + 2f);
                height += ButtonHeight + 8f;
                float payWidth = canCancel ? 156f : RowWidth - 16f;
                Place(row.Pay, 8f, y, payWidth);
                Place(row.Cancel, canPay ? 170f : 8f, y, canPay ? RowWidth - 178f : RowWidth - 16f);
                bool rich = MoonOrbitClientState.LastKnownContributedGems >= TeamObjectiveRules.RewardStep;
                row.Pay.interactable = rich;
                row.PayLabel.color = rich ? GoalColor : OverColor;
                row.PayLabel.text = rich
                    ? "ADD " + TeamObjectiveRules.RewardStep + " GEMS"
                    : "NEEDS " + TeamObjectiveRules.RewardStep + " BANKED";
            }

            row.Root.sizeDelta = new Vector2(RowWidth, height);
        }

        /// <summary>The order in plain words, such as "ATTACK KRYOS" or "MINE GEMS".</summary>
        string GoalText(in TeamObjectiveRpc order)
        {
            string place = order.PlanetId != 0 ? PlanetName(order.PlanetId) : string.Empty;
            string text;
            switch ((BotTaskKind)order.Task)
            {
                case BotTaskKind.Mine: text = "Mine gems"; break;
                case BotTaskKind.Deposit: text = "Bank your gems"; break;
                case BotTaskKind.Upgrade:
                    text = order.UpgradeTarget == BotUpgradeNoun.Planet
                        ? "Level up " + (place.Length > 0 ? place : "our planets")
                        : order.UpgradeTarget == BotUpgradeNoun.Turret
                            ? (place.Length > 0 ? "Turrets at " + place : "Build turrets")
                            : "Upgrade your ship";
                    break;
                case BotTaskKind.Transport:
                    text = place.Length > 0 ? "Troops to " + place : "Bring troops"; break;
                case BotTaskKind.Attack: text = place.Length > 0 ? "Attack " + place : "Attack"; break;
                case BotTaskKind.Defend: text = place.Length > 0 ? "Defend " + place : "Defend your leader"; break;
                case BotTaskKind.Follow: text = "Follow your leader"; break;
                case BotTaskKind.Regroup: text = place.Length > 0 ? "Regroup at " + place : "Regroup"; break;
                case BotTaskKind.Hold: text = "Hold position"; break;
                case BotTaskKind.Advance: text = "Advance"; break;
                default: text = "Follow orders"; break;
            }

            return text.ToUpperInvariant();
        }

        /// <summary>The same place name the planet's label and the minimap tip use.</summary>
        string PlanetName(int planetId)
        {
            if (_names == null)
                _names = PlanetShipFamilyConfig.LoadDefault();
            if (_names == null || !EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState planet))
                return "the planet";
            string name = _names.GetPlanetDisplayName(planetId, planet.IsHomePlanet, planet.ShipFamilyConfigIndex);
            return string.IsNullOrEmpty(name) ? "the planet" : name;
        }

        // --- Clicks ---

        /// <summary>Opens or closes a row. Only one stays open, so the list never gets long.</summary>
        void OnRowClicked(int slot)
        {
            bool opens = Time.unscaledTime >= _rows[slot].OpenUntil;
            for (int i = 0; i < _rows.Length; i++)
                _rows[i].OpenUntil = 0f;
            if (!opens || _rows[slot].Shown.Status != (byte)TeamObjectiveStatus.Active)
                return;
            _rows[slot].OpenUntil = Time.unscaledTime + ClickedOpenSeconds;
            MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
        }

        /// <summary>Spends one step from the player's bank on this order, then asks for the new balance.</summary>
        void OnPayClicked(int slot)
        {
            TeamObjectiveRpcClient.TryAddReward(_rows[slot].Shown.OrderId);
            MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
            // Adding more is likely, so the row stays open.
            _rows[slot].OpenUntil = Time.unscaledTime + ClickedOpenSeconds;
        }

        /// <summary>Calls off the player's own order. The row goes when the server agrees.</summary>
        void OnCancelClicked(int slot) => TeamObjectiveRpcClient.TryCancel(_rows[slot].Shown.OrderId);

        // --- Building ---

        /// <summary>Builds the four rows the first time an order arrives.</summary>
        void Build()
        {
            _canvas = new GameObject("TeamOrderCanvas");
            _canvas.transform.SetParent(transform, false);
            var canvas = _canvas.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;
            var scaler = _canvas.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            _canvas.AddComponent<GraphicRaycaster>();

            var list = new GameObject("List", typeof(RectTransform));
            list.transform.SetParent(_canvas.transform, false);
            var listRt = (RectTransform)list.transform;
            listRt.anchorMin = listRt.anchorMax = listRt.pivot = new Vector2(0f, 1f);
            listRt.anchoredPosition = new Vector2(ListLeft, -ListTop);
            listRt.sizeDelta = Vector2.zero;
            if (TitanOrbitTouchPlay.IsActive)
                listRt.localScale = new Vector3(TouchScale, TouchScale, 1f);

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            for (int i = 0; i < _rows.Length; i++)
            {
                int slot = i; // Each button needs its own copy of the number.
                var row = new Row();
                Image back = Block(listRt, "Order" + (i + 1), 0f, 0f, RowWidth, RowHeight, PanelFill);
                back.raycastTarget = true;
                row.Root = back.rectTransform;
                AddButton(back).onClick.AddListener(() => OnRowClicked(slot));

                row.Chip = Block(row.Root, "Chip", 0f, 0f, RowHeight, RowHeight, ButtonFill);
                row.Number = Text(row.Chip.rectTransform, "Number", 0f, 0f, RowHeight, RowHeight, 18f, GoalColor, font);
                row.Number.alignment = TextAlignmentOptions.Center;
                row.Headline = Text(row.Root, "Headline", 36f, 0f, RowWidth - 38f, RowHeight, 18f, BodyColor, font);
                row.Reward = Text(row.Root, "Reward", RowWidth - 52f, 0f, 46f, RowHeight, 17f, GoalColor, font);
                row.Reward.alignment = TextAlignmentOptions.MidlineRight;
                row.TimeLine = Block(row.Root, "Time", 0f, -(RowHeight - 2f), RowWidth, 2f,
                    new Color(GoalColor.r, GoalColor.g, GoalColor.b, 0.55f));
                row.Who = Text(row.Root, "Who", 10f, -(RowHeight + 2f), RowWidth - 20f, DetailHeight, 16f, CaptionColor, font);
                row.Status = Text(
                    row.Root, "Status", 10f, -(RowHeight + 2f + DetailHeight), RowWidth - 20f, DetailHeight, 16f, BodyColor, font);

                row.Pay = MakeButton(row.Root, "AddReward", font, out row.PayLabel);
                row.Pay.onClick.AddListener(() => OnPayClicked(slot));
                row.Cancel = MakeButton(row.Root, "CancelOrder", font, out TextMeshProUGUI cancel);
                cancel.text = "CANCEL";
                row.Cancel.onClick.AddListener(() => OnCancelClicked(slot));

                back.gameObject.SetActive(false);
                _rows[i] = row;
            }
        }

        static Button MakeButton(RectTransform parent, string name, TMP_FontAsset font, out TextMeshProUGUI label)
        {
            Image face = Block(parent, name, 0f, 0f, 100f, ButtonHeight, ButtonFill);
            face.raycastTarget = true;
            Button button = AddButton(face);
            label = Text(face.rectTransform, "Label", 0f, 0f, 100f, ButtonHeight, 16f, CaptionColor, font);
            label.alignment = TextAlignmentOptions.Center;
            // The label follows the button when Paint resizes it.
            label.rectTransform.anchorMin = Vector2.zero;
            label.rectTransform.anchorMax = Vector2.one;
            label.rectTransform.offsetMin = new Vector2(6f, 0f);
            label.rectTransform.offsetMax = new Vector2(-6f, 0f);
            return button;
        }

        /// <summary>Makes a plate clickable. It brightens a little under the mouse.</summary>
        static Button AddButton(Image face)
        {
            var button = face.gameObject.AddComponent<Button>();
            button.targetGraphic = face;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            // Too poor to pay: keep the plate dark and dim the words. Unity's see-through disabled
            // tint would look like a hole in the row.
            ColorBlock tint = button.colors;
            tint.normalColor = new Color(0.82f, 0.82f, 0.82f, 1f);
            tint.selectedColor = tint.normalColor;
            tint.highlightedColor = Color.white;
            tint.disabledColor = tint.normalColor;
            button.colors = tint;
            return button;
        }

        static void Place(Button button, float x, float y, float width)
        {
            var rt = (RectTransform)button.transform;
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(width, ButtonHeight);
        }

        /// <summary>A flat rectangle that ignores clicks unless the caller turns them on.</summary>
        static Image Block(RectTransform parent, string name, float x, float y, float width, float height, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            SetRect((RectTransform)go.transform, x, y, width, height);
            var image = go.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        /// <summary>One line of text, measured from the parent's top left corner.</summary>
        static TextMeshProUGUI Text(
            RectTransform parent, string name, float x, float y, float width, float height, float fontSize, Color color,
            TMP_FontAsset font)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            SetRect((RectTransform)go.transform, x, y, width, height);
            var text = go.AddComponent<TextMeshProUGUI>();
            if (font != null)
                text.font = font;
            text.alignment = TextAlignmentOptions.MidlineLeft;
            text.enableAutoSizing = true;
            text.fontSizeMin = 12f;
            text.fontSizeMax = fontSize;
            text.fontSize = fontSize;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.color = color;
            text.raycastTarget = false;
            return text;
        }

        /// <summary>Places a child by its top left corner. y is negative going down, as Unity counts.</summary>
        static void SetRect(RectTransform rt, float x, float y, float width, float height)
        {
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(width, height);
        }
    }
}

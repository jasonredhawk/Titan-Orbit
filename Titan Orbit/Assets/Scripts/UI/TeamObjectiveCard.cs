using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// The team's one goal, kept on screen until it is done or replaced: "CAPTURE KRYOS, 3 of 10
    /// helping, 150 gem reward, 2:41". A button lets any teammate add gems from their own bank.
    /// <para>
    /// [TITAN-ORBIT] New players should be able to answer "what is my team trying to do?" at any
    /// moment. Chat words fade in seconds, so this card is the answer that stays.
    /// </para>
    /// Client presentation only. Reads <see cref="TeamObjectiveFeed"/>; the server owns the goal
    /// (<see cref="TeamObjectiveSystem"/>). Same dark cockpit look as <see cref="MatchAlertPresenter"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TeamObjectiveCard : MonoBehaviour
    {
        // --- Look ---

        /// <summary>Just under the alert banner (240), so a warning is never covered.</summary>
        const int SortingOrder = 235;

        const float CardWidth = 560f;
        const float CardHeight = 74f;

        /// <summary>Distance from the top edge. Clears the speed gauges and the small numbers under them.</summary>
        const float TopOffset = 74f;

        /// <summary>Extra drop while the alert banner (124 tall) uses the same spot.</summary>
        const float BannerDrop = 132f;

        /// <summary>How long "DONE" or "OVER" stays after a goal ends.</summary>
        const float ResultSeconds = 6f;

        static readonly Color PanelFill = new Color(0.012f, 0.016f, 0.028f, 0.90f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyColor = new Color(0.88f, 0.92f, 0.98f, 1f);

        /// <summary>Goal gold. The minimap ring uses the same color so the two read as one thing.</summary>
        public static readonly Color GoalColor = new Color(1f, 0.80f, 0.32f, 1f);

        static readonly Color DoneColor = new Color(0.45f, 0.95f, 0.70f, 1f);
        static readonly Color OverColor = new Color(0.60f, 0.66f, 0.74f, 1f);

        static TeamObjectiveCard s_Instance;

        RectTransform _card;
        CanvasGroup _group;
        Image _rail;
        TextMeshProUGUI _headline;
        TextMeshProUGUI _detail;
        Button _rewardButton;
        TextMeshProUGUI _rewardLabel;
        PlanetShipFamilyConfig _names;

        /// <summary>The goal on the card. Differs from the feed while a new order is held back by jamming.</summary>
        TeamObjectiveRpc _shown;
        float _shownReceivedAt;
        int _seenVersion = -1;
        int _shownSecond = -1;
        float _hideAt;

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
            var go = new GameObject("TeamObjectiveCard");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<TeamObjectiveCard>();
#endif
        }

        /// <summary>Takes in news, then keeps the countdown and position current.</summary>
        void Update()
        {
            bool visibleNow = EcsGameBridge.IsNetworkInGame() && EcsGameBridge.HasLocalPlayerShip()
                              && !PlayerEliminatedScreenController.IsShowing
                              && !MatchEndScreenController.IsShowing;
            if (!visibleNow)
            {
                SetVisible(false);
                _seenVersion = -1;
                _shown = default;
                return;
            }

            if (TeamObjectiveFeed.Version != _seenVersion)
                TakeNews();

            var status = (TeamObjectiveStatus)_shown.Status;
            // The respawn countdown and the "keep your gear" card use this spot, and a dead pilot
            // cannot help with a goal. The card comes back with the new ship.
            bool show = !DeathScreenController.IsShowing
                        && (status == TeamObjectiveStatus.Active
                            || ((status == TeamObjectiveStatus.Done || status == TeamObjectiveStatus.Ended)
                                && Time.unscaledTime < _hideAt));
            SetVisible(show);
            if (!show)
                return;

            // The countdown shows whole seconds, so the text is rebuilt once a second at most.
            int second = Mathf.CeilToInt(SecondsLeft());
            if (second != _shownSecond)
                Paint();

            float drop = MatchAlertPresenter.IsBannerShowing ? BannerDrop : 0f;
            _card.anchoredPosition = new Vector2(0f, -(TopOffset + drop));
        }

        /// <summary>
        /// Moves the newest message onto the card. A brand new order waits while the pilot is inside
        /// enemy territory: jamming stops new words, but never hides the order they already have.
        /// </summary>
        void TakeNews()
        {
            TeamObjectiveRpc news = TeamObjectiveFeed.Current;
            bool isNewOrder = news.Status == (byte)TeamObjectiveStatus.Active && !SameGoal(news, _shown);
            if (isNewOrder && ShipCommsRpcClient.IsLocalShipJammed())
                return;

            _seenVersion = TeamObjectiveFeed.Version;
            bool finishedNow = news.Status != (byte)TeamObjectiveStatus.Active &&
                               _shown.Status == (byte)TeamObjectiveStatus.Active;
            _shown = news;
            _shownReceivedAt = TeamObjectiveFeed.ReceivedAt;
            if (finishedNow)
            {
                _hideAt = Time.unscaledTime + ResultSeconds;
                // Gems may have moved into this player's bank, so refresh the number the menus show.
                MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
                if (news.YourShare > 0)
                    AudioManagerNote(news.YourShare);
            }
            else if (isNewOrder)
            {
                MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
            }

            Paint();
        }

        /// <summary>Plays the pickup note for a reward of this size, so a big payout sounds big.</summary>
        static void AudioManagerNote(int gems)
        {
            var audio = Audio.AudioManager.GetOrFind();
            if (audio != null)
                audio.PlayGemCollectSound(gems);
        }

        /// <summary>True when two messages describe the same order, only with newer numbers.</summary>
        static bool SameGoal(in TeamObjectiveRpc a, in TeamObjectiveRpc b) =>
            a.Task == b.Task && a.PlanetId == b.PlanetId && a.UpgradeTarget == b.UpgradeTarget
            && a.SubjectNetworkId == b.SubjectNetworkId && b.Status == (byte)TeamObjectiveStatus.Active;

        float SecondsLeft() =>
            Mathf.Max(0f, _shown.SecondsLeft - (Time.unscaledTime - _shownReceivedAt));

        /// <summary>Rewrites the two lines and the button.</summary>
        void Paint()
        {
            EnsureCard();
            _shownSecond = Mathf.CeilToInt(SecondsLeft());
            var status = (TeamObjectiveStatus)_shown.Status;
            string goal = GoalText();
            bool active = status == TeamObjectiveStatus.Active;

            Color accent = active ? GoalColor : status == TeamObjectiveStatus.Done ? DoneColor : OverColor;
            _rail.color = accent;
            _headline.color = accent;
            _headline.text = active ? goal : status == TeamObjectiveStatus.Done ? "DONE: " + goal : "OVER: " + goal;

            if (active)
            {
                string helpers = _shown.PlanetId != 0
                    ? _shown.Helping + " of " + _shown.TeamSize + " helping   "
                    : string.Empty;
                string reward = _shown.Reward > 0 ? _shown.Reward + " gem reward   " : string.Empty;
                _detail.text = helpers + reward + (_shownSecond / 60) + ":" + (_shownSecond % 60).ToString("00");
            }
            else if (status == TeamObjectiveStatus.Done)
            {
                _detail.text = _shown.YourShare > 0
                    ? "You helped. +" + _shown.YourShare + " gems in your bank"
                    : "Good work, team";
            }
            else
            {
                _detail.text = _shown.Reward > 0 ? "The reward went back to whoever paid it" : "Waiting for the next order";
            }

            // --- Reward button ---
            // Only a planet goal can be paid, because helping is measured by being near the planet.
            bool canPay = active && _shown.PlanetId != 0 && _shown.Reward < TeamObjectiveRules.MaxReward;
            if (_rewardButton.gameObject.activeSelf != canPay)
                _rewardButton.gameObject.SetActive(canPay);
            if (canPay)
            {
                bool rich = MoonOrbitClientState.LastKnownContributedGems >= TeamObjectiveRules.RewardStep;
                _rewardButton.interactable = rich;
                _rewardLabel.color = rich ? GoalColor : OverColor;
                _rewardLabel.text = rich
                    ? "ADD " + TeamObjectiveRules.RewardStep + " GEMS"
                    : "NEEDS " + TeamObjectiveRules.RewardStep + " BANKED";
            }
        }

        /// <summary>The order in plain words, such as "CAPTURE KRYOS" or "MINE GEMS".</summary>
        string GoalText()
        {
            string place = _shown.PlanetId != 0 ? PlanetName(_shown.PlanetId) : string.Empty;
            string text;
            switch ((BotTaskKind)_shown.Task)
            {
                case BotTaskKind.Mine: text = "Mine gems"; break;
                case BotTaskKind.Deposit: text = "Bank your gems"; break;
                case BotTaskKind.Upgrade:
                    text = _shown.UpgradeTarget == BotUpgradeNoun.Planet
                        ? "Level up " + (place.Length > 0 ? place : "our planets")
                        : _shown.UpgradeTarget == BotUpgradeNoun.Turret ? "Build turrets" : "Upgrade your ship";
                    break;
                case BotTaskKind.Transport:
                    text = place.Length > 0 ? "Bring troops to " + place : "Load troops and capture"; break;
                case BotTaskKind.Attack: text = place.Length > 0 ? "Attack " + place : "Attack"; break;
                case BotTaskKind.Defend: text = place.Length > 0 ? "Defend " + place : "Defend your leader"; break;
                case BotTaskKind.Follow: text = "Follow your leader"; break;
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

        /// <summary>Spends one step from the player's bank on the goal, then asks for the new balance.</summary>
        void OnRewardClicked()
        {
            if (_shown.Status != (byte)TeamObjectiveStatus.Active || _shown.PlanetId == 0)
                return;
            TeamObjectiveRpcClient.TryAddReward(_shown.PlanetId);
            MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
        }

        void SetVisible(bool visible)
        {
            if (_card == null)
            {
                if (!visible)
                    return;
                EnsureCard();
            }

            if (_card.gameObject.activeSelf != visible)
                _card.gameObject.SetActive(visible);
        }

        /// <summary>Builds the card the first time a goal arrives.</summary>
        void EnsureCard()
        {
            if (_card != null)
                return;

            var canvasGo = new GameObject("TeamObjectiveCanvas");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            // Only the reward button takes clicks. Everything else lets them through to the game.
            canvasGo.AddComponent<GraphicRaycaster>();

            var cardGo = new GameObject("Card", typeof(RectTransform));
            cardGo.transform.SetParent(canvasGo.transform, false);
            _card = (RectTransform)cardGo.transform;
            _card.anchorMin = _card.anchorMax = new Vector2(0.5f, 1f);
            _card.pivot = new Vector2(0.5f, 1f);
            _card.sizeDelta = new Vector2(CardWidth, CardHeight);
            var fill = cardGo.AddComponent<Image>();
            fill.color = PanelFill;
            fill.raycastTarget = false;

            _rail = Block(_card, "Rail", new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(4f, 0f));
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            _headline = Text(_card, "Headline", new Vector2(18f, -8f), new Vector2(370f, 34f), 28f, GoalColor, font);
            _detail = Text(_card, "Detail", new Vector2(18f, -42f), new Vector2(370f, 24f), 19f, BodyColor, font);

            Image face = Block(
                _card, "AddReward", new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(150f, 40f));
            face.rectTransform.anchoredPosition = new Vector2(-12f, 0f);
            face.color = new Color(0.10f, 0.16f, 0.24f, 0.98f);
            face.raycastTarget = true;
            var edge = face.gameObject.AddComponent<Outline>();
            edge.effectColor = new Color(GoalColor.r, GoalColor.g, GoalColor.b, 0.55f);
            edge.effectDistance = new Vector2(1f, -1f);
            _rewardButton = face.gameObject.AddComponent<Button>();
            _rewardButton.targetGraphic = face;
            _rewardButton.navigation = new Navigation { mode = Navigation.Mode.None };
            // Too poor to pay: keep the plate dark and dim the words. Unity's see-through disabled
            // tint let the gold outline shine through, which looked more pressable, not less.
            ColorBlock tint = _rewardButton.colors;
            tint.disabledColor = Color.white;
            _rewardButton.colors = tint;
            _rewardButton.onClick.AddListener(OnRewardClicked);
            // Narrower than the button, so "NEEDS 50 BANKED" shrinks a little instead of touching the edges.
            _rewardLabel = Text(face.rectTransform, "Label", new Vector2(10f, 0f), new Vector2(130f, 40f), 17f, CaptionColor, font);
            _rewardLabel.alignment = TextAlignmentOptions.Center;

            cardGo.SetActive(false);
        }

        /// <summary>A flat rectangle that ignores clicks unless the caller turns them on.</summary>
        static Image Block(RectTransform parent, string name, Vector2 min, Vector2 max, Vector2 pivot, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = min;
            rt.anchorMax = max;
            rt.pivot = pivot;
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = size;
            var image = go.AddComponent<Image>();
            image.raycastTarget = false;
            return image;
        }

        /// <summary>One line of text, measured from the parent's top left corner.</summary>
        static TextMeshProUGUI Text(
            RectTransform parent, string name, Vector2 topLeft, Vector2 size, float fontSize, Color color, TMP_FontAsset font)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = topLeft;
            rt.sizeDelta = size;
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
    }
}

using TitanOrbit.Audio;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TMPro;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Shows and plays match news on the client: the capital alarm, a capital falling, troops lost to a
    /// broken link, and the notes of newly linked planets.
    /// <para>
    /// Reads <see cref="MatchAlertFeed"/> once per frame. The banner is one dark cockpit card at the
    /// top centre, built in code like the other overlays. It never blocks clicks and never pauses play.
    /// Client presentation only; the server decides what happened.
    /// </para>
    /// </summary>
    public sealed class MatchAlertPresenter : MonoBehaviour
    {
        // --- Timing ---

        /// <summary>Shortest time between two sirens. An attack can last minutes, and constant noise is worse than none.</summary>
        const float SirenRepeatSeconds = 30f;

        /// <summary>How long the attack banner stays up after the last hit was reported.</summary>
        const float AttackBannerSeconds = 4.5f;

        /// <summary>How long a "capital has fallen" banner stays up. It is rarer and has more to read.</summary>
        const float TeamOutBannerSeconds = 8f;

        /// <summary>Fade time at both ends of a banner.</summary>
        const float FadeSeconds = 0.25f;

        /// <summary>
        /// Links are silent for this long after joining. Planets arrive over a few seconds, and each
        /// one would otherwise look like a brand new link.
        /// </summary>
        const float LinkNotesWarmupSeconds = 6f;

        /// <summary>How long truce news stays up.</summary>
        const float TruceBannerSeconds = 4.5f;

        // --- Look (same palette as the other cockpit overlays) ---

        /// <summary>Above the orbit menu (200), below loading (500), death (8500) and match end (9000).</summary>
        const int BannerSortingOrder = 240;

        static readonly Color PanelFill = new Color(0.012f, 0.016f, 0.028f, 0.92f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color DangerColor = new Color(0.95f, 0.48f, 0.28f, 1f);

        /// <summary>Troops an enemy lost. Cool colour, because it is good news for the viewer.</summary>
        static readonly Color EnemyLossColor = new Color(0.55f, 0.90f, 0.95f, 1f);

        static MatchAlertPresenter s_Instance;


        /// <summary>Usual distance from the top edge. Clears the speed gauges and the small numbers under them.</summary>
        const float BannerTop = 74f;

        CanvasGroup _group;
        RectTransform _cardRt;
        Image _rail;
        TextMeshProUGUI _caption;
        TextMeshProUGUI _headline;
        TextMeshProUGUI _body;
        PlanetShipFamilyConfig _names;

        /// <summary>Real time the current banner should be gone by. 0 = nothing showing.</summary>
        float _bannerUntil;

        /// <summary>True while the banner shows a fallen capital. Attack warnings wait for it to finish.</summary>
        bool _bannerIsTeamOut;

        float _nextSirenAt;
        float _inMatchSince;

        /// <summary>
        /// How long the shared total must stay still before the gift message shows. A teammate banks
        /// in many small beats, and one line for the whole haul reads better than twenty.
        /// </summary>
        const float GiftSettleSeconds = 1.2f;

        /// <summary>Shared total already announced. -1 until the first reading of a match.</summary>
        int _giftsShown;

        /// <summary>False until the total was read once. The total itself can be below 0.</summary>
        bool _giftsRead;

        /// <summary>Newest shared total, and when it last went up.</summary>
        int _giftsLatest;
        float _giftsChangedAt;

        /// <summary>Clears the static when entering Play without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => s_Instance = null;

        /// <summary>Creates the one presenter. Dedicated servers skip it: nobody is watching.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInstanceExists()
        {
#if !UNITY_SERVER
            if (s_Instance != null)
                return;
            var go = new GameObject("MatchAlertPresenter");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<MatchAlertPresenter>();
#endif
        }

        /// <summary>Drains the feed, then fades the banner.</summary>
        void Update()
        {
            // --- Only during a match with a ship ---
            bool inMatch = EcsGameBridge.IsNetworkInGame() && EcsGameBridge.HasLocalPlayerShip();
            if (!inMatch)
            {
                _inMatchSince = 0f;
                _nextSirenAt = 0f;
                _giftsRead = false;
                HideNow();
                // News from a match we are not in is worthless later, so throw it away.
                while (MatchAlertFeed.TryDequeue(out _)) { }
                return;
            }

            float now = Time.unscaledTime;
            if (_inMatchSince <= 0f)
                _inMatchSince = now;

            while (MatchAlertFeed.TryDequeue(out MatchAlert alert))
                Present(alert, now);

            WatchGifts(now);

            // --- Full-screen cards win ---
            // The knocked-out and victory cards tell the same story in full, and the banner
            // would show through behind them.
            if (PlayerEliminatedScreenController.IsShowing || MatchEndScreenController.IsShowing)
            {
                HideNow();
                return;
            }

            Fade(now);
        }

        /// <summary>
        /// Thanks the player when teammates use gems they gave away: "Gift used: +48 score" by their ship.
        /// <para>
        /// [NETCODE] Needs no message of its own. The total rides on the ship's replicated
        /// <see cref="ShipMatchStats"/>, so this only watches it go up.
        /// </para>
        /// </summary>
        void WatchGifts(float now)
        {
            if (!EcsGameBridge.TryGetLocalShipMatchStats(out ShipMatchStats stats))
                return;

            // First reading: a player who rejoins already has a total, and that is not news.
            if (!_giftsRead)
            {
                _giftsRead = true;
                _giftsShown = _giftsLatest = stats.GemsShared;
                return;
            }

            // The total also goes down, when this player uses a gift. That is not news, so the
            // shown number moves down with it and only gems going up are announced.
            if (stats.GemsShared < _giftsLatest)
                _giftsShown -= _giftsLatest - stats.GemsShared;
            else if (stats.GemsShared > _giftsLatest)
                _giftsChangedAt = now;
            _giftsLatest = stats.GemsShared;

            int fresh = _giftsLatest - _giftsShown;
            if (fresh <= 0 || now - _giftsChangedAt < GiftSettleSeconds)
                return;

            _giftsShown = _giftsLatest;
            if (WorldFloatingCountManager.Instance != null &&
                EcsGameBridge.TryGetLocalShipPresentationPosition(out Vector3 position))
            {
                WorldFloatingCountManager.Instance.ShowShipNotice(
                    EcsGameBridge.GetLocalNetworkId(), position,
                    "Gift used: +" + TeamCommanderRules.ScoreForGems(fresh) + " score",
                    TeamCommanderRules.QuartermasterMint);
            }

            // The same piano note a pickup of that size plays, so a big gift sounds big.
            AudioManager audio = AudioManager.GetOrFind();
            if (audio != null)
                audio.PlayGemCollectSound(fresh);
        }

        /// <summary>Sends one alert to the right mix of banner, number and sound.</summary>
        void Present(in MatchAlert alert, float now)
        {
            TeamId myTeam = EcsGameBridge.TryGetLocalShipState(out ShipState ship) ? ship.Team : TeamId.None;
            AudioManager audio = AudioManager.GetOrFind();

            switch (alert.Kind)
            {
                case MatchAlertKind.PlanetAttacked:
                    // Smaller planets only flash on the minimap (MinimapController asks the feed).
                    if (alert.IsCapital)
                        ShowCapitalAttacked(alert.PlanetId, audio, now);
                    break;

                case MatchAlertKind.TeamOut:
                    ShowTeamOut(alert, myTeam, audio, now);
                    break;

                case MatchAlertKind.LinkTroopsLost:
                    ShowTroopsLost(alert, myTeam, audio);
                    break;

                case MatchAlertKind.PlanetsLinked:
                    if (audio != null && alert.Team == myTeam && myTeam != TeamId.None &&
                        now - _inMatchSince >= LinkNotesWarmupSeconds)
                        audio.PlayPlanetNotes(alert.PlanetId, alert.PlanetIdB, alert.PlanetIdC);
                    break;

                case MatchAlertKind.Truce:
                    ShowTruce(alert, myTeam, audio, now);
                    break;

                case MatchAlertKind.PlayerTruce:
                    ShowPlayerTruce(alert, myTeam, audio, now);
                    break;
            }
        }

        /// <summary>
        /// News about a truce with one other player. An offer gets a banner here, unlike a team offer,
        /// because this player is the only one who can answer it.
        /// </summary>
        void ShowPlayerTruce(in MatchAlert alert, TeamId myTeam, AudioManager audio, float now)
        {
            string other = EcsGameBridge.GetCachedPlayerDisplayName(alert.PlanetId);
            bool byMe = alert.PlanetIdB == 1;
            bool byThem = alert.PlanetIdB == 2;
            // Never cover the news that a capital fell.
            bool mayShow = !(_bannerIsTeamOut && now < _bannerUntil);
            var phase = (TrucePhase)alert.Amount;

            // --- Sound --- The notes of both teams, like a truce between those teams.
            if (audio != null && (phase == TrucePhase.Active || (phase == TrucePhase.Offered && byThem)))
                audio.PlayPlanetNotes((int)myTeam, (int)ShipCommsTargets.ShipTeam(alert.PlanetId), 0);
            else if (audio != null && phase == TrucePhase.Ending && byThem)
                audio.PlayLinkLostSound();
            if (!mayShow)
                return;

            // --- Banner ---
            switch (phase)
            {
                case TrucePhase.Offered when byThem:
                    ShowBanner(
                        "TRUCE?", other + " offers you a truce", "Answer beside the minimap. It is only between you two.",
                        CaptionColor, TruceBannerSeconds, teamOut: false, now);
                    break;
                case TrucePhase.Active:
                    ShowBanner(
                        "TRUCE", "Truce with " + other, "You cannot hurt each other. Their team still can.",
                        EnemyLossColor, TruceBannerSeconds, teamOut: false, now);
                    break;
                case TrucePhase.Ending:
                    ShowBanner(
                        "TRUCE ENDING", "Truce with " + other + " is ending", "You can hurt each other in 10 seconds.",
                        DangerColor, TruceBannerSeconds, teamOut: false, now);
                    break;
                case TrucePhase.Declined when !byMe:
                    ShowBanner(
                        "NO TRUCE", byThem ? other + " said no" : "No truce with " + other, string.Empty,
                        CaptionColor, TruceBannerSeconds, teamOut: false, now);
                    break;
                case TrucePhase.Over:
                    ShowBanner(
                        "TRUCE OVER", "Truce with " + other + " is over", "They can hurt you again.",
                        DangerColor, TruceBannerSeconds, teamOut: false, now);
                    break;
            }
        }

        /// <summary>
        /// Truce news as a banner. Offers have their own row beside the minimap
        /// (<c>TruceCard</c>), so here an offer only makes a sound for the team that was asked.
        /// </summary>
        void ShowTruce(in MatchAlert alert, TeamId myTeam, AudioManager audio, float now)
        {
            var by = (TeamId)alert.PlanetId;
            bool mine = myTeam != TeamId.None && (alert.Team == myTeam || alert.OtherTeam == myTeam);
            string other = (alert.Team == myTeam ? alert.OtherTeam : alert.Team).ToColorName();
            string both = alert.Team.ToColorName() + " and " + alert.OtherTeam.ToColorName();
            // Never cover the news that a capital fell.
            bool mayShow = !(_bannerIsTeamOut && now < _bannerUntil);

            switch ((TrucePhase)alert.Amount)
            {
                case TrucePhase.Offered:
                    // The two teams' own notes, so an offer and the truce itself sound related.
                    if (audio != null && mine && by != myTeam)
                        audio.PlayPlanetNotes((int)alert.Team, (int)alert.OtherTeam, 0);
                    break;

                case TrucePhase.Active:
                    if (audio != null)
                        audio.PlayPlanetNotes((int)alert.Team, (int)alert.OtherTeam, 0);
                    if (mayShow)
                        ShowBanner(
                            "TRUCE",
                            mine ? "Truce with " + other : both + " made a truce",
                            mine ? "Ships and turrets hold fire. No capturing each other's planets."
                                : "They may be coming for you.",
                            EnemyLossColor, TruceBannerSeconds, teamOut: false, now);
                    break;

                case TrucePhase.Ending:
                    if (audio != null && mine)
                        audio.PlayLinkLostSound();
                    if (mayShow && mine)
                        ShowBanner(
                            "TRUCE ENDING",
                            "Truce with " + other + " is ending",
                            "Their ships and turrets can hurt you in 10 seconds.",
                            DangerColor, TruceBannerSeconds, teamOut: false, now);
                    break;

                case TrucePhase.Declined:
                    if (mayShow && mine && by != TeamId.None && by != myTeam)
                        ShowBanner(
                            "NO TRUCE", other + " said no", "Try again when someone else is winning.",
                            CaptionColor, TruceBannerSeconds, teamOut: false, now);
                    break;

                case TrucePhase.AlreadyAllied:
                    // This player asked for a truce that is not possible. Only they get this message.
                    if (audio != null)
                        audio.PlayLinkLostSound();
                    if (mayShow)
                    {
                        TeamId partner = TruceFeed.PartnerOf(by);
                        bool known = partner != TeamId.None;
                        if (by == myTeam)
                            ShowBanner(
                                "ONE ALLY AT A TIME",
                                "We can't ally with more than one team at a time",
                                known ? "End the truce with " + partner.ToColorName() + " first." : string.Empty,
                                DangerColor, TruceBannerSeconds, teamOut: false, now);
                        else
                            ShowBanner(
                                "ALREADY ALLIED",
                                by.ToColorName() + " is already allied with another team",
                                known ? "They have a truce with " + partner.ToColorName() + "." : string.Empty,
                                DangerColor, TruceBannerSeconds, teamOut: false, now);
                    }

                    break;

                case TrucePhase.Over:
                    if (mayShow)
                        ShowBanner(
                            "TRUCE OVER",
                            mine ? "Truce with " + other + " is over" : both + " are enemies again",
                            mine ? "Their ships and turrets will shoot you." : "Now is a good time to strike.",
                            mine ? DangerColor : EnemyLossColor, TruceBannerSeconds, teamOut: false, now);
                    break;
            }
        }

        /// <summary>Banner for as long as the attack lasts, and a siren at most every 30 seconds.</summary>
        void ShowCapitalAttacked(int planetId, AudioManager audio, float now)
        {
            if (now >= _nextSirenAt)
            {
                _nextSirenAt = now + SirenRepeatSeconds;
                if (audio != null)
                    audio.PlayCapitalSiren();
            }

            if (_bannerIsTeamOut && now < _bannerUntil)
                return;

            ShowBanner(
                "YOUR CAPITAL IS UNDER ATTACK",
                "Defend " + PlanetName(planetId),
                "If it falls, your team is out.",
                DangerColor, AttackBannerSeconds, teamOut: false, now);
        }

        /// <summary>A capital fell: bad news for its team, an opening for everyone else.</summary>
        void ShowTeamOut(in MatchAlert alert, TeamId myTeam, AudioManager audio, float now)
        {
            bool mine = alert.Team == myTeam;
            if (audio != null)
                audio.PlayCapitalFellSound(mine);

            string captor = alert.OtherTeam == TeamId.None ? "The enemy" : alert.OtherTeam.ToColorName();
            if (mine)
            {
                ShowBanner(
                    "YOUR CAPITAL HAS FALLEN",
                    captor + " captured it",
                    "Your team is out of this match.",
                    DangerColor, TeamOutBannerSeconds, teamOut: true, now);
                return;
            }

            string fallen = alert.Team.ToColorName();
            string body = alert.Amount <= 0
                ? "Protect your own capital."
                : alert.Amount == 1
                    ? "1 planet turned neutral. Go and claim it."
                    : alert.Amount + " planets turned neutral. Go and claim them.";
            ShowBanner(
                fallen.ToUpperInvariant() + " IS OUT",
                captor + " captured the " + fallen + " capital",
                body, alert.Team.ToColor(), TeamOutBannerSeconds, teamOut: true, now);
        }

        /// <summary>
        /// "-27 troops" over the planet that lost a link. Everyone sees it, because the attacker needs to
        /// learn that cutting the link worked. The sound only plays for our own planets and for ones on
        /// screen.
        /// </summary>
        void ShowTroopsLost(in MatchAlert alert, TeamId myTeam, AudioManager audio)
        {
            if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(
                    alert.PlanetId, out float3 position, out _, out PlanetState planet))
                return;

            bool mine = planet.Ownership == myTeam && myTeam != TeamId.None;
            var world = new Vector3(position.x, 0.4f, position.z);
            if (WorldFloatingCountManager.Instance != null)
            {
                WorldFloatingCountManager.Instance.ShowPlanetNotice(
                    alert.PlanetId, world, "-" + alert.Amount + " troops", mine ? DangerColor : EnemyLossColor);
            }

            if (audio != null && (mine || IsOnScreen(world)))
                audio.PlayLinkLostSound();
        }

        /// <summary>True when a world point is inside the main camera's picture.</summary>
        static bool IsOnScreen(Vector3 world)
        {
            Camera cam = Camera.main;
            if (cam == null)
                return false;
            Vector3 v = cam.WorldToViewportPoint(world);
            return v.z > 0f && v.x > 0f && v.x < 1f && v.y > 0f && v.y < 1f;
        }

        /// <summary>The same place name the planet's label and the minimap tip use.</summary>
        string PlanetName(int planetId)
        {
            if (_names == null)
                _names = PlanetShipFamilyConfig.LoadDefault();
            if (_names == null || !EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState planet))
                return "your home planet";
            string name = _names.GetPlanetDisplayName(planetId, planet.IsHomePlanet, planet.ShipFamilyConfigIndex);
            return string.IsNullOrEmpty(name) ? "your home planet" : name;
        }

        // --- Banner ---

        /// <summary>Fills the card and starts its timer. A repeat of the same news just extends it.</summary>
        void ShowBanner(
            string caption, string headline, string body, Color accent, float seconds, bool teamOut, float now)
        {
            EnsureBanner();
            _bannerIsTeamOut = teamOut;
            _bannerUntil = now + seconds;
            _rail.color = accent;
            _caption.color = Color.Lerp(accent, CaptionColor, 0.35f);

            // [UNITY] Setting TMP text rebuilds its mesh, so only touch a line that changed.
            if (_caption.text != caption) _caption.text = caption;
            if (_headline.text != headline) _headline.text = headline;
            if (_body.text != body) _body.text = body;

            if (!_group.gameObject.activeSelf)
            {
                _group.alpha = 0f;
                _group.gameObject.SetActive(true);
            }
        }

        /// <summary>Fades in, holds, fades out, then switches the card off so it costs nothing.</summary>
        void Fade(float now)
        {
            if (_group == null || !_group.gameObject.activeSelf)
                return;

            // A dead pilot still needs the alarm, so it moves below the countdown instead of over it.
            float below = DeathScreenController.OverlayBottom;
            _cardRt.anchoredPosition = new Vector2(0f, -Mathf.Max(BannerTop, below > 0f ? below + 12f : 0f));

            float target = now < _bannerUntil ? 1f : 0f;
            _group.alpha = Mathf.MoveTowards(_group.alpha, target, Time.unscaledDeltaTime / FadeSeconds);
            if (target <= 0f && _group.alpha <= 0f)
                HideNow();
        }

        /// <summary>Switches the card off at once.</summary>
        void HideNow()
        {
            _bannerUntil = 0f;
            _bannerIsTeamOut = false;
            if (_group != null && _group.gameObject.activeSelf)
                _group.gameObject.SetActive(false);
        }

        /// <summary>
        /// Builds the card the first time there is news: dark fill, a thin coloured rail on the left, and
        /// three lines of text. It has no raycaster, so clicks pass straight through.
        /// </summary>
        void EnsureBanner()
        {
            if (_group != null)
                return;

            var canvasGo = new GameObject("MatchAlertBanner");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = BannerSortingOrder;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            var card = new GameObject("Card", typeof(RectTransform));
            card.transform.SetParent(canvasGo.transform, false);
            var cardRt = (RectTransform)card.transform;
            cardRt.anchorMin = cardRt.anchorMax = new Vector2(0.5f, 1f);
            cardRt.pivot = new Vector2(0.5f, 1f);
            cardRt.anchoredPosition = new Vector2(0f, -BannerTop);
            cardRt.sizeDelta = new Vector2(640f, 124f);
            _cardRt = cardRt;
            _group = card.AddComponent<CanvasGroup>();
            _group.interactable = false;
            _group.blocksRaycasts = false;
            var fill = card.AddComponent<Image>();
            fill.color = PanelFill;
            fill.raycastTarget = false;

            var railGo = new GameObject("Rail", typeof(RectTransform));
            railGo.transform.SetParent(card.transform, false);
            var railRt = (RectTransform)railGo.transform;
            railRt.anchorMin = Vector2.zero;
            railRt.anchorMax = new Vector2(0f, 1f);
            railRt.pivot = new Vector2(0f, 0.5f);
            railRt.anchoredPosition = Vector2.zero;
            railRt.sizeDelta = new Vector2(4f, 0f);
            _rail = railGo.AddComponent<Image>();
            _rail.raycastTarget = false;

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            _caption = Line(card.transform, "Caption", -12f, 26f, 20f, CaptionColor, font);
            _caption.characterSpacing = 3f;
            _headline = Line(card.transform, "Headline", -38f, 44f, 36f, BodyColor, font);
            _body = Line(card.transform, "Body", -84f, 28f, 21f, new Color(BodyColor.r, BodyColor.g, BodyColor.b, 0.85f), font);

            card.SetActive(false);
        }

        /// <summary>One centred text line, <paramref name="top"/> units below the card's top edge.</summary>
        static TextMeshProUGUI Line(
            Transform parent, string name, float top, float height, float size, Color color, TMP_FontAsset font)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, top);
            rt.sizeDelta = new Vector2(-40f, height);

            var text = go.AddComponent<TextMeshProUGUI>();
            if (font != null)
                text.font = font;
            text.alignment = TextAlignmentOptions.Center;
            text.enableAutoSizing = true;
            text.fontSizeMin = 14f;
            text.fontSizeMax = size;
            text.fontSize = size;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.color = color;
            text.raycastTarget = false;
            return text;
        }
    }
}

using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using TitanOrbit.UI;
using TMPro;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace TitanOrbit.Game
{
    /// <summary>
    /// World-space prompt parked screen-above the local ship. Title, fleet, then what to do.
    /// An orbit ring talks about troops. A full hold adds "Next: Capture" and a Capture path.
    /// The ring of a truce partner's planet says that allied planets are not captured.
    /// A defense turret pad the hull is standing on talks about the turret being built and
    /// wins over the ring, because pads sit inside it.
    /// Client presentation only. It does not move troops or gems. The server still waits
    /// <see cref="PeopleTransportConstants.OrbitDwellBeforeTransferSeconds"/> after thrust
    /// and the trigger are released, and <see cref="PlanetaryDefenseConfig.depositRequireStillSeconds"/> after
    /// the hull is nearly stopped on a pad. This label counts those same waits locally.
    /// Paired with <see cref="ShipWorldNameplate"/> (that plate sits screen-below the hull).
    /// </summary>
    [DefaultExecutionOrder(67040)]
    public sealed class OrbitRingTroopPrompt : MonoBehaviour
    {
        // --- Layout ---
        // [TITAN-ORBIT] Top-down cameras read world +Y as "back onto the mesh". Screen-up
        // on the play plane (camera.up, Y flattened) is what looks higher. The nameplate
        // already owns screen-below, so this prompt uses the opposite side.

        /// <summary>Draws after ship nameplates (5002) if the two ever share a pixel.</summary>
        const int TextSortingOrder = 5010;

        /// <summary>
        /// Root scale before camera zoom. Title height in world units at level-1 camera
        /// height is about <see cref="TitleFontSize"/> × this (~5, a bit under twice a
        /// ship nameplate). <see cref="WorldFloatingCountManager.ResolveCameraZoomScale"/>
        /// grows it as the follow camera rises so the words stay this size on screen.
        /// </summary>
        const float WorldScale = 0.36f;

        /// <summary>First line, local TMP units.</summary>
        const float TitleFontSize = 14f;

        /// <summary>
        /// Fleet and bullet line, as a percent of the title size.
        /// Smaller than the action line so it reads as a caption, not a second headline.
        /// </summary>
        const int MidSizePercent = 58;

        /// <summary>How far the fleet and bullet line is pulled toward white, still the title hue.</summary>
        const float FleetToneTowardWhite = 0.5f;

        /// <summary>Action line, as a percent of the title size.</summary>
        const int SubtitleSizePercent = 84;

        /// <summary>Gap past the hull edge, in world units, after the text's own half-height.</summary>
        const float ClearancePastHull = 1.05f;

        /// <summary>Used until the hull footprint cache has measured this proxy.</summary>
        const float FallbackHullRadius = 1.15f;

        /// <summary>
        /// Local half-height until TMP has built a mesh. Two lines at
        /// <see cref="TitleFontSize"/>, so the first frame already clears the hull.
        /// </summary>
        const float FallbackLocalHalfHeight = 30f;

        /// <summary>How often a full ship rechecks which planet is nearest to capture.</summary>
        const float CaptureGuideRescanSeconds = 0.4f;

        const float OutlineWidth = 0.18f;
        const float FaceDilate = 0.08f;

        static readonly int RenderQueueOverlay = (int)RenderQueue.Overlay;
        static readonly Color SubtitleColor = new Color(0.9f, 0.94f, 1f, 1f);

        /// <summary>Color of <see cref="AllyMessage"/>. The same cool blue as the truce banner.</summary>
        static readonly Color AllyColor = new Color(0.55f, 0.90f, 0.95f, 1f);

        /// <summary>Orbit ring phase while the trigger is down. Shooting restarts the wait.</summary>
        const int PhaseFiring = 3;

        /// <summary>Second line is troops (orbit ring).</summary>
        const int KindTroops = 0;

        /// <summary>Second line is gems (defense pad).</summary>
        const int KindGems = 1;

        /// <summary>Second line says why no troops move here (orbit ring of a truce partner).</summary>
        const int KindAlly = 2;

        /// <summary>The message in an ally's orbit ring.</summary>
        const string AllyMessage = "We Don't Capture Allied Planets";

        static OrbitRingTroopPrompt _instance;
        static PlanetShipFamilyConfig _shipFamilyConfig;

        TextMeshPro _text;
        float _dwellSeconds;
        int _dwellPlanetId;
        bool _latchedUnload;
        bool _hasLatch;

        /// <summary>
        /// Last seen <see cref="ShipLoadoutState.NextRocketFireTime"/>. It moves when a rocket
        /// leaves the hull, which is when the server starts the wait over.
        /// </summary>
        double _seenRocketTime;

        /// <summary>How long the hull has been nearly stopped on the current pad.</summary>
        float _padStillSeconds;

        /// <summary>Planet of the pad the still-timer belongs to. 0 when moving.</summary>
        int _padPlanetId;

        /// <summary>Slot of that pad. -1 when moving.</summary>
        int _padSlot = -1;

        float _cachedLocalHalfHeight = FallbackLocalHalfHeight;

        int _shownKind = -1;
        int _shownPlanetId = int.MinValue;
        int _shownLevel = int.MinValue;
        int _shownFamilyIndex = int.MinValue;
        int _shownBulletBank = int.MinValue;
        int _shownPhase = int.MinValue;
        int _shownSecs = int.MinValue;
        int _shownPeople = int.MinValue;
        int _shownCapacity = int.MinValue;
        bool _shownUnload;
        string _shownName;
        string _shownFleet;
        string _shownBullet;
        string _shownNextCapture;
        int _shownBuildLevel = int.MinValue;

        /// <summary>Nearest planet a full troop ship should capture. 0 when the guide is off.</summary>
        static int s_guidePlanetId;

        /// <summary>Display name of <see cref="s_guidePlanetId"/>.</summary>
        static string s_guideName;

        float _guideScanTime = -999f;

        /// <summary>Time.time when the current guide planet was chosen. Drives the travel pulse.</summary>
        static float s_guideStartTime;

        /// <summary>
        /// True while the player is stowed or landed, so the path hides without resetting its clock.
        /// </summary>
        static bool s_guideHidden;

        /// <summary>
        /// This full hold already showed its hint. Stays set until troops drop below capacity,
        /// so the path does not immediately start again.
        /// </summary>
        bool _guideSpent;

        /// <summary>True while a capture hint is still inside the commander path window.</summary>
        public static bool HasCaptureGuide => s_guidePlanetId != 0 && !s_guideHidden;

        /// <summary>Planet the capture path points at.</summary>
        public static int CaptureGuidePlanetId => s_guidePlanetId;

        /// <summary>World name on the "Next: Capture" line.</summary>
        public static string CaptureGuidePlanetName => s_guideName;

        /// <summary>Seconds the current guide planet has been the target.</summary>
        public static float CaptureGuideAge =>
            s_guidePlanetId == 0 ? 0f : Mathf.Max(0f, Time.time - s_guideStartTime);

        /// <summary>
        /// Creates the one prompt after the first scene loads. Dedicated server builds
        /// skip this — there is no local ship to label.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInstanceExists()
        {
#if UNITY_SERVER
            return;
#else
            if (_instance != null)
                return;

            _instance = FindAnyObjectByType<OrbitRingTroopPrompt>();
            if (_instance != null)
                return;

            var go = new GameObject("OrbitRingTroopPrompt");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<OrbitRingTroopPrompt>();
#endif
        }

        /// <summary>Builds the billboard once. The object stays alive; we only hide the text.</summary>
        void Awake()
        {
            _instance = this;
            EnsureText();
            Hide();
        }

        /// <summary>Drops the static pointer when Play Mode exits or the object is destroyed.</summary>
        void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
            ClearCaptureGuide();
        }

        /// <summary>
        /// Each frame: a defense pad under the hull wins. Otherwise an orbit ring.
        /// Leaving either zone clears its wait so the next visit starts from the full time.
        /// </summary>
        void LateUpdate()
        {
#if UNITY_SERVER
            Hide();
            return;
#else
            // --- No local pilot (team select, death, disconnect) ---
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl() ||
                !EcsGameBridge.TryGetLocalShipState(out ShipState ship) ||
                ship.IsDead ||
                ship.AwaitingTeamSelection)
            {
                ResetDwell();
                ResetPadStill();
                ClearCaptureGuide();
                _guideSpent = false;
                Hide();
                return;
            }

            // Stowed in a turret, or fully docked on a moon — neither flow is running.
            // Hide the path without wiping its clock, so the hint can finish when they undock.
            bool fullyLanded = EcsGameBridge.TryGetLocalShipMoonDockState(out ShipMoonDockState moon) &&
                               moon.IsFullyLanded;
            if (PlanetaryDefenseTurretClientState.IsControlling || fullyLanded)
            {
                ResetDwell();
                ResetPadStill();
                s_guideHidden = true;
                Hide();
                return;
            }

            UpdateCaptureGuide(in ship);

            // --- Defense pad (inside the ring, more specific) ---
            if (TryGetShipWorld(out Vector3 shipWorld) &&
                PlanetaryDefenseVisualDriver.TryGetPadDepositCue(shipWorld, ship.Team, out var pad) &&
                EcsGameBridge.TryGetPlanetPoseByPlanetId(pad.PlanetId, out _, out _, out PlanetState padPlanet))
            {
                ResetDwell();
                ShowPadPrompt(in padPlanet, in pad);
                return;
            }

            ResetPadStill();

            if (!EcsGameBridge.TryGetLocalShipOrbitState(out ShipOrbitState orbit) ||
                !orbit.InOrbitRing ||
                orbit.OrbitPlanetId == 0)
            {
                ResetDwell();
                Hide();
                return;
            }

            // Moon landing uses the orbit station. Troop transfer is blocked the same way
            // on the server once landing progress leaves zero. Pad deposit already returned.
            if (moon.LandingProgress > 0.01f)
            {
                ResetDwell();
                Hide();
                return;
            }

            if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(
                    orbit.OrbitPlanetId, out _, out float planetScale, out PlanetState planet))
            {
                ResetDwell();
                Hide();
                return;
            }

            // --- Truce partner's planet ---
            // The server moves no troops here, so say why instead of counting down to nothing.
            if (TeamTruces.AtPeace(ship.Team, planet.Ownership, PlanetConnectionGraphSide.Client))
            {
                ResetDwell();
                ApplyText(in planet, KindAlly, 0, 0, 0, 0, false);
                PlaceAboveShip();
                return;
            }

            // Thrust is the server's "still flying" bit. Shooting takes the ship out of orbit
            // the same way, so either one starts the wait over.
            bool thrusting = !EcsGameBridge.TryGetLocalShipInput(out ShipInput input) || input.Thrust;
            bool firing = !thrusting && input.IsFireDown();
            bool unload = ResolveUnload(in ship, in planet, planetScale);

            bool rocketFired = false;
            if (EcsGameBridge.TryGetLocalShipLoadout(out ShipLoadoutState loadout) &&
                loadout.NextRocketFireTime != _seenRocketTime)
            {
                _seenRocketTime = loadout.NextRocketFireTime;
                rocketFired = true;
            }

            if (thrusting || firing || rocketFired || orbit.OrbitPlanetId != _dwellPlanetId)
                ResetDwell();

            int phase;
            int secs = 0;
            if (thrusting)
            {
                // Still driving through the annulus. The verb follows the planet right now.
                phase = 0;
            }
            else if (firing)
            {
                phase = PhaseFiring;
            }
            else
            {
                // Coasting or orbit-locked. Latch the verb for this visit so a planet
                // crossing the 50% line mid-wait does not swap Load and Unload.
                if (!_hasLatch || _dwellPlanetId != orbit.OrbitPlanetId)
                {
                    _hasLatch = true;
                    _latchedUnload = unload;
                    _dwellPlanetId = orbit.OrbitPlanetId;
                }

                _dwellSeconds += Time.deltaTime;
                float limit = PeopleTransportConstants.OrbitDwellBeforeTransferSeconds;
                if (_dwellSeconds < limit)
                {
                    phase = 1;
                    float remain = limit - _dwellSeconds;
                    secs = Mathf.Max(1, Mathf.CeilToInt(remain - 0.0001f));
                    unload = _latchedUnload;
                }
                else
                {
                    // Wait is over. The second line becomes troops aboard versus ship cap.
                    phase = 2;
                }
            }

            string nextCapture = null;
            if (phase == 2 &&
                ship.PeopleCapacity > 0 &&
                ship.CurrentPeople >= ship.PeopleCapacity)
                nextCapture = s_guideName;
            ApplyText(
                in planet, KindTroops, phase, secs,
                ship.CurrentPeople, ship.PeopleCapacity, unload, 0, nextCapture);
            PlaceAboveShip();
#endif
        }

        /// <summary>
        /// Gem lines for the pad under the hull. Moving (above the still-speed gate) says
        /// stop. Nearly stopped counts the same wait the server uses, then shows how full
        /// the current build rung is.
        /// </summary>
        void ShowPadPrompt(in PlanetState planet, in PlanetaryDefenseVisualDriver.PadDepositCue pad)
        {
            // Missing velocity counts as still moving so the countdown does not start blind.
            bool hasSpeed = EcsGameBridge.TryGetLocalShipVelocity(out Vector3 velocity);
            float speed = 0f;
            if (hasSpeed)
            {
                float x = velocity.x;
                float z = velocity.z;
                speed = Mathf.Sqrt(x * x + z * z);
            }

            bool moving = !hasSpeed || speed > pad.StillSpeed;
            if (moving || pad.PlanetId != _padPlanetId || pad.SlotIndex != _padSlot)
            {
                _padStillSeconds = 0f;
                _padPlanetId = moving ? 0 : pad.PlanetId;
                _padSlot = moving ? -1 : pad.SlotIndex;
            }

            int phase;
            int secs = 0;
            if (moving)
            {
                phase = 0;
            }
            else
            {
                _padStillSeconds += Time.deltaTime;
                float limit = Mathf.Max(0.05f, pad.StillSeconds);
                if (_padStillSeconds < limit)
                {
                    phase = 1;
                    float remain = limit - _padStillSeconds;
                    secs = Mathf.Max(1, Mathf.CeilToInt(remain - 0.0001f));
                }
                else
                {
                    phase = 2;
                }
            }

            ApplyText(in planet, KindGems, phase, secs, pad.GemCurrent, pad.GemCost, false, pad.TurretLevel);
            PlaceAboveShip();
        }

        /// <summary>Forgets the pad wait so the next disc starts the countdown over.</summary>
        void ResetPadStill()
        {
            _padStillSeconds = 0f;
            _padPlanetId = 0;
            _padSlot = -1;
        }

        /// <summary>
        /// Visual hull position when the proxy exists, so the test uses the same tile as the
        /// pad meshes. Falls back to the presentation pose before the proxy spawns.
        /// </summary>
        static bool TryGetShipWorld(out Vector3 position)
        {
            Transform hull = EcsWorldVisualizer.LocalPlayerShipVisualRoot;
            if (hull != null)
            {
                position = hull.position;
                return true;
            }

            return EcsGameBridge.TryGetLocalShipPresentationPosition(out position);
        }

        /// <summary>
        /// True when this visit drops troops. An enemy or unowned world always unloads.
        /// A friendly world unloads only while it is under the garrison line and the ship
        /// still has people aboard. Otherwise the visit loads from the planet's surplus.
        /// </summary>
        static bool ResolveUnload(in ShipState ship, in PlanetState planet, float planetScale)
        {
            bool friendly = ship.Team != TeamId.None && planet.Ownership == ship.Team;
            if (!friendly)
                return true;

            if (ship.CurrentPeople <= 0)
                return false;

            float bonus = PlanetConnectionGraphCache.GetStackedConnectionBonusFraction(planet.PlanetId);
            int maxPop = PlanetPopulationMath.GetEffectiveMaxPopulation(
                math.max(0.5f, planetScale),
                planet.PlanetLevel,
                bonus);
            return PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, maxPop);
        }

        /// <summary>
        /// Proper world name (Helios, Aetheris, …). Same catalog the planet label and
        /// minimap use, so the prompt does not invent a second title.
        /// </summary>
        static string ResolvePlanetName(in PlanetState planet)
        {
            if (_shipFamilyConfig == null)
                _shipFamilyConfig = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");

            if (_shipFamilyConfig != null)
            {
                string named = _shipFamilyConfig.GetPlanetDisplayName(
                    planet.PlanetId,
                    planet.IsHomePlanet,
                    planet.ShipFamilyConfigIndex);
                if (!string.IsNullOrEmpty(named))
                    return named;
            }

            return PlanetDisplayNames.Resolve(planet.PlanetId, planet.IsHomePlanet);
        }

        /// <summary>
        /// Ship-tree family for this world (Astro Eagle, Cosmic Shark, …).
        /// Same string the planet label prints after FLEET.
        /// </summary>
        static string ResolveFleetName(in PlanetState planet)
        {
            if (_shipFamilyConfig == null)
                _shipFamilyConfig = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
            if (_shipFamilyConfig == null)
                return string.Empty;

            return _shipFamilyConfig.GetFamilyDisplayName(
                planet.PlanetId,
                planet.IsHomePlanet,
                planet.ShipFamilyConfigIndex);
        }

        /// <summary>
        /// Gun rolled for this world (Fireballs, Rift, Laserbolt, …).
        /// Same string the planet label prints after GUN. A family can fire a different bank each match.
        /// </summary>
        static string ResolveBulletType(in PlanetState planet)
        {
            if (_shipFamilyConfig == null)
                _shipFamilyConfig = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
            if (_shipFamilyConfig == null)
                return string.Empty;

            return _shipFamilyConfig.GetPlanetBulletTypeName(
                planet.PlanetId,
                planet.IsHomePlanet,
                planet.ShipFamilyConfigIndex,
                planet.BulletBankIndex);
        }

        /// <summary>
        /// One middle line. Fleet and bullet type share the lighter title tone.
        /// Either half is dropped when that catalog misses.
        /// </summary>
        static string FormatFleetAndBullet(string fleetName, string bulletType, string lightHex)
        {
            bool hasFleet = !string.IsNullOrEmpty(fleetName);
            bool hasBullet = !string.IsNullOrEmpty(bulletType);
            if (hasFleet && hasBullet)
                return "<color=#" + lightHex + ">" + fleetName + " · " + bulletType + "</color>";
            if (hasFleet)
                return "<color=#" + lightHex + ">" + fleetName + "</color>";
            if (hasBullet)
                return "<color=#" + lightHex + ">" + bulletType + "</color>";
            return string.Empty;
        }

        /// <summary>A lighter or deeper shade of <paramref name="source"/>, same hue.</summary>
        static string ToneHex(Color source, float towardWhite, float towardBlack)
        {
            Color tone = source;
            if (towardWhite > 0f)
                tone = Color.Lerp(tone, Color.white, towardWhite);
            if (towardBlack > 0f)
                tone = Color.Lerp(tone, Color.black, towardBlack);
            tone.a = 1f;
            return ColorUtility.ToHtmlStringRGB(tone);
        }

        /// <summary>Clears the local wait. Once thrust and the trigger are up, the countdown starts over.</summary>
        void ResetDwell()
        {
            _dwellSeconds = 0f;
            _dwellPlanetId = 0;
            _hasLatch = false;
            _latchedUnload = false;
        }

        /// <summary>
        /// Rewrites the lines only when the words actually change. Assigning TMP text
        /// rebuilds the mesh and allocates the string, so a steady hover must not do that
        /// every frame. Title is the world name plus its level, then fleet and bullet type,
        /// then the action.
        /// </summary>
        void ApplyText(
            in PlanetState planet,
            int kind,
            int phase,
            int secs,
            int currentAmount,
            int maxAmount,
            bool unload,
            byte turretLevel = 0,
            string nextCaptureName = null)
        {
            EnsureText();
            if (_text == null)
                return;

            if (!_text.gameObject.activeSelf)
                _text.gameObject.SetActive(true);

            // Level, fleet, and gun can change while the hull sits on the same world.
            bool sameIdentity = _shownPlanetId == planet.PlanetId &&
                                _shownLevel == planet.PlanetLevel &&
                                _shownFamilyIndex == planet.ShipFamilyConfigIndex &&
                                _shownBulletBank == planet.BulletBankIndex &&
                                _shownName != null;
            string planetName;
            string fleetName;
            string bulletType;
            if (sameIdentity)
            {
                planetName = _shownName;
                fleetName = _shownFleet;
                bulletType = _shownBullet;
            }
            else
            {
                planetName = ResolvePlanetName(in planet);
                fleetName = ResolveFleetName(in planet);
                bulletType = ResolveBulletType(in planet);
            }

            if (sameIdentity &&
                _shownKind == kind &&
                _shownPhase == phase &&
                _shownSecs == secs &&
                _shownPeople == currentAmount &&
                _shownCapacity == maxAmount &&
                _shownUnload == unload &&
                _shownBuildLevel == turretLevel &&
                _shownNextCapture == nextCaptureName)
                return;

            _shownKind = kind;
            _shownPlanetId = planet.PlanetId;
            _shownLevel = planet.PlanetLevel;
            _shownFamilyIndex = planet.ShipFamilyConfigIndex;
            _shownBulletBank = planet.BulletBankIndex;
            _shownPhase = phase;
            _shownSecs = secs;
            _shownPeople = currentAmount;
            _shownCapacity = maxAmount;
            _shownUnload = unload;
            _shownName = planetName;
            _shownFleet = fleetName;
            _shownBullet = bulletType;
            _shownBuildLevel = turretLevel;
            _shownNextCapture = nextCaptureName;

            bool gems = kind == KindGems;
            int buildLevel = turretLevel <= 0 ? 1 : turretLevel + 1;
            string subtitle;
            if (kind == KindAlly)
            {
                subtitle = AllyMessage;
            }
            else if (phase == 0)
            {
                if (gems)
                    subtitle = turretLevel <= 0
                        ? "Stop to Build Turret"
                        : "Stop to Upgrade to Lv " + buildLevel;
                else
                    subtitle = unload ? "Stop to Unload Troops" : "Stop to Load Troops";
            }
            else if (phase == PhaseFiring)
            {
                subtitle = unload ? "Stop Firing to Unload Troops" : "Stop Firing to Load Troops";
            }
            else if (phase == 1)
            {
                if (gems)
                    subtitle = turretLevel <= 0
                        ? "Building Turret in.. " + secs + " secs"
                        : "Upgrading to Lv " + buildLevel + " in.. " + secs + " secs";
                else if (unload)
                    subtitle = "Unloading Troops in.. " + secs + " secs";
                else
                    subtitle = "Loading Troops in.. " + secs + " secs";
            }
            else
            {
                int current = Mathf.Max(0, currentAmount);
                int cap = Mathf.Max(0, maxAmount);
                int percent = cap > 0
                    ? Mathf.Clamp(Mathf.RoundToInt(100f * current / cap), 0, 100)
                    : 0;
                subtitle = gems
                    ? percent + "% (" + current + "/" + cap + " gems)"
                    : percent + "% (" + current + "/" + cap + " troops)";
            }

            Color team = planet.Ownership.ToColor();
            string hex = ColorUtility.ToHtmlStringRGB(team);
            string subHex = ColorUtility.ToHtmlStringRGB(kind == KindAlly ? AllyColor : SubtitleColor);
            string place = gems ? "Turret Pad" : "Orbit Ring";
            int level = Mathf.Max(1, planet.PlanetLevel);
            string nameWithLevel = string.IsNullOrEmpty(planetName)
                ? "Lv " + level
                : planetName + " Lv " + level;
            string title = nameWithLevel + " - " + place;
            string lightHex = ToneHex(team, FleetToneTowardWhite, 0f);
            string identity = FormatFleetAndBullet(fleetName, bulletType, lightHex);
            string body = "<color=#" + hex + ">" + title + "</color>";
            if (!string.IsNullOrEmpty(identity))
                body += "\n<size=" + MidSizePercent + "%>" + identity + "</size>";

            body += "\n<size=" + SubtitleSizePercent + "%><color=#" + subHex + ">" +
                    subtitle + "</color></size>";
            // Only under a full troop hold. Names the world the capture path is pointing at.
            if (!string.IsNullOrEmpty(nextCaptureName))
            {
                string captureHex = ColorUtility.ToHtmlStringRGB(ShipCommsCalloutGraphics.CaptureActionColor);
                body += "\n<size=" + SubtitleSizePercent + "%><color=#" + captureHex +
                        ">Next: Capture " + nextCaptureName + "</color></size>";
            }

            _text.text = body;
            _text.ForceMeshUpdate();

            float half = _text.textBounds.extents.y;
            if (half > 0.05f)
                _cachedLocalHalfHeight = half;
        }

        /// <summary>Turns the label off and forgets the last string so the next ring repaints.</summary>
        void Hide()
        {
            if (_text != null && _text.gameObject.activeSelf)
                _text.gameObject.SetActive(false);

            _shownKind = -1;
            _shownPlanetId = int.MinValue;
            _shownLevel = int.MinValue;
            _shownFamilyIndex = int.MinValue;
            _shownBulletBank = int.MinValue;
            _shownPhase = int.MinValue;
            _shownBuildLevel = int.MinValue;
            _shownNextCapture = null;
        }

        /// <summary>
        /// One capture hint per full troop hold. The planet is locked when the hold starts.
        /// The path then follows a commander order: full stroke, quieter ghost, then gone.
        /// Dropping below capacity arms the next hint.
        /// </summary>
        void UpdateCaptureGuide(in ShipState ship)
        {
            s_guideHidden = false;
            bool full = ship.PeopleCapacity > 0 && ship.CurrentPeople >= ship.PeopleCapacity;
            if (!full || ship.Team == TeamId.None)
            {
                ClearCaptureGuide();
                _guideSpent = false;
                return;
            }

            if (_guideSpent)
                return;

            // Already pointing. Keep that planet until the window ends or we own it.
            if (s_guidePlanetId != 0)
            {
                float age = Mathf.Max(0f, Time.time - s_guideStartTime);
                bool known = EcsGameBridge.TryGetPlanetStateByPlanetId(
                    s_guidePlanetId, out PlanetState locked);
                // A truce started with its owner. Drop it and point at another planet.
                if (known && TeamTruces.AtPeace(
                        ship.Team, locked.Ownership, PlanetConnectionGraphSide.Client))
                {
                    ClearCaptureGuide();
                    return;
                }

                bool captured = known && locked.Ownership == ship.Team;
                bool expired = !ShipCommsCalloutGraphics.TryResolvePathPresentation(
                    age,
                    ShipCommsCalloutGraphics.CalloutChipLifetimeSeconds,
                    ShipCommsCalloutGraphics.CommanderPathLingerSeconds,
                    out _,
                    out _,
                    out _);
                if (captured || expired)
                {
                    ClearCaptureGuide();
                    _guideSpent = true;
                }

                return;
            }

            // No target yet. Recheck on a short timer so a full ship is not walking the planet list every frame.
            if (Time.unscaledTime - _guideScanTime < CaptureGuideRescanSeconds)
                return;
            _guideScanTime = Time.unscaledTime;

            Vector3 from;
            Transform hull = EcsWorldVisualizer.LocalPlayerShipVisualRoot;
            if (hull != null)
                from = hull.position;
            else if (!EcsGameBridge.TryGetLocalShipPresentationPosition(out from))
                return;

            if (!EcsGameBridge.TryGetNearestCapturablePlanet(
                    ship.Team, from, out int planetId, out _, out _))
                return;

            s_guidePlanetId = planetId;
            s_guideStartTime = Time.time;
            s_guideName = "a planet";
            if (EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState target))
            {
                string named = ResolvePlanetName(in target);
                if (!string.IsNullOrEmpty(named))
                    s_guideName = named;
            }
        }

        /// <summary>Drops the capture path and the "Next: Capture" sentence.</summary>
        void ClearCaptureGuide()
        {
            s_guidePlanetId = 0;
            s_guideName = null;
            s_guideStartTime = 0f;
            s_guideHidden = false;
        }

        /// <summary>
        /// Centers the block on screen-up, far enough that the lower line clears the hull.
        /// Theatrical orbit billboards toward the camera; gameplay stays flat for the top-down lens.
        /// </summary>
        void PlaceAboveShip()
        {
            if (_text == null)
                return;

            Transform hull = EcsWorldVisualizer.LocalPlayerShipVisualRoot;
            Vector3 center;
            float radius = FallbackHullRadius;
            if (hull != null)
            {
                center = hull.position;
                if (ShipWeaponProxyRegistry.TryGetCachedHullFootprint(
                        hull, out float xzRadius, out Vector3 localCenter))
                {
                    center = hull.TransformPoint(localCenter);
                    radius = Mathf.Max(FallbackHullRadius * 0.45f, xzRadius);
                }
            }
            else if (!EcsGameBridge.TryGetLocalShipPresentationPosition(out center))
            {
                Hide();
                return;
            }

            Camera cam = Camera.main;
            Vector3 screenUp = ScreenUpOnPlayPlane(cam);
            // Zoom matches damage numbers and comms chips: higher camera, larger world type,
            // same size on screen. Level 1 stays at WorldScale.
            float zoom = Mathf.Max(1f, WorldFloatingCountManager.ResolveCameraZoomScale());
            float scale = WorldScale * zoom;
            _text.transform.localScale = new Vector3(scale, -scale, scale);
            float halfText = Mathf.Max(0.8f, _cachedLocalHalfHeight * scale);
            float clearance = radius + halfText + ClearancePastHull * zoom;
            Vector3 pos = center + screenUp * clearance;
            pos.y = center.y + 0.12f;

            bool theatrical = TheatricalWorldSpaceLabelRotation.IsTheatricalEngaged();
            Quaternion rot = theatrical
                ? TheatricalWorldSpaceLabelRotation.BillboardRotationFacingCamera()
                : TheatricalWorldSpaceLabelRotation.GameplayTopDownLocalRotation;
            _text.transform.SetPositionAndRotation(pos, rot);
        }

        /// <summary>
        /// Screen-up flattened onto the play plane. A pure world-+Y lift still sits on the
        /// hull when the camera is looking straight down.
        /// </summary>
        static Vector3 ScreenUpOnPlayPlane(Camera cam)
        {
            if (cam == null)
                return Vector3.forward;

            Vector3 dir = cam.transform.up;
            dir.y = 0f;
            if (dir.sqrMagnitude < 1e-8f)
                dir = Vector3.ProjectOnPlane(-cam.transform.forward, Vector3.up);
            if (dir.sqrMagnitude < 1e-8f)
                return Vector3.forward;
            return dir.normalized;
        }

        /// <summary>One world-space TMP, centered, with a dark outline so it reads on planets and space.</summary>
        void EnsureText()
        {
            if (_text != null)
                return;

            // Reuse the child after a script reload so a second label is not spawned on top.
            Transform existing = transform.Find("OrbitRingTroopPromptText");
            GameObject go = existing != null
                ? existing.gameObject
                : new GameObject("OrbitRingTroopPromptText");
            if (existing == null)
                go.transform.SetParent(transform, false);

            _text = go.GetComponent<TextMeshPro>();
            if (_text == null)
                _text = go.AddComponent<TextMeshPro>();
            _text.font = ResolveFont();
            _text.fontSize = TitleFontSize;
            _text.alignment = TextAlignmentOptions.Center;
            _text.richText = true;
            _text.enableWordWrapping = false;
            _text.overflowMode = TextOverflowModes.Overflow;
            _text.lineSpacing = 12f;
            _text.color = Color.white;
            _text.rectTransform.sizeDelta = new Vector2(36f, 8f);

            Material mat = _text.fontMaterial;
            if (mat != null)
            {
                mat.EnableKeyword("OUTLINE_ON");
                if (mat.HasProperty("_OutlineColor"))
                    mat.SetColor("_OutlineColor", new Color(0f, 0f, 0f, 0.9f));
                if (mat.HasProperty("_OutlineWidth"))
                    mat.SetFloat("_OutlineWidth", OutlineWidth);
                if (mat.HasProperty("_FaceDilate"))
                    mat.SetFloat("_FaceDilate", FaceDilate);
                mat.renderQueue = RenderQueueOverlay;
                if (mat.HasProperty("_ZTestMode"))
                    mat.SetFloat("_ZTestMode", 8f);
            }

            var renderer = _text.GetComponent<Renderer>();
            if (renderer != null)
            {
                renderer.sortingOrder = TextSortingOrder;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            }
        }

        /// <summary>Same fallback chain as ship nameplates, so a missing Resources font still draws in the editor.</summary>
        static TMP_FontAsset ResolveFont()
        {
            if (TMP_Settings.defaultFontAsset != null)
                return TMP_Settings.defaultFontAsset;

            var fallback = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF - Fallback");
            if (fallback != null)
                return fallback;

#if UNITY_EDITOR
            return UnityEditor.AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(
                "Assets/TextMesh Pro/Resources/Fonts & Materials/LiberationSans SDF - Fallback.asset");
#else
            return null;
#endif
        }
    }
}

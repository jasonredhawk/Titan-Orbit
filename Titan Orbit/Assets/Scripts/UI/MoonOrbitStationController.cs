using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Shows/hides the moon orbit station menu when the local ship lands on a friendly gem moon.
    /// Opens <see cref="OrbitStationUI"/> with the docked store planet and the team's home planet id
    /// (needed for Bank / contributed-gem RPC polls). Client-only presentation controller.
    /// Orbit Menu chrome + every planet-family GEAR grid are built on the join loading
    /// screen (<see cref="OrbitStationUI.TickJoinLoadWarmup"/>). This controller only
    /// ticks <see cref="OrbitStationUI.TickIdleOrbitMenuCache"/> as a leftover if that
    /// warmup timed out. Landing must not construct widgets — that made the approach hitch.
    /// During the 0.5s cinematic delay this controller ticks
    /// <see cref="OrbitStationUI.TickLandedMoonTreePrepare"/> so the shared upgrade tree
    /// swaps to this moon's hull screenshots while the overlay is still hidden.
    /// <para>
    /// [TITAN-ORBIT] Deposit intent stays on while truly docked. Failed ECS reads and brief
    /// <c>LandingProgress</c> dips use hysteresis — they must not call <see cref="HideMenuImmediate"/>
    /// (that cleared <see cref="MoonOrbitClientState.WantDepositGems"/> and silenced server deposits
    /// + SFX in both Editor and Windows).
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(50)]
    public class MoonOrbitStationController : MonoBehaviour
    {
        /// <summary>Seconds after landing completes before the orbit menu appears (cinematic pause).</summary>
        const float MenuDelayAfterLandingSeconds = 0.5f;

        /// <summary>
        /// Consecutive bad dock frames required before hide while a dock session is active.
        /// Prevents one-frame LandingProgress / planet-cache gaps from killing deposit.
        /// </summary>
        const float UndockHysteresisSeconds = 0.75f;

        /// <summary>
        /// In-game frames to wait after join Instantiates before leftover Orbit Menu
        /// caching. Join warmup already ran on the loading screen; this delay only
        /// protects first flight if that warmup timed out incomplete.
        /// </summary>
        const int IdleCacheMinInGameFrames = 90;

        /// <summary>
        /// [UNITY] Ensures one controller exists after scene load so moon dock can open the store
        /// without a scene-placed prefab.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            // --- Ensure setup ---
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (FindFirstObjectByType<MoonOrbitStationController>() != null)
                return;
            var go = new GameObject("MoonOrbitStationController");
            DontDestroyOnLoad(go);
            go.AddComponent<MoonOrbitStationController>();
        }

        /// <summary>Cached orbit UI instance (created on first dock).</summary>
        OrbitStationUI _ui;

        /// <summary>Time.time when landing first hit the complete threshold; -1 when not docked.</summary>
        float _landingCompleteTime = -1f;

        /// <summary>True while ShowFromEcs has opened the menu for this dock session.</summary>
        bool _menuVisible;

        /// <summary>
        /// When &gt; 0, first observed soft-undock / read-fail at this <see cref="Time.time"/>.
        /// Hard leave (thrust / dead) bypasses hysteresis.
        /// </summary>
        float _undockPendingSince = -1f;

        /// <summary>Last known docked moon planet id while this dock session is active.</summary>
        int _latchedMoonPlanetId;

        /// <summary>Last known home planet id for Bank RPC while this dock session is active.</summary>
        int _latchedHomePlanetId;

        /// <summary>
        /// Each frame: while flying, cache Orbit Menus for every known planet; if the ship is
        /// fully landed on a friendly moon (and not thrusting), paint this moon's tree
        /// screenshots during the cinematic pause, then open the overlay; otherwise hide
        /// and clear deposit intent.
        /// </summary>
        void Update()
        {
            // --- Per-frame dock / menu gate ---
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (!EcsGameBridge.IsNetworkInGame())
            {
                HideMenuImmediate();
                return;
            }

            // --- Hard leave: thrust always undocks ---
            if (EcsGameBridge.TryGetLocalShipInput(out var input) && input.Thrust)
            {
                HideMenuImmediate();
                return;
            }

            // --- Planetary defense turret possession — never open Orbit Menu on the pad ---
            // [TITAN-ORBIT] Server also clears ShipMoonDockState while controlling; this is a
            // client belt-and-suspenders so a late ghost blip cannot flash the store UI.
            if (PlanetaryDefenseTurretClientState.IsControlling)
            {
                HideMenuImmediate();
                return;
            }

            // Idle theatrical: the bot brain is landing to bank gems. The store
            // overlay stays shut. HideMenuImmediate would also clear deposit intent
            // and stop the transfer the brain just started.
            if (CameraFollowEcs.Instance != null &&
                CameraFollowEcs.Instance.IsIdleTheatricalAutopilot)
            {
                if (_menuVisible)
                {
                    if (_ui != null)
                        _ui.Hide();
                    _menuVisible = false;
                }

                _landingCompleteTime = -1f;
                _undockPendingSince = -1f;
                return;
            }

            // --- Resolve living local ship (tagged path works during GhostSpawnBacklog) ---
            if (!EcsGameBridge.TryGetLocalShipState(out var ship))
            {
                // Read miss — keep deposit while a dock session is active.
                if (_menuVisible || _landingCompleteTime >= 0f)
                {
                    MaybeHideAfterHysteresis();
                    return;
                }

                return;
            }

            if (ship.Team == TeamId.None || ship.AwaitingTeamSelection || ship.IsDead)
            {
                HideMenuImmediate();
                return;
            }

            // --- Moon dock component ---
            if (!EcsGameBridge.TryGetLocalShipMoonDockState(out var moonDock))
            {
                if (_menuVisible || _landingCompleteTime >= 0f)
                {
                    MaybeHideAfterHysteresis();
                    return;
                }

                MaybeTickIdleOrbitMenuCache(inDockZone: false);
                return;
            }

            // Hard undock: moon cleared.
            if (moonDock.MoonPlanetId == 0)
            {
                HideMenuImmediate();
                MaybeTickIdleOrbitMenuCache(inDockZone: false);
                return;
            }

            // [TITAN-ORBIT] Do not build Orbit Menu widgets in the dock zone. That was the
            // laggy landing. Caching happens only while flying (MaybeTickIdleOrbitMenuCache).

            // Soft undock: landing progress dipped — hysteresis while session active.
            if (moonDock.LandingProgress < GemEconomyConstants.MoonLandingCompleteThreshold)
            {
                if (_menuVisible || _landingCompleteTime >= 0f)
                {
                    MaybeHideAfterHysteresis();
                    return;
                }

                return;
            }

            _latchedMoonPlanetId = moonDock.MoonPlanetId;

            // --- Friendly ownership ---
            if (!EcsGameBridge.TryGetPlanetStateByPlanetId(moonDock.MoonPlanetId, out var planet))
            {
                if (_menuVisible || _landingCompleteTime >= 0f)
                {
                    MaybeHideAfterHysteresis();
                    return;
                }

                return;
            }

            if (planet.Ownership != ship.Team)
            {
                HideMenuImmediate();
                return;
            }

            // Still docked — cancel pending soft-undock.
            _undockPendingSince = -1f;

            // --- First frame of completed landing: start timer + apply auto-deposit once ---
            if (_landingCompleteTime < 0f)
            {
                _landingCompleteTime = Time.time;
                bool autoDeposit = PlayerPrefs.GetInt(
                    OrbitDockSidebarPanelUI.AutoDepositGemsPrefsKey,
                    OrbitDockSidebarPanelUI.AutoDepositGemsDefaultEnabled) != 0;
                MoonOrbitRpcClient.SetWantDepositGems(autoDeposit);
                GetOrCreateUi();
            }

            int homePlanetId = ResolveHomePlanetId(ship.Team, planet, moonDock.MoonPlanetId);
            _latchedHomePlanetId = homePlanetId;

            // --- Hidden screenshot swap ---
            // [TITAN-ORBIT] The shared 24-node tree still shows the last (or warmup)
            // family's thumbs until we paint this moon. Do that during the delay so
            // Show is a fade-in, not a 24-texture hitch.
            if (!_menuVisible)
                GetOrCreateUi().TickLandedMoonTreePrepare(moonDock.MoonPlanetId, homePlanetId);

            bool shouldShow = Time.time >= _landingCompleteTime + MenuDelayAfterLandingSeconds;
            if (shouldShow && !_menuVisible)
            {
                GetOrCreateUi().ShowFromEcs(moonDock.MoonPlanetId, homePlanetId);
                _menuVisible = true;
            }
            else if (!shouldShow && _menuVisible)
            {
                HideMenuImmediate();
            }
        }

        /// <summary>
        /// Starts/continues soft-undock hysteresis. Only hides after
        /// <see cref="UndockHysteresisSeconds"/> of consecutive bad dock frames.
        /// </summary>
        void MaybeHideAfterHysteresis()
        {
            if (_landingCompleteTime < 0f && !_menuVisible)
                return;

            if (_undockPendingSince < 0f)
                _undockPendingSince = Time.time;

            if (Time.time - _undockPendingSince < UndockHysteresisSeconds)
                return;

            HideMenuImmediate();
        }

        /// <summary>
        /// Closes the orbit UI, clears the landing timer, and turns off deposit intent so gems
        /// stop transferring once the player leaves the dock.
        /// </summary>
        void HideMenuImmediate()
        {
            // --- HideMenuImmediate ---
            _undockPendingSince = -1f;
            MoonOrbitRpcClient.SetWantDepositGems(false);
            _landingCompleteTime = -1f;
            _latchedMoonPlanetId = 0;
            _latchedHomePlanetId = 0;
            if (!_menuVisible)
                return;
            if (_ui != null)
                _ui.Hide();
            _menuVisible = false;
        }

        /// <summary>
        /// Leftover Orbit Menu cache while the ship is flying. Join Team already waited
        /// on loading-screen warmup; this only runs if that warmup timed out.
        /// Skips during join Instantiates and during any dock / landing so approach stays smooth.
        /// </summary>
        /// <param name="inDockZone">True when <c>ShipMoonDockState.MoonPlanetId</c> is set.</param>
        void MaybeTickIdleOrbitMenuCache(bool inDockZone)
        {
            // --- Idle cache gate ---
            // [TITAN-ORBIT] Landing used to Instantiates the tree and store on approach frames.
            // Join warmup now builds those under the loading overlay. Flight cache is leftover only.
            if (OrbitStationUI.Instance != null && OrbitStationUI.Instance.IsJoinLoadWarmupComplete)
                return;
            if (inDockZone)
                return;
            if (_menuVisible || _landingCompleteTime >= 0f)
                return;
            if (ClientJoinSettleCache.Settling || ClientJoinSettleCache.ShouldSkipMapBodyQueries)
                return;
            if (ClientJoinSettleCache.InGameFrames < IdleCacheMinInGameFrames)
                return;
            if (!EcsGameBridge.TryGetLocalShipState(out var ship))
                return;
            if (ship.Team == TeamId.None || ship.AwaitingTeamSelection || ship.IsDead)
                return;

            int homePlanetId = 0;
            EcsGameBridge.TryGetHomePlanetIdForTeam(ship.Team, out homePlanetId);
            GetOrCreateUi().TickIdleOrbitMenuCache(homePlanetId, homePlanetId);
        }

        /// <summary>
        /// Returns the cached <see cref="OrbitStationUI"/>, creating the empty host on first use.
        /// Widget construction is deferred to join-load warmup / leftover idle cache so
        /// GetOrCreate itself stays cheap.
        /// </summary>
        OrbitStationUI GetOrCreateUi()
        {
            if (_ui == null)
                _ui = OrbitStationUI.GetOrCreate();
            return _ui;
        }

        /// <summary>
        /// Resolves the team's home planet id for Bank / store spending.
        /// Prefers <see cref="EcsGameBridge.TryGetHomePlanetIdForTeam"/> (replicated IsHomePlanet);
        /// if that fails while docked on the home moon, uses the docked planet id as a fallback.
        /// </summary>
        static int ResolveHomePlanetId(TeamId team, in PlanetState dockedPlanet, int dockedPlanetId)
        {
            // [TITAN-ORBIT] HomePlanetTag is server-only — querying it on the client always returned 0.
            if (EcsGameBridge.TryGetHomePlanetIdForTeam(team, out int homePlanetId) && homePlanetId > 0)
                return homePlanetId;

            if (dockedPlanet.IsHomePlanet && dockedPlanetId > 0)
                return dockedPlanetId;

            return 0;
        }
    }
}

using System.Collections.Generic;
using TitanOrbit;
using TitanOrbit.Audio;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// [HYBRID] Client-side floating +/- popups driven by replicated ECS state deltas
    /// and immediate combat hooks.
    /// Compares per-frame snapshots of ship gems/people/health. Asteroid bullet HitRpc floats
    /// use <see cref="TryNotifyLocalAsteroidBulletHit"/> with server <c>AsteroidHealthAfter</c>
    /// (never ghost − damage) and park on the asteroid proxy. Ship bullet HitRpc floats use
    /// <see cref="TryNotifyShipBulletHit"/> (actual hull loss, accumulated on
    /// <see cref="FloatingCountChannel.DamageShipOrDrone"/>). Cannon lasers have no HitRpc —
    /// <see cref="TryNotifyLaserBeamSlice"/> is the presentation hook from
    /// <see cref="CannonLaserBeamVisual"/> (same ship / asteroid channels, optimistic HP so
    /// <see cref="PollShips"/> / <see cref="PollAsteroids"/> do not double-count).
    /// Asteroids are seed-hydrated — the beam must pass the clipped rock entity,
    /// not a <c>TargetGhostId</c> (those stay 0 on map bodies).
    /// <see cref="PollShips"/> / <see cref="PollAsteroids"/> remain fallbacks for rams / mines.
    /// Delegates display to <see cref="WorldFloatingCountManager"/>.
    /// Runs on main thread in Update.
    /// <para>
    /// People load/unload floats are owned by <see cref="PeopleTransportVfxDriver"/> (sphere leave/consume).
    /// Asteroid health polling walks hybrid map-body proxies only — never a full asteroid
    /// <c>ToEntityArray</c> — so it still works under session-long <see cref="ClientJoinSettleCache.TransformQuarantine"/>.
    /// </para>
    /// <para>
    /// Gem-deposit audio follows the <b>server</b> metronome via ghosted
    /// <see cref="ShipDepositFeedback.BeatSequence"/> (moon orbit and turret-pad deposits).
    /// Local beats use <see cref="TickLocalDepositMetronome"/> (tagged ship read). Remotes use
    /// <see cref="TickRemoteGemDepositMetronomes"/> only while both hulls are fully landed on the
    /// same moon. Each beat uses the server <see cref="ShipDepositFeedback.LastChunkAmount"/> for
    /// pitch. Moon-orbit also notifies Orbit Menu Ship/Bank so UI stays locked to real deposits.
    /// </para>
    /// </summary>
    public class EcsFloatingCountPresenter : MonoBehaviour
    {
        /// <summary>
        /// Live presenter instance — <see cref="BulletVfxDriver"/> calls
        /// <see cref="TryNotifyLocalAsteroidBulletHit"/> on HitRpc so mining floats use
        /// server <c>AsteroidHealthAfter</c> (not lagging ghost Health).
        /// </summary>
        public static EcsFloatingCountPresenter Active { get; private set; }

        /// <summary>Per-ship last-known values for delta detection — keyed by <see cref="GhostOwner.NetworkId"/>.</summary>
        struct ShipSnapshot
        {
            public int People;
            public float Gems;
            public float Health;
            public bool IsDead;
            public int ShipLevel;
            /// <summary>
            /// Last observed <see cref="ShipDepositFeedback.BeatSequence"/> for this remote ship.
            /// Advances → one remote deposit SFX tick (server-driven).
            /// </summary>
            public uint LastDepositBeatSequence;
            /// <summary>Last observed <see cref="ShipBurnOverTimeState.TickSequence"/> for DoT floats.</summary>
            public uint LastBurnTickSequence;
        }

        readonly Dictionary<int, ShipSnapshot> _ships = new Dictionary<int, ShipSnapshot>();
        readonly Dictionary<int, float> _planetGems = new Dictionary<int, float>();
        /// <summary>
        /// Tracked asteroid HP for floats — may be optimistic (below ghost Health) after local bullet hits.
        /// </summary>
        readonly Dictionary<Entity, float> _asteroidHealth = new Dictionary<Entity, float>();
        /// <summary>
        /// Unscaled-time deadline while optimistic HP may stay below ghost Health.
        /// After expiry, <see cref="PollAsteroids"/> snaps back up so a missed server hit cannot
        /// leave “HP Left: 0” forever on a living rock.
        /// </summary>
        readonly Dictionary<Entity, float> _asteroidOptimisticUntil = new Dictionary<Entity, float>();
        /// <summary>
        /// Scratch for <see cref="EcsWorldVisualizer.CopyLiveProxyEntities"/> — reused each frame to avoid GC.
        /// </summary>
        readonly List<Entity> _proxyEntityScratch = new List<Entity>(512);
        /// <summary>Asteroids seen this PollAsteroids pass — reused (was <c>new HashSet</c> every frame).</summary>
        readonly HashSet<Entity> _asteroidSeenScratch = new HashSet<Entity>();
        /// <summary>Stale asteroid keys to remove — reused (was <c>new List</c> on prune).</summary>
        readonly List<Entity> _asteroidStaleScratch = new List<Entity>(64);
        /// <summary>Scooped crystals this frame — reused so collect SFX does not allocate.</summary>
        readonly List<GemCollectSfxBuffer.Event> _gemSfxScratch = new List<GemCollectSfxBuffer.Event>(16);
        /// <summary>Same ship + tint scoops summed into one sting.</summary>
        readonly List<GemCollectSfxBucket> _gemSfxBuckets = new List<GemCollectSfxBucket>(8);

        struct GemCollectSfxBucket
        {
            public int NetworkId;
            public byte Tint;
            public float Amount;
        }
        /// <summary>Skip delta popups on first frame after connect — avoids spurious +N from baseline.</summary>
        bool _primed;

        /// <summary>
        /// Deaths waiting on <see cref="ShipDeathVfxState"/> — that ghost word can arrive a tick
        /// after <see cref="ShipState.IsDead"/>. Dropped if the killer id never shows up.
        /// </summary>
        readonly List<PendingKillCredit> _pendingKillCredits = new List<PendingKillCredit>(4);

        struct PendingKillCredit
        {
            public int VictimNetworkId;
            public float GiveUpAt;
            public uint BaselinePacked;
            public int BaselineSource;
            public byte BaselineKind;
            public byte BaselineHasPos;
        }

        /// <summary>How long to wait for the killer id after the hull flips dead.</summary>
        const float KillCreditResolveSeconds = 0.85f;

        static readonly Color KillCreditKillerColor = new Color(1f, 0.93f, 0.62f, 1f);
        static readonly Color KillCreditVictimColor = new Color(1f, 0.55f, 0.48f, 1f);

        /// <summary>
        /// Last consumed <see cref="ShipDepositFeedback.BeatSequence"/> for the local ship.
        /// 0 means “not primed yet” — first observed sequence is latched without playing (join mid-deposit).
        /// </summary>
        uint _localDepositBeatSequence;

        /// <summary>True after the first local feedback sample this in-game session.</summary>
        bool _localDepositBeatPrimed;

        /// <summary>Last known local cargo — seeded from ghost; estimated down on each server beat.</summary>
        float _cachedLocalGems = -1f;

        /// <summary>Last known local team for deposit floating-count tint.</summary>
        TeamId _cachedLocalTeam = TeamId.None;

        /// <summary>
        /// How long optimistic bullet HP may lag under replicated Health before we trust the ghost again.
        /// Asteroid ghosts use a low MaxSendRate — keep this above one snapshot interval.
        /// </summary>
        const float AsteroidOptimisticHoldSeconds = 1.25f;

        /// <summary>
        /// How long HitRpc / burn-tick hull estimates may sit below ghost Health before we
        /// accept a snapshot heal. Same idea as <see cref="AsteroidOptimisticHoldSeconds"/>.
        /// </summary>
        const float ShipOptimisticHoldSeconds = 1.25f;

        /// <summary>
        /// Optimistic hull after a HitRpc / burn tick, keyed by NetworkId. May sit below
        /// ghost Health until the snapshot catches up.
        /// </summary>
        readonly Dictionary<int, float> _shipOptimisticHealth = new Dictionary<int, float>();

        /// <summary>
        /// Unscaled-time deadline while optimistic ship HP may stay below ghost Health
        /// (HitRpc and burn ticks land before the hull snapshot).
        /// </summary>
        readonly Dictionary<int, float> _shipOptimisticUntil = new Dictionary<int, float>();

        void OnEnable()
        {
            Active = this;
        }

        void OnDisable()
        {
            if (Active == this)
                Active = null;
        }

        /// <summary>
        /// [UNITY] Polls visualization world each frame when in-game; primes snapshots once on join.
        /// Local deposit metronome runs from <see cref="MoonOrbitClientState"/> even while ship
        /// entity queries are gated (GhostSpawnBacklog).
        /// </summary>
        void Update()
        {
            if (!EcsGameBridge.IsNetworkInGame())
            {
                _primed = false;
                _localDepositBeatSequence = 0;
                _localDepositBeatPrimed = false;
                _cachedLocalGems = -1f;
                _pendingKillCredits.Clear();
                GemCollectSfxBuffer.Clear();
                return;
            }

            // Scoop stings follow GemConsumedRpc (per crystal colour), not the cargo total.
            PlayQueuedGemCollectSounds();

            // --- Local deposit beats from ghosted ShipDepositFeedback (tagged ship read) ---
            TickLocalDepositMetronome();

            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;

            // [TITAN-ORBIT] Ship ToComponentDataArray during GhostSpawn Instantiates Crash!!!
            // (TeamChoiceResult window — Settling OFF, backlog ON). Wait until ships are idle.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;

            // --- First frame: record baseline without showing popups ---
            if (!_primed)
            {
                PrimeSnapshots(em);
                _primed = true;
                return;
            }

            // --- Remote deposit metronome BEFORE PollShips (needs previous-frame gems for latch) ---
            TickRemoteGemDepositMetronomes(em);

            // Pickup / health floats need the popup manager; skip delta UI if it is not in the scene.
            if (WorldFloatingCountManager.Instance != null)
            {
                PollShips(em);

                // [TITAN-ORBIT] Asteroid mining floats must run under TransformQuarantine (session-long on
                // Windows). PollAsteroids walks hybrid proxies + per-entity reads — same pattern as
                // BulletCosmeticHitQuery / minimap. Skip only while Settling (map Instantiates storm).
                if (!ClientJoinSettleCache.Settling)
                    PollAsteroids(em);

                // Planet gem dictionary is reserved for future deposit popups. Full planet
                // ToComponentDataArray stays gated — unsafe under TransformQuarantine after Settling OFF.
                if (!ClientJoinSettleCache.TransformQuarantine)
                    PollPlanetGems(em);
            }
            else
            {
                // Keep cargo baselines fresh so the next metronome frame can detect remote drain.
                RefreshShipGemBaselines(em);
            }
        }

        /// <summary>
        /// Local deposit presentation driven by ghosted <see cref="ShipDepositFeedback"/>.
        /// Fires gem-size SFX whenever the server increments <c>BeatSequence</c> (moon orbit or
        /// turret pad). Bank ticks for a player deposit toggle and for an AI moon deposit.
        /// Turret-pad beats stay SFX only — those gems never enter the personal Bank.
        /// Tagged ship reads stay safe during Instantiates backlog.
        /// </summary>
        void TickLocalDepositMetronome()
        {
            bool moonOrbitDeposit = MoonOrbitClientState.WantDepositGems;
            // AI banks gems while the player toggle is off. The hull is still on the moon.
            // A defense-pad beat is not docked, so it must not clear or credit Bank.
            bool creditMoonBank = moonOrbitDeposit || IsLocalShipMoonDocked();

            // --- Drop the predicted total only after we leave the moon ---
            // [TITAN-ORBIT] Clearing every frame the toggle was off wiped AI deposits
            // between beats, so GEM DEPOSITS never added up until the menu reopened.
            if (!creditMoonBank)
            {
                if (MoonOrbitClientState.TryGetOptimisticDepositCargo(out _) ||
                    MoonOrbitClientState.TryGetOptimisticDepositBank(out _))
                    MoonOrbitClientState.ClearOptimisticDepositCargo();
            }

            // --- Seed cargo / team from tagged ShipState when available ---
            if (EcsGameBridge.TryGetLocalShipState(out ShipState ship))
            {
                if (ship.IsDead || ship.AwaitingTeamSelection)
                    return;

                // Seed once from ghost. While depositing, only follow ghost down when it is clearly
                // behind our estimate — never Min(cache, 0) from a stale empty snapshot (that stuck
                // the Orbit Menu Ship column at 0).
                if (_cachedLocalGems < 0f)
                    _cachedLocalGems = ship.CurrentGems;
                else if (ship.CurrentGems + 0.51f < _cachedLocalGems)
                    _cachedLocalGems = ship.CurrentGems;

                if (creditMoonBank)
                    MoonOrbitClientState.EnsureOptimisticDepositCargoSeed(_cachedLocalGems);
                _cachedLocalTeam = ship.Team;
            }

            // --- Server beat feedback (tagged LocalPlayerShipTag) ---
            if (!EcsGameBridge.TryGetLocalShipDepositFeedback(out ShipDepositFeedback feedback))
                return;

            // First sample this session: latch without playing (avoid join mid-deposit burst).
            if (!_localDepositBeatPrimed)
            {
                _localDepositBeatPrimed = true;
                _localDepositBeatSequence = feedback.BeatSequence;
                return;
            }

            if (feedback.BeatSequence == _localDepositBeatSequence)
                return;

            uint missed = feedback.BeatSequence - _localDepositBeatSequence;
            _localDepositBeatSequence = feedback.BeatSequence;

            float chunkAmount = feedback.LastChunkAmount;
            if (chunkAmount <= 0.001f)
                return;

            // Multi-beat hitch: prefer authoritative ghost cargo for the UI estimate.
            if (missed > 1u && EcsGameBridge.TryGetLocalShipState(out ship))
                _cachedLocalGems = ship.CurrentGems;

            // --- Atomic beat: gem-size SFX (+ moon Bank when this chunk is a moon deposit) ---
            TryGetLocalShipAnchor(out Transform anchor);
            EmitGemDepositBeat(EcsGameBridge.GetLocalNetworkId(), anchor, chunkAmount, _cachedLocalTeam, 1f);

            if (!creditMoonBank)
            {
                if (_cachedLocalGems >= 0f)
                    _cachedLocalGems = Mathf.Max(0f, _cachedLocalGems - chunkAmount);
                return;
            }

            if (_cachedLocalGems >= 0f)
            {
                float cargoAfter = Mathf.Max(0f, _cachedLocalGems - chunkAmount);
                _cachedLocalGems = cargoAfter;
                MoonOrbitClientState.NotifyLocalDepositBeat(chunkAmount, cargoAfter, updateCargo: true);
            }
            else
            {
                // No cargo baseline yet — bump Bank only; Ship column keeps reading ghost CurrentGems.
                MoonOrbitClientState.NotifyLocalDepositBeat(chunkAmount, 0f, updateCargo: false);
            }
        }

        /// <summary>
        /// True when the local hull is fully landed on a gem moon. That is the only
        /// place a deposit beat moves gems into the personal Bank. Defense-pad beats
        /// use the same feedback counter and must stay out of GEM DEPOSITS.
        /// </summary>
        static bool IsLocalShipMoonDocked()
        {
            if (!EcsGameBridge.TryGetLocalShipMoonDockState(out ShipMoonDockState dock))
                return false;
            return dock.MoonPlanetId != 0
                && dock.LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold;
        }

        /// <summary>
        /// Lightweight gem cargo snapshot sync used when floating-count UI is unavailable so the
        /// deposit metronome still has a previous-frame <c>CurrentGems</c> baseline for remotes.
        /// </summary>
        void RefreshShipGemBaselines(EntityManager em)
        {
            using var shipQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var shipStates = shipQuery.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = shipQuery.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var shipEntities = shipQuery.ToEntityArray(Allocator.Temp);

            for (int i = 0; i < shipStates.Length; i++)
            {
                int networkId = owners[i].NetworkId;
                if (networkId == 0)
                    continue;

                var state = shipStates[i];
                if (_ships.TryGetValue(networkId, out ShipSnapshot snap))
                {
                    snap.Gems = state.CurrentGems;
                    snap.People = state.CurrentPeople;
                    snap.Health = state.Health;
                    snap.IsDead = state.IsDead;
                    snap.ShipLevel = state.ShipLevel;
                    _ships[networkId] = snap;
                }
                else
                {
                    _ships[networkId] = new ShipSnapshot
                    {
                        People = state.CurrentPeople,
                        Gems = state.CurrentGems,
                        Health = state.Health,
                        IsDead = state.IsDead,
                        ShipLevel = state.ShipLevel,
                        LastDepositBeatSequence = ReadDepositBeatSequence(em, shipEntities[i]),
                        LastBurnTickSequence = ReadBurnTickSequence(em, shipEntities[i]),
                    };
                }
            }
        }

        /// <summary>
        /// Captures initial ship/planet/asteroid state into snapshot dictionaries so the first
        /// real delta frame does not treat the baseline as a +N popup.
        /// </summary>
        void PrimeSnapshots(EntityManager em)
        {
            _ships.Clear();
            _pendingKillCredits.Clear();
            _planetGems.Clear();
            _asteroidHealth.Clear();
            _asteroidOptimisticUntil.Clear();
            _shipOptimisticHealth.Clear();
            _shipOptimisticUntil.Clear();

            // --- Ships (tiny query — safe after ShouldSkipShipEntityQueries clears) ---
            using var shipQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var shipStates = shipQuery.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = shipQuery.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var shipEntities = shipQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < shipStates.Length; i++)
            {
                int networkId = owners[i].NetworkId;
                if (networkId == 0)
                    continue;

                var state = shipStates[i];
                _ships[networkId] = new ShipSnapshot
                {
                    People = state.CurrentPeople,
                    Gems = state.CurrentGems,
                    Health = state.Health,
                    IsDead = state.IsDead,
                    ShipLevel = state.ShipLevel,
                    LastDepositBeatSequence = ReadDepositBeatSequence(em, shipEntities[i]),
                    LastBurnTickSequence = ReadBurnTickSequence(em, shipEntities[i]),
                };
            }

            // --- Asteroids via hybrid proxies (quarantine-safe) ---
            // First-sight in PollAsteroids also baselines Health; priming here avoids a one-frame lag
            // before mining feedback after Join Team.
            PrimeAsteroidHealthFromProxies(em);

            // Skip planet baseline under TransformQuarantine (same Crash!!! pattern as minimap).
            if (ClientJoinSettleCache.Settling || ClientJoinSettleCache.TransformQuarantine)
                return;

            using var planetQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>());
            using var planetStates = planetQuery.ToComponentDataArray<PlanetState>(Allocator.Temp);
            for (int i = 0; i < planetStates.Length; i++)
                _planetGems[planetStates[i].PlanetId] = planetStates[i].CurrentGems;
        }

        /// <summary>
        /// Seeds <see cref="_asteroidHealth"/> from live hybrid map-body proxies.
        /// Walks the managed proxy dictionary only — never <c>ToEntityArray</c> over all asteroids.
        /// </summary>
        void PrimeAsteroidHealthFromProxies(EntityManager em)
        {
            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null)
                return;

            visualizer.CopyLiveProxyEntities(_proxyEntityScratch);
            for (int i = 0; i < _proxyEntityScratch.Count; i++)
            {
                Entity entity = _proxyEntityScratch[i];
                if (!em.Exists(entity) ||
                    !em.HasComponent<AsteroidTag>(entity) ||
                    !em.HasComponent<AsteroidState>(entity))
                    continue;

                var state = em.GetComponentData<AsteroidState>(entity);
                _asteroidHealth[entity] = state.Health;
            }
        }

        /// <summary>
        /// Detects ship gem/health deltas and shows floating popups parked above the live hull.
        /// Remote health/burn floats only appear when that hull is on screen.
        /// People load/unload popups are driven by <see cref="PeopleTransportVfxDriver"/> instead.
        /// </summary>
        void PollShips(EntityManager em)
        {
            using var shipQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var shipStates = shipQuery.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = shipQuery.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var shipEntities = shipQuery.ToEntityArray(Allocator.Temp);

            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            bool hasLocalNetworkId = localNetworkId > 0;
            double elapsed = em.World.Time.ElapsedTime;

            for (int i = 0; i < shipStates.Length; i++)
            {
                int networkId = owners[i].NetworkId;
                if (networkId == 0)
                    continue;

                var state = shipStates[i];
                Entity shipEntity = shipEntities[i];
                bool hasAnchor = TryGetShipAnchor(networkId, out Transform anchor);
                bool hadSnapshot = _ships.TryGetValue(networkId, out ShipSnapshot last);
                bool justDied = hadSnapshot && !last.IsDead && state.IsDead;
                bool justRespawned = hadSnapshot && last.IsDead && !state.IsDead;

                if (justRespawned)
                    ClearPendingKill(networkId);
                if (state.IsDead && (justDied || IsPendingKill(networkId)))
                    TryPresentKillCredit(em, shipEntity, networkId);

                if (!hasAnchor)
                {
                    // Hull proxy can be missing on the death frame. Still latch IsDead so the
                    // next poll does not treat the same death as a new edge.
                    if (justDied)
                    {
                        last.IsDead = true;
                        _ships[networkId] = last;
                    }

                    continue;
                }

                ReadBurnTick(em, shipEntity, out uint burnSeq, out float burnTickDamage, out _, elapsed);

                if (!hadSnapshot)
                {
                    _ships[networkId] = new ShipSnapshot
                    {
                        People = state.CurrentPeople,
                        Gems = state.CurrentGems,
                        Health = PeekTrackedShipHealth(networkId, state.Health),
                        IsDead = state.IsDead,
                        ShipLevel = state.ShipLevel,
                        LastDepositBeatSequence = ReadDepositBeatSequence(em, shipEntity),
                        LastBurnTickSequence = burnSeq,
                    };
                    continue;
                }

                var snap = last;
                snap.ShipLevel = state.ShipLevel;

                if (!state.IsDead && !justDied && !justRespawned)
                {
                    // [TITAN-ORBIT] People ±N floats are owned by PeopleTransportVfxDriver at the
                    // transport sphere (leave / consume) — not by CurrentPeople deltas on the hull.

                    // --- Gem pickup popup only ---
                    // Collect audio is PlayQueuedGemCollectSounds (one clip per crystal colour).
                    // Deposit drains are ignored here so bursty ghost updates cannot stutter the beat.
                    float gemsDelta = state.CurrentGems - last.Gems;
                    if (gemsDelta > 0.01f)
                    {
                        WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                            networkId,
                            anchor,
                            FloatingCountChannel.GemPickup,
                            gemsDelta,
                            state.Team);
                    }
                }

                bool isLocalShip = hasLocalNetworkId && networkId == localNetworkId;
                bool canShowCombat = isLocalShip || IsAnchorOnScreen(anchor);

                bool showedBurnDamage = false;
                float burnShown = 0f;
                if (!justRespawned &&
                    !TitanOrbitDebugFlags.IsolateDisableFloatingCounts &&
                    burnSeq > last.LastBurnTickSequence &&
                    burnTickDamage > 0.01f)
                {
                    uint skipped = burnSeq - last.LastBurnTickSequence;
                    burnShown = burnTickDamage * skipped;
                    if (canShowCombat)
                    {
                        WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                            networkId,
                            anchor,
                            FloatingCountChannel.DamageShipOrDrone,
                            -burnShown,
                            state.Team);
                        showedBurnDamage = true;
                    }
                }

                float trackedHealth = PeekTrackedShipHealth(networkId, last.Health);
                if (showedBurnDamage && burnShown > 0.01f)
                {
                    trackedHealth = math.max(0f, trackedHealth - burnShown);
                    NoteOptimisticShipHealth(networkId, trackedHealth);
                }

                float ghostHealth = state.Health;
                bool holdOptimistic = IsShipOptimisticHoldActive(networkId);
                float healthDelta = ghostHealth - trackedHealth;

                // HitRpc / burn already subtracted hull — ignore the lagging ghost sitting higher.
                if (holdOptimistic && healthDelta > 0f)
                    healthDelta = 0f;

                if (!state.IsDead && !justDied && !justRespawned &&
                    !TitanOrbitDebugFlags.IsolateDisableFloatingCounts &&
                    canShowCombat)
                {
                    // Hull loss that was not already presented as a burn tick this frame.
                    if (healthDelta <= -0.01f)
                    {
                        WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                            networkId,
                            anchor,
                            FloatingCountChannel.DamageShipOrDrone,
                            healthDelta,
                            state.Team);
                        TryShowShipRemainingHealth(networkId, anchor, ghostHealth);
                    }
                    else if (healthDelta >= 1f)
                    {
                        WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                            networkId,
                            anchor,
                            FloatingCountChannel.Healing,
                            healthDelta,
                            state.Team);
                    }
                    else if (showedBurnDamage)
                    {
                        TryShowShipRemainingHealth(networkId, anchor, trackedHealth);
                    }
                }

                if (justRespawned || justDied || !holdOptimistic || ghostHealth <= trackedHealth + 0.01f)
                {
                    trackedHealth = ghostHealth;
                    _shipOptimisticHealth.Remove(networkId);
                    _shipOptimisticUntil.Remove(networkId);
                }

                // Preserve remote deposit BeatSequence across cargo snapshot writes.
                _ships[networkId] = new ShipSnapshot
                {
                    People = state.CurrentPeople,
                    Gems = state.CurrentGems,
                    Health = trackedHealth,
                    IsDead = state.IsDead,
                    ShipLevel = state.ShipLevel,
                    LastDepositBeatSequence = snap.LastDepositBeatSequence,
                    LastBurnTickSequence = burnSeq,
                };
            }
        }

        /// <summary>
        /// Plays one collect sting per ship per crystal colour. Same-colour scoops in the
        /// queue share a pitch (cargo added). Regular, team, and commander clips stay separate
        /// so a mixed burst is three sounds, not one blended note.
        /// </summary>
        void PlayQueuedGemCollectSounds()
        {
            var audio = AudioManager.GetOrFind();
            if (audio == null)
                return;

            GemCollectSfxBuffer.CopyAndClear(_gemSfxScratch);
            if (_gemSfxScratch.Count == 0)
                return;

            _gemSfxBuckets.Clear();
            for (int i = 0; i < _gemSfxScratch.Count; i++)
            {
                GemCollectSfxBuffer.Event scoop = _gemSfxScratch[i];
                int found = -1;
                for (int b = 0; b < _gemSfxBuckets.Count; b++)
                {
                    if (_gemSfxBuckets[b].NetworkId == scoop.CollectorNetworkId &&
                        _gemSfxBuckets[b].Tint == scoop.Tint)
                    {
                        found = b;
                        break;
                    }
                }

                if (found < 0)
                {
                    _gemSfxBuckets.Add(new GemCollectSfxBucket
                    {
                        NetworkId = scoop.CollectorNetworkId,
                        Tint = scoop.Tint,
                        Amount = scoop.Amount,
                    });
                }
                else
                {
                    GemCollectSfxBucket bucket = _gemSfxBuckets[found];
                    bucket.Amount += scoop.Amount;
                    _gemSfxBuckets[found] = bucket;
                }
            }

            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            for (int b = 0; b < _gemSfxBuckets.Count; b++)
            {
                GemCollectSfxBucket bucket = _gemSfxBuckets[b];
                float hear;
                if (TryGetShipAnchor(bucket.NetworkId, out Transform anchor) && anchor != null)
                    hear = GameplaySfxProximity.VolumeAt(anchor.position);
                else if (localNetworkId > 0 && bucket.NetworkId == localNetworkId)
                    hear = 1f;
                else
                    continue;

                if (hear <= 0.001f)
                    continue;

                audio.PlayGemCollectSound(bucket.Amount, bucket.Tint, hear);
            }
        }

        /// <summary>Tracks planet gem totals — reserved for future planet deposit popups.</summary>
        void PollPlanetGems(EntityManager em)
        {
            using var planetQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>());
            using var planetStates = planetQuery.ToComponentDataArray<PlanetState>(Allocator.Temp);

            for (int i = 0; i < planetStates.Length; i++)
            {
                var state = planetStates[i];
                _planetGems[state.PlanetId] = state.CurrentGems;
            }
        }

        /// <summary>
        /// Immediate asteroid mining float for the local player's bullet impact.
        /// Parks on the asteroid hybrid proxy (not the local ship). Called from
        /// <see cref="BulletVfxDriver"/> on HitRpc (impact VFX may already have
        /// played from client-predicted cosmetic collide).
        /// </summary>
        /// <param name="asteroidEntity">Hybrid-proxy asteroid ghost that was hit.</param>
        /// <param name="damage">Bullet damage from the tracer / HitRpc (server-authored amount).</param>
        /// <param name="ownerTeam">Shooter team for tint colors.</param>
        /// <param name="authoritativeRemainingHealth">
        /// When set (HitRpc <c>AsteroidHealthAfter</c>), show that “HP Left” — never ghost − damage.
        /// Null = +Damage only (legacy / non-authoritative path).
        /// </param>
        /// <param name="impactWorldPosition">Display-space hit point from the tracer / HitRpc.</param>
        /// <param name="sustainDepletedEstimate">
        /// Laser beams only. Keep adding after the client HP estimate hits 0 until the
        /// rock is actually destroyed. Bullet HitRpc must leave this false so a sniper
        /// overkill does not stack on a baseline PollAsteroids already zeroed.
        /// </param>
        /// <returns>True when a popup was spawned.</returns>
        public static bool TryNotifyLocalAsteroidBulletHit(
            Entity asteroidEntity,
            float damage,
            TeamId ownerTeam,
            float? authoritativeRemainingHealth = null,
            Vector3? impactWorldPosition = null,
            bool sustainDepletedEstimate = false)
        {
            // [TITAN-ORBIT] Isolation F2 — skip floats to see if Instantiates/UI drives the step.
            if (TitanOrbitDebugFlags.IsolateDisableFloatingCounts)
                return false;

            // --- Resolve live presenter ---
            var presenter = Active;
            if (presenter == null || WorldFloatingCountManager.Instance == null)
                return false;
            if (asteroidEntity == Entity.Null || damage <= 0.01f)
                return false;

            if (!TryGetAsteroidAnchor(asteroidEntity, out Transform asteroidAnchor, out float asteroidRadius))
                return false;

            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!em.Exists(asteroidEntity) ||
                !em.HasComponent<AsteroidState>(asteroidEntity))
                return false;

            var state = em.GetComponentData<AsteroidState>(asteroidEntity);
            // Authoritative HitRpc may report HP Left: 0 while ghost still looks alive — allow it.
            if (!authoritativeRemainingHealth.HasValue &&
                (state.IsDestroyed || state.Health <= 0f))
                return false;

            // --- RemainingHealth from server HitRpc only ---
            // [TITAN-ORBIT] Logs proved ghost Health can stay at ~16 while server already killed
            // (healthAfter=0). Never compute remaining as ghost − damage on the HitRpc path.
            float shownDamage = damage;
            float? remainingHealth = null;
            if (authoritativeRemainingHealth.HasValue)
            {
                remainingHealth = Mathf.Max(0f, authoritativeRemainingHealth.Value);

                // Killing blow: the bullet can exceed the rock. PollAsteroids (Update)
                // already showed the HP actually removed and zeroed the baseline.
                // A later HitRpc must not add the full sniper damage on top.
                // Laser slices are the exception — the seed-HP estimate hits 0 while
                // the server is still burning, and the streak must keep moving until
                // AsteroidDestroyedRpc actually pops the rock.
                if (remainingHealth.Value <= 0.01f &&
                    presenter._asteroidHealth.TryGetValue(asteroidEntity, out float trackedBefore))
                {
                    if (trackedBefore <= 0.01f)
                    {
                        if (!sustainDepletedEstimate || state.IsDestroyed)
                            return false;
                    }
                    else
                        shownDamage = Mathf.Min(damage, trackedBefore);
                }

                // Align PollAsteroids baseline so a late ghost snapshot does not double-popup.
                presenter._asteroidHealth[asteroidEntity] = remainingHealth.Value;
                presenter._asteroidOptimisticUntil[asteroidEntity] =
                    Time.unscaledTime + AsteroidOptimisticHoldSeconds;
            }

            if (shownDamage <= 0.01f)
                return false;

            // [TITAN-ORBIT] Same overlap rule as world tint: prefer shooter/viewer team when in mask.
            byte mask = state.TerritoryTeamsMask;
            if (mask == 0 && state.TerritoryTeam != TeamId.None)
                mask = PlanetConnectionGraphLogic.TeamToMaskBit(state.TerritoryTeam);
            TeamId tintTeam = PlanetConnectionGraphLogic.ResolveAsteroidTintTeam(
                mask, state.TerritoryTeam, ownerTeam);
            if (tintTeam == TeamId.None)
                tintTeam = ownerTeam;

            WorldFloatingCountManager.Instance.ShowAsteroidFeedback(
                WorldFloatingCountManager.TargetIdForAsteroid(asteroidEntity),
                asteroidAnchor,
                asteroidRadius,
                new AsteroidFloatingFeedback
                {
                    Team = tintTeam,
                    Damage = shownDamage,
                    RemainingHealth = remainingHealth,
                },
                impactWorldPosition);

            return true;
        }

        /// <summary>
        /// Immediate ship-hull float for a <c>BulletHitRpc</c> that was not an asteroid or
        /// planetary-defense pad. Parks on the hull proxy, accumulates on
        /// <see cref="FloatingCountChannel.DamageShipOrDrone"/>, and latches optimistic HP
        /// so <see cref="PollShips"/> does not double-count the lagging ghost drop.
        /// </summary>
        /// <param name="shipEntity">Hybrid-proxy ship ghost that was hit.</param>
        /// <param name="incomingDamage">
        /// Bullet damage from the HitRpc. Card resist is applied here so the number matches
        /// server <see cref="CardEffectQuery.ScaleIncomingDamage"/>.
        /// </param>
        /// <param name="ownerTeam">Shooter team — same-team hits are heals and are ignored.</param>
        /// <returns>True when a damage popup was spawned or accumulated.</returns>
        public static bool TryNotifyShipBulletHit(
            Entity shipEntity,
            float incomingDamage,
            TeamId ownerTeam)
        {
            if (TitanOrbitDebugFlags.IsolateDisableFloatingCounts)
                return false;

            var presenter = Active;
            if (presenter == null || WorldFloatingCountManager.Instance == null)
                return false;
            if (shipEntity == Entity.Null || incomingDamage <= 0.01f)
                return false;

            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!em.Exists(shipEntity) ||
                !em.HasComponent<ShipState>(shipEntity) ||
                !em.HasComponent<GhostOwner>(shipEntity))
                return false;

            var state = em.GetComponentData<ShipState>(shipEntity);
            if (state.IsDead)
                return false;
            if (state.Team != TeamId.None && state.Team == ownerTeam)
                return false;

            int networkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;
            if (networkId <= 0)
                return false;
            if (!TryGetShipAnchor(networkId, out Transform anchor) || anchor == null)
                return false;

            float scaled = CardEffectQuery.ScaleIncomingDamage(em, shipEntity, incomingDamage);
            float tracked = presenter.PeekTrackedShipHealth(networkId, state.Health);
            float hullLoss = math.min(scaled, math.max(0f, tracked));
            if (hullLoss < 0.01f)
                return false;

            float remaining = math.max(0f, tracked - hullLoss);
            presenter.NoteOptimisticShipHealth(networkId, remaining);

            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            bool isLocal = localNetworkId > 0 && networkId == localNetworkId;
            if (!isLocal && !IsAnchorOnScreen(anchor))
                return false;

            WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                networkId,
                anchor,
                FloatingCountChannel.DamageShipOrDrone,
                -hullLoss,
                state.Team);
            TryShowShipRemainingHealth(networkId, anchor, remaining);
            return true;
        }

        /// <summary>
        /// Damage float for a planetary-defense turret HitRpc. Turrets are not ghosts, so this
        /// parks on the hybrid pad from <see cref="PlanetaryDefenseVisualDriver"/> and uses
        /// server <paramref name="healthAfter"/> for the HP-left line. Same −damage channel
        /// as ship hulls. Your own shots always show; other players' shots only when the
        /// pad is on screen.
        /// </summary>
        /// <param name="planetId">Stable planet id from the HitRpc.</param>
        /// <param name="slotIndex">Defense slot index from the HitRpc.</param>
        /// <param name="damage">Server bullet damage.</param>
        /// <param name="healthAfter">Turret HP after this hit (0 = destroyed).</param>
        /// <param name="ownerTeam">Shooter team tint fallback when the pad has no skin yet.</param>
        /// <param name="ownerNetworkId">Shooter GhostOwner id. 0 = unknown (on-screen only).</param>
        /// <returns>True when a damage popup was spawned or accumulated.</returns>
        public static bool TryNotifyDefenseTurretBulletHit(
            int planetId,
            int slotIndex,
            float damage,
            float healthAfter,
            TeamId ownerTeam,
            int ownerNetworkId)
        {
            if (TitanOrbitDebugFlags.IsolateDisableFloatingCounts)
                return false;
            if (WorldFloatingCountManager.Instance == null)
                return false;
            if (planetId <= 0 || slotIndex < 0 || damage <= 0.01f)
                return false;
            if (!PlanetaryDefenseVisualDriver.TryGetTurretFloatAnchor(
                    planetId, slotIndex, out Transform anchor, out float radius, out TeamId victimTeam))
                return false;

            bool localShot = BulletMuzzlePresentation.IsLocalOwner(ownerNetworkId);
            if (!localShot && !IsAnchorOnScreen(anchor))
                return false;

            TeamId tint = victimTeam != TeamId.None ? victimTeam : ownerTeam;
            int targetId = WorldFloatingCountManager.TargetIdForDefenseTurret(planetId, slotIndex);
            var manager = WorldFloatingCountManager.Instance;
            manager.ShowOrAccumulate(
                targetId,
                anchor,
                radius,
                FloatingCountChannel.DamageShipOrDrone,
                -damage,
                tint);

            if (manager.Settings == null ||
                manager.Settings.IsEnabled(FloatingCountChannel.HealthChange))
            {
                manager.ShowRemainingHealth(
                    targetId,
                    anchor,
                    radius,
                    math.max(0f, healthAfter));
            }

            return true;
        }

        /// <summary>
        /// Presentation damage for a live cannon-laser beam. Lasers never send
        /// <c>BulletHitRpc</c> (a per-tick RPC per barrel would hitch the ~60 Hz step).
        /// The beam driver passes one slice per new
        /// <c>CannonLaserBurnSequence</c> step (server tick × ramped DPS) so the
        /// streak stays on the same timeline as <c>AsteroidDestroyedRpc</c>.
        /// Ships reuse <see cref="TryNotifyShipBulletHit"/> (card resist + optimistic hull).
        /// Asteroids reuse the mining float, local shots only — same rule as bullet HitRpc.
        /// Same-team / heal beams are ignored (heal still comes from <see cref="PollShips"/>).
        /// </summary>
        /// <param name="shooter">MEGA hull that owns the barrel (local-shot test).</param>
        /// <param name="target">Clipped beam contact (ship or seed-hydrated asteroid).</param>
        /// <param name="slice">Estimated hull damage this presentation frame.</param>
        /// <param name="ownerTeam">Shooter team — same-team ship hits are skipped.</param>
        /// <param name="impactDisplayPos">Beam end in display space (asteroid park).</param>
        /// <returns>True when a ship or asteroid popup was spawned or accumulated.</returns>
        public static bool TryNotifyLaserBeamSlice(
            Entity shooter,
            Entity target,
            float slice,
            TeamId ownerTeam,
            Vector3 impactDisplayPos)
        {
            // --- Guard ---
            // [TITAN-ORBIT] Isolation F2 — skip floats to see if Instantiates/UI drives the step.
            if (TitanOrbitDebugFlags.IsolateDisableFloatingCounts)
                return false;
            if (target == Entity.Null || slice <= 0.01f)
                return false;

            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!em.Exists(target))
                return false;

            // --- Ship hull (any on-screen / local victim, like HitRpc) ---
            if (em.HasComponent<ShipState>(target))
                return TryNotifyShipBulletHit(target, slice, ownerTeam);

            // --- Asteroid mining (local shots only — same as bullet HitRpc) ---
            // Seed-hydrated rocks never ghost Health. Subtract this slice from the
            // presenter's tracked HP so a multi-barrel burn counts down instead of
            // resetting to full − dt every frame.
            if (!em.HasComponent<AsteroidState>(target))
                return false;
            if (!IsLocalShooter(em, shooter))
                return false;
            if (em.HasComponent<ShipLoadoutState>(shooter)
                && em.GetComponentData<ShipLoadoutState>(shooter).HealingBulletsActive)
                return false;

            var presenter = Active;
            if (presenter == null)
                return false;

            var rock = em.GetComponentData<AsteroidState>(target);
            // Seed-hydrated Health stays at spawn until DestroyRpc. A local DPS
            // integral used to hit 0 while the rock was still alive, and the
            // shared bullet gate then froze the streak until the pop (~a round
            // trip later). Keep adding replicated slices until that destroy.
            float tracked = presenter.PeekTrackedAsteroidHealth(target, rock.Health);
            if (rock.IsDestroyed && tracked <= 0.01f)
                return false;

            float remaining = math.max(0f, tracked - slice);
            return TryNotifyLocalAsteroidBulletHit(
                target,
                slice,
                ownerTeam,
                authoritativeRemainingHealth: remaining,
                impactWorldPosition: impactDisplayPos,
                sustainDepletedEstimate: !rock.IsDestroyed);
        }

        /// <summary>
        /// True when <paramref name="shooter"/> is this client's ship (GhostOwner NetworkId).
        /// Asteroid mining floats stay local-shot only so a remote Titan does not spam rocks.
        /// </summary>
        static bool IsLocalShooter(EntityManager em, Entity shooter)
        {
            if (shooter == Entity.Null || !em.Exists(shooter))
                return false;
            if (em.HasComponent<LocalPlayerShipTag>(shooter))
                return true;
            if (!em.HasComponent<GhostOwner>(shooter))
                return false;
            int localId = EcsGameBridge.GetLocalNetworkId();
            return localId > 0 && em.GetComponentData<GhostOwner>(shooter).NetworkId == localId;
        }

        static void TryShowShipRemainingHealth(int networkId, Transform anchor, float remainingHealth)
        {
            var manager = WorldFloatingCountManager.Instance;
            if (manager == null)
                return;
            if (manager.Settings != null &&
                !manager.Settings.IsEnabled(FloatingCountChannel.HealthChange))
                return;

            manager.ShowRemainingHealth(
                WorldFloatingCountManager.TargetIdForShip(networkId),
                anchor,
                WorldFloatingCountManager.ResolveShipBodyRadius(anchor),
                remainingHealth,
                clearShipHull: true);
        }

        float PeekTrackedShipHealth(int networkId, float fallbackHealth)
        {
            if (IsShipOptimisticHoldActive(networkId) &&
                _shipOptimisticHealth.TryGetValue(networkId, out float optimistic))
                return math.min(optimistic, fallbackHealth);
            return fallbackHealth;
        }

        /// <summary>
        /// True while local laser / HitRpc tracking still holds this rock at 0 HP.
        /// Seed-hydrated <see cref="AsteroidState.Health"/> stays full until
        /// DestroyRpc. Do not use this to drop a live lock — a too-early 0
        /// paused cannon-laser floats until spawn HP snapped back.
        /// </summary>
        public static bool IsAsteroidOptimisticallyDead(Entity asteroid)
        {
            var presenter = Active;
            if (presenter == null || asteroid == Entity.Null)
                return false;
            if (!presenter._asteroidHealth.TryGetValue(asteroid, out float tracked)
                || tracked > 0.01f)
                return false;
            return presenter._asteroidOptimisticUntil.TryGetValue(asteroid, out float until)
                   && Time.unscaledTime < until;
        }

        /// <summary>
        /// Last laser / HitRpc remaining HP for this rock. Seed-hydrated
        /// <see cref="AsteroidState.Health"/> does not fall with cannon DPS, so
        /// the beam must count down from this value, not from the stale snapshot.
        /// </summary>
        float PeekTrackedAsteroidHealth(Entity asteroid, float fallbackHealth)
        {
            if (!_asteroidHealth.TryGetValue(asteroid, out float tracked))
                return fallbackHealth;

            // Always prefer the lower estimate. Seed Health is not a live
            // snapshot — using it after the hold expired restarted the burn.
            return math.min(tracked, fallbackHealth);
        }

        bool IsShipOptimisticHoldActive(int networkId) =>
            _shipOptimisticUntil.TryGetValue(networkId, out float until) &&
            Time.unscaledTime < until;

        void NoteOptimisticShipHealth(int networkId, float remainingHealth)
        {
            _shipOptimisticHealth[networkId] = remainingHealth;
            _shipOptimisticUntil[networkId] = Time.unscaledTime + ShipOptimisticHoldSeconds;
            if (_ships.TryGetValue(networkId, out ShipSnapshot snap))
            {
                snap.Health = remainingHealth;
                _ships[networkId] = snap;
            }
        }

        /// <summary>
        /// Fallback asteroid mining feedback from replicated Health deltas (ramming, or when
        /// cosmetic hit prediction did not run). Bullet hits should prefer
        /// <see cref="TryNotifyLocalAsteroidBulletHit"/> for zero-latency floats.
        /// <para>
        /// [TITAN-ORBIT] Under session-long TransformQuarantine we must not
        /// <c>ToEntityArray</c> / <c>ToComponentDataArray</c> all asteroids (Windows late-join Crash!!!).
        /// Instead walk <see cref="EcsWorldVisualizer"/> hybrid proxy keys and read
        /// <see cref="AsteroidState"/> per entity — same quarantine-safe pattern as
        /// <see cref="BulletCosmeticHitQuery"/>.
        /// </para>
        /// </summary>
        void PollAsteroids(EntityManager em)
        {
            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null)
                return;

            // Managed dictionary of live GameObject proxies — no Burst gather over asteroids.
            visualizer.CopyLiveProxyEntities(_proxyEntityScratch);

            // [TITAN-ORBIT] Reuse scratch — allocating HashSet/List every Update caused GC spikes
            // while flying (move-probe session 74383c).
            var seen = _asteroidSeenScratch;
            seen.Clear();

            for (int i = 0; i < _proxyEntityScratch.Count; i++)
            {
                Entity entity = _proxyEntityScratch[i];
                // Per-entity HasComponent — never GatherEntitiesWithoutFilter over AsteroidTag.
                if (!em.Exists(entity) ||
                    !em.HasComponent<AsteroidTag>(entity) ||
                    !em.HasComponent<AsteroidState>(entity))
                    continue;

                seen.Add(entity);
                var state = em.GetComponentData<AsteroidState>(entity);

                // First sight of this ghost: baseline Health so we do not flash a fake +Damage.
                if (!_asteroidHealth.TryGetValue(entity, out float lastHealth))
                    lastHealth = state.Health;

                float damage = lastHealth - state.Health;

                // --- Reconcile tracked HP ---
                // Seed-hydrated Health is not a live snapshot. Keep the lower
                // laser / HitRpc estimate; never restore spawn HP after expiry.
                float tracked = lastHealth;
                if (state.IsDestroyed)
                {
                    tracked = 0f;
                    _asteroidOptimisticUntil.Remove(entity);
                }
                else if (state.Health < tracked - 0.01f)
                {
                    // HitRpc / ram wrote a lower live value — trust that.
                    tracked = state.Health;
                    _asteroidOptimisticUntil.Remove(entity);
                }
                else
                {
                    // Seed-hydrated Health stays at spawn until DestroyRpc. Never
                    // snap the laser / HitRpc estimate back up to that stale full
                    // value — expiry used to restart the damage streak mid-burn.
                    tracked = Mathf.Min(tracked, state.Health);
                }

                _asteroidHealth[entity] = tracked;

                // Show the HP actually removed. A one-shot kill (sniper damage > rock HP)
                // sets IsDestroyed before BulletVfxDriver can park a HitRpc float — the
                // visualizer tears the proxy down in LateUpdate, and that path used to
                // drop the number. This Update still has the proxy. `damage` is the
                // tracked HP that disappeared, not the bullet's overkill.
                // Chip hits that HitRpc already counted leave lastHealth <= Health, so
                // damage stays ~0 and this does not double them on the next frame.
                if (damage <= 0.01f)
                    continue;

                byte mask = state.TerritoryTeamsMask;
                if (mask == 0 && state.TerritoryTeam != TeamId.None)
                    mask = PlanetConnectionGraphLogic.TeamToMaskBit(state.TerritoryTeam);
                TeamId tintTeam = PlanetConnectionGraphLogic.ResolveAsteroidTintTeam(
                    mask, state.TerritoryTeam, _cachedLocalTeam);

                if (!TryGetAsteroidAnchor(entity, out Transform asteroidAnchor, out float asteroidRadius))
                    continue;

                Vector3 ramImpact = EstimateAsteroidImpactTowardLocalShip(asteroidAnchor, asteroidRadius);
                WorldFloatingCountManager.Instance.ShowAsteroidFeedback(
                    WorldFloatingCountManager.TargetIdForAsteroid(entity),
                    asteroidAnchor,
                    asteroidRadius,
                    new AsteroidFloatingFeedback
                    {
                        Team = tintTeam,
                        Damage = damage,
                        RemainingHealth = state.Health,
                    },
                    ramImpact);
            }

            // --- Drop snapshots for despawned / recycled entities ---
            if (_asteroidHealth.Count > seen.Count)
            {
                var stale = _asteroidStaleScratch;
                stale.Clear();
                foreach (var kv in _asteroidHealth)
                {
                    if (!seen.Contains(kv.Key))
                        stale.Add(kv.Key);
                }

                for (int i = 0; i < stale.Count; i++)
                {
                    _asteroidHealth.Remove(stale[i]);
                    _asteroidOptimisticUntil.Remove(stale[i]);
                }
            }
        }

        /// <summary>
        /// Remote deposit SFX driven by ghosted <see cref="ShipDepositFeedback"/>.
        /// Plays only while the local ship and that remote ship are both fully landed on the
        /// same moon (<see cref="ShipMoonDockState.MoonPlanetId"/>). Beats on other moons,
        /// in flight, or on a turret pad stay silent. Sequence still advances off-moon so
        /// landing does not replay a beat that already happened.
        /// Local beats are owned by <see cref="TickLocalDepositMetronome"/> (skips local owner).
        /// </summary>
        void TickRemoteGemDepositMetronomes(EntityManager em)
        {
            // --- Same moon as the local hull (ghosted dock state) ---
            bool hearSameMoon = false;
            int localMoonPlanetId = 0;
            if (EcsGameBridge.TryGetLocalShipMoonDockState(out ShipMoonDockState localDock) &&
                localDock.IsFullyLanded)
            {
                hearSameMoon = true;
                localMoonPlanetId = localDock.MoonPlanetId;
            }

            // Throttle: ship gather is fine after ShouldSkipShipEntityQueries; keep cheap when idle.
            if ((Time.frameCount % 3) != 0)
                return;

            using var shipQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipDepositFeedback>(),
                ComponentType.ReadOnly<ShipMoonDockState>());
            using var entities = shipQuery.ToEntityArray(Allocator.Temp);
            using var shipStates = shipQuery.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = shipQuery.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var feedbacks = shipQuery.ToComponentDataArray<ShipDepositFeedback>(Allocator.Temp);
            using var docks = shipQuery.ToComponentDataArray<ShipMoonDockState>(Allocator.Temp);

            int localNetworkId = EcsGameBridge.GetLocalNetworkId();

            for (int i = 0; i < shipStates.Length; i++)
            {
                int networkId = owners[i].NetworkId;
                if (networkId == 0)
                    continue;

                Entity shipEntity = entities[i];

                // Local owner is handled by TickLocalDepositMetronome — avoid double beats.
                // [NETCODE] GhostOwnerIsLocal exists on every OwnerPredicted hull and is only
                // enabled for this machine. HasComponent is true for remotes too, which used to
                // skip their deposit beats entirely.
                if (localNetworkId > 0 && networkId == localNetworkId)
                    continue;
                if (em.HasComponent<GhostOwnerIsLocal>(shipEntity) &&
                    em.IsComponentEnabled<GhostOwnerIsLocal>(shipEntity))
                    continue;

                var state = shipStates[i];
                var feedback = feedbacks[i];

                if (!_ships.TryGetValue(networkId, out ShipSnapshot snap))
                {
                    snap = new ShipSnapshot
                    {
                        People = state.CurrentPeople,
                        Gems = state.CurrentGems,
                        Health = state.Health,
                        IsDead = state.IsDead,
                        ShipLevel = state.ShipLevel,
                        LastDepositBeatSequence = feedback.BeatSequence,
                        LastBurnTickSequence = ReadBurnTickSequence(em, shipEntity),
                    };
                    _ships[networkId] = snap;
                    continue;
                }

                if (feedback.BeatSequence == snap.LastDepositBeatSequence)
                {
                    snap.ShipLevel = state.ShipLevel;
                    _ships[networkId] = snap;
                    continue;
                }

                snap.LastDepositBeatSequence = feedback.BeatSequence;
                float gemValue = feedback.LastChunkAmount;
                if (gemValue <= 0.001f || state.IsDead)
                {
                    _ships[networkId] = snap;
                    continue;
                }

                // Fully landed on the listener's moon — full volume, no distance falloff.
                // Moon bodies are small; sharing the moon is the hear rule.
                ShipMoonDockState remoteDock = docks[i];
                bool sameMoon = hearSameMoon &&
                                remoteDock.IsFullyLanded &&
                                remoteDock.MoonPlanetId == localMoonPlanetId;
                if (!sameMoon)
                {
                    _ships[networkId] = snap;
                    continue;
                }

                TryGetShipAnchor(networkId, out Transform anchor);
                EmitGemDepositBeat(networkId, anchor, gemValue, state.Team, 1f);
                snap.ShipLevel = state.ShipLevel;
                _ships[networkId] = snap;
            }
        }

        /// <summary>
        /// Single deposit metronome tick — pitch matches the actual chunk amount
        /// (ship × planet, or leftover cargo), plus floating count when a hull proxy exists.
        /// </summary>
        /// <param name="anchor">Optional ship hull proxy (null = sound only).</param>
        /// <param name="gemValue">Actual gems this beat (ship × planet, or leftover — drives pitch).</param>
        /// <param name="team">Team tint for the floating count.</param>
        /// <param name="volumeScale">1 for the local ship and for remotes on the same moon.</param>
        static void EmitGemDepositBeat(int networkId, Transform anchor, float gemValue, TeamId team, float volumeScale)
        {
            // Sound does not require a hull proxy — local deposit must tick even if GO sync lags.
            // [TITAN-ORBIT] Use GetOrFind so Windows player builds still hear deposits if Awake
            // order left Instance unset for a frame (Editor often had the singleton already hot).
            AudioManager.GetOrFind()?.PlayGemDepositSound(gemValue, volumeScale);

            if (anchor == null || WorldFloatingCountManager.Instance == null || networkId <= 0)
                return;

            WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                networkId,
                anchor,
                FloatingCountChannel.GemDeposit,
                gemValue,
                team);
        }

        /// <summary>Ghosted deposit beat counter, or 0 when the ship has no feedback component.</summary>
        static uint ReadDepositBeatSequence(EntityManager em, Entity shipEntity)
        {
            if (shipEntity == Entity.Null || !em.HasComponent<ShipDepositFeedback>(shipEntity))
                return 0;
            return em.GetComponentData<ShipDepositFeedback>(shipEntity).BeatSequence;
        }

        /// <summary>Ghosted burn tick counter, or 0 when the ship has no burn component.</summary>
        static uint ReadBurnTickSequence(EntityManager em, Entity shipEntity)
        {
            if (shipEntity == Entity.Null || !em.HasComponent<ShipBurnOverTimeState>(shipEntity))
                return 0;
            return em.GetComponentData<ShipBurnOverTimeState>(shipEntity).TickSequence;
        }

        /// <summary>Reads ghosted burn tick fields used for DoT floating damage.</summary>
        static void ReadBurnTick(
            EntityManager em,
            Entity shipEntity,
            out uint sequence,
            out float lastTickDamage,
            out bool isActive,
            double elapsed)
        {
            sequence = 0;
            lastTickDamage = 0f;
            isActive = false;
            if (shipEntity == Entity.Null || !em.HasComponent<ShipBurnOverTimeState>(shipEntity))
                return;

            var burn = em.GetComponentData<ShipBurnOverTimeState>(shipEntity);
            sequence = burn.TickSequence;
            lastTickDamage = burn.LastTickDamage;
            isActive = burn.IsActive(elapsed);
        }

        /// <summary>[HYBRID] Popup anchor is ship hull proxy transform from ShipWeaponProxyRegistry.</summary>
        static bool TryGetShipAnchor(int networkId, out Transform anchor) =>
            ShipWeaponProxyRegistry.TryGetHull(networkId, out anchor);

        /// <summary>
        /// Shows "I killed [name]" to the killer and "[name] killed me" to the victim.
        /// Uses ghosted <see cref="ShipDeathVfxState.SourceNetworkId"/> (same stamp as kill credit).
        /// Other clients see nothing. Asteroid / environment deaths have no player id and stay quiet.
        /// </summary>
        void TryPresentKillCredit(EntityManager em, Entity victim, int victimNetworkId)
        {
            if (!em.Exists(victim))
            {
                ClearPendingKill(victimNetworkId);
                return;
            }

            bool haveVfx = em.HasComponent<ShipDeathVfxState>(victim);
            ShipDeathVfxState vfx = haveVfx
                ? em.GetComponentData<ShipDeathVfxState>(victim)
                : default;
            int pendingIndex = FindPendingKill(victimNetworkId);

            if (!haveVfx)
            {
                if (pendingIndex < 0)
                    QueuePendingKill(victimNetworkId, default);
                else if (Time.unscaledTime >= _pendingKillCredits[pendingIndex].GiveUpAt)
                    ClearPendingKill(victimNetworkId);
                return;
            }

            if (pendingIndex < 0)
            {
                if (IsPlayerKiller(vfx, victimNetworkId))
                {
                    ShowKillCreditLine(victimNetworkId, vfx.SourceNetworkId);
                    return;
                }

                // Stamp already says this was not a player (rock, turret pad with no owner, …).
                // Self-kills also get no line.
                if (IsEnvironmentDeath(vfx) || vfx.SourceNetworkId == victimNetworkId)
                    return;

                QueuePendingKill(victimNetworkId, vfx);
                return;
            }

            PendingKillCredit pending = _pendingKillCredits[pendingIndex];
            bool changed = vfx.Packed != pending.BaselinePacked
                || vfx.SourceNetworkId != pending.BaselineSource
                || vfx.SourceKind != pending.BaselineKind
                || vfx.SourceHasPos != pending.BaselineHasPos;
            if (!changed)
            {
                if (Time.unscaledTime >= pending.GiveUpAt)
                    ClearPendingKill(victimNetworkId);
                return;
            }

            ClearPendingKill(victimNetworkId);
            if (IsPlayerKiller(vfx, victimNetworkId))
                ShowKillCreditLine(victimNetworkId, vfx.SourceNetworkId);
        }

        static bool IsPlayerKiller(ShipDeathVfxState vfx, int victimNetworkId) =>
            vfx.SourceNetworkId > 0 && vfx.SourceNetworkId != victimNetworkId;

        static bool IsEnvironmentDeath(ShipDeathVfxState vfx) =>
            vfx.SourceNetworkId <= 0 &&
            (vfx.Packed != 0 || vfx.SourceKind != 0 || vfx.SourceHasPos != 0 || vfx.SourceGhostId != 0);

        void ShowKillCreditLine(int victimNetworkId, int killerId)
        {
            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0)
                return;

            bool iKilled = killerId == localId;
            bool iDied = victimNetworkId == localId;
            if (!iKilled && !iDied)
                return;

            if (WorldFloatingCountManager.Instance == null)
                return;

            EcsGameBridge.RefreshPlayerDisplayNameCache();
            string otherName = EcsGameBridge.GetCachedPlayerDisplayName(iKilled ? victimNetworkId : killerId);
            string message = iKilled ? "You killed " + otherName : otherName + " killed me";
            Color color = iKilled ? KillCreditKillerColor : KillCreditVictimColor;

            // Both lines sit on the local hull. The killer reads "You killed …" over their own
            // ship; the victim reads who killed them over their own wreck.
            if (!TryGetLocalKillCreditPose(out Transform park, out Vector3 worldPos))
                return;

            Vector3 fallback = worldPos;
            fallback.y += 0.4f;

            WorldFloatingCountManager.Instance.ShowKillCredit(
                victimNetworkId,
                park,
                fallback,
                message,
                color);
        }

        /// <summary>
        /// Local hull center. Follows the proxy while it is visible; otherwise parks at its last pose.
        /// </summary>
        static bool TryGetLocalKillCreditPose(out Transform park, out Vector3 worldPos)
        {
            park = null;
            worldPos = Vector3.zero;
            if (TryGetLocalShipAnchor(out Transform localHull) && localHull != null)
            {
                worldPos = localHull.position;
                if (localHull.gameObject.activeInHierarchy)
                    park = localHull;
                return true;
            }

            return EcsGameBridge.TryGetLocalShipPresentationPosition(out worldPos);
        }

        bool IsPendingKill(int victimNetworkId) => FindPendingKill(victimNetworkId) >= 0;

        int FindPendingKill(int victimNetworkId)
        {
            for (int i = 0; i < _pendingKillCredits.Count; i++)
            {
                if (_pendingKillCredits[i].VictimNetworkId == victimNetworkId)
                    return i;
            }

            return -1;
        }

        void QueuePendingKill(int victimNetworkId, ShipDeathVfxState baseline)
        {
            if (FindPendingKill(victimNetworkId) >= 0)
                return;

            _pendingKillCredits.Add(new PendingKillCredit
            {
                VictimNetworkId = victimNetworkId,
                GiveUpAt = Time.unscaledTime + KillCreditResolveSeconds,
                BaselinePacked = baseline.Packed,
                BaselineSource = baseline.SourceNetworkId,
                BaselineKind = baseline.SourceKind,
                BaselineHasPos = baseline.SourceHasPos,
            });
        }

        void ClearPendingKill(int victimNetworkId)
        {
            int index = FindPendingKill(victimNetworkId);
            if (index >= 0)
                _pendingKillCredits.RemoveAt(index);
        }

        /// <summary>Local player hull proxy — deposit floats attach near own ship.</summary>
        static bool TryGetLocalShipAnchor(out Transform anchor)
        {
            anchor = null;
            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            if (localNetworkId <= 0)
                return false;
            return ShipWeaponProxyRegistry.TryGetHull(localNetworkId, out anchor);
        }

        /// <summary>
        /// Surface point on the rock toward the local hull — used when we have no bullet hit position.
        /// </summary>
        static Vector3 EstimateAsteroidImpactTowardLocalShip(Transform asteroidAnchor, float asteroidRadius)
        {
            Vector3 center = asteroidAnchor.position;
            if (!TryGetLocalShipAnchor(out Transform ship) || ship == null)
                return center;

            Vector3 toShip = ship.position - center;
            toShip.y = 0f;
            if (toShip.sqrMagnitude < 1e-6f)
                return center;

            return center + toShip.normalized * Mathf.Max(0.15f, asteroidRadius);
        }

        /// <summary>
        /// Hybrid asteroid proxy + drawn-mesh radius. Dictionary lookup only — no map-body gather.
        /// </summary>
        static bool TryGetAsteroidAnchor(Entity asteroidEntity, out Transform anchor, out float radius)
        {
            anchor = null;
            radius = 0f;
            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null ||
                !visualizer.TryGetProxy(asteroidEntity, out GameObject proxy) ||
                proxy == null)
                return false;

            anchor = proxy.transform;
            radius = BulletImpactAttach.GetAsteroidVisualRadiusWorld(anchor);
            return true;
        }

        /// <summary>True when the hull proxy is in front of the camera and roughly on screen.</summary>
        static bool IsAnchorOnScreen(Transform anchor)
        {
            if (anchor == null)
                return false;
            var cam = Camera.main;
            if (cam == null)
                return false;

            Vector3 vp = cam.WorldToViewportPoint(anchor.position);
            return vp.z > 0f && vp.x > -0.08f && vp.x < 1.08f && vp.y > -0.08f && vp.y < 1.08f;
        }
    }
}

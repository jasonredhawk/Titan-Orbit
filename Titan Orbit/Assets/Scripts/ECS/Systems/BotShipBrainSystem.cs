using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server brain for AI ships and for a player hull in idle theatrical mode
    /// (<see cref="TheatricalAutopilotTag"/> plus <see cref="BotShipBrain"/>, never
    /// <see cref="BotShipTag"/>). Decides a task about twice a second, then writes
    /// <see cref="ShipInput"/> every tick so the existing motor, guns, moon dock,
    /// deposit, and troop systems do the work. Home-planet mining stays the goal until
    /// this hull matches the highest level that planet can sell right now (its planet
    /// level, and never past <see cref="MaxShipLevel"/>). Gems deposited there fill the
    /// bank that buys the next hull, and that purchase stays ahead of the ability bar.
    /// A haul that is already being banked may spend one rank on a stat that makes the
    /// next haul faster — gem capacity, firepower, move speed, or energy regen — and
    /// then deposits the rest. It does not fill the other abilities, and it does not
    /// wait on those ranks before buying the hull. Each bot rolls one level-6 branch
    /// once and only buys a tree step that can still reach it, so the fleet does not
    /// pile onto the cheap side of the ladder. A nearby capture starts only after that
    /// hull is reached. Ready teammates add their troop
    /// holds together, so a planet one ship
    /// cannot zero is still taken when the fleet can carry the garrison in one wave.
    /// A load already in a friendly ring stays there until the hold is full or that
    /// planet can no longer pack a full sphere (surplus under ship level × planet level).
    /// People still in flight seat before the hull thrusts out. A short sphere sends
    /// it to the nearest friendly world in capture range that can still fill one.
    /// The 50% reserve is only the floor when no such world is in range.
    /// An unload already in the capture ring stays there until the hold is empty
    /// or the planet is captured, then until that world reaches its 49% garrison.
    /// An enemy inside this hull's bullet range retasks immediately, ahead of mining,
    /// capture, and commander orders, except during those troop dwells. With nobody
    /// in range the previous job resumes.
    /// A landed gem deposit still finishes, because one thrust tick resets that metronome.
    /// While the attack holds, one enemy stays the target for a few seconds unless
    /// that ship dies or leaves gun range. Commit spends longer facing a lead
    /// intercept than sliding beside it, and the guns fire only while the nose is
    /// on that point. A bullet on a collision course turns the hull out of the way.
    /// Asteroids on the way are avoided by sampling headings toward the goal
    /// and taking the one that stays clear the longest. A rock on that line
    /// that is quicker to destroy than to go around is shot, which opens the
    /// lane. The asteroid being mined stays a straight approach.
    /// A run of about 20 units or more holds afterburn — the same Shift overdrive a
    /// player uses — while the energy bar can pay for it, and lets go inside that
    /// so the last stretch is cruise speed.
    /// Loot from a rock that
    /// just broke is followed every tick so the hull does not sit out the scan
    /// while the gems coast away. An attack intercept
    /// cycles <see cref="BotEngagePhase"/> (acquire, approach, commit, re-evaluate).
    /// Each tick is a distance and deadline compare. A missed window thrusts off the
    /// orbit ring, then takes a new side or a new target. Guns stay locked while
    /// <see cref="ShipOrbitState.InOrbitRing"/> is set, so commit does not fire there.
    /// <para>
    /// Runs inside the predicted fixed step, after NetCode copies the command buffer
    /// into <see cref="ShipInput"/> and before <see cref="ShipPhysicsDriveSystem"/>.
    /// That copy is OrderFirst and writes the latest buffer sample (default / no thrust
    /// when nobody owns the ghost). A system that is not itself OrderFirst cannot
    /// reliably sit between that copy and the drive, so the jets would show thrust
    /// that the motor never applied.
    /// </para>
    /// Map width and height come from <see cref="MapStateSingleton"/> via
    /// <see cref="ToroidalMapEcs.TryGetMapSize"/>. Missing size skips the tick.
    /// A live mine target is kept until the half-second scan. Once that rock is gone,
    /// gems from the wreck are followed every tick. Ship and planet lists stay small
    /// and refresh every tick.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(ShipPhysicsMassSyncSystem))]
    [UpdateBefore(typeof(ShipPhysicsDriveSystem))]
    public partial struct BotShipBrainSystem : ISystem
    {
        const float DecisionInterval = 0.5f;
        /// <summary>
        /// Defend sticks to an enemy inside this distance. Attack uses the hull's
        /// bullet range (<see cref="ShipWeaponConfig.BulletMaxDistance"/>), so a
        /// ship engages anyone its guns can already reach and does not cross the map.
        /// </summary>
        const float EngageRange = 14f;
        /// <summary>
        /// Seconds an approach or an in-ring commit may spend without a shot.
        /// One float compare per ship against <see cref="SystemAPI.Time.ElapsedTime"/>.
        /// </summary>
        const float EngageWindow = 4f;
        /// <summary>How long re-evaluate thrusts out of a ring before it retargets anyway.</summary>
        const float OrbitBreakWindow = 1.5f;
        /// <summary>Commit slides beside the lead for this long, then brakes and tracks the shot.</summary>
        const float AttackMoveSeconds = 1.35f;
        /// <summary>Commit faces the intercept and fires. Longer than the slide so the nose can settle.</summary>
        const float AttackStopSeconds = 2.05f;
        /// <summary>
        /// A living attack target is not replaced before this, even if another hull is closer.
        /// Death, landing, and leaving gun range do not wait it out.
        /// </summary>
        const float CombatStickSeconds = 3.25f;
        /// <summary>
        /// After the stick expires, a new hull must be this much closer or the current one stays.
        /// A few units of crossing is not a new priority.
        /// </summary>
        const float CombatSwitchMargin = 12f;
        /// <summary>Lateral offset of the commit slide, in world units. Small so the next stop is a short turn.</summary>
        const float CommitSlideLateral = 3.5f;
        /// <summary>Nose must be this close to the lead (dot) before a ship shot is fired. About 20 degrees.</summary>
        const float ShotFacingDot = 0.94f;
        /// <summary>A bullet that will pass inside this radius of the hull is dodged.</summary>
        const float EvadeRadius = 2.75f;
        /// <summary>Shots that arrive later than this are left to the slide/track cycle.</summary>
        const float EvadeHorizon = 0.4f;
        /// <summary>
        /// Ignore bullets farther than this on the toroidal XZ plane. Map width and
        /// height come from <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        const float EvadeScan = 36f;
        /// <summary>Lateral offset of the approach aim, in world units. Sign is <see cref="BotShipBrain.ApproachSide"/>.</summary>
        const float ApproachLateral = 8f;
        /// <summary>After two failed approaches, ignore that hull this long so the next scan picks someone else.</summary>
        const float EngageAvoidSeconds = 6f;
        /// <summary>
        /// While the goal is still a rock or a loose gem, guns answer an enemy
        /// inside this reach and the hull does not follow them. Bullet range is ~30.
        /// Past this, the asteroid stays the only target.
        /// </summary>
        const float SecondaryShotRange = 22f;
        /// <summary>
        /// Crystals counted as this kill's drop. Destroy bursts coast about 8u and a
        /// jam can shove one farther; past this the gem belongs to some other wreck.
        /// Measured from the rock, so a hull that fired from <see cref="MineShotReach"/>
        /// still acquires the drop and flies in.
        /// </summary>
        const float WreckGemRadius = 24f;
        /// <summary>
        /// Keep the same crystal while it drifts. Two gems in one burst must not swap
        /// the nose every tick.
        /// </summary>
        const float GemStickRadius = 6f;
        const float DepositFill = 0.75f;
        /// <summary>
        /// Room left in the hold when a mine order is finished. Matches the scoop cutoff:
        /// closer than this, the tractor will not take another gem, so the ship should
        /// deposit instead of shooting another rock.
        /// </summary>
        const float MineOrderFullGap = 0.5f;
        /// <summary>
        /// Auto-capture only considers planets inside this toroidal distance.
        /// Homes sit about 90 apart and neutrals clear them by about 40, so this
        /// reaches the next worlds over on a 300–1000 map without a map-wide raid.
        /// A capture already in progress ignores the range so the haul home for
        /// troops does not cancel the target. Map size comes from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        const float CaptureNearbyRange = 180f;
        const float FollowDistance = 8f;
        const float HoldDistance = 6f;
        /// <summary>
        /// Highest regular hull a planet can sell. Planet level caps the next purchase
        /// at the home world's current level, and planets themselves stop at 6, so a
        /// ship at this level has nothing left to buy from the planet it spawned at.
        /// </summary>
        const int MaxShipLevel = 6;
        /// <summary>Server-only roll for the level-6 goal and a fork that still reaches it. Not ghosted.</summary>
        static uint _upgradeRoll = 0xC001D00Du;
        const float DockShipRadius = 0.8f;
        const float DockZoneMultiplier = 1.05f;
        /// <summary>Gap past the drawn rock so the hull sits close without touching it.</summary>
        const float MineSurfaceGap = 1.75f;
        /// <summary>Open fire once the rock surface is within this distance. Bullet range is ~30.</summary>
        const float MineShotReach = 20f;
        /// <summary>
        /// Stop inside the hull scoop. The live tractor settings use a hull range of 1,
        /// and a burst has more crystals than beams, so parking at 1.6 never absorbed
        /// the ones the tractor was not already pulling.
        /// </summary>
        const float CollectArrive = 0.45f;
        /// <summary>
        /// Collect has to finish the last units. <see cref="CruiseResumeGap"/> (7) parks
        /// the hull outside pickup and leaves thrust latched off while the gem sits there.
        /// </summary>
        const float CollectResumeGap = 0.45f;

        /// <summary>
        /// After thrust latches off, the hull must drift this far past the hold before
        /// thrust comes back. Stops the arrive-and-reverse twitch at a mine or escort hold.
        /// Scooping uses <see cref="CollectResumeGap"/> instead.
        /// </summary>
        const float CruiseResumeGap = 7f;
        /// <summary>
        /// Afterburn (Shift) only while the toroidal run to the goal is at least this long.
        /// Shorter hops stay at cruise so the arrive brake is unchanged.
        /// </summary>
        const float OverdriveMinDistance = 20f;
        /// <summary>
        /// Let go of afterburn below this fraction of <see cref="ShipState.MaxEnergy"/>
        /// when regen cannot cover the burn, so a shot is still paid for.
        /// </summary>
        const float OverdriveEnergyFloor = 0.32f;
        /// <summary>Grab afterburn again only after regen climbs back to this fraction.</summary>
        const float OverdriveEnergyResume = 0.5f;
        /// <summary>
        /// Extra gap past the bullet-sweep radius while the goal is still far.
        /// The sweep sits near the physics sphere; the drawn rock puffs past it.
        /// </summary>
        const float AsteroidAvoidWidePad = 0.85f;
        /// <summary>Pad once the hull is close to its goal, so a gem beside a rock can still be reached.</summary>
        const float AsteroidAvoidTightPad = 0.45f;
        /// <summary>Radians between path samples around the goal. Five steps each side, about 75 degrees.</summary>
        const float AsteroidFanStep = 0.26f;
        const int AsteroidFanSteps = 5;
        /// <summary>
        /// A rock that dies within this many seconds is worth shooting when the
        /// way around it takes longer. A corridor that is blocked on every heading
        /// may spend <see cref="AsteroidShootBlockedSeconds"/> to open a hole.
        /// </summary>
        const float AsteroidShootMaxSeconds = 2.4f;
        const float AsteroidShootBlockedSeconds = 4.2f;

        struct PlanetSnap
        {
            public Entity Entity;
            public int PlanetId;
            public TeamId Ownership;
            public float3 Position;
            public float Scale;
            public int Level;
            public int Population;
            public int HalfPopulation;
            public int MaxPopulation;
            public byte IsHome;
        }

        struct ShipSnap
        {
            public int NetworkId;
            public TeamId Team;
            public float3 Position;
            /// <summary>Planar velocity from <see cref="ShipKinematics"/>. Zero when that component is missing.</summary>
            public float3 Velocity;
            public byte Dead;
            public byte Landed;
            public int PeopleCapacity;
            public int ShipLevel;
            public int CurrentPeople;
            /// <summary>Planet a bot is already hauling troops toward. 0 when it is not.</summary>
            public int CapturePlanetId;
            /// <summary>
            /// 1 for a spawned bot or a player hull in idle theatrical mode.
            /// Capture math counts that hold. Other <see cref="BotShipIds.IsBot"/> checks stay put.
            /// </summary>
            public byte Commandable;
        }

        struct RockSnap
        {
            public float3 Position;
            public float Radius;
        }

        EntityQuery _bots;
        EntityQuery _planets;
        EntityQuery _ships;
        EntityQuery _rocks;
        EntityQuery _gems;
        /// <summary>Gem-bearing rocks for mine-target choice. Not used for steering.</summary>
        NativeList<RockSnap> _mineRocks;
        /// <summary>Nearby-cell indices filled by <see cref="BulletObstacleSpatialHash.GatherNearby"/>.</summary>
        NativeList<int> _nearbyRocks;
        NativeHashSet<int> _nearbySeen;
        BulletObstacleSpatialHash _asteroidHash;

        public void OnCreate(ref SystemState state)
        {
            // Spawned bots and theatrical player hulls both carry BotShipBrain.
            // BotShipTag stays on spawned bots only — a player hull must not take it,
            // or disconnect cleanup and the roster would treat that player as a bot.
            _bots = state.GetEntityQuery(
                ComponentType.ReadOnly<BotShipBrain>(),
                ComponentType.ReadOnly<ShipTag>());
            _planets = state.GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _ships = state.GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GhostOwner>());
            _rocks = state.GetEntityQuery(
                ComponentType.ReadOnly<AsteroidTag>(),
                ComponentType.ReadOnly<AsteroidState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _gems = state.GetEntityQuery(
                ComponentType.ReadOnly<GemTag>(),
                ComponentType.ReadOnly<GemState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GemMotionState>());
            // No RequireForUpdate on the brain query. A theatrical hull can be the
            // first brain this match, added earlier this tick by
            // TheatricalAutopilotServerSystem. An empty list returns below.
            _mineRocks = new NativeList<RockSnap>(64, Allocator.Persistent);
            _nearbyRocks = new NativeList<int>(32, Allocator.Persistent);
            _nearbySeen = new NativeHashSet<int>(32, Allocator.Persistent);
            BotShipOrderLogic.EnsureSingleton(state.EntityManager);
        }

        public void OnDestroy(ref SystemState state)
        {
            if (_asteroidHash.IsCreated)
                _asteroidHash.Dispose();
            if (_mineRocks.IsCreated)
                _mineRocks.Dispose();
            if (_nearbyRocks.IsCreated)
                _nearbyRocks.Dispose();
            if (_nearbySeen.IsCreated)
                _nearbySeen.Dispose();
        }

        public void OnUpdate(ref SystemState state)
        {
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return;

            float now = (float)SystemAPI.Time.ElapsedTime;
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            var em = state.EntityManager;
            BotTeamOrders orders = default;
            bool haveOrders = false;
            if (SystemAPI.TryGetSingleton<BotTeamOrders>(out var orderSingleton))
            {
                orders = orderSingleton;
                haveOrders = true;
            }

            using var bots = _bots.ToEntityArray(Allocator.Temp);
            if (bots.Length == 0)
                return;

            // No human hull in the match: keep the bots spawned, but do not mine, haul, or fight.
            if (!MatchHasHuman())
            {
                ParkIdle(em, bots);
                return;
            }

            // Ownership is what ends a capture order. Gather before the early scan so a
            // planet that just flipped retasks this tick, not half a second later.
            using var planets = GatherPlanets(em);
            bool anyDecide = false;
            bool anyLoot = false;
            for (int i = 0; i < bots.Length; i++)
            {
                if (!em.HasComponent<BotShipBrain>(bots[i]) || !em.HasComponent<ShipState>(bots[i]))
                    continue;
                if (em.GetComponentData<ShipState>(bots[i]).IsDead)
                    continue;
                var earlyBrain = em.GetComponentData<BotShipBrain>(bots[i]);
                if (earlyBrain.Task == BotTaskKind.Mine || earlyBrain.Task == BotTaskKind.Collect)
                    anyLoot = true;
                if (earlyBrain.NextDecisionTime <= now)
                {
                    anyDecide = true;
                    continue;
                }

                if (!haveOrders || !em.HasComponent<GhostOwner>(bots[i]))
                    continue;
                var earlyShip = em.GetComponentData<ShipState>(bots[i]);
                int earlyId = em.GetComponentData<GhostOwner>(bots[i]).NetworkId;
                BotTeamOrder earlyOrder = orders.Get(earlyShip.Team);
                if (earlyOrder.IsActive(now) && earlyOrder.Includes(earlyId) &&
                    !OrderAlreadyFinished(earlyOrder, earlyBrain) &&
                    (OrderNeedsRetask(earlyOrder, earlyBrain) ||
                     CommanderTaskDone(earlyOrder, earlyBrain, earlyShip, planets.AsArray())))
                    anyDecide = true;
            }
            using var ships = GatherShips(em);
            // Rocks every loot tick so a kill is noticed on the next tick, not half a
            // second later. The bullet hash stays on the decision scan. Gems are built
            // only once a wreck actually needs a scoop (one shared hash, not per ship).
            if (anyDecide)
                RefreshAsteroidHash(mapW, mapH);
            else if (anyLoot)
                RefreshMineRocks();
            NativeArray<RockSnap> rocks = _mineRocks.AsArray();
            GemSpatialHash lootGems = default;
            if (anyDecide)
                lootGems = BuildGemHash(mapW, mapH);
            // Combat retasks every tick. Rocks and gems are rebuilt once on the tick a
            // fight ends, so a hull can go back to mining without a half-second hole.
            bool simResourcesReady = anyDecide;
            float claimNow = (float)orbitElapsed;
            using var commanderShips = _ships.ToEntityArray(Allocator.Temp);
            using var commanderOwners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);

            for (int i = 0; i < bots.Length; i++)
            {
                Entity shipEntity = bots[i];
                if (!em.Exists(shipEntity) ||
                    !em.HasComponent<ShipState>(shipEntity) ||
                    !em.HasComponent<LocalTransform>(shipEntity) ||
                    !em.HasComponent<GhostOwner>(shipEntity) ||
                    !em.HasComponent<ShipInput>(shipEntity) ||
                    !em.HasComponent<BotShipBrain>(shipEntity))
                    continue;

                var ship = em.GetComponentData<ShipState>(shipEntity);
                var brain = em.GetComponentData<BotShipBrain>(shipEntity);
                if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                {
                    em.SetComponentData(shipEntity, new ShipInput());
                    ClearDeposit(em, shipEntity);
                    int idleId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;
                    BotTeamOrder idleOrder = haveOrders ? orders.Get(ship.Team) : default;
                    // A player's paint stays theirs. Commander skin is a bot-only copy.
                    if (BotShipIds.IsBot(idleId))
                    {
                        BotShipAimLogic.Clear(em, shipEntity);
                        BotShipPresentation.ApplyCommanderSkin(
                            em, shipEntity, idleId, idleOrder, now, commanderShips, commanderOwners);
                    }
                    continue;
                }

                // Drive job is WithAll<Simulate>. Unowned ghosts can sit with it disabled,
                // which leaves ShipInput.Thrust true for the jets and zero velocity on the hull.
                if (em.HasComponent<Simulate>(shipEntity) && !em.IsComponentEnabled<Simulate>(shipEntity))
                    em.SetComponentEnabled<Simulate>(shipEntity, true);

                // One level-6 hull, chosen the first tick this bot is alive. Death and
                // idle park keep the same branch so the ladder is not re-rolled.
                EnsureLevel6Goal(ref brain, ship.ShipLevel, ship.BranchIndex);

                float3 pos = em.GetComponentData<LocalTransform>(shipEntity).Position;
                int networkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;
                bool landed = false;
                bool docking = false;
                int dockedPlanetId = 0;
                if (em.HasComponent<ShipMoonDockState>(shipEntity))
                {
                    var dock = em.GetComponentData<ShipMoonDockState>(shipEntity);
                    landed = dock.IsFullyLanded;
                    docking = dock.MoonPlanetId != 0 && !dock.IsTakingOff;
                    if (landed)
                        dockedPlanetId = dock.MoonPlanetId;
                }
                if (!landed)
                    brain.AttributeBoughtWhileLanded = 0;
                int levelBeforeBuy = ship.ShipLevel;

                bool inOrbit = false;
                int orbitPlanetId = 0;
                if (em.HasComponent<ShipOrbitState>(shipEntity))
                {
                    var orbit = em.GetComponentData<ShipOrbitState>(shipEntity);
                    inOrbit = orbit.InOrbitRing;
                    if (inOrbit)
                        orbitPlanetId = orbit.OrbitPlanetId;
                }

                int inbound = 0;
                if (em.HasComponent<ShipPeopleTransferState>(shipEntity))
                    inbound = math.max(0, (int)math.round(
                        em.GetComponentData<ShipPeopleTransferState>(shipEntity).PeopleInTransit));

                if ((brain.Task == BotTaskKind.Follow || brain.Task == BotTaskKind.Attack) &&
                    brain.GoalNetworkId != 0 &&
                    TryShipPosition(ships.AsArray(), brain.GoalNetworkId, out float3 tracked))
                    brain.Goal = tracked;

                BotTeamOrder liveOrder = haveOrders ? orders.Get(ship.Team) : default;
                bool orderOpen = liveOrder.IsActive(now) && liveOrder.Includes(networkId)
                                 && !OrderAlreadyFinished(liveOrder, brain);
                // A finished mine, deposit, or capture must not wait out the half-second
                // scan. The hold is full, already empty, or the planet is already friendly.
                bool orderNow = orderOpen &&
                                (OrderNeedsRetask(liveOrder, brain) ||
                                 CommanderTaskDone(liveOrder, brain, ship, planets.AsArray()));
                // A hull still short of the level its home planet sells should not finish
                // a capture that started before the level check. Transport orders are
                // the exception.
                bool originGrind = HullBelowOriginCap(ship, planets.AsArray(), out _);
                bool captureTask = brain.Task == BotTaskKind.LoadTroops ||
                                   brain.Task == BotTaskKind.UnloadTroops;
                bool transportOrder = liveOrder.IsActive(now) && liveOrder.Includes(networkId) &&
                                      liveOrder.Task == BotTaskKind.Transport;
                // A moon that is already taking gems must finish. Thrust here undocks and
                // resets the deposit metronome. Every other job yields to a ship in gun range.
                bool finishingDeposit = landed && ship.CurrentGems > 0.05f && dockedPlanetId != 0 &&
                                        TryPlanet(planets.AsArray(), dockedPlanetId, out PlanetSnap dockedMoon) &&
                                        dockedMoon.Ownership == ship.Team;
                ReadGuns(
                    em, shipEntity, out float gunRange, out float bulletSpeed,
                    out float rockDps, out float shotCost);
                // Assigned before the call. The && can skip TryCombatTarget, and the
                // compiler then treats the out variable as unassigned inside if (combat).
                ShipSnap combatTarget = default;
                bool combat = !finishingDeposit &&
                              TryCombatTarget(
                                  ref brain, ships.AsArray(), pos, ship.Team, networkId, gunRange,
                                  mapW, mapH, now, out combatTarget);
                // Jets off in this ring until a load finishes, or until an unload
                // empties the hold or the planet is captured. A gun-range retask
                // would thrust out and end the dwell after the first sphere.
                bool holdTroopOrbit = HoldOrbitForTroopLoad(
                        brain, ship, inOrbit, orbitPlanetId, inbound, planets.AsArray())
                    || HoldOrbitForTroopUnload(
                        brain, ship, inOrbit, orbitPlanetId, planets.AsArray());
                if (holdTroopOrbit)
                    combat = false;
                // The target left gun range. Pick the next job this tick instead of
                // coasting at the last intercept until the half-second scan.
                bool lostAttack = !combat &&
                                  brain.Task == BotTaskKind.Attack &&
                                  brain.GoalNetworkId != 0;
                bool decide = combat || lostAttack ||
                              brain.NextDecisionTime <= now || orderNow ||
                              (originGrind && captureTask && !transportOrder);
                bool attemptedHullBuy = false;
                if (combat)
                {
                    int taskBefore = (int)brain.Task;
                    float3 goalBefore = brain.Goal;
                    SetAttack(ref brain, combatTarget, now);
                    if ((int)brain.Task != taskBefore ||
                        math.distancesq(goalBefore, brain.Goal) > 16f)
                        brain.ThrustHeld = 1;
                }
                else if (decide)
                {
                    if (!simResourcesReady)
                    {
                        RefreshAsteroidHash(mapW, mapH);
                        if (lootGems.IsCreated)
                            lootGems.Dispose();
                        lootGems = BuildGemHash(mapW, mapH);
                        rocks = _mineRocks.AsArray();
                        simResourcesReady = true;
                    }

                    BotTeamOrder order = liveOrder.IsActive(now) && liveOrder.Includes(networkId)
                        ? liveOrder
                        : default;
                    int taskBefore = (int)brain.Task;
                    float3 goalBefore = brain.Goal;
                    Choose(
                        ref brain, ship, networkId, pos, inbound, landed, dockedPlanetId, order,
                        planets.AsArray(), ships.AsArray(),
                        rocks,
                        in lootGems, _nearbyRocks, _nearbySeen,
                        mapW, mapH, gunRange, em, now, claimNow, holdTroopOrbit);
                    if (landed && (brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade))
                    {
                        // Hull buys adopt the moon they are purchased on. Only the home
                        // moon sells the tree this ship spawned with.
                        bool originDock = dockedPlanetId != 0 &&
                                          TryHome(planets.AsArray(), ship.Team, out PlanetSnap buyHome) &&
                                          buyHome.PlanetId == dockedPlanetId;
                        TryBuy(em, shipEntity, ref ship, ref brain, originDock);
                        attemptedHullBuy = true;
                    }
                    if (!orderNow)
                        brain.NextDecisionTime = now + DecisionInterval;
                    // A new goal starts from thrust-on. The latch then coasts once
                    // brakes can finish the stop, instead of carrying the old coast.
                    if ((int)brain.Task != taskBefore ||
                        math.distancesq(goalBefore, brain.Goal) > 16f)
                        brain.ThrustHeld = 1;
                }
                else if (brain.Task == BotTaskKind.LoadTroops || brain.Task == BotTaskKind.UnloadTroops)
                {
                    // Keep the load decision current between scans: seat inbound troops,
                    // fill the hold, or leave a planet that can no longer pack a full sphere.
                    int taskBefore = (int)brain.Task;
                    float3 goalBefore = brain.Goal;
                    // A hull that already finished this sentence must not keep the
                    // ordered planet. The team order can still be timing out for
                    // teammates who have not delivered yet.
                    bool transport = liveOrder.IsActive(now) && liveOrder.Includes(networkId) &&
                                     liveOrder.Task == BotTaskKind.Transport &&
                                     !OrderAlreadyFinished(liveOrder, brain);
                    if (!AdvanceTroops(
                            ref brain, ship, networkId, pos, planets.AsArray(), ships.AsArray(),
                            mapW, mapH, inbound,
                            transport, transport ? liveOrder.PlanetId : 0))
                    {
                        ClearCapture(ref brain);
                        if (TryHome(planets.AsArray(), ship.Team, out PlanetSnap home))
                            SetPlanet(ref brain, BotTaskKind.Hold, home);
                        else
                        {
                            brain.Task = BotTaskKind.None;
                            brain.GoalPlanetId = 0;
                            brain.GoalNetworkId = 0;
                        }
                    }

                    if ((int)brain.Task != taskBefore ||
                        math.distancesq(goalBefore, brain.Goal) > 16f)
                        brain.ThrustHeld = 1;
                }
                else if (!landed &&
                         (brain.Task == BotTaskKind.Mine || brain.Task == BotTaskKind.Collect))
                {
                    // The half-second scan is what left miners parked on a dead rock.
                    // Follow the burst as soon as the rock is gone, then the next rock.
                    bool rockHeld = brain.Task == BotTaskKind.Mine &&
                                    TryKeepMineRock(ref brain, rocks, mapW, mapH);
                    if (!rockHeld)
                    {
                        if (!lootGems.IsCreated)
                            lootGems = BuildGemHash(mapW, mapH);
                        TickLoot(
                            ref brain, ship, networkId, pos, rocks,
                            in lootGems, _nearbyRocks, _nearbySeen,
                            mapW, mapH, em, claimNow);
                    }
                }

                float3 velocity = float3.zero;
                if (em.HasComponent<ShipKinematics>(shipEntity))
                {
                    velocity = em.GetComponentData<ShipKinematics>(shipEntity).Velocity;
                    velocity.y = 0f;
                }

                LocalTransform shipTransform = em.GetComponentData<LocalTransform>(shipEntity);
                quaternion rotation = shipTransform.Rotation;
                DynamicBuffer<BulletElement> liveBullets = default;
                bool hasBullets = false;
                if (SystemAPI.TryGetSingletonEntity<ActiveBulletsTag>(out Entity bulletEntity) &&
                    em.HasBuffer<BulletElement>(bulletEntity))
                {
                    liveBullets = em.GetBuffer<BulletElement>(bulletEntity, true);
                    hasBullets = true;
                }

                // One helpful ability per landing, after any hull attempt. A hull that
                // was just bought cleared the bar, so this tick banks the rest instead
                // of spending a rank that would have been wiped. While a higher hull is
                // still for sale, wait for the decision that tries to buy it.
                bool boughtHull = ship.ShipLevel != levelBeforeBuy;
                bool hullForSale = !boughtHull &&
                                   brain.LevelBuyBlocked == 0 &&
                                   HullBelowOriginCap(ship, planets.AsArray(), out _);
                if (landed && !boughtHull && (!hullForSale || attemptedHullBuy))
                    TrySpendHelpfulAbility(em, shipEntity, ref ship, ref brain);

                bool allowOverdrive = true;
                if (em.HasComponent<MegaShipState>(shipEntity) &&
                    em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                    allowOverdrive = false;
                float energyRegen = 5f;
                float energyDrain = ShipOverdriveTuning.DefaultEnergyDrainPerSecond;
                if (em.HasComponent<ShipVitalsConfig>(shipEntity))
                    energyRegen = em.GetComponentData<ShipVitalsConfig>(shipEntity).EnergyRegenPerSecond;
                if (em.HasComponent<ShipMotorConfig>(shipEntity))
                {
                    float drain = em.GetComponentData<ShipMotorConfig>(shipEntity).ThrustEnergyDrainPerSecond;
                    if (drain > 0.01f)
                        energyDrain = drain;
                }

                var input = BuildInput(
                    ref brain, ship, networkId, pos, rotation, velocity, landed, docking, inOrbit,
                    orbitPlanetId, inbound,
                    planets.AsArray(), ships.AsArray(),
                    mapW, mapH, gunRange, bulletSpeed, orbitElapsed, now, hasBullets, liveBullets,
                    allowOverdrive, energyRegen, energyDrain);
                // Map size is the same MapStateSingleton read at the top of OnUpdate.
                SteerAroundAsteroids(
                    ref input, ref brain, pos, rotation, velocity, shipTransform.Scale,
                    landed, docking, inOrbit, mapW, mapH, gunRange, rockDps,
                    ship.CurrentEnergy, shotCost, em);
                // Commander material replaces bot paint while this hull is still on
                // the order. A finished objective drops it the same tick the ship
                // goes back to its own program. The same write on a player hull
                // would wipe their accents when the order ends.
                if (BotShipIds.IsBot(networkId))
                {
                    BotTeamOrder skinOrder = OrderAlreadyFinished(liveOrder, brain) ? default : liveOrder;
                    BotShipPresentation.ApplyCommanderSkin(
                        em, shipEntity, networkId, skinOrder, now, commanderShips, commanderOwners);
                }
                em.SetComponentData(shipEntity, input);
                em.SetComponentData(shipEntity, brain);
                // Teammate aim line, including a player hull this brain is flying in
                // theatrical mode. Identity only — a chased hull is a network id,
                // not a position rewritten every tick.
                BotShipAimLogic.Write(em, shipEntity, brain);

                bool wantDeposit = input.WantDepositGems;
                if (em.HasComponent<ShipDepositIntent>(shipEntity))
                    em.SetComponentData(shipEntity, new ShipDepositIntent { WantDepositGems = wantDeposit });
                else if (wantDeposit)
                    em.AddComponentData(shipEntity, new ShipDepositIntent { WantDepositGems = true });
            }

            if (lootGems.IsCreated)
                lootGems.Dispose();
        }

        static void ClearDeposit(EntityManager em, Entity ship)
        {
            if (em.HasComponent<ShipDepositIntent>(ship))
                em.SetComponentData(ship, new ShipDepositIntent());
        }

        /// <summary>
        /// True when a real player already has a team ship. Dead humans still count —
        /// they are in the match. Bots and hulls waiting on Join Team do not.
        /// </summary>
        bool MatchHasHuman()
        {
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            int count = math.min(owners.Length, states.Length);
            for (int i = 0; i < count; i++)
            {
                if (BotShipIds.IsBot(owners[i].NetworkId))
                    continue;
                if (states[i].Team == TeamId.None || states[i].AwaitingTeamSelection)
                    continue;
                return true;
            }

            return false;
        }

        /// <summary>Zeros thrust and drops a copied commander material. The entity stays in the world.</summary>
        static void ParkIdle(EntityManager em, NativeArray<Entity> bots)
        {
            for (int i = 0; i < bots.Length; i++)
            {
                Entity ship = bots[i];
                if (!em.Exists(ship))
                    continue;

                if (em.HasComponent<ShipInput>(ship))
                    em.SetComponentData(ship, new ShipInput());

                if (em.HasComponent<BotShipBrain>(ship))
                {
                    BotShipBrain brain = em.GetComponentData<BotShipBrain>(ship);
                    if (brain.Task != BotTaskKind.None || brain.GoalNetworkId != 0 || brain.GoalPlanetId != 0)
                        em.SetComponentData(ship, brain.ClearedKeepingGoal());
                }

                ClearDeposit(em, ship);
                BotShipAimLogic.Clear(em, ship);
                BotShipPresentation.ClearCommanderSkin(em, ship);
            }
        }

        /// <summary>
        /// Picks the next job for one AI ship. Combat, a live commander order, and a
        /// deposit already in progress win. Otherwise the ship buys the next hull the
        /// home moon can sell before it looks for a capture.
        /// </summary>
        static void Choose(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            bool landed,
            int dockedPlanetId,
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            float gunRange,
            EntityManager em,
            float now,
            float claimNow,
            bool holdTroopOrbit)
        {
            // A mine order ends when the hold cannot take another gem. A deposit order
            // ends when the hold is empty. A capture order ends once that planet is
            // friendly, after any garrison drop still aboard. This ship then uses its
            // own program. The team order stays up so a hull that is not done yet
            // keeps following it. A new sentence has a new ExpireTime and retasks this ship.
            if (order.Task != BotTaskKind.None && order.Includes(networkId) &&
                !OrderAlreadyFinished(order, brain) &&
                CommanderTaskDone(order, brain, ship, planets))
            {
                brain.FinishedOrderExpireTime = order.ExpireTime;
                brain.FinishedOrderTask = order.Task;
            }

            // Cargo leaves only through GemDepositSystem: one shipLevel × planetLevel
            // chunk per beat, same as a player holding deposit. Stay on this moon until
            // the hold is empty so an order or a nearby enemy cannot cut the metronome.
            if (landed && ship.CurrentGems > 0.05f &&
                dockedPlanetId != 0 &&
                TryPlanet(planets, dockedPlanetId, out PlanetSnap docked) &&
                docked.Ownership == ship.Team)
            {
                ClearCapture(ref brain);
                SetDeposit(ref brain, docked);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // Gun range is the top priority. Mining, capture, and a commander order
            // resume on the tick that ship leaves range. CapturePlanetId is left set
            // so the haul continues after the fight. A troop dwell is the exception:
            // leaving a load drops spheres that have not seated, and leaving an
            // unload stops the drop before the hold is empty.
            if (!holdTroopOrbit &&
                TryCombatTarget(
                    ref brain, ships, pos, ship.Team, networkId, gunRange, mapW, mapH, now,
                    out ShipSnap combat))
            {
                SetAttack(ref brain, combat, now);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            if (order.Task != BotTaskKind.None && order.Includes(networkId) &&
                !OrderAlreadyFinished(order, brain))
            {
                ApplyOrder(
                    ref brain, ship, networkId, pos, inbound, order, planets, ships, rocks,
                    gems, nearby, seen, mapW, mapH, gunRange, em, claimNow, now);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // The home planet sells hulls up to its own level, and never past
            // MaxShipLevel. Until this ship is there, it mines and buys. Captures
            // wait, including one already picked.
            bool grinding = HullBelowOriginCap(ship, planets, out PlanetSnap origin);
            if (!grinding &&
                AdvanceTroops(
                    ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound, false, 0))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            ClearCapture(ref brain);

            if (grinding &&
                ContinueOriginGrind(
                    ref brain, ship, networkId, pos, in origin, rocks, in gems, nearby, seen,
                    mapW, mapH, em, claimNow))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            bool nearFull = ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill;
            if (nearFull && TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap depositMoon))
            {
                SetDeposit(ref brain, depositMoon);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // Stay on the same rock until it is out of gems. Re-picking the nearest
            // rock every decision makes a dodge inside a cluster look like a new target.
            if (TryKeepMineRock(ref brain, rocks, mapW, mapH))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            if (TryNearestRock(rocks, pos, networkId, mapW, mapH, out RockSnap rock))
            {
                SetMine(ref brain, rock);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // An enemy in gun range already took the task above. With none left, wait at home.
            if (TryHome(planets, ship.Team, out PlanetSnap home))
                SetPlanet(ref brain, BotTaskKind.Hold, home);
            NoteTask(ref brain, ship.CurrentPeople, now);
        }

        /// <summary>
        /// True while <paramref name="ship"/> can still buy a higher hull from its
        /// team's home planet. That moon sells up to its current level, and planets
        /// stop at <see cref="MaxShipLevel"/>, so a matching hull is done.
        /// </summary>
        static bool HullBelowOriginCap(in ShipState ship, NativeArray<PlanetSnap> planets, out PlanetSnap origin)
        {
            origin = default;
            if (ship.ShipLevel >= MaxShipLevel)
                return false;
            if (!TryHome(planets, ship.Team, out origin))
                return false;
            int cap = math.min(MaxShipLevel, math.max(1, origin.Level));
            return ship.ShipLevel < cap;
        }

        static void NoteTask(ref BotShipBrain brain, int people, float now)
        {
            if (brain.TaskClock <= 0f || people != brain.PeopleSnapshot)
            {
                brain.TaskClock = now;
                brain.PeopleSnapshot = people;
            }
        }

        /// <summary>
        /// Mine asteroids and bring the gems home until <paramref name="ship"/> can buy
        /// the next hull <paramref name="origin"/> already sells. A deposit fills the
        /// bank that purchase spends, and that buy runs on the landing. An empty hold
        /// does not fly home just to try the store — that was every ship's first job.
        /// The moon is a full hold, or gems with no rock left. One helpful ability
        /// may be skimmed from the hold on the way into the bank.
        /// </summary>
        static bool ContinueOriginGrind(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            in PlanetSnap origin,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            bool nearFull = ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill;
            if (nearFull)
            {
                SetDeposit(ref brain, origin);
                return true;
            }

            if (TryKeepMineRock(ref brain, rocks, mapW, mapH))
                return true;

            if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
                return true;

            if (TryNearestRock(rocks, pos, networkId, mapW, mapH, out RockSnap rock))
            {
                SetMine(ref brain, rock);
                return true;
            }

            // No rock left. A partial hold still belongs on the home moon, where it
            // becomes the bank the next hull is bought with.
            if (ship.CurrentGems > 0.05f)
            {
                SetDeposit(ref brain, origin);
                return true;
            }

            // Nothing left to shoot. Sit on the home moon so a planet that levels up
            // under this ship can be bought without wandering into a capture.
            SetPlanet(ref brain, BotTaskKind.Hold, origin);
            return true;
        }

        static void ApplyOrder(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            float gunRange,
            EntityManager em,
            float claimNow,
            float now)
        {
            if (order.Task != BotTaskKind.Transport)
                ClearCapture(ref brain);

            float3 ping = order.HasWaypoint != 0 ? order.Waypoint : pos;
            switch (order.Task)
            {
                case BotTaskKind.Mine:
                    if (TryKeepMineRock(ref brain, rocks, mapW, mapH))
                        return;
                    if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
                        return;
                    if (TryNearestRock(rocks, pos, networkId, mapW, mapH, out RockSnap rock))
                    {
                        SetMine(ref brain, rock);
                    }
                    else
                    {
                        brain.Task = BotTaskKind.Advance;
                        brain.Goal = ping;
                        brain.GoalPlanetId = 0;
                        brain.GoalNetworkId = 0;
                    }
                    return;
                case BotTaskKind.Deposit:
                    if (TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap moon))
                        SetDeposit(ref brain, moon);
                    return;
                case BotTaskKind.Transport:
                    if (!AdvanceTroops(
                            ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound,
                            true, order.PlanetId))
                    {
                        ClearCapture(ref brain);
                        brain.Task = BotTaskKind.Advance;
                        brain.Goal = ping;
                        brain.GoalPlanetId = 0;
                        brain.GoalNetworkId = 0;
                    }
                    return;
                case BotTaskKind.Attack:
                    if (order.SubjectNetworkId > 0 &&
                        TryShip(ships, order.SubjectNetworkId, out ShipSnap marked) &&
                        marked.Dead == 0 &&
                        marked.Team != ship.Team &&
                        marked.Team != TeamId.None &&
                        ToroidalMapEcs.ToroidalDistance(pos, marked.Position, mapW, mapH) <= gunRange)
                    {
                        SetAttack(ref brain, marked, now);
                        return;
                    }

                    int skip = brain.AvoidUntil > now ? brain.AvoidNetworkId : 0;
                    if (TryNearestEnemy(ships, pos, ship.Team, networkId, gunRange, mapW, mapH, out ShipSnap enemy, skip))
                    {
                        SetAttack(ref brain, enemy, now);
                        return;
                    }

                    brain.Task = BotTaskKind.Attack;
                    brain.Goal = ping;
                    brain.GoalPlanetId = order.PlanetId;
                    brain.GoalNetworkId = 0;
                    brain.EngagePhase = BotEngagePhase.Acquire;
                    brain.EngageTries = 0;
                    brain.ApproachSide = 0;
                    brain.EngageDeadline = 0f;
                    return;
                case BotTaskKind.Defend:
                    if (order.PlanetId != 0 && TryPlanet(planets, order.PlanetId, out PlanetSnap planet))
                        SetPlanet(ref brain, BotTaskKind.Defend, planet);
                    else
                    {
                        brain.Task = BotTaskKind.Defend;
                        brain.Goal = ping;
                        brain.GoalPlanetId = 0;
                        brain.GoalNetworkId = 0;
                    }
                    return;
                case BotTaskKind.Follow:
                    if (order.SubjectNetworkId > 0 &&
                        TryShip(ships, order.SubjectNetworkId, out ShipSnap lead) &&
                        lead.Dead == 0 &&
                        lead.Team == ship.Team)
                    {
                        brain.Task = BotTaskKind.Follow;
                        brain.Goal = lead.Position;
                        brain.GoalNetworkId = lead.NetworkId;
                        brain.GoalPlanetId = 0;
                        return;
                    }

                    brain.Task = BotTaskKind.Hold;
                    brain.Goal = ping;
                    brain.GoalNetworkId = 0;
                    brain.GoalPlanetId = 0;
                    return;
                case BotTaskKind.Advance:
                    brain.Task = BotTaskKind.Advance;
                    brain.Goal = ping;
                    brain.GoalPlanetId = order.PlanetId;
                    brain.GoalNetworkId = 0;
                    return;
                default:
                    brain.Task = BotTaskKind.Hold;
                    brain.Goal = ping;
                    brain.GoalPlanetId = 0;
                    brain.GoalNetworkId = 0;
                    return;
            }
        }

        /// <summary>
        /// Buys the next hull from the home moon's gem bank when this ship is docked
        /// there. This stays ahead of ability ranks. A successful buy clears the bar,
        /// so <see cref="TrySpendHelpfulAbility"/> runs after it and skips the tick
        /// the hull was just purchased.
        /// </summary>
        static void TryBuy(
            EntityManager em,
            Entity shipEntity,
            ref ShipState ship,
            ref BotShipBrain brain,
            bool allowHullUpgrade)
        {
            if (!em.HasComponent<ShipMoonDockState>(shipEntity))
                return;
            int storePlanetId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
            if (storePlanetId == 0)
                return;

            EnsureLevel6Goal(ref brain, ship.ShipLevel, ship.BranchIndex);
            int nextLevel = ship.ShipLevel + 1;
            if (allowHullUpgrade &&
                nextLevel <= MaxShipLevel &&
                brain.GoalLevel6Chosen != 0 &&
                TryStepTowardLevel6Goal(
                    ship.ShipLevel, ship.BranchIndex, brain.GoalLevel6Branch, out int branch) &&
                UpgradeTree.IsValidUpgradeStep(ship.ShipLevel, ship.BranchIndex, nextLevel, branch))
            {
                if (MoonOrbitStoreSystem.TryPurchaseShipUpgradeForNetworkId(
                        em,
                        em.GetComponentData<GhostOwner>(shipEntity).NetworkId,
                        storePlanetId,
                        nextLevel,
                        branch,
                        out FixedString128Bytes message))
                {
                    ship = em.GetComponentData<ShipState>(shipEntity);
                    brain.LevelBuyBlocked = 0;
                }
                else if (ship.CurrentGems <= 0.05f &&
                         message.ToString() != "Planet level too low.")
                {
                    // The hold is already in the bank and this moon still will not
                    // sell the next hull. Leave and mine. A planet-level rejection
                    // does not set this: the next scan buys as soon as a deposit
                    // raises the home world.
                    brain.LevelBuyBlocked = 1;
                }
            }
        }

        /// <summary>
        /// Buys one rank of a stat that speeds the next gem haul, then leaves the
        /// rest of the hold for the planet bank. Only gem capacity, firepower,
        /// move speed, and energy regen qualify, and only while that stat is still
        /// at 0. One landing buys one rank. The next hull is not delayed for this.
        /// </summary>
        static void TrySpendHelpfulAbility(
            EntityManager em,
            Entity shipEntity,
            ref ShipState ship,
            ref BotShipBrain brain)
        {
            if (brain.AttributeBoughtWhileLanded != 0)
                return;
            if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                return;
            // Titans do not use the bottom bar. TryPurchase would refuse them anyway.
            if (em.HasComponent<MegaShipState>(shipEntity) &&
                em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                return;

            ShipAttributeUpgradeState attrs = em.HasComponent<ShipAttributeUpgradeState>(shipEntity)
                ? em.GetComponentData<ShipAttributeUpgradeState>(shipEntity)
                : default;
            if (!TryPickHelpfulAbility(attrs, ship.ShipLevel, ship.CurrentGems, out int attribute))
                return;

            if (!ShipAttributeUpgradeLogic.TryPurchase(em, shipEntity, attribute))
                return;

            brain.AttributeBoughtWhileLanded = 1;
            ship = em.GetComponentData<ShipState>(shipEntity);
        }

        /// <summary>
        /// Rolls <see cref="BotShipBrain.GoalLevel6Branch"/> once, among level-6 branches
        /// this hull can still reach. A branch already on file is kept while the tree
        /// can still get there. Level 6 remembers the hull it is already flying.
        /// </summary>
        static void EnsureLevel6Goal(ref BotShipBrain brain, int shipLevel, int branchIndex)
        {
            int goal = brain.GoalLevel6Branch;
            if (brain.GoalLevel6Chosen != 0 && Level6GoalReachable(shipLevel, branchIndex, goal))
                return;

            if (shipLevel >= MaxShipLevel)
            {
                int count = UpgradeTree.GetShipCountForLevel(MaxShipLevel);
                if (branchIndex < 0 || branchIndex >= count)
                    return;
                brain.GoalLevel6Chosen = 1;
                brain.GoalLevel6Branch = (byte)branchIndex;
                return;
            }

            if (!TryRollReachableLevel6(shipLevel, branchIndex, out int rolled))
                return;
            brain.GoalLevel6Chosen = 1;
            brain.GoalLevel6Branch = (byte)rolled;
        }

        /// <summary>
        /// True when <paramref name="goal"/> is a level-6 branch this hull can still
        /// reach. Each step stays on the current branch or moves one higher, so the
        /// goal has to sit between the current branch and that branch plus the steps left.
        /// </summary>
        static bool Level6GoalReachable(int shipLevel, int branchIndex, int goal)
        {
            int count = UpgradeTree.GetShipCountForLevel(MaxShipLevel);
            if (goal < 0 || goal >= count || branchIndex < 0)
                return false;
            if (shipLevel >= MaxShipLevel)
                return shipLevel == MaxShipLevel && branchIndex == goal;
            if (shipLevel < 1)
                return false;
            int steps = MaxShipLevel - shipLevel;
            return goal >= branchIndex && goal <= branchIndex + steps;
        }

        /// <summary>Uniform pick among level-6 branches still reachable from this hull.</summary>
        static bool TryRollReachableLevel6(int shipLevel, int branchIndex, out int goal)
        {
            goal = 0;
            if (shipLevel < 1 || shipLevel >= MaxShipLevel || branchIndex < 0)
                return false;
            int steps = MaxShipLevel - shipLevel;
            int min = branchIndex;
            int max = branchIndex + steps;
            int cap = UpgradeTree.GetShipCountForLevel(MaxShipLevel) - 1;
            if (max > cap)
                max = cap;
            if (min > max)
                return false;
            int span = max - min + 1;
            goal = min + (int)(NextUpgradeRoll() % (uint)span);
            return true;
        }

        /// <summary>
        /// Next hull on the way to <paramref name="goal"/>. A step is legal when the
        /// tree allows it and the goal is still reachable afterward. When staying and
        /// moving up both still arrive, either purchase is taken.
        /// </summary>
        static bool TryStepTowardLevel6Goal(int fromLevel, int fromBranch, int goal, out int branch)
        {
            branch = fromBranch;
            bool stay = StepReachesLevel6Goal(fromLevel, fromBranch, fromBranch, goal);
            bool rise = StepReachesLevel6Goal(fromLevel, fromBranch, fromBranch + 1, goal);
            if (!stay && !rise)
                return false;
            if (stay && rise)
            {
                branch = (NextUpgradeRoll() & 1u) == 0u ? fromBranch : fromBranch + 1;
                return true;
            }

            branch = stay ? fromBranch : fromBranch + 1;
            return true;
        }

        static bool StepReachesLevel6Goal(int fromLevel, int fromBranch, int nextBranch, int goal)
        {
            int nextLevel = fromLevel + 1;
            if (!UpgradeTree.IsValidUpgradeStep(fromLevel, fromBranch, nextLevel, nextBranch))
                return false;
            return Level6GoalReachable(nextLevel, nextBranch, goal);
        }

        static uint NextUpgradeRoll()
        {
            uint x = _upgradeRoll;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            if (x == 0u)
                x = 0xC001D00Du;
            _upgradeRoll = x;
            return x;
        }

        /// <summary>
        /// Next helpful ability that is still at 0 and affordable from cargo.
        /// Gem capacity first (larger hauls), then firepower (faster rocks),
        /// move speed (shorter trips), then energy regen (stay under thrust).
        /// One rank is enough. Further ranks would compete with the next hull.
        /// </summary>
        static bool TryPickHelpfulAbility(in ShipAttributeUpgradeState attrs, int shipLevel, float gems, out int index)
        {
            index = -1;
            if (shipLevel < 1)
                return false;
            int cost = ShipAttributeUpgradeLogic.GetUpgradeCost(shipLevel);
            if (gems < cost - 0.01f)
                return false;

            // Indices match ShipAttributeUpgradeLogic: 8 gem cap, 0 firepower,
            // 6 move speed, 5 energy regen.
            if (attrs.GemCapacity < 1)
                index = 8;
            else if (attrs.FirePower < 1)
                index = 0;
            else if (attrs.MovementSpeed < 1)
                index = 6;
            else if (attrs.EnergyRegen < 1)
                index = 5;
            else
                return false;

            return true;
        }

        /// <summary>
        /// Turns the current task into thrust, aim, fire, and deposit for this tick.
        /// </summary>
        static ShipInput BuildInput(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            quaternion rotation,
            float3 velocity,
            bool landed,
            bool docking,
            bool inOrbit,
            int orbitPlanetId,
            int inbound,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            float gunRange,
            float bulletSpeed,
            double orbitElapsed,
            float now,
            bool hasBullets,
            DynamicBuffer<BulletElement> bullets,
            bool allowOverdrive,
            float energyRegen,
            float energyDrain)
        {
            // Heading and thrust are separate, same as a player. AimPlanarDir is the
            // direction to face. ShipPhysicsDriveLogic turns the hull toward it at the
            // ship's rotation speed, then thrust accelerates along that facing.
            // Thrust latches off once brakes can finish the stop, and stays off until
            // the hull is clearly outside the hold. Flipping it every tick aliases
            // through the snapshot and looks like the client cannot catch the server.
            float speed = math.length(new float2(velocity.x, velocity.z));
            var input = new ShipInput();
            float3 aim = brain.Goal;
            bool thrust = true;
            bool releaseThrust = false;
            bool fire = false;
            bool deposit = false;

            switch (brain.Task)
            {
                case BotTaskKind.Deposit:
                case BotTaskKind.Upgrade:
                    if (TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap moonPlanet))
                    {
                        aim = MoonPosition(pos, moonPlanet, orbitElapsed, mapW, mapH);
                        float dockRadius = PlanetGemMoonMath.GetMoonDockZoneRadiusWorld(
                            moonPlanet.Scale, moonPlanet.IsHome != 0, DockShipRadius, DockZoneMultiplier);
                        float dist = ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH);
                        bool inside = dist <= dockRadius;
                        deposit = landed && ship.CurrentGems > 0.05f;
                        // Same as letting go of the stick. Thrust inside the dock zone
                        // cancels landing, and the hull sinks into the moon mesh.
                        if (landed || docking || inside)
                        {
                            thrust = false;
                            releaseThrust = true;
                        }
                        else
                            thrust = true;
                    }
                    break;
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                    if (TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap orbitPlanet))
                    {
                        aim = RingPoint(pos, orbitPlanet, mapW, mapH);
                        // Thrust in the ring ends the dwell. Stay on a load until the hold
                        // is full or this planet can no longer pack a full sphere. Stay on
                        // an unload until the hold is empty or the planet is captured. The
                        // hold helpers require this ring to be the goal planet, so a hull
                        // still on the friendly ring keeps thrusting toward the world it is taking.
                        bool stayForLoad = HoldOrbitForTroopLoad(
                            brain, ship, inOrbit, orbitPlanetId, inbound, planets);
                        bool stayForUnload = HoldOrbitForTroopUnload(
                            brain, ship, inOrbit, orbitPlanetId, planets);
                        bool stayForTransfer = stayForLoad || stayForUnload;
                        thrust = !stayForTransfer;
                        releaseThrust = stayForTransfer;
                    }
                    break;
                case BotTaskKind.Mine:
                {
                    aim = brain.Goal;
                    float stop = math.max(2f, brain.GoalRadius);
                    float dist = ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH);
                    thrust = CruiseToward(dist, stop, speed, ref brain.ThrustHeld);
                    break;
                }
                case BotTaskKind.Collect:
                    aim = brain.Goal;
                    // Keep closing. The mine-hold gap (7u) latches thrust off outside
                    // pickup range, and the old range check did the same once a crystal
                    // coasted past ~18u. Hull scoop is about 1u.
                    thrust = CruiseToward(
                        ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH),
                        CollectArrive, speed, ref brain.ThrustHeld, CollectResumeGap);
                    break;
                case BotTaskKind.Attack:
                    aim = brain.Goal;
                    {
                        float dist = ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH);
                        TickEngage(ref brain, now, dist, inOrbit, gunRange);
                        bool trackingEnemy = brain.GoalNetworkId != 0;
                        // A ping with no hull still flies to the goal. A tracked hull
                        // uses the engage phase. Coasting inside a ring hands the ship
                        // to the passive orbit motor, and guns stay locked there.
                        if (!trackingEnemy)
                        {
                            brain.EngagePhase = BotEngagePhase.Acquire;
                            if (inOrbit && TryPlanet(planets, orbitPlanetId, out PlanetSnap ring))
                                aim = HoldOutsideRing(pos, ring, mapW, mapH);
                            thrust = inOrbit || CruiseToward(dist, 10f, speed, ref brain.ThrustHeld);
                            fire = false;
                            break;
                        }

                        // A shot on a collision course beats the attack. The hull turns
                        // across the bullet and thrusts. Guns wait until it faces the lead again.
                        if (TryEvadeBullet(
                                hasBullets, bullets, pos, velocity, ship.Team, mapW, mapH,
                                out float3 dodgeAim))
                        {
                            aim = dodgeAim;
                            thrust = true;
                            brain.ThrustHeld = 1;
                            fire = false;
                            break;
                        }

                        bool coast = AttackCoast(now, networkId);
                        PlanetSnap orbiting = default;
                        bool leavingRing = inOrbit && TryPlanet(planets, orbitPlanetId, out orbiting);
                        float3 targetVel = float3.zero;
                        if (TryShip(ships, brain.GoalNetworkId, out ShipSnap aimed))
                            targetVel = aimed.Velocity;
                        float3 lead = LeadAim(
                            pos, velocity, brain.Goal, targetVel, bulletSpeed, gunRange, mapW, mapH);
                        if (leavingRing)
                            aim = HoldOutsideRing(pos, orbiting, mapW, mapH);
                        else if (brain.EngagePhase == BotEngagePhase.Approach ||
                                 brain.EngagePhase == BotEngagePhase.Reevaluate)
                            aim = ApproachAim(pos, brain.Goal, brain.ApproachSide, mapW, mapH);
                        else if (coast)
                            aim = lead;
                        else
                        {
                            // Scale the slide down when the hull is close, so the turn
                            // back onto the lead stays inside the track window.
                            float slide = math.min(CommitSlideLateral, math.max(1.2f, dist * 0.18f));
                            aim = ApproachAim(
                                pos, lead, brain.ApproachSide, mapW, mapH, slide);
                        }

                        if (inOrbit ||
                            brain.EngagePhase == BotEngagePhase.Approach ||
                            brain.EngagePhase == BotEngagePhase.Reevaluate)
                        {
                            thrust = true;
                            brain.ThrustHeld = 1;
                        }
                        else if (coast)
                        {
                            thrust = false;
                            brain.ThrustHeld = 0;
                        }
                        else
                        {
                            thrust = true;
                            brain.ThrustHeld = 1;
                        }

                        // Barrels fire along the nose, or at this aim point in point mode.
                        // Only the track half is on the intercept. The slide and the
                        // approach offset are movement, so those ticks do not shoot.
                        fire = !inOrbit &&
                               dist <= gunRange &&
                               brain.EngagePhase == BotEngagePhase.Commit &&
                               coast &&
                               HullFaces(rotation, pos, lead, mapW, mapH, ShotFacingDot);
                    }
                    break;
                case BotTaskKind.Defend:
                    if (brain.GoalPlanetId != 0 && TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap holdPlanet))
                        aim = HoldOutsideRing(pos, holdPlanet, mapW, mapH);
                    else
                        aim = brain.Goal;
                    {
                        float hold = HoldDistance;
                        float3 cruise = aim;
                        if (TryStickyEnemy(ref brain, ships, pos, ship.Team, networkId, mapW, mapH, now, out ShipSnap hostile))
                        {
                            // Close on the ship. The aim point is the intercept, which
                            // sits ahead of a moving hull and is the wrong place to stop.
                            cruise = hostile.Position;
                            aim = LeadAim(
                                pos, velocity, hostile.Position, hostile.Velocity,
                                bulletSpeed, gunRange, mapW, mapH);
                            hold = FollowDistance;
                            float shotDist = ToroidalMapEcs.ToroidalDistance(
                                pos, hostile.Position, mapW, mapH);
                            fire = !inOrbit &&
                                   shotDist <= gunRange &&
                                   HullFaces(rotation, pos, aim, mapW, mapH, ShotFacingDot);
                        }

                        float dist = ToroidalMapEcs.ToroidalDistance(pos, cruise, mapW, mapH);
                        thrust = CruiseToward(dist, hold, speed, ref brain.ThrustHeld);
                    }
                    break;
                case BotTaskKind.Follow:
                    aim = brain.Goal;
                    thrust = CruiseToward(
                        ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH),
                        FollowDistance, speed, ref brain.ThrustHeld);
                    break;
                default:
                    if (brain.GoalPlanetId != 0 && TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap holdHome))
                        aim = HoldOutsideRing(pos, holdHome, mapW, mapH);
                    else
                        aim = brain.Goal;
                    thrust = CruiseToward(
                        ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH),
                        HoldDistance, speed, ref brain.ThrustHeld);
                    break;
            }

            // Coasting must set releaseThrust. Otherwise the orbit override below
            // forces thrust back on inside a ring and the hull spirals instead of
            // settling on the passive orbit motor.
            if (!thrust)
                releaseThrust = true;

            // Releasing thrust inside the orbit annulus hands the hull to the passive
            // orbit motor, which keeps it on the ring facing the goal.
            // A landed ship with cargo must keep thrust off every tick. One thrust
            // tick undocks and resets the deposit metronome.
            bool unloadCargo = landed && ship.CurrentGems > 0.05f;
            if (unloadCargo)
            {
                thrust = false;
                releaseThrust = true;
                deposit = true;
            }
            else if (docking && (brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade))
            {
                thrust = false;
                releaseThrust = true;
            }
            else if (inOrbit && !releaseThrust)
                thrust = true;
            else if (landed && brain.Task != BotTaskKind.Deposit && brain.Task != BotTaskKind.Upgrade)
                thrust = true;

            // Secondary target. The mine goal stays put. Guns turn onto a close enemy
            // and thrust stays off so the hull brakes instead of chasing.
            // A scoop is the exception: braking here left the drop on the ground while
            // the hull waited out the next scan. Deposit, docking, and orbit are left
            // alone so a level-up is not cut short.
            bool chasingLoot = false;
            if (brain.Task == BotTaskKind.Collect)
            {
                float lootDist = ToroidalMapEcs.ToroidalDistance(pos, brain.Goal, mapW, mapH);
                chasingLoot = lootDist > CollectArrive + CollectResumeGap;
            }

            bool shootShip = false;
            if (!chasingLoot && !landed && !docking && !inOrbit && !unloadCargo &&
                (brain.Task == BotTaskKind.Mine || brain.Task == BotTaskKind.Collect) &&
                TrySecondaryShip(
                    ref brain, ships, pos, ship.Team, networkId, mapW, mapH, now, out ShipSnap threat))
            {
                aim = LeadAim(
                    pos, velocity, threat.Position, threat.Velocity,
                    bulletSpeed, gunRange, mapW, mapH);
                shootShip = true;
                thrust = false;
                releaseThrust = true;
                brain.ThrustHeld = 0;
            }

            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(pos, aim, mapW, mapH);
            float len = math.length(new float2(offset.x, offset.z));
            if (len > 0.05f)
            {
                input.AimPlanarDir = new float2(offset.x / len, offset.z / len);
                input.AimDistance = len;
            }

            input.Thrust = thrust;
            if (shootShip)
            {
                // Barrels fire along hull forward. Wait until the turn finishes so
                // the burst does not dump into the rock the ship was mining.
                fire = HullFaces(rotation, pos, aim, mapW, mapH, ShotFacingDot);
            }
            else if (brain.Task == BotTaskKind.Mine && !inOrbit)
            {
                float3 toRock = ToroidalMapEcs.ShortestOffsetXZ(pos, brain.Goal, mapW, mapH);
                toRock.y = 0f;
                float rockDist = math.length(toRock);
                float stop = math.max(2f, brain.GoalRadius);
                bool facing = len > 0.05f && rockDist > 0.05f &&
                              math.dot(
                                  new float2(offset.x / len, offset.z / len),
                                  new float2(toRock.x / rockDist, toRock.z / rockDist)) > 0.8f;
                // Guns use the same aim the hull is facing. A dodge or a brake-out
                // points elsewhere, so those ticks do not shoot. Point mode
                // converges the barrels on this rock while thrusting and while
                // gliding, so a small asteroid between the muzzles can be hit.
                fire = facing && rockDist <= stop + MineShotReach;
            }

            if (fire)
            {
                var fireEvent = new InputEvent();
                fireEvent.Set();
                input.Fire = fireEvent;
            }

            input.WantDepositGems = deposit && !thrust;
            // Same Shift flag a player holds. The run is the shorter of the nose aim
            // and the task goal, so a close dodge or a close enemy does not burn
            // afterburn while the old goal is still far away. Map width and height
            // are the MapStateSingleton values already passed into this tick.
            float goalDist = ToroidalMapEcs.ToroidalDistance(pos, brain.Goal, mapW, mapH);
            float travel = len > 0.05f ? math.min(len, goalDist) : goalDist;
            input.Overdrive = allowOverdrive && WantAfterburn(
                ref brain, ship, thrust, landed, docking, inOrbit,
                travel, energyRegen, energyDrain);
            return input;
        }

        /// <summary>
        /// Holds afterburn on a thrust run of <see cref="OverdriveMinDistance"/> or more,
        /// the way a player holds Shift. Lets go inside that distance, in orbit, and
        /// while braking, docking, or landed.
        /// When energy regen covers <paramref name="energyDrain"/>, the bar stays full
        /// and the key stays down for the whole run. When the burn wins, the key
        /// releases near <see cref="OverdriveEnergyFloor"/> and comes back at
        /// <see cref="OverdriveEnergyResume"/> so the guns still have a shot.
        /// </summary>
        static bool WantAfterburn(
            ref BotShipBrain brain,
            in ShipState ship,
            bool thrust,
            bool landed,
            bool docking,
            bool inOrbit,
            float travel,
            float energyRegen,
            float energyDrain)
        {
            bool eligible = thrust && !landed && !docking && !inOrbit && travel >= OverdriveMinDistance;
            if (!eligible)
            {
                brain.OverdriveHeld = 0;
                return false;
            }

            float max = math.max(1f, ship.MaxEnergy);
            float energy = ship.CurrentEnergy;
            // Empty pool locks burst until the engage floor. Releasing Shift clears it,
            // so stay off until that floor rather than tapping the key on a dead bar.
            if (ship.OverdriveLockout && energy < ShipOverdriveTuning.EngageEnergyThreshold(max))
            {
                brain.OverdriveHeld = 0;
                return false;
            }

            bool sustainable = energyRegen + 0.25f >= math.max(0f, energyDrain);
            if (sustainable)
            {
                if (energy <= 1f)
                {
                    brain.OverdriveHeld = 0;
                    return false;
                }

                brain.OverdriveHeld = 1;
                return true;
            }

            float frac = energy / max;
            if (brain.OverdriveHeld != 0)
            {
                if (frac < OverdriveEnergyFloor)
                {
                    brain.OverdriveHeld = 0;
                    return false;
                }

                return true;
            }

            if (frac < OverdriveEnergyResume ||
                energy < ShipOverdriveTuning.EngageEnergyThreshold(max))
                return false;

            brain.OverdriveHeld = 1;
            return true;
        }

        /// <summary>
        /// Picks a heading toward the goal that stays clear of asteroids for as long
        /// as possible, and shoots a rock on that line when destroying it is quicker
        /// than going around. The hull thrusts along its nose, so the aim is the path.
        /// The asteroid being mined is not an obstacle. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// Nearby rocks come from the asteroid hash built on the decision scan — this
        /// does not walk the map.
        /// </summary>
        void SteerAroundAsteroids(
            ref ShipInput input,
            ref BotShipBrain brain,
            float3 pos,
            quaternion rotation,
            float3 velocity,
            float shipScale,
            bool landed,
            bool docking,
            bool inOrbit,
            float mapW,
            float mapH,
            float gunRange,
            float rockDps,
            float energy,
            float shotCost,
            EntityManager em)
        {
            if (landed || docking || !_asteroidHash.IsCreated || _asteroidHash.Count == 0)
            {
                brain.AvoidSide = 0;
                return;
            }

            float2 goalDir = input.AimPlanarDir;
            if (math.lengthsq(goalDir) < 0.01f)
            {
                brain.AvoidSide = 0;
                return;
            }

            goalDir = math.normalizesafe(goalDir);
            float2 velFlat = new float2(velocity.x, velocity.z);
            float speed = math.length(velFlat);
            float2 velDir = speed > 1.5f ? velFlat / speed : goalDir;
            // Start the turn before the nose meets the rock. Faster hulls look farther.
            float look = math.clamp(22f + speed * 1.35f, 24f, 58f);
            float lead = math.min(11f, speed * 0.5f);
            float shipR = BodyCollisionMath.GetShipHullRadiusWorld(math.max(0.25f, shipScale));
            float goalDist = ToroidalMapEcs.ToroidalDistance(pos, brain.Goal, mapW, mapH);
            // Far from the goal, clear the drawn puff. Close in, only clear the collider
            // so a crystal sitting beside a rock can still be scooped.
            float relax = math.saturate((goalDist - 3.5f) / 12f);

            _asteroidHash.GatherNearby(pos, look + 8f, _nearbyRocks, _nearbySeen);
            var entries = _asteroidHash.Entries;

            int insideIndex = -1;
            float insideDistSq = float.MaxValue;
            float insideClear = 0f;
            float2 insideTo = default;

            int block0 = -1;
            int block1 = -1;
            float enter0 = float.MaxValue;
            float enter1 = float.MaxValue;
            float rad0 = 0f;
            float rad1 = 0f;
            float2 to0 = default;
            float2 to1 = default;

            int velIndex = -1;
            float velEnter = float.MaxValue;
            float velRad = 0f;
            float2 velTo = default;

            for (int n = 0; n < _nearbyRocks.Length; n++)
            {
                int index = _nearbyRocks[n];
                BulletObstacleEntry rock = entries[index];
                if (rock.Kind != BulletObstacleKind.Asteroid)
                    continue;
                if (IsMineGoalRock(brain, rock.Position, mapW, mapH))
                    continue;

                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, rock.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                float clearance = AsteroidClearance(rock.Radius, shipR, relax);
                float distSq = math.lengthsq(to);
                if (distSq < clearance * clearance && distSq < insideDistSq)
                {
                    insideIndex = index;
                    insideDistSq = distSq;
                    insideClear = clearance;
                    insideTo = to;
                }

                if (RayEnter(to, goalDir, clearance, look, out float goalEnter) &&
                    goalEnter <= goalDist + 0.8f)
                {
                    if (goalEnter < enter0)
                    {
                        block1 = block0;
                        enter1 = enter0;
                        rad1 = rad0;
                        to1 = to0;
                        block0 = index;
                        enter0 = goalEnter;
                        rad0 = clearance;
                        to0 = to;
                    }
                    else if (goalEnter < enter1)
                    {
                        block1 = index;
                        enter1 = goalEnter;
                        rad1 = clearance;
                        to1 = to;
                    }
                }

                if (speed > 2f &&
                    RayEnter(to, velDir, clearance, look, out float vEnter) &&
                    vEnter < velEnter)
                {
                    velIndex = index;
                    velEnter = vEnter;
                    velRad = clearance;
                    velTo = to;
                }
            }

            if (insideIndex < 0 && block0 < 0 && velIndex < 0)
            {
                brain.AvoidSide = 0;
                return;
            }

            float2 forward = HullForward(rotation);
            float travelClear = HeadingClear(
                forward, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            if (speed > 2f)
            {
                travelClear = math.min(
                    travelClear,
                    HeadingClear(velDir, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries));
            }

            // A coast at a hold keeps its facing. A coast that is about to meet a rock
            // still turns. Orbit rings keep the passive motor unless the hull is inside a rock.
            bool imminent = insideIndex >= 0 || travelClear < math.max(8f, speed * 0.55f);
            if (insideIndex < 0)
            {
                if (!input.Thrust && !imminent)
                    return;
                if (!input.Thrust && inOrbit)
                    return;
            }

            if (insideIndex >= 0)
            {
                PushOutOfRock(
                    ref input, ref brain, insideTo, goalDir, goalDist, look, relax, shipR,
                    pos, mapW, mapH, entries);
                return;
            }

            float bestScore = -4f;
            float2 bestDir = goalDir;
            sbyte bestSide = 0;
            float pathClear = 0f;
            for (int s = -AsteroidFanSteps; s <= AsteroidFanSteps; s++)
            {
                AcceptHeading(
                    Rotate(goalDir, s * AsteroidFanStep), 0.2f, goalDir, goalDist, look, relax,
                    shipR, pos, brain.AvoidSide, mapW, mapH, brain, entries,
                    ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (block0 >= 0)
            {
                AddRockTangents(
                    to0, rad0, lead, goalDir, goalDist, look, relax, shipR, pos, brain.AvoidSide,
                    mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (block1 >= 0)
            {
                AddRockTangents(
                    to1, rad1, lead, goalDir, goalDist, look, relax, shipR, pos, brain.AvoidSide,
                    mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (velIndex >= 0 && velIndex != block0 && velIndex != block1)
            {
                AddRockTangents(
                    velTo, velRad, lead, goalDir, goalDist, look, relax, shipR, pos, brain.AvoidSide,
                    mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (math.dot(bestDir, goalDir) > 0.985f)
                bestSide = 0;

            bool goalOpen = math.dot(bestDir, goalDir) > 0.985f &&
                            pathClear >= math.min(goalDist, look) - 1.25f;
            bool travelOpen = travelClear >= math.max(10f, speed * 0.55f);
            if (goalOpen && travelOpen)
            {
                brain.AvoidSide = 0;
                return;
            }

            bool mayShoot = block0 >= 0 && !inOrbit && brain.GoalNetworkId == 0 &&
                            brain.Task != BotTaskKind.Attack &&
                            brain.Task != BotTaskKind.Defend &&
                            energy >= shotCost &&
                            rockDps >= 4f;
            if (mayShoot &&
                TryShootBlocker(
                    ref input, entries[block0], to0, goalDir, bestDir, goalDist, look, pathClear,
                    rad0, shipR, speed, gunRange, rockDps, energy, shotCost, pos, rotation,
                    mapW, mapH, em))
            {
                brain.AvoidSide = bestSide;
                return;
            }

            brain.AvoidSide = bestSide;
            input.AimPlanarDir = bestDir;
            float face = math.dot(forward, bestDir);
            // Thrust is along the nose. A rock still in front of that nose means the
            // hull should brake and yaw onto the open heading before it adds speed.
            bool noseIntoRock = face < 0.9f && travelClear < math.max(8f, speed * 0.5f);
            bool closingFast = pathClear < math.max(6.5f, speed * 0.38f);
            if (noseIntoRock || closingFast)
            {
                // Thrust is along the nose. Braking lets the hull yaw off the rock
                // before more speed is added into it.
                input.Thrust = false;
                input.Overdrive = false;
                input.WantDepositGems = false;
            }
            else if (!input.Thrust && imminent && face > 0.72f && !inOrbit)
            {
                input.Thrust = true;
                input.WantDepositGems = false;
            }

            // Point-mode guns follow this aim. A hard skirt would dump the burst
            // into the rock being avoided. A small bend still faces the goal.
            if (math.dot(bestDir, goalDir) < 0.8f)
                input.Fire = default;
        }

        /// <summary>
        /// Already overlapping a rock. Aim out of it and thrust. Map width and height
        /// come from <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        void PushOutOfRock(
            ref ShipInput input,
            ref BotShipBrain brain,
            float2 toRock,
            float2 goalDir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            float mapW,
            float mapH,
            NativeList<BulletObstacleEntry> entries)
        {
            float dist = math.length(toRock);
            float2 dir = dist > 0.05f ? toRock / dist : goalDir;
            float2 perp = new float2(-dir.y, dir.x);
            float2 left = math.normalizesafe(-dir + perp, perp);
            float2 right = math.normalizesafe(-dir - perp, -perp);
            float clearL = HeadingClear(
                left, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            float clearR = HeadingClear(
                right, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            sbyte sideL = (sbyte)(goalDir.x * left.y - goalDir.y * left.x >= 0f ? 1 : -1);
            sbyte sideR = (sbyte)(goalDir.x * right.y - goalDir.y * right.x >= 0f ? 1 : -1);
            bool keepLeft = brain.AvoidSide != 0 && math.abs(clearL - clearR) < 1.5f &&
                            (sideL == brain.AvoidSide || sideR == brain.AvoidSide)
                ? brain.AvoidSide == sideL
                : clearL >= clearR;
            float2 steered = keepLeft ? left : right;
            brain.AvoidSide = keepLeft ? sideL : sideR;
            input.AimPlanarDir = steered;
            input.Thrust = true;
            input.Overdrive = false;
            input.WantDepositGems = false;
            if (math.dot(steered, goalDir) < 0.8f)
                input.Fire = default;
        }

        /// <summary>
        /// True for the rock this mine task is flying to. Its center is
        /// <see cref="BotShipBrain.Goal"/>.
        /// </summary>
        static bool IsMineGoalRock(in BotShipBrain brain, float3 rockPos, float mapW, float mapH)
        {
            if (brain.Task != BotTaskKind.Mine)
                return false;
            return ToroidalMapEcs.ToroidalDistance(rockPos, brain.Goal, mapW, mapH) <= 1.25f;
        }

        /// <summary>
        /// World clearance around one hashed asteroid. <paramref name="sweepRadius"/> is
        /// the bullet sweep stored on the hash (near the physics sphere).
        /// <paramref name="relax"/> is 1 far from the goal and 0 beside it.
        /// </summary>
        static float AsteroidClearance(float sweepRadius, float shipRadius, float relax)
        {
            float wide = sweepRadius * 1.5f + shipRadius + AsteroidAvoidWidePad;
            float tight = sweepRadius + shipRadius + AsteroidAvoidTightPad;
            return math.lerp(tight, wide, relax);
        }

        /// <summary>
        /// Distance along <paramref name="dir"/> until the circle around
        /// <paramref name="toCenter"/> is entered. 0 when the origin is already inside.
        /// False when the circle misses the ray or sits entirely behind it.
        /// <paramref name="toCenter"/> is a toroidal shortest offset on XZ.
        /// </summary>
        static bool RayEnter(float2 toCenter, float2 dir, float radius, float horizon, out float enter)
        {
            enter = horizon;
            float along = math.dot(toCenter, dir);
            float lat2 = math.lengthsq(toCenter - dir * along);
            float r2 = radius * radius;
            if (lat2 >= r2)
                return false;
            float half = math.sqrt(math.max(0f, r2 - lat2));
            if (along + half < 0f)
                return false;
            float hit = along - half;
            if (hit > horizon)
                return false;
            enter = math.max(0f, hit);
            return true;
        }

        /// <summary>Yaw <paramref name="dir"/> by <paramref name="radians"/> on XZ.</summary>
        static float2 Rotate(float2 dir, float radians)
        {
            float s = math.sin(radians);
            float c = math.cos(radians);
            return new float2(dir.x * c - dir.y * s, dir.x * s + dir.y * c);
        }

        /// <summary>Planar nose (+Z). Falls back to +Z when the hull is pitched straight up.</summary>
        static float2 HullForward(quaternion rotation)
        {
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.normalizesafe(new float2(forward.x, forward.z), new float2(0f, 1f));
        }

        /// <summary>Unit tangents of a circle. <paramref name="sinA"/> is radius / distance, clamped.</summary>
        static void TangentPair(float2 dir, float sinA, out float2 left, out float2 right)
        {
            sinA = math.saturate(sinA);
            float cosA = math.sqrt(math.max(0f, 1f - sinA * sinA));
            left = new float2(dir.x * cosA - dir.y * sinA, dir.x * sinA + dir.y * cosA);
            right = new float2(dir.x * cosA + dir.y * sinA, -dir.x * sinA + dir.y * cosA);
        }

        /// <summary>
        /// How far <paramref name="dir"/> stays clear of hashed asteroids, capped at
        /// <paramref name="look"/>. Rocks past the goal are ignored. The mine target
        /// is not an obstacle. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        float HeadingClear(
            float2 dir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries)
        {
            float clear = look;
            for (int n = 0; n < _nearbyRocks.Length; n++)
            {
                int index = _nearbyRocks[n];
                BulletObstacleEntry rock = entries[index];
                if (rock.Kind != BulletObstacleKind.Asteroid)
                    continue;
                if (IsMineGoalRock(brain, rock.Position, mapW, mapH))
                    continue;

                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, rock.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                float clearance = AsteroidClearance(rock.Radius, shipR, relax);
                if (!RayEnter(to, dir, clearance, look, out float enter))
                    continue;
                if (enter > goalDist + 0.8f)
                    continue;
                clear = math.min(clear, enter);
            }

            return clear;
        }

        /// <summary>
        /// Keeps <paramref name="dir"/> when it points enough toward the goal and
        /// stays clear longer than the heading already chosen. A matching
        /// <paramref name="stickySide"/> gets a small bonus so the nose does not
        /// flip across a rock.
        /// </summary>
        void AcceptHeading(
            float2 dir,
            float minAlign,
            float2 goalDir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            sbyte stickySide,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries,
            ref float bestScore,
            ref float2 bestDir,
            ref sbyte bestSide,
            ref float bestClear)
        {
            dir = math.normalizesafe(dir);
            if (math.lengthsq(dir) < 0.25f)
                return;
            float align = math.dot(dir, goalDir);
            if (align < minAlign)
                return;

            float clear = HeadingClear(
                dir, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            float need = math.max(4f, math.min(goalDist, look));
            float score = align * 0.55f + math.saturate(clear / need) * 1.45f;
            sbyte side = (sbyte)(goalDir.x * dir.y - goalDir.y * dir.x >= 0f ? 1 : -1);
            if (stickySide != 0 && side == stickySide)
                score += 0.1f;
            if (score <= bestScore)
                return;

            bestScore = score;
            bestDir = dir;
            bestSide = side;
            bestClear = clear;
        }

        /// <summary>
        /// Left and right grazes of one rock, widened by <paramref name="lead"/> while
        /// the hull is still far so the turn starts early.
        /// </summary>
        void AddRockTangents(
            float2 to,
            float clearance,
            float lead,
            float2 goalDir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            sbyte stickySide,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries,
            ref float bestScore,
            ref float2 bestDir,
            ref sbyte bestSide,
            ref float bestClear)
        {
            float dist = math.length(to);
            float2 left;
            float2 right;
            if (dist <= clearance || dist < 0.05f)
            {
                float2 dir = dist > 0.05f ? to / dist : goalDir;
                float2 perp = new float2(-dir.y, dir.x);
                left = math.normalizesafe(-dir + perp, perp);
                right = math.normalizesafe(-dir - perp, -perp);
            }
            else
            {
                float steerR = clearance + lead;
                float useR = math.max(clearance, math.min(steerR, dist * 0.92f));
                TangentPair(to / dist, useR / dist, out left, out right);
            }

            AcceptHeading(
                left, -0.05f, goalDir, goalDist, look, relax, shipR, pos, stickySide,
                mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref bestClear);
            AcceptHeading(
                right, -0.05f, goalDir, goalDist, look, relax, shipR, pos, stickySide,
                mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref bestClear);
        }

        /// <summary>
        /// Aim at <paramref name="rock"/> and fire when that kill is quicker than the
        /// detour already scored into <paramref name="pathClear"/>. Brakes when the
        /// hull would arrive before the rock breaks. Returns false when the rock
        /// should be steered around instead. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static bool TryShootBlocker(
            ref ShipInput input,
            in BulletObstacleEntry rock,
            float2 toRock,
            float2 goalDir,
            float2 steerDir,
            float goalDist,
            float look,
            float pathClear,
            float clearance,
            float shipR,
            float speed,
            float gunRange,
            float rockDps,
            float energy,
            float shotCost,
            float3 pos,
            quaternion rotation,
            float mapW,
            float mapH,
            EntityManager em)
        {
            float center = math.length(toRock);
            float surface = center - rock.Radius - shipR;
            if (surface < 0.8f || surface > gunRange)
                return false;
            if (energy < shotCost)
                return false;
            if (!TryLiveRockHealth(em, rock.Entity, rock.Position, mapW, mapH, out float health, out bool inProgress))
                return false;
            // A fresh rock needs a few shots in the bank. One already being broken
            // is finished on whatever energy is left, so the hull does not abort
            // into the rock it just opened.
            if (!inProgress && energy < shotCost * 3f)
                return false;

            bool corridorBlocked = pathClear < math.min(math.max(8f, goalDist * 0.55f), 16f);
            // How far the open heading leaves the goal line. A gentle weave stays
            // under the floor below and is flown, not shot.
            float bend = 1f - math.saturate(math.dot(steerDir, goalDir));
            float detourSeconds = (bend * math.max(clearance, 4f) * 3.2f) / math.max(7f, speed);
            if (corridorBlocked)
                detourSeconds += (math.min(goalDist, look) - pathClear) / math.max(7f, speed);

            float kill = health / math.max(4f, rockDps);
            float maxKill = corridorBlocked ? AsteroidShootBlockedSeconds : AsteroidShootMaxSeconds;
            if (kill > maxKill || kill + 0.35f >= detourSeconds || detourSeconds <= 0.55f)
                return false;

            float brake = math.max(0.5f, ShipMassLogic.DefaultBrakeDeceleration);
            float brakeDist = (speed * speed) / (2f * brake);
            bool killInTime = kill * math.max(speed, 4f) < surface * 0.8f;
            bool canStop = surface > brakeDist * 0.8f;
            bool facing = HullFaces(rotation, pos, rock.Position, mapW, mapH, 0.86f);
            if ((!killInTime && !canStop) || (!facing && !canStop))
                return false;

            input.AimPlanarDir = math.normalizesafe(toRock, goalDir);
            input.AimDistance = center;
            input.Overdrive = false;
            if (facing && killInTime)
                input.Thrust = true;
            else
            {
                input.Thrust = false;
                input.WantDepositGems = false;
            }

            if (facing)
            {
                var fireEvent = new InputEvent();
                fireEvent.Set();
                input.Fire = fireEvent;
            }
            else
                input.Fire = default;

            return true;
        }

        /// <summary>
        /// Live health of one hashed asteroid. A recycled entity or a rock that
        /// moved off the stored pose is treated as gone. One lookup — the hash
        /// itself is rebuilt on the decision scan, not every tick.
        /// </summary>
        static bool TryLiveRockHealth(
            EntityManager em,
            Entity rock,
            float3 hashPos,
            float mapW,
            float mapH,
            out float health,
            out bool inProgress)
        {
            health = 0f;
            inProgress = false;
            if (rock == Entity.Null || !em.Exists(rock))
                return false;
            if (!em.HasComponent<AsteroidState>(rock) || !em.HasComponent<LocalTransform>(rock))
                return false;

            AsteroidState state = em.GetComponentData<AsteroidState>(rock);
            if (!state.IsAliveForCombat)
                return false;
            float3 live = em.GetComponentData<LocalTransform>(rock).Position;
            if (ToroidalMapEcs.ToroidalDistance(live, hashPos, mapW, mapH) > 4f)
                return false;

            health = state.Health;
            float maxHealth = math.max(health, state.MaxHealth);
            inProgress = maxHealth > 1f && health < maxHealth * 0.9f;
            return health > 0.5f;
        }

        /// <summary>
        /// Player-style arrive: thrust stays on until space-brakes can finish the stop,
        /// then stays off until the hull is <see cref="CruiseResumeGap"/> past the hold.
        /// A raw <c>dist &gt; hold</c> test flips every tick as the hull crosses the line.
        /// </summary>
        static bool CruiseToward(float dist, float hold, float speed, ref byte held, float resumeGap = CruiseResumeGap)
        {
            bool thrusting = held != 0;
            if (thrusting)
            {
                float brake = math.max(0.5f, ShipMassLogic.DefaultBrakeDeceleration);
                float brakeDist = math.min(36f, (speed * speed) / (2f * brake));
                if (dist <= hold + brakeDist)
                    thrusting = false;
            }
            else if (dist > hold + resumeGap)
                thrusting = true;

            held = (byte)(thrusting ? 1 : 0);
            return thrusting;
        }

        /// <summary>
        /// Enemy hull to shoot while a rock or gem stays the goal. Keeps the current
        /// ship through <see cref="CombatStickSeconds"/>, and until they leave
        /// <see cref="SecondaryShotRange"/> plus a small pad. After the stick, a new
        /// hull must be <see cref="CombatSwitchMargin"/> closer. Clears
        /// <see cref="BotShipBrain.GoalNetworkId"/> when nobody is close.
        /// </summary>
        static bool TrySecondaryShip(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float mapW,
            float mapH,
            float now,
            out ShipSnap best)
        {
            const float stickPad = 4f;
            float stickRange = SecondaryShotRange + stickPad;
            if (brain.GoalNetworkId != 0 &&
                TryShip(ships, brain.GoalNetworkId, out ShipSnap current) &&
                current.Dead == 0 &&
                current.Landed == 0 &&
                current.Team != TeamId.None &&
                current.Team != team &&
                ToroidalMapEcs.ToroidalDistance(from, current.Position, mapW, mapH) <= stickRange)
            {
                best = current;
                bool locked = now < brain.CombatStickUntil;
                if (!locked &&
                    TryNearestEnemy(ships, from, team, selfId, SecondaryShotRange, mapW, mapH, out ShipSnap nearer) &&
                    nearer.NetworkId != current.NetworkId)
                {
                    float currentDist = ToroidalMapEcs.ToroidalDistance(from, current.Position, mapW, mapH);
                    float nearerDist = ToroidalMapEcs.ToroidalDistance(from, nearer.Position, mapW, mapH);
                    if (nearerDist + CombatSwitchMargin < currentDist)
                        best = nearer;
                }

                if (best.NetworkId != brain.GoalNetworkId)
                    brain.CombatStickUntil = now + CombatStickSeconds;
                brain.GoalNetworkId = best.NetworkId;
                return true;
            }

            if (!TryNearestEnemy(ships, from, team, selfId, SecondaryShotRange, mapW, mapH, out best))
            {
                brain.GoalNetworkId = 0;
                return false;
            }

            if (best.NetworkId != brain.GoalNetworkId)
                brain.CombatStickUntil = now + CombatStickSeconds;
            brain.GoalNetworkId = best.NetworkId;
            return true;
        }

        /// <summary>
        /// True when hull forward (+Z) is within <paramref name="minDot"/> of <paramref name="target"/>.
        /// The default 0.8 is about 37 degrees. Ship shots pass <see cref="ShotFacingDot"/>.
        /// </summary>
        static bool HullFaces(
            quaternion rotation, float3 from, float3 target, float mapW, float mapH, float minDot = 0.8f)
        {
            float3 toTarget = ToroidalMapEcs.ShortestOffsetXZ(from, target, mapW, mapH);
            toTarget.y = 0f;
            float targetLen = math.length(toTarget);
            if (targetLen < 0.05f)
                return true;

            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            forward.y = 0f;
            float forwardLen = math.length(forward);
            if (forwardLen < 0.01f)
                return false;

            return math.dot(forward / forwardLen, toTarget / targetLen) > minDot;
        }

        /// <summary>
        /// World point a shot should fly toward. Bullets spawn as aim × muzzle speed
        /// plus the shooter's velocity, so the intercept is solved in that relative frame.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>. A coincident target stays where it is.
        /// </summary>
        static float3 LeadAim(
            float3 from,
            float3 shooterVel,
            float3 targetPos,
            float3 targetVel,
            float bulletSpeed,
            float gunRange,
            float mapW,
            float mapH)
        {
            shooterVel.y = 0f;
            targetVel.y = 0f;
            if (MegaShipLeadAim.TryComputeFireSolution(
                    from,
                    shooterVel,
                    targetPos,
                    targetVel,
                    math.max(bulletSpeed, PlanetaryDefenseAimMath.MinBulletSpeed),
                    mapW,
                    mapH,
                    math.max(0.5f, gunRange),
                    out _,
                    out _,
                    out _,
                    out float3 aim))
                return aim;

            return targetPos;
        }

        /// <summary>
        /// Keeps the enemy this hull is already facing while they stay in range.
        /// Nearest-enemy every tick swaps the heading when two ships cross.
        /// </summary>
        static bool TryStickyEnemy(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float mapW,
            float mapH,
            float now,
            out ShipSnap best)
        {
            float stickRange = EngageRange * 1.35f;
            if (brain.GoalNetworkId != 0 &&
                TryShip(ships, brain.GoalNetworkId, out ShipSnap current) &&
                current.Dead == 0 &&
                current.Landed == 0 &&
                current.Team != TeamId.None &&
                current.Team != team &&
                ToroidalMapEcs.ToroidalDistance(from, current.Position, mapW, mapH) <= stickRange)
            {
                best = current;
                bool locked = now < brain.CombatStickUntil;
                if (!locked &&
                    TryNearestEnemy(ships, from, team, selfId, EngageRange, mapW, mapH, out ShipSnap nearer) &&
                    nearer.NetworkId != current.NetworkId)
                {
                    float currentDist = ToroidalMapEcs.ToroidalDistance(from, current.Position, mapW, mapH);
                    float nearerDist = ToroidalMapEcs.ToroidalDistance(from, nearer.Position, mapW, mapH);
                    if (nearerDist + CombatSwitchMargin < currentDist)
                        best = nearer;
                }

                if (best.NetworkId != brain.GoalNetworkId)
                    brain.CombatStickUntil = now + CombatStickSeconds;
                brain.GoalNetworkId = best.NetworkId;
                return true;
            }

            if (!TryNearestEnemy(ships, from, team, selfId, EngageRange, mapW, mapH, out best))
                return false;

            if (best.NetworkId != brain.GoalNetworkId)
                brain.CombatStickUntil = now + CombatStickSeconds;
            brain.GoalNetworkId = best.NetworkId;
            return true;
        }

        static bool IsGoalPlanet(in BotShipBrain brain, in PlanetSnap planet) =>
            brain.GoalPlanetId == planet.PlanetId;

        static float3 MoonPosition(float3 near, in PlanetSnap planet, double elapsed, float mapW, float mapH) =>
            PlanetOrbitMath.GetMoonWorldPositionNear(
                near, planet.Position, math.max(0.25f, planet.Scale), planet.Level, planet.PlanetId,
                elapsed, mapW, mapH);

        static float3 RingPoint(float3 shipPos, in PlanetSnap planet, float mapW, float mapH)
        {
            PlanetOrbitMath.GetRingRadiiWorld(math.max(0.25f, planet.Scale), planet.Level, out _, out _, out float center);
            float3 planetNear = shipPos + ToroidalMapEcs.ShortestOffsetXZ(shipPos, planet.Position, mapW, mapH);
            float3 fromPlanet = shipPos - planetNear;
            fromPlanet.y = 0f;
            float radial = math.length(fromPlanet);
            float3 radialDir = radial > 0.05f ? fromPlanet / radial : new float3(1f, 0f, 0f);
            float3 point = planetNear + radialDir * center;
            point.y = 0f;
            return point;
        }

        static float3 HoldOutsideRing(float3 shipPos, in PlanetSnap planet, float mapW, float mapH)
        {
            PlanetOrbitMath.GetRingRadiiWorld(
                math.max(0.25f, planet.Scale), planet.Level, out _, out float outer, out _);
            float3 planetNear = shipPos + ToroidalMapEcs.ShortestOffsetXZ(shipPos, planet.Position, mapW, mapH);
            float3 fromPlanet = shipPos - planetNear;
            fromPlanet.y = 0f;
            float radial = math.length(fromPlanet);
            float3 radialDir = radial > 0.05f ? fromPlanet / radial : new float3(1f, 0f, 0f);
            float3 point = planetNear + radialDir * (outer + 4f);
            point.y = 0f;
            return point;
        }

        static void SetPlanet(ref BotShipBrain brain, BotTaskKind task, in PlanetSnap planet)
        {
            brain.Task = task;
            brain.Goal = planet.Position;
            brain.GoalRadius = 0f;
            brain.GoalPlanetId = planet.PlanetId;
            brain.GoalNetworkId = 0;
            if (task == BotTaskKind.UnloadTroops)
                brain.DeliverTroops = 1;
            else if (task == BotTaskKind.LoadTroops)
                brain.DeliverTroops = 0;
        }

        /// <summary>
        /// Deposit, and allow another hull purchase. The gems about to land in the bank
        /// are why the previous buy was refused.
        /// </summary>
        static void SetDeposit(ref BotShipBrain brain, in PlanetSnap planet)
        {
            brain.LevelBuyBlocked = 0;
            SetPlanet(ref brain, BotTaskKind.Deposit, planet);
        }

        static bool OrderNeedsRetask(in BotTeamOrder order, in BotShipBrain brain)
        {
            if (order.Task == brain.Task)
                return false;
            // Scooping the burst is still the Mining order, not a new command.
            return !(order.Task == BotTaskKind.Mine && brain.Task == BotTaskKind.Collect);
        }

        /// <summary>
        /// True when this hull already finished <paramref name="order"/> and should
        /// be on its own program until that sentence is replaced.
        /// </summary>
        static bool OrderAlreadyFinished(in BotTeamOrder order, in BotShipBrain brain) =>
            order.ExpireTime > 0f &&
            brain.FinishedOrderExpireTime == order.ExpireTime &&
            brain.FinishedOrderTask == order.Task;

        /// <summary>
        /// Mine is done when the hold cannot take another scoop. Deposit is done when
        /// the hold is empty. Capture is done once the target world belongs to this
        /// team. Hold, follow, defend, and advance have no separate finish — they
        /// stay in force until the sentence expires.
        /// </summary>
        static bool CommanderTaskDone(
            in BotTeamOrder order,
            in BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets)
        {
            if (order.Task == BotTaskKind.Mine)
                return ship.GemCapacity > 1f &&
                       ship.CurrentGems >= ship.GemCapacity - MineOrderFullGap;
            if (order.Task == BotTaskKind.Deposit)
                return ship.CurrentGems <= 0.05f;
            if (order.Task == BotTaskKind.Transport)
                return TransportOrderAccomplished(order, brain, ship, planets);
            return false;
        }

        /// <summary>
        /// The capture sentence is over once its world is friendly. A named planet
        /// is that world. A sentence with no planet uses the world this hull is
        /// already hauling to, so one capture does not chain into the next for the
        /// rest of the timer. A hull still dropping people onto a garrison under
        /// the 49% line finishes that drop first — the same crew must not be loaded
        /// straight back off the world it just took.
        /// </summary>
        static bool TransportOrderAccomplished(
            in BotTeamOrder order,
            in BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets)
        {
            int planetId = order.PlanetId != 0 ? order.PlanetId : brain.CapturePlanetId;
            if (planetId == 0 || !TryPlanet(planets, planetId, out PlanetSnap planet))
                return false;
            if (planet.Ownership != ship.Team)
                return false;

            bool toppingGarrison = ship.CurrentPeople > 0 &&
                (brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                brain.CapturePlanetId == planetId &&
                PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, planet.MaxPopulation);
            return !toppingGarrison;
        }

        static void SetMine(ref BotShipBrain brain, in RockSnap rock)
        {
            brain.Task = BotTaskKind.Mine;
            brain.Goal = rock.Position;
            brain.GoalRadius = rock.Radius;
            brain.GoalPlanetId = 0;
            // GoalNetworkId stays. It is the secondary ship, not the rock.
        }

        static void SetCollect(ref BotShipBrain brain, float3 gemPos, float3 origin)
        {
            brain.Task = BotTaskKind.Collect;
            brain.Goal = gemPos;
            brain.CollectOrigin = origin;
            brain.GoalRadius = 0f;
            brain.GoalPlanetId = 0;
            // GoalNetworkId stays. It is the secondary ship, not the gem.
        }

        static void SetAttack(ref BotShipBrain brain, in ShipSnap enemy, float now)
        {
            bool same = brain.Task == BotTaskKind.Attack && brain.GoalNetworkId == enemy.NetworkId;
            brain.Task = BotTaskKind.Attack;
            brain.Goal = enemy.Position;
            brain.GoalNetworkId = enemy.NetworkId;
            brain.GoalPlanetId = 0;
            if (same)
                return;

            brain.CombatStickUntil = now + CombatStickSeconds;
            brain.EngagePhase = BotEngagePhase.Acquire;
            brain.EngageTries = 0;
            brain.ApproachSide = 0;
            brain.EngageDeadline = 0f;
        }

        /// <summary>
        /// One compare pass for an attack intercept. No scans. Acquire stamps an
        /// approach, approach becomes commit once the range closes, and a missed
        /// window becomes re-evaluate: leave the ring, then a new side or a new target.
        /// </summary>
        static void TickEngage(ref BotShipBrain brain, float now, float dist, bool inOrbit, float gunRange)
        {
            if (brain.GoalNetworkId == 0)
            {
                brain.EngagePhase = BotEngagePhase.Acquire;
                return;
            }

            // Leash. An intercept may step this far past gun range while leaving a
            // ring or dodging, then has to close again. Farther than this is a chase,
            // so the hull drops the target and the next decision resumes the old job.
            float leash = gunRange + 8f;
            if (dist > leash && !inOrbit)
            {
                brain.AvoidNetworkId = brain.GoalNetworkId;
                brain.AvoidUntil = now + OrbitBreakWindow + 0.5f;
                brain.GoalNetworkId = 0;
                brain.EngagePhase = BotEngagePhase.Acquire;
                brain.EngageTries = 0;
                brain.ApproachSide = 0;
                brain.EngageDeadline = 0f;
                brain.NextDecisionTime = now;
                return;
            }

            switch (brain.EngagePhase)
            {
                case BotEngagePhase.None:
                case BotEngagePhase.Acquire:
                    if (dist <= gunRange && !inOrbit)
                    {
                        if (brain.ApproachSide == 0)
                            brain.ApproachSide = 1;
                        brain.EngagePhase = BotEngagePhase.Commit;
                        brain.EngageDeadline = now + EngageWindow;
                    }
                    else
                        BeginApproach(ref brain, now);
                    break;
                case BotEngagePhase.Approach:
                    if (dist <= gunRange && !inOrbit)
                    {
                        brain.EngagePhase = BotEngagePhase.Commit;
                        brain.EngageDeadline = now + EngageWindow;
                    }
                    else if (brain.EngageDeadline > 0f && now >= brain.EngageDeadline)
                        EnterReevaluate(ref brain, now, inOrbit);
                    break;
                case BotEngagePhase.Commit:
                    // Guns work in this band once the hull is off the ring. Refresh the
                    // window so a strafe in progress is not treated as a failed approach.
                    if (!inOrbit && dist <= gunRange)
                    {
                        brain.EngageTries = 0;
                        brain.EngageDeadline = now + EngageWindow;
                    }
                    else if (brain.EngageDeadline > 0f && now >= brain.EngageDeadline)
                        EnterReevaluate(ref brain, now, inOrbit);
                    break;
                case BotEngagePhase.Reevaluate:
                    if (!inOrbit || now >= brain.EngageDeadline)
                        FinishReevaluate(ref brain, now);
                    break;
            }
        }

        static void BeginApproach(ref BotShipBrain brain, float now)
        {
            if (brain.ApproachSide == 0)
                brain.ApproachSide = 1;
            brain.EngagePhase = BotEngagePhase.Approach;
            brain.EngageDeadline = now + EngageWindow;
        }

        static void EnterReevaluate(ref BotShipBrain brain, float now, bool inOrbit)
        {
            brain.EngageTries++;
            if (!inOrbit)
            {
                FinishReevaluate(ref brain, now);
                return;
            }

            brain.EngagePhase = BotEngagePhase.Reevaluate;
            brain.EngageDeadline = now + OrbitBreakWindow;
        }

        /// <summary>
        /// First miss flips the approach side. The second drops the hull and asks
        /// the next decision scan to pick someone else.
        /// </summary>
        static void FinishReevaluate(ref BotShipBrain brain, float now)
        {
            if (brain.EngageTries >= 2)
            {
                brain.AvoidNetworkId = brain.GoalNetworkId;
                brain.AvoidUntil = now + EngageAvoidSeconds;
                brain.GoalNetworkId = 0;
                brain.EngagePhase = BotEngagePhase.Acquire;
                brain.EngageTries = 0;
                brain.ApproachSide = 0;
                brain.EngageDeadline = 0f;
                brain.NextDecisionTime = now;
                return;
            }

            brain.ApproachSide = (sbyte)(brain.ApproachSide >= 0 ? -1 : 1);
            brain.EngagePhase = BotEngagePhase.Approach;
            brain.EngageDeadline = now + EngageWindow;
        }

        /// <summary>
        /// Point beside the target so the intercept is not a straight tangent into a ring.
        /// The offset is world XZ; steering wraps it with the toroidal shortest path.
        /// </summary>
        static float3 ApproachAim(
            float3 pos, float3 target, sbyte side, float mapW, float mapH, float lateral = ApproachLateral)
        {
            float3 toTarget = ToroidalMapEcs.ShortestOffsetXZ(pos, target, mapW, mapH);
            float2 flat = new float2(toTarget.x, toTarget.z);
            float len = math.length(flat);
            if (len < 0.05f)
                return target;

            float2 dir = flat / len;
            float sign = side >= 0 ? 1f : -1f;
            float2 perp = new float2(-dir.y, dir.x) * sign;
            float3 aim = target + new float3(perp.x, 0f, perp.y) * lateral;
            aim.y = 0f;
            return aim;
        }

        /// <summary>
        /// Gun reach, muzzle speed, and a rough asteroid DPS (damage × rate × barrels).
        /// Range falls back to
        /// <see cref="ShipWeaponConfig.DefaultBulletMaxDistance"/>. Speed falls back to 20,
        /// then to the first mount that carries its own <see cref="ShipWeaponMountElement.BulletSpeed"/>
        /// (regular hulls leave that at 0 and use the hull config). Bank modifiers are
        /// applied last, the same multiply <see cref="BulletShotMath.Build"/> uses at
        /// spawn. Leading with the chassis speed while Fireballs (0.65) or Ion Bolts
        /// (1.3) leave the barrel is a miss on any moving hull and a hit on a still one.
        /// </summary>
        static void ReadGuns(
            EntityManager em,
            Entity ship,
            out float range,
            out float bulletSpeed,
            out float rockDps,
            out float shotCost)
        {
            range = ShipWeaponConfig.DefaultBulletMaxDistance;
            bulletSpeed = 20f;
            float bulletDamage = 8f;
            float shotsPerSecond = 2f;
            shotCost = 8f;
            int barrels = 1;
            if (em.HasComponent<ShipWeaponConfig>(ship))
            {
                ShipWeaponConfig cfg = em.GetComponentData<ShipWeaponConfig>(ship);
                if (cfg.BulletMaxDistance > 0.5f)
                    range = cfg.BulletMaxDistance;
                if (cfg.BulletSpeed > 0.5f)
                    bulletSpeed = cfg.BulletSpeed;
                if (cfg.BulletDamage > 0.5f)
                    bulletDamage = cfg.BulletDamage;
                if (cfg.FireRate > 0.05f)
                    shotsPerSecond = cfg.FireRate;
                if (cfg.EnergyCostPerShot > 0.01f)
                    shotCost = cfg.EnergyCostPerShot;
            }

            if (em.HasBuffer<ShipWeaponMountElement>(ship))
            {
                DynamicBuffer<ShipWeaponMountElement> mounts =
                    em.GetBuffer<ShipWeaponMountElement>(ship, true);
                if (mounts.Length > 0)
                    barrels = math.min(mounts.Length, 4);
                for (int i = 0; i < mounts.Length; i++)
                {
                    float mountSpeed = mounts[i].BulletSpeed;
                    if (mountSpeed <= 0.01f)
                        continue;
                    bulletSpeed = BulletShotMath.ResolveMuzzleSpeed(mountSpeed, bulletSpeed);
                    if (mounts[i].BulletRange > 0.5f)
                        range = mounts[i].BulletRange;
                    break;
                }
            }

            // Same bank the bullet sim will stamp on this shot. Chassis BulletSpeed
            // does not include the category multiplier.
            int bankIndex = 0;
            if (em.HasComponent<ShipLoadoutState>(ship))
                bankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    em.GetComponentData<ShipLoadoutState>(ship));

            int extras = 0;
            if (em.HasComponent<ShipState>(ship))
            {
                ShipState hull = em.GetComponentData<ShipState>(ship);
                int ability = 0;
                if (em.HasComponent<ShipAttributeUpgradeState>(ship))
                    ability = em.GetComponentData<ShipAttributeUpgradeState>(ship).FirePower;
                extras = BulletBankCombatLogic.CountFirePowerExtraLevels(hull.ShipLevel, ability);
            }

            float lifetime = 0f;
            BulletBankCombatLogic.ApplyFireModifiers(
                bankIndex, ref bulletDamage, ref bulletSpeed, ref range, ref lifetime, ref shotsPerSecond, extras);
            bulletSpeed = math.max(PlanetaryDefenseAimMath.MinBulletSpeed, bulletSpeed);
            range = math.max(0.5f, range);
            // One barrel's catalog rate, times a small barrel cap. Used only to decide
            // whether a blocking rock dies faster than the detour — not to spawn shots.
            rockDps = math.max(1f, bulletDamage) * math.max(0.25f, shotsPerSecond) * barrels;
            shotCost = math.max(1f, shotCost);
        }

        /// <summary>
        /// Enemy to fight. Keeps the hull already being shot through
        /// <see cref="CombatStickSeconds"/>, and for a few units past gun range after that,
        /// unless a different hull is <see cref="CombatSwitchMargin"/> closer.
        /// Death, landing, and leaving that pad do not wait the clock out.
        /// Distances are toroidal. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static bool TryCombatTarget(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float gunRange,
            float mapW,
            float mapH,
            float now,
            out ShipSnap best)
        {
            const float stickPad = 8f;
            int skip = brain.AvoidUntil > now ? brain.AvoidNetworkId : 0;
            float stickRange = gunRange + stickPad;
            if (brain.GoalNetworkId != 0 &&
                brain.GoalNetworkId != skip &&
                TryShip(ships, brain.GoalNetworkId, out ShipSnap current) &&
                current.Dead == 0 &&
                current.Landed == 0 &&
                current.Team != TeamId.None &&
                current.Team != team &&
                ToroidalMapEcs.ToroidalDistance(from, current.Position, mapW, mapH) <= stickRange)
            {
                best = current;
                // The lock is a clock compare. A closer hull waits it out, then still
                // has to be clearly nearer. Dying or leaving range falls through below.
                bool locked = now < brain.CombatStickUntil;
                if (!locked &&
                    TryNearestEnemy(ships, from, team, selfId, gunRange, mapW, mapH, out ShipSnap nearer, skip) &&
                    nearer.NetworkId != current.NetworkId)
                {
                    float currentDist = ToroidalMapEcs.ToroidalDistance(from, current.Position, mapW, mapH);
                    float nearerDist = ToroidalMapEcs.ToroidalDistance(from, nearer.Position, mapW, mapH);
                    if (nearerDist + CombatSwitchMargin < currentDist)
                        best = nearer;
                }

                return true;
            }

            return TryNearestEnemy(ships, from, team, selfId, gunRange, mapW, mapH, out best, skip);
        }

        /// <summary>True during the track half of an attack, so the hull stops and faces the lead.</summary>
        static bool AttackCoast(float now, int networkId)
        {
            float cycle = AttackMoveSeconds + AttackStopSeconds;
            float phase = math.fmod(now + (networkId & 31) * 0.11f, cycle);
            return phase >= AttackMoveSeconds;
        }

        /// <summary>
        /// Soonest enemy bullet that will pass through the hull. Dodge aim is perpendicular
        /// to that shot. Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>. Friendly shots and mining bolts are ignored.
        /// </summary>
        static bool TryEvadeBullet(
            bool hasBullets,
            DynamicBuffer<BulletElement> bullets,
            float3 pos,
            float3 velocity,
            TeamId team,
            float mapW,
            float mapH,
            out float3 dodgeAim)
        {
            dodgeAim = pos;
            if (!hasBullets || bullets.Length == 0)
                return false;

            float bestT = EvadeHorizon;
            bool found = false;
            float2 dodgeDir = float2.zero;
            float scanSq = EvadeScan * EvadeScan;
            float hitSq = EvadeRadius * EvadeRadius;
            for (int i = 0; i < bullets.Length; i++)
            {
                BulletElement bullet = bullets[i];
                if ((TeamId)bullet.OwnerTeam == team)
                    continue;
                if (bullet.DamageFilter == BulletDamageFilter.AsteroidsOnly)
                    continue;

                float3 raw = bullet.Position - pos;
                float ax = math.abs(raw.x);
                float az = math.abs(raw.z);
                if (mapW > 1f && ax > mapW * 0.5f)
                    ax = mapW - ax;
                if (mapH > 1f && az > mapH * 0.5f)
                    az = mapH - az;
                if (ax * ax + az * az > scanSq)
                    continue;

                float3 relVel = bullet.Velocity - velocity;
                relVel.y = 0f;
                float speedSq = math.lengthsq(new float2(relVel.x, relVel.z));
                if (speedSq < 4f)
                    continue;

                float3 rel = ToroidalMapEcs.ShortestOffsetXZ(bullet.Position, pos, mapW, mapH);
                float t = math.dot(rel, relVel) / speedSq;
                if (t < 0f || t >= bestT)
                    continue;

                float3 closest = rel - relVel * t;
                closest.y = 0f;
                if (math.lengthsq(new float2(closest.x, closest.z)) > hitSq)
                    continue;

                float2 velFlat = new float2(relVel.x, relVel.z);
                float velLen = math.length(velFlat);
                if (velLen < 0.01f)
                    continue;
                float2 left = new float2(-velFlat.y, velFlat.x) / velLen;
                float side = math.dot(new float2(closest.x, closest.z), left);
                if (math.abs(side) < 0.2f)
                    side = (bullet.Sequence & 1u) == 0u ? 1f : -1f;
                else
                    side = side >= 0f ? 1f : -1f;

                bestT = t;
                dodgeDir = left * side;
                found = true;
            }

            if (!found)
                return false;

            dodgeAim = pos + new float3(dodgeDir.x, 0f, dodgeDir.y) * 14f;
            dodgeAim.y = 0f;
            return true;
        }

        NativeList<PlanetSnap> GatherPlanets(EntityManager em)
        {
            using var entities = _planets.ToEntityArray(Allocator.Temp);
            using var states = _planets.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var transforms = _planets.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            var list = new NativeList<PlanetSnap>(entities.Length, Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                float bonus = 0f;
                if (em.HasComponent<PlanetGrowthState>(entities[i]))
                    bonus = em.GetComponentData<PlanetGrowthState>(entities[i]).ConnectionBonusFraction;
                float scale = math.max(0.5f, transforms[i].Scale);
                int maxPop = PlanetPopulationMath.GetEffectiveMaxPopulation(
                    scale, states[i].PlanetLevel, bonus);
                int half = math.max(1, maxPop / 2);
                list.Add(new PlanetSnap
                {
                    Entity = entities[i],
                    PlanetId = states[i].PlanetId,
                    Ownership = states[i].Ownership,
                    Position = transforms[i].Position,
                    Scale = scale,
                    Level = states[i].PlanetLevel,
                    Population = states[i].Population,
                    HalfPopulation = half,
                    MaxPopulation = maxPop,
                    IsHome = (byte)(states[i].IsHomePlanet ? 1 : 0),
                });
            }

            return list;
        }

        NativeList<ShipSnap> GatherShips(EntityManager em)
        {
            using var states = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var transforms = _ships.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = _ships.ToEntityArray(Allocator.Temp);
            var list = new NativeList<ShipSnap>(entities.Length, Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                byte landed = 0;
                if (em.HasComponent<ShipMoonDockState>(entities[i]) &&
                    em.GetComponentData<ShipMoonDockState>(entities[i]).IsFullyLanded)
                    landed = 1;
                float3 velocity = float3.zero;
                if (em.HasComponent<ShipKinematics>(entities[i]))
                {
                    velocity = em.GetComponentData<ShipKinematics>(entities[i]).Velocity;
                    velocity.y = 0f;
                }
                byte commandable = (byte)(BotShipIds.IsBot(owners[i].NetworkId) ||
                                        em.HasComponent<TheatricalAutopilotTag>(entities[i])
                    ? 1
                    : 0);
                int capturePlanet = 0;
                if (commandable != 0 && em.HasComponent<BotShipBrain>(entities[i]))
                {
                    BotShipBrain mate = em.GetComponentData<BotShipBrain>(entities[i]);
                    if (mate.SeekTroops != 0)
                        capturePlanet = mate.CapturePlanetId;
                }

                list.Add(new ShipSnap
                {
                    NetworkId = owners[i].NetworkId,
                    Team = states[i].Team,
                    Position = transforms[i].Position,
                    Velocity = velocity,
                    Dead = (byte)(states[i].IsDead || states[i].AwaitingTeamSelection ? 1 : 0),
                    Landed = landed,
                    PeopleCapacity = states[i].PeopleCapacity,
                    ShipLevel = states[i].ShipLevel,
                    CurrentPeople = states[i].CurrentPeople,
                    CapturePlanetId = capturePlanet,
                    Commandable = commandable,
                });
            }

            return list;
        }

        void RefreshAsteroidHash(float mapW, float mapH)
        {
            if (_asteroidHash.IsCreated)
                _asteroidHash.Dispose();

            using var states = _rocks.ToComponentDataArray<AsteroidState>(Allocator.Temp);
            using var transforms = _rocks.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var rockEntities = _rocks.ToEntityArray(Allocator.Temp);
            _asteroidHash = BulletObstacleSpatialHash.Create(mapW, mapH, states.Length, Allocator.Persistent);
            _mineRocks.Clear();
            for (int i = 0; i < states.Length; i++)
            {
                if (!states[i].IsAliveForCombat)
                    continue;

                float scale = math.max(0.1f, transforms[i].Scale);
                float sweep = BulletCollision.AsteroidHitRadiusForSweep(scale, 1f);
                // Entity lets a later tick read live health for one blocker without
                // rebuilding this hash. Positions are static between decision scans.
                _asteroidHash.Insert(new BulletObstacleEntry
                {
                    Entity = i < rockEntities.Length ? rockEntities[i] : Entity.Null,
                    Position = transforms[i].Position,
                    Radius = sweep,
                    Kind = BulletObstacleKind.Asteroid,
                });

                if (TryMineSnap(states[i], transforms[i], out RockSnap rock))
                    _mineRocks.Add(rock);
            }
        }

        /// <summary>
        /// Gem-bearing rocks only. Used between decision scans so a destroyed mine
        /// target is noticed on the next tick. Does not rebuild the bullet hash.
        /// </summary>
        void RefreshMineRocks()
        {
            using var states = _rocks.ToComponentDataArray<AsteroidState>(Allocator.Temp);
            using var transforms = _rocks.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            _mineRocks.Clear();
            for (int i = 0; i < states.Length; i++)
            {
                if (TryMineSnap(states[i], transforms[i], out RockSnap rock))
                    _mineRocks.Add(rock);
            }
        }

        /// <summary>
        /// Drawn mesh puffs past the physics sphere. The stop radius sits outside that puff.
        /// </summary>
        static bool TryMineSnap(in AsteroidState state, in LocalTransform transform, out RockSnap rock)
        {
            rock = default;
            if (!state.IsAliveForCombat || state.RemainingGems <= 0.01f)
                return false;

            float scale = math.max(0.1f, transform.Scale);
            float visual = scale * (BodyCollisionMath.AsteroidMeshBaseRadius +
                                    BodyCollisionMath.AsteroidVisualDisplacementLocal);
            rock = new RockSnap
            {
                Position = transform.Position,
                Radius = visual + MineSurfaceGap,
            };
            return true;
        }

        /// <summary>
        /// One shared gem hash for this tick. TempJob so it can outlive the scratch
        /// lists (Temp is a stack). Caller disposes before <c>OnUpdate</c> returns.
        /// </summary>
        GemSpatialHash BuildGemHash(float mapW, float mapH)
        {
            using var states = _gems.ToComponentDataArray<GemState>(Allocator.Temp);
            using var transforms = _gems.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var motions = _gems.ToComponentDataArray<GemMotionState>(Allocator.Temp);
            var entities = new NativeList<Entity>(states.Length, Allocator.Temp);
            var poses = new NativeList<LocalTransform>(states.Length, Allocator.Temp);
            var liveMotions = new NativeList<GemMotionState>(states.Length, Allocator.Temp);
            var source = _gems.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].IsConsumed || states[i].Value <= 0.01f)
                    continue;
                entities.Add(source[i]);
                poses.Add(transforms[i]);
                liveMotions.Add(motions[i]);
            }

            source.Dispose();
            GemSpatialHash hash = GemSpatialHash.Build(
                entities.AsArray(), poses.AsArray(), default, liveMotions.AsArray(),
                mapW, mapH, Allocator.TempJob);
            liveMotions.Dispose();
            poses.Dispose();
            entities.Dispose();
            return hash;
        }

        /// <summary>
        /// True when the current mine goal is still a gem-bearing rock.
        /// Refreshes the stop radius from that same rock and does not search for a nearer one.
        /// </summary>
        static bool TryKeepMineRock(
            ref BotShipBrain brain,
            NativeArray<RockSnap> rocks,
            float mapW,
            float mapH)
        {
            if (brain.Task != BotTaskKind.Mine)
                return false;
            if (!TryRockAt(rocks, brain.Goal, mapW, mapH, out RockSnap kept))
                return false;
            SetMine(ref brain, kept);
            return true;
        }

        /// <summary>
        /// Rock is already gone. Chase this wreck's gems, then the next rock.
        /// Runs every tick so the hull does not wait out <see cref="DecisionInterval"/>
        /// parked on the old stop radius.
        /// </summary>
        static void TickLoot(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            BotTaskKind before = brain.Task;
            if (TryCollectBurst(
                    ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
            {
                if (brain.Task != before)
                    brain.ThrustHeld = 1;
                return;
            }

            // Hold is full enough that the next scan will deposit. Don't peel off to a new rock.
            if (ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill)
                return;

            if (!TryNearestRock(rocks, pos, networkId, mapW, mapH, out RockSnap rock))
                return;

            SetMine(ref brain, rock);
            if (brain.Task != before)
                brain.ThrustHeld = 1;
        }

        /// <summary>
        /// After the mine target is gone, scoop loose gems within <see cref="WreckGemRadius"/>
        /// of that rock. The search is around the wreck, not the hull, so a kill from
        /// <see cref="MineShotReach"/> still counts. A gem reserved for another ship, or
        /// already tractored by one, is left alone. The same crystal is kept until it
        /// is scooped or leaves the wreck.
        /// </summary>
        static bool TryCollectBurst(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            bool gathering = brain.Task == BotTaskKind.Collect;
            bool wreck = brain.Task == BotTaskKind.Mine;
            if (!gathering && !wreck)
                return false;
            if (ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity - 0.5f)
                return false;
            if (!gems.IsCreated || gems.Count == 0 || !nearby.IsCreated || !seen.IsCreated)
                return false;

            float3 origin = gathering ? brain.CollectOrigin : brain.Goal;
            if (gathering &&
                TryGemNear(
                    gems, brain.Goal, GemStickRadius, networkId, nearby, seen, mapW, mapH,
                    em, claimNow, out float3 kept) &&
                ToroidalMapEcs.ToroidalDistance(origin, kept, mapW, mapH) <= WreckGemRadius)
            {
                SetCollect(ref brain, kept, origin);
                return true;
            }

            if (!TryNearestGem(
                    gems, origin, pos, networkId, nearby, seen, mapW, mapH, em, claimNow, out float3 gem))
                return false;

            SetCollect(ref brain, gem, origin);
            return true;
        }

        static bool TryGemNear(
            in GemSpatialHash gems,
            float3 goal,
            float radius,
            int networkId,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            out float3 match)
        {
            match = default;
            gems.GatherNearby(goal, radius, nearby, seen);
            float best = radius;
            bool found = false;
            for (int n = 0; n < nearby.Length; n++)
            {
                GemSpatialEntry gem = gems.Entries[nearby[n]];
                if (SkipLootGem(em, gem, networkId, claimNow))
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(goal, gem.Position, mapW, mapH);
                if (dist > best)
                    continue;
                best = dist;
                match = gem.Position;
                found = true;
            }

            return found;
        }

        static bool TryNearestGem(
            in GemSpatialHash gems,
            float3 origin,
            float3 pos,
            int networkId,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            out float3 match)
        {
            match = default;
            gems.GatherNearby(origin, WreckGemRadius, nearby, seen);
            float best = float.MaxValue;
            bool found = false;
            for (int n = 0; n < nearby.Length; n++)
            {
                GemSpatialEntry gem = gems.Entries[nearby[n]];
                if (SkipLootGem(em, gem, networkId, claimNow))
                    continue;
                if (ToroidalMapEcs.ToroidalDistance(origin, gem.Position, mapW, mapH) > WreckGemRadius)
                    continue;
                float fromShip = ToroidalMapEcs.ToroidalDistance(pos, gem.Position, mapW, mapH);
                if (fromShip >= best)
                    continue;
                best = fromShip;
                match = gem.Position;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// True when this hull should not fly to the crystal: another ship already has
        /// the tractor, or first-dibs / a self-spill block would reject the pickup.
        /// Chasing those is what left the bot sitting on a gem it could not take.
        /// </summary>
        static bool SkipLootGem(EntityManager em, in GemSpatialEntry gem, int networkId, float claimNow)
        {
            if (gem.TractorShipId != 0 && gem.TractorShipId != networkId)
                return true;
            if (networkId <= 0 || !em.Exists(gem.Entity) || !em.HasComponent<GemState>(gem.Entity))
                return true;
            return GemSelfPickupBlock.IsPickupBlockedForShip(
                em.GetComponentData<GemState>(gem.Entity), networkId, claimNow);
        }

        static bool TryRockAt(
            NativeArray<RockSnap> rocks,
            float3 goal,
            float mapW,
            float mapH,
            out RockSnap match)
        {
            match = default;
            if (!rocks.IsCreated || rocks.Length == 0)
                return false;

            // The goal is the rock position stored on the last decision. Asteroids do not move.
            const float matchRadius = 2f;
            float best = matchRadius;
            bool found = false;
            for (int i = 0; i < rocks.Length; i++)
            {
                float dist = ToroidalMapEcs.ToroidalDistance(goal, rocks[i].Position, mapW, mapH);
                if (dist > best)
                    continue;
                best = dist;
                match = rocks[i];
                found = true;
            }

            return found;
        }

        static bool TryNearestRock(
            NativeArray<RockSnap> rocks,
            float3 from,
            int networkId,
            float mapW,
            float mapH,
            out RockSnap best)
        {
            best = default;
            if (!rocks.IsCreated || rocks.Length == 0)
                return false;

            int bias = networkId & 7;
            float bestScore = float.MaxValue;
            bool found = false;
            for (int i = 0; i < rocks.Length; i++)
            {
                float dist = ToroidalMapEcs.ToroidalDistance(from, rocks[i].Position, mapW, mapH);
                float score = dist + ((i + bias) % 5) * 6f;
                if (score >= bestScore)
                    continue;
                bestScore = score;
                best = rocks[i];
                found = true;
            }

            return found;
        }

        static bool TryNearestEnemy(
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float range,
            float mapW,
            float mapH,
            out ShipSnap best,
            int skipNetworkId = 0)
        {
            best = default;
            float bestDist = range;
            bool found = false;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (other.Dead != 0 || other.Landed != 0)
                    continue;
                if (other.NetworkId == selfId || other.Team == TeamId.None || other.Team == team)
                    continue;
                if (skipNetworkId != 0 && other.NetworkId == skipNetworkId)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, other.Position, mapW, mapH);
                if (dist > bestDist)
                    continue;
                bestDist = dist;
                best = other;
                found = true;
            }

            return found;
        }

        static bool TryShip(NativeArray<ShipSnap> ships, int networkId, out ShipSnap ship)
        {
            for (int i = 0; i < ships.Length; i++)
            {
                if (ships[i].NetworkId != networkId)
                    continue;
                ship = ships[i];
                return true;
            }

            ship = default;
            return false;
        }

        static bool TryShipPosition(NativeArray<ShipSnap> ships, int networkId, out float3 position)
        {
            if (TryShip(ships, networkId, out ShipSnap ship) && ship.Dead == 0)
            {
                position = ship.Position;
                return true;
            }

            position = default;
            return false;
        }

        static bool TryPlanet(NativeArray<PlanetSnap> planets, int planetId, out PlanetSnap planet)
        {
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].PlanetId != planetId)
                    continue;
                planet = planets[i];
                return true;
            }

            planet = default;
            return false;
        }

        static bool TryHome(NativeArray<PlanetSnap> planets, TeamId team, out PlanetSnap home)
        {
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].IsHome == 0 || planets[i].Ownership != team)
                    continue;
                home = planets[i];
                return true;
            }

            home = default;
            return false;
        }

        static void ClearCapture(ref BotShipBrain brain)
        {
            brain.SeekTroops = 0;
            brain.CapturePlanetId = 0;
            brain.CapturePeopleNeeded = 0;
            brain.DeliverTroops = 0;
            brain.PausePartialLoad = 0;
        }

        /// <summary>
        /// Load this hull's share of <see cref="BotShipBrain.CapturePlanetId"/>, then fly
        /// there and unload. A planet one ship cannot zero is still taken when ready
        /// teammates can carry the garrison together. A short crew stays on the friendly
        /// ring until the surplus runs out. Distances are toroidal on the map size from
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/> (passed in as <paramref name="mapW"/>
        /// and <paramref name="mapH"/>).
        /// </summary>
        static bool AdvanceTroops(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            int inbound,
            bool orderedTransport,
            int forcedPlanetId)
        {
            int forced = orderedTransport ? forcedPlanetId : 0;
            return TryCommitCapture(
                ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound, forced);
        }

        static bool TryCommitCapture(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            int inbound,
            int forcedPlanetId)
        {
            // Just captured, or still sitting on a friendly world under the buffer.
            // Keep unloading until the planet reaches 49% so the 50% load line does
            // not pick the same crew back up.
            if ((brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                brain.CapturePlanetId != 0 &&
                (forcedPlanetId == 0 || forcedPlanetId == brain.CapturePlanetId) &&
                TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap reinforcing) &&
                reinforcing.Ownership == ship.Team &&
                ship.CurrentPeople > 0 &&
                PlanetPopulationMath.NeedsFriendlyGarrison(
                    reinforcing.Population, reinforcing.MaxPopulation))
            {
                brain.SeekTroops = 1;
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, reinforcing);
                return true;
            }

            // The launch quota was already met. Do not apply it again. The ship
            // debits a sphere on dispatch, before that sphere lands, so CurrentPeople
            // falls under pop+2 after the first launch and the old check flew home
            // with the rest of the hold. Stay until the hold is empty. Capture
            // (ownership flip) is handled above and tops the planet up to 49%.
            if ((brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                brain.CapturePlanetId != 0 &&
                (forcedPlanetId == 0 || forcedPlanetId == brain.CapturePlanetId) &&
                TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap dropping) &&
                dropping.Ownership != ship.Team &&
                dropping.Population > 0 &&
                ship.CurrentPeople > 0)
            {
                brain.SeekTroops = 1;
                brain.CapturePeopleNeeded = CaptureQuota(dropping, ship.PeopleCapacity);
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, dropping);
                return true;
            }

            if (ship.PeopleCapacity <= 0)
                return false;

            if (!TryPickCaptureTarget(
                    planets, ships, pos, ship.Team, networkId, ship.PeopleCapacity,
                    ship.CurrentPeople, inbound, mapW, mapH,
                    brain.CapturePlanetId, forcedPlanetId,
                    out PlanetSnap target, out int needed))
                return false;

            return BeginCaptureTrip(
                ref brain, ship, pos, planets, mapW, mapH, inbound, in target, needed);
        }

        /// <summary>
        /// People who must be aboard before the hull may leave for <paramref name="target"/>.
        /// One ship that can zero the garrison waits for two extra bodies when the hold
        /// has room. A shared capture fills this hold and leaves the rest to teammates.
        /// </summary>
        static int CaptureQuota(in PlanetSnap target, int capacity)
        {
            int pop = math.max(1, target.Population);
            if (capacity <= 0)
                return pop;
            if (capacity < pop)
                return capacity;
            return math.min(capacity, pop + 2);
        }

        /// <summary>
        /// Point the hull at a friendly surplus world until the hold is full, then at
        /// the enemy ring. Leave a loading ring when the hold is full, or when that
        /// planet's surplus can no longer fill one sphere (ship level × planet level).
        /// The next stop is the nearest friendly world in capture range that still can. A sphere still
        /// in flight seats before either departure. With no full sphere left anywhere,
        /// the hull trickles down to the 50% reserve, then delivers a partial crew.
        /// </summary>
        static bool BeginCaptureTrip(
            ref BotShipBrain brain,
            in ShipState ship,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            float mapW,
            float mapH,
            int inbound,
            in PlanetSnap target,
            int needed)
        {
            int boarded = math.max(0, ship.CurrentPeople);
            int incoming = math.max(0, inbound);
            int capacity = math.max(0, ship.PeopleCapacity);
            int stickSource = brain.Task == BotTaskKind.LoadTroops ? brain.GoalPlanetId : 0;

            brain.SeekTroops = 1;
            brain.CapturePlanetId = target.PlanetId;
            // The bar to leave a loading world is a full hold, not the garrison quota.
            brain.CapturePeopleNeeded = math.max(1, capacity > 0 ? capacity : needed);

            int shipLevel = math.max(1, ship.ShipLevel);
            PlanetSnap loading = default;
            bool haveStick = stickSource != 0 &&
                TryPlanet(planets, stickSource, out loading) &&
                loading.Ownership == ship.Team;
            bool stickFullRate = haveStick && SuppliesAtFullRate(loading, shipLevel);
            // Nearest other friendly world that can still pack a full sphere.
            // Map size is the caller's MapStateSingleton. Declared up front: the &&
            // can skip the call, and the later hop still reads this snap.
            PlanetSnap nextFull = default;
            bool hopToFullRate = !stickFullRate &&
                TryNextFullRate(
                    planets, pos, ship.Team, shipLevel, mapW, mapH, stickSource, out nextFull);
            // Hold the next partial while spheres already in flight seat. Cleared
            // once this world can fill a sphere again, or once no other world can.
            brain.PausePartialLoad = (byte)(hopToFullRate ? 1 : 0);

            // Launched transports have not locked into a seat yet. Thrust would end
            // the dwell and drop them. Stay on this ring until PeopleInTransit clears.
            // PausePartialLoad stops a new partial, so this wait ends and the hop runs.
            if (incoming > 0 && brain.Task == BotTaskKind.LoadTroops && brain.GoalPlanetId != 0)
                return true;

            bool holdFull = capacity > 0 && boarded >= capacity;
            if (holdFull)
            {
                brain.PausePartialLoad = 0;
                brain.CapturePeopleNeeded = math.max(1, needed);
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, target);
                return true;
            }

            // Surplus still covers one full sphere. Keep this world until the hold fills.
            if (stickFullRate)
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, loading);
                return true;
            }

            if (hopToFullRate)
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, nextFull);
                return true;
            }

            // No world left that can fill a sphere. Keep trickling above the 50% reserve.
            bool sourceDry = haveStick && loading.Population <= loading.HalfPopulation;
            if (!sourceDry && capacity > 0 &&
                TryLoadSource(planets, pos, ship.Team, mapW, mapH, stickSource, out PlanetSnap source))
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, source);
                return true;
            }

            // Reserve hit and the hold still has room. Next planet that can spare troops.
            if (TryNextSurplus(planets, pos, ship.Team, mapW, mapH, stickSource, out PlanetSnap next))
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, next);
                return true;
            }

            // No world left above 50%. Deliver a partial crew. An empty hold stays
            // on the friendly ring until the reserve climbs again.
            if (boarded > 0)
            {
                brain.CapturePeopleNeeded = math.max(1, needed);
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, target);
                return true;
            }

            if (stickSource != 0 &&
                TryPlanet(planets, stickSource, out PlanetSnap stay) &&
                stay.Ownership == ship.Team)
            {
                if (brain.Task != BotTaskKind.LoadTroops || brain.GoalPlanetId != stay.PlanetId)
                    SetPlanet(ref brain, BotTaskKind.LoadTroops, stay);
                return true;
            }

            if (TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap wait))
            {
                if (brain.Task != BotTaskKind.LoadTroops || brain.GoalPlanetId != wait.PlanetId)
                    SetPlanet(ref brain, BotTaskKind.LoadTroops, wait);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Jets stay off while this hull is in the ring it is unloading into and
        /// the hold still has people. A hostile world keeps the drop until it is
        /// captured. A world that just flipped keeps it until the 49% garrison line,
        /// so the 50% load reserve does not pick the same crew back up. Thrust
        /// would end the dwell. Map size is not used here.
        /// </summary>
        static bool HoldOrbitForTroopUnload(
            in BotShipBrain brain,
            in ShipState ship,
            bool inOrbit,
            int orbitPlanetId,
            NativeArray<PlanetSnap> planets)
        {
            if (!inOrbit || brain.Task != BotTaskKind.UnloadTroops)
                return false;
            if (orbitPlanetId == 0 || orbitPlanetId != brain.GoalPlanetId)
                return false;
            if (ship.CurrentPeople <= 0)
                return false;
            if (!TryPlanet(planets, orbitPlanetId, out PlanetSnap planet))
                return false;
            if (planet.Ownership != ship.Team)
                return true;
            return PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, planet.MaxPopulation);
        }

        /// <summary>
        /// Jets stay off while this hull is in the friendly ring it is loading from
        /// and the hold is not yet full. People still in flight keep the jets off
        /// so they can lock into a seat. Returns false once the goal is another
        /// planet (hold full, or this world can no longer pack a full sphere) so the hull can thrust.
        /// The orbit flag is the ring test. Map size is not used here.
        /// </summary>
        static bool HoldOrbitForTroopLoad(
            in BotShipBrain brain,
            in ShipState ship,
            bool inOrbit,
            int orbitPlanetId,
            int inbound,
            NativeArray<PlanetSnap> planets)
        {
            if (!inOrbit || brain.Task != BotTaskKind.LoadTroops)
                return false;
            if (orbitPlanetId == 0 || orbitPlanetId != brain.GoalPlanetId)
                return false;
            if (!TryPlanet(planets, orbitPlanetId, out PlanetSnap planet) ||
                planet.Ownership != ship.Team)
                return false;

            if (inbound > 0)
                return true;

            if (ship.PeopleCapacity > 0 && ship.CurrentPeople >= ship.PeopleCapacity)
                return false;

            // Still the load goal. Leaving for a world that can still pack a full
            // sphere changes GoalPlanetId first, which fails the match above and
            // lets the hull thrust. An empty hold with nowhere else to load keeps this ring.
            return true;
        }

        static bool TryPickCaptureTarget(
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            int capacity,
            int aboard,
            int inbound,
            float mapW,
            float mapH,
            int stickId,
            int forcedPlanetId,
            out PlanetSnap best,
            out int needed)
        {
            best = default;
            needed = 0;
            int surplus = FriendlySurplus(planets, team);
            if (forcedPlanetId != 0 &&
                TryPlanet(planets, forcedPlanetId, out PlanetSnap forced) &&
                CanAffordCapture(forced, ships, planets, team, selfId, inbound, surplus))
            {
                best = forced;
                needed = CaptureQuota(forced, capacity);
                return true;
            }

            // An empty hold joins the planet the most teammates are already hauling to.
            // A ship that already has people finishes the world it loaded for.
            if (aboard <= 0 &&
                TryTeamCapturePlanet(
                    planets, ships, team, selfId, inbound, surplus, out PlanetSnap grouped))
            {
                best = grouped;
                needed = CaptureQuota(grouped, capacity);
                return true;
            }

            if (stickId != 0 &&
                TryPlanet(planets, stickId, out PlanetSnap sticky) &&
                CanAffordCapture(sticky, ships, planets, team, selfId, inbound, surplus))
            {
                best = sticky;
                needed = CaptureQuota(sticky, capacity);
                return true;
            }

            if (aboard > 0 &&
                TryTeamCapturePlanet(
                    planets, ships, team, selfId, inbound, surplus, out PlanetSnap groupAfter))
            {
                best = groupAfter;
                needed = CaptureQuota(groupAfter, capacity);
                return true;
            }

            // 100 floor reaches the next world past a ~90 home separation. The cap
            // keeps a small map from treating the far side as nearby.
            float span = math.max(1f, math.min(mapW, mapH));
            float range = math.min(CaptureNearbyRange, math.max(100f, span * 0.34f));
            float bestDist = range;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (!CanAffordCapture(planet, ships, planets, team, selfId, inbound, surplus))
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist > range || dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            if (!found)
                return false;
            needed = CaptureQuota(best, capacity);
            return true;
        }

        /// <summary>
        /// Planet the most living teammates are already capturing. Ties take the lower
        /// planet id so two ships on the same tick pick the same world. Distances are
        /// not used here; the caller still rejects a world the fleet cannot carry.
        /// </summary>
        static bool TryTeamCapturePlanet(
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            TeamId team,
            int selfId,
            int inbound,
            int surplus,
            out PlanetSnap best)
        {
            best = default;
            int bestCount = 0;
            int bestPlanetId = int.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership == team || planet.Population <= 0)
                    continue;

                int count = 0;
                for (int s = 0; s < ships.Length; s++)
                {
                    ShipSnap mate = ships[s];
                    if (mate.NetworkId == selfId || mate.Dead != 0 || mate.Team != team)
                        continue;
                    if (mate.Commandable == 0 || mate.CapturePlanetId != planet.PlanetId)
                        continue;
                    count++;
                }

                if (count <= 0)
                    continue;
                if (!CanAffordCapture(planet, ships, planets, team, selfId, inbound, surplus))
                    continue;
                if (found && (count < bestCount || (count == bestCount && planet.PlanetId >= bestPlanetId)))
                    continue;

                found = true;
                bestCount = count;
                bestPlanetId = planet.PlanetId;
                best = planet;
            }

            return found;
        }

        static bool CanAffordCapture(
            in PlanetSnap planet,
            NativeArray<ShipSnap> ships,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int selfId,
            int inbound,
            int surplus)
        {
            if (planet.Ownership == team || planet.Population <= 0)
                return false;
            int cap = TeamCaptureCapacity(ships, planets, team, planet.PlanetId, selfId);
            if (cap < planet.Population)
                return false;
            int pool = surplus + TeamTroopsAboard(
                ships, planets, team, planet.PlanetId, selfId, inbound);
            return pool >= planet.Population;
        }

        /// <summary>
        /// Home-planet sell cap. Ships still under it are mining for a hull and do not
        /// join a capture unless they are already hauling to <paramref name="planetId"/>.
        /// </summary>
        static int ReadyLevelCap(NativeArray<PlanetSnap> planets, TeamId team)
        {
            if (!TryHome(planets, team, out PlanetSnap origin))
                return MaxShipLevel;
            return math.min(MaxShipLevel, math.max(1, origin.Level));
        }

        /// <summary>
        /// True when this bot's hold, or a theatrical autopilot hull's hold, can be
        /// sent at <paramref name="planetId"/>. A loaded haul to a different world
        /// is left to finish that delivery.
        /// </summary>
        static bool CountsForCapture(in ShipSnap other, TeamId team, int levelCap, int planetId, int selfId)
        {
            if (other.Dead != 0 || other.Team != team || other.Commandable == 0)
                return false;
            bool loadedElsewhere = other.CapturePlanetId != 0 &&
                                   other.CapturePlanetId != planetId &&
                                   other.CurrentPeople > 0;
            if (other.NetworkId == selfId)
                return !loadedElsewhere && (other.PeopleCapacity > 0 || other.CurrentPeople > 0);
            if (planetId != 0 && other.CapturePlanetId == planetId)
                return true;
            if (other.ShipLevel < levelCap || loadedElsewhere)
                return false;
            return true;
        }

        static int TeamCaptureCapacity(
            NativeArray<ShipSnap> ships,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int planetId,
            int selfId)
        {
            int levelCap = ReadyLevelCap(planets, team);
            int sum = 0;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (!CountsForCapture(other, team, levelCap, planetId, selfId))
                    continue;
                sum += math.max(0, other.PeopleCapacity);
            }

            return sum;
        }

        static int TeamTroopsAboard(
            NativeArray<ShipSnap> ships,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int planetId,
            int selfId,
            int inbound)
        {
            int levelCap = ReadyLevelCap(planets, team);
            int sum = 0;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (!CountsForCapture(other, team, levelCap, planetId, selfId))
                    continue;
                sum += math.max(0, other.CurrentPeople);
                // People still in flight are off the planet and not in CurrentPeople yet.
                if (other.NetworkId == selfId)
                    sum += math.max(0, inbound);
            }

            return sum;
        }

        static int FriendlySurplus(NativeArray<PlanetSnap> planets, TeamId team)
        {
            int sum = 0;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership != team)
                    continue;
                int extra = planet.Population - planet.HalfPopulation;
                if (extra > 0)
                    sum += extra;
            }

            return sum;
        }

        static bool TryLoadSource(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            int stickPlanetId,
            out PlanetSnap best)
        {
            if (stickPlanetId != 0 &&
                TryPlanet(planets, stickPlanetId, out PlanetSnap stick) &&
                stick.Ownership == team &&
                stick.Population > stick.HalfPopulation)
            {
                best = stick;
                return true;
            }

            return TryFriendlySurplus(planets, from, team, mapW, mapH, out best);
        }

        /// <summary>
        /// True when surplus above the 50% reserve still covers one full load sphere.
        /// That sphere is <c>shipLevel × planetLevel</c>, the same pack
        /// <see cref="PeopleTransportMath.GetTransferChunk"/> dispatches. Below it the
        /// planet can only send a partial, which is the slow rate.
        /// </summary>
        static bool SuppliesAtFullRate(in PlanetSnap planet, int shipLevel)
        {
            int chunk = PeopleTransportMath.GetTransferChunk(shipLevel, planet.Level);
            return planet.Population - planet.HalfPopulation >= chunk;
        }

        /// <summary>
        /// Nearest friendly world that can still pack a full sphere for
        /// <paramref name="shipLevel"/>, within the same nearby reach capture
        /// uses, skipping <paramref name="excludePlanetId"/> (the planet that
        /// just dropped under that rate). Distance is toroidal on the map size
        /// from <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static bool TryNextFullRate(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            int shipLevel,
            float mapW,
            float mapH,
            int excludePlanetId,
            out PlanetSnap best)
        {
            best = default;
            float span = math.max(1f, math.min(mapW, mapH));
            float range = math.min(CaptureNearbyRange, math.max(100f, span * 0.34f));
            float bestDist = range;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.PlanetId == excludePlanetId || planet.Ownership != team)
                    continue;
                if (!SuppliesAtFullRate(planet, shipLevel))
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist > range || dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Nearest friendly world still above its 50% reserve, skipping
        /// <paramref name="excludePlanetId"/> (the planet that just hit the line).
        /// </summary>
        static bool TryNextSurplus(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            int excludePlanetId,
            out PlanetSnap best)
        {
            best = default;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.PlanetId == excludePlanetId || planet.Ownership != team)
                    continue;
                if (planet.Population <= planet.HalfPopulation)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }

        static bool TryNearestFriendly(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            return TryNearestPlanet(planets, from, team, mapW, mapH, friendly: true, surplusOnly: false, out best);
        }

        static bool TryNearestHostile(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            return TryNearestPlanet(planets, from, team, mapW, mapH, friendly: false, surplusOnly: false, out best);
        }

        static bool TryFriendlySurplus(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            return TryNearestPlanet(planets, from, team, mapW, mapH, friendly: true, surplusOnly: true, out best);
        }

        static bool TryNearestPlanet(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            bool friendly,
            bool surplusOnly,
            out PlanetSnap best)
        {
            best = default;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                bool isFriend = planet.Ownership == team;
                if (friendly != isFriend)
                    continue;
                if (surplusOnly && planet.Population <= planet.HalfPopulation)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }
    }
}

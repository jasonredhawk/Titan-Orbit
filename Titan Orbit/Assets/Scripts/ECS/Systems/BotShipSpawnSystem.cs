using TitanOrbit.Core;
using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Keeps each team's crew at the same size with AI ships, spawned the same way
    /// <see cref="PlayerShipSpawn.TrySpawn"/> spawns a player.
    /// <para>
    /// [TITAN-ORBIT] <b>A player takes the place of an AI ship.</b> With four AI ships per team, one
    /// player joining leaves three, and a second player leaves two. The least valuable AI ship goes, so
    /// a team never loses its best one (see <see cref="Worth"/>). When a player leaves, a new AI ship
    /// takes the free place. Every team stays the same size this way, with or without players.
    /// </para>
    /// Death sends an AI ship to the closest friendly
    /// planet in place — it is not replaced with a new ghost. Home is only the fallback
    /// when the map size is missing. A team that lost its homeworld keeps its bots for as
    /// long as it owns any planet, the same rule <see cref="ShipRespawnSystem"/> eliminates on.
    /// Runs on the dedicated server (WebGL clients only render the ghosts).
    /// Map width and height come from <see cref="MapStateSingleton"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(ShipRespawnSystem))]
    public partial struct BotShipSpawnSystem : ISystem
    {
        EntityQuery _bots;

        public void OnCreate(ref SystemState state)
        {
            _bots = state.GetEntityQuery(
                ComponentType.ReadOnly<BotShipTag>(),
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            bool enabled = TitanOrbitDebugFlags.AiShips;
            if (!enabled && _bots.IsEmpty)
                return;

            if (!enabled)
            {
                DestroyAll(em);
                return;
            }

            int desired = TitanOrbitDebugFlags.AiShipsPerTeam;
            if (desired < 1)
                desired = 1;
            if (desired > BotShipIds.MaxPerTeam)
                desired = BotShipIds.MaxPerTeam;

            if (!SystemAPI.TryGetSingleton<TeamStateSingleton>(out var roster))
                return;
            int maxPerTeam = roster.MaxPlayersPerTeam > 0
                ? roster.MaxPlayersPerTeam
                : TitanOrbitDebugFlags.AiShipsPerTeamCap;

            float now = (float)SystemAPI.Time.ElapsedTime;
            float mapW = 0f;
            float mapH = 0f;
            bool haveMap = SystemAPI.TryGetSingleton<MapStateSingleton>(out var map)
                && ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight);
            if (haveMap)
            {
                mapW = map.MapWidth;
                mapH = map.MapHeight;
            }
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            // Players spawn after the ghost collection exists. Bots must wait for that same prefab.
            bool collectionReady = PlayerShipSpawn.IsShipGhostCollectionReady(em);
            using var entities = _bots.ToEntityArray(Allocator.Temp);
            using var owners = _bots.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _bots.ToComponentDataArray<ShipState>(Allocator.Temp);

            for (int teamIndex = 1; teamIndex <= BotShipIds.TeamCount; teamIndex++)
            {
                var team = (TeamId)teamIndex;
                if (roster.ActiveTeamCount > 0 && teamIndex > roster.ActiveTeamCount)
                    continue;
                // Any owned world will do. Asking for the homeworld here left every dead bot
                // dead once the capital was captured, even with other planets to come back to.
                if (!ShipHomeSpawnLogic.TeamOwnsAnyPlanet(em, team))
                    continue;

                // --- How many AI ships this team should have ---
                // Every player takes one of the places. A big team can also run out of room.
                int humans = HumanCount(roster, team);
                int wanted = math.clamp(desired - humans, 0, math.max(0, maxPerTeam - humans));
                int have = 0;
                for (int slot = 0; slot < BotShipIds.MaxPerTeam; slot++)
                {
                    if (FindSlot(owners, BotShipIds.ForSlot(team, slot)) >= 0)
                        have++;
                }

                // --- Too many: the least valuable ones go ---
                for (; have > wanted; have--)
                {
                    int least = LeastValuable(em, owners, entities, ships, team);
                    if (least < 0)
                        break;
                    DestroyShip(em, entities[least]);
                }

                // --- Keep the rest flying, and fill free places ---
                for (int slot = 0; slot < BotShipIds.MaxPerTeam; slot++)
                {
                    int networkId = BotShipIds.ForSlot(team, slot);
                    int found = FindSlot(owners, networkId);
                    if (found < 0)
                    {
                        if (have < wanted && collectionReady
                            && PlayerShipSpawn.TrySpawnBot(em, networkId, team, orbitElapsed, out _, out _))
                            have++;
                        continue;
                    }

                    Entity ship = entities[found];
                    if (!em.Exists(ship))
                        continue;
                    TryRespawn(em, ship, ships[found], team, networkId, now, orbitElapsed, haveMap, mapW, mapH);
                }
            }
        }

        /// <summary>
        /// The AI ship a team would miss the least, or -1 when it has none. Ships already removed on this
        /// tick are skipped.
        /// </summary>
        static int LeastValuable(
            EntityManager em, NativeArray<GhostOwner> owners, NativeArray<Entity> entities,
            NativeArray<ShipState> ships, TeamId team)
        {
            int least = -1;
            double lowest = double.MaxValue;
            for (int slot = 0; slot < BotShipIds.MaxPerTeam; slot++)
            {
                int i = FindSlot(owners, BotShipIds.ForSlot(team, slot));
                if (i < 0 || !em.Exists(entities[i]))
                    continue;
                double worth = Worth(em, entities[i], ships[i]);
                // On a tie the later slot goes, so the first AI ships of a match stay the longest.
                if (worth > lowest)
                    continue;
                lowest = worth;
                least = i;
            }

            return least;
        }

        /// <summary>
        /// What an AI ship is worth to its team. Higher is better.
        /// <list type="number">
        /// <item>Ship level counts most. A Titan is level 7, so it is the last to go.</item>
        /// <item>Then match score: gems banked, troops delivered and kills.</item>
        /// <item>Then what it carries, so a full hold is not thrown away for an empty one.</item>
        /// <item>Last, a ship that is destroyed right now goes before one that is flying.</item>
        /// </list>
        /// </summary>
        static double Worth(EntityManager em, Entity entity, in ShipState ship)
        {
            // Each step is larger than anything the steps below it can add up to. A double, because a
            // float this large would drop the small steps.
            double worth = ship.ShipLevel * 1e9;
            if (em.HasComponent<ShipMatchStats>(entity))
                worth += math.min(9e8, em.GetComponentData<ShipMatchStats>(entity).Score * 100d);
            double cargo = ship.CurrentGems + ship.CurrentPeople;
            return worth + math.min(99d, cargo * 0.01d) + (ship.IsDead ? 0d : 0.005d);
        }

        static int HumanCount(in TeamStateSingleton team, TeamId id)
        {
            switch (id)
            {
                case TeamId.TeamA: return math.max(0, team.TeamACount);
                case TeamId.TeamB: return math.max(0, team.TeamBCount);
                case TeamId.TeamC: return math.max(0, team.TeamCCount);
                case TeamId.TeamD: return math.max(0, team.TeamDCount);
                case TeamId.TeamE: return math.max(0, team.TeamECount);
                default: return 0;
            }
        }

        static int FindSlot(NativeArray<GhostOwner> owners, int networkId)
        {
            for (int i = 0; i < owners.Length; i++)
            {
                if (owners[i].NetworkId == networkId)
                    return i;
            }

            return -1;
        }

        static void DestroyAll(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<BotShipTag>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
                DestroyShip(em, entities[i]);
        }

        /// <summary>
        /// Destroys the bot and the ghost children listed on it. Destroying only the root
        /// leaves those children in the world as a hull that keeps moving.
        /// </summary>
        static void DestroyShip(EntityManager em, Entity root)
        {
            if (!em.Exists(root) || em.HasComponent<Prefab>(root))
                return;

            var doomed = new NativeList<Entity>(8, Allocator.Temp);
            if (em.HasBuffer<LinkedEntityGroup>(root))
            {
                DynamicBuffer<LinkedEntityGroup> links = em.GetBuffer<LinkedEntityGroup>(root);
                for (int i = 0; i < links.Length; i++)
                {
                    Entity member = links[i].Value;
                    if (member != Entity.Null)
                        doomed.Add(member);
                }
            }

            doomed.Add(root);
            for (int i = 0; i < doomed.Length; i++)
            {
                if (em.Exists(doomed[i]))
                    em.DestroyEntity(doomed[i]);
            }

            doomed.Dispose();
        }

        /// <summary>
        /// Sends a dead bot to the closest friendly planet after the same delay players wait,
        /// without a respawn RPC. Eliminated hulls (team owns no planets) stay dead.
        /// <paramref name="mapW"/> / <paramref name="mapH"/> come from <see cref="MapStateSingleton"/>.
        /// </summary>
        static void TryRespawn(
            EntityManager em,
            Entity ship,
            in ShipState shipState,
            TeamId team,
            int networkId,
            float now,
            double orbitElapsed,
            bool haveMap,
            float mapW,
            float mapH)
        {
            if (!shipState.IsDead || shipState.IsEliminated)
                return;
            if (!em.HasComponent<ShipDeathState>(ship))
                return;
            if (now < em.GetComponentData<ShipDeathState>(ship).RespawnAtTime)
                return;

            float3 from = em.HasComponent<LocalTransform>(ship)
                ? em.GetComponentData<LocalTransform>(ship).Position
                : float3.zero;
            float3 spawnPos = float3.zero;
            bool haveSpawn = false;
            uint spawnSalt = (uint)networkId;
            if (haveMap
                && ShipHomeSpawnLogic.TryFindClosestFriendlyPlanet(
                    em, team, from, mapW, mapH, out int planetId))
            {
                haveSpawn = ShipHomeSpawnLogic.TryFindPlanetSpawnPosition(
                    em, planetId, orbitElapsed, spawnSalt, out spawnPos);
            }

            if (!haveSpawn)
                haveSpawn = ShipHomeSpawnLogic.TryFindHomeSpawnPosition(
                    em, team, orbitElapsed, spawnSalt, out spawnPos);
            if (!haveSpawn)
                return;

            if (em.HasComponent<MegaShipState>(ship)
                && em.GetComponentData<MegaShipState>(ship).IsMega)
            {
                MegaShipStatApplyLogic.RestorePreviousHull(em, ship);
            }

            var state = em.GetComponentData<ShipState>(ship);
            state.Health = state.MaxHealth;
            state.CurrentGems = 0f;
            state.CurrentPeople = 0;
            state.IsDead = false;
            state.IsEliminated = false;
            state.OverdriveLockout = false;
            state.OverdriveBurstActive = false;
            state.CurrentEnergy = state.MaxEnergy;
            em.SetComponentData(ship, state);

            if (em.HasComponent<LocalTransform>(ship))
            {
                var transform = em.GetComponentData<LocalTransform>(ship);
                transform.Position = spawnPos;
                transform.Rotation = quaternion.identity;
                em.SetComponentData(ship, transform);
            }

            if (em.HasComponent<ShipKinematics>(ship))
            {
                var kinematics = em.GetComponentData<ShipKinematics>(ship);
                kinematics.Velocity = float3.zero;
                kinematics.FormationHeading = float3.zero;
                float3 origin = spawnPos;
                origin.y = 0f;
                kinematics.FormationOrigin = origin;
                kinematics.FormationCenterSeeded = 1;
                em.SetComponentData(ship, kinematics);
            }

            if (em.HasComponent<PhysicsVelocity>(ship))
                em.SetComponentData(ship, PhysicsVelocity.Zero);

            if (em.HasComponent<ShipOrbitState>(ship))
            {
                var orbit = em.GetComponentData<ShipOrbitState>(ship);
                orbit.OrbitPlanetId = 0;
                orbit.InOrbitRing = false;
                orbit.UsingOrbitMotor = false;
                orbit.OrbitLocked = false;
                orbit.IsTransferringPeople = false;
                em.SetComponentData(ship, orbit);
            }

            if (em.HasComponent<ShipMoonDockState>(ship))
                em.SetComponentData(ship, new ShipMoonDockState());

            if (em.HasComponent<ShipDepositIntent>(ship))
                em.SetComponentData(ship, new ShipDepositIntent());

            if (em.HasComponent<ShipTerritoryBoostLatch>(ship))
            {
                var latch = em.GetComponentData<ShipTerritoryBoostLatch>(ship);
                ShipPhysicsDriveLogic.ClearTerritoryBoostLatch(ref latch);
                em.SetComponentData(ship, latch);
            }

            if (em.HasComponent<ShipInput>(ship))
                em.SetComponentData(ship, new ShipInput());

            if (em.HasComponent<BotShipBrain>(ship))
            {
                BotShipBrain brain = em.GetComponentData<BotShipBrain>(ship);
                em.SetComponentData(ship, brain.ClearedKeepingGoal());
            }

            PeopleTransportEscortLogic.ClearAll(em, ship);

            if (em.HasComponent<ShipDeathVfxState>(ship))
                em.SetComponentData(ship, new ShipDeathVfxState());

            if (em.HasComponent<ShipAutoClosestRespawn>(ship))
                em.RemoveComponent<ShipAutoClosestRespawn>(ship);
            em.RemoveComponent<ShipDeathState>(ship);
        }
    }
}

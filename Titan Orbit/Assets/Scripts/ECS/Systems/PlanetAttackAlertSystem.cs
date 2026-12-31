using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: tells a team when one of its planets is being attacked, so defenders know to come home.
    /// <para>
    /// An attack is any of three things: shots on the gem moon, enemy troops landing, or damage to a
    /// defense turret. The combat code already stamps a time on each of those, so this system only
    /// compares clocks. It adds nothing to the hot combat paths.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Looks four times a second and sends at most one message per planet every
    /// <see cref="RepeatSeconds"/>. Only the owning team is told, so an attacker cannot learn whether
    /// the defenders noticed. The message ignores enemy-territory jamming on purpose: a team that can
    /// be knocked out by losing its capital must always hear the alarm.
    /// </para>
    /// World: ServerSimulation. Group: SimulationSystemGroup, after troop landings.
    /// Client side: <see cref="MatchAlertRpcClientSystem"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(CaptureSystem))]
    public partial struct PlanetAttackAlertSystem : ISystem
    {
        /// <summary>Seconds between looks at the planets.</summary>
        const double LookEverySeconds = 0.25d;

        /// <summary>Shortest time between two messages about the same planet.</summary>
        const double RepeatSeconds = 3d;

        double _nextLook;

        /// <summary>Planet id → server time of the last message sent about it.</summary>
        NativeHashMap<int, double> _lastSent;

        /// <summary>Allocates the small lookup once for the life of this world.</summary>
        public void OnCreate(ref SystemState state)
        {
            _lastSent = new NativeHashMap<int, double>(32, Allocator.Persistent);
            state.RequireForUpdate<PlanetTag>();
        }

        /// <summary>Frees the lookup when the server world closes.</summary>
        public void OnDestroy(ref SystemState state)
        {
            if (_lastSent.IsCreated)
                _lastSent.Dispose();
        }

        /// <summary>Four times a second: find planets hit since the last look and warn their owners.</summary>
        public void OnUpdate(ref SystemState state)
        {
            double now = SystemAPI.Time.ElapsedTime;
            if (now < _nextLook)
                return;
            _nextLook = now + LookEverySeconds;

            // --- Who was hit ---
            // Capacity 8 stays on the stack allocator; most looks find nothing and send nothing.
            var hits = new NativeList<PlanetState>(8, Allocator.Temp);
            var turretClocks = SystemAPI.GetBufferLookup<PlanetaryDefenseSlotRegenElement>(isReadOnly: true);
            var moons = SystemAPI.GetComponentLookup<PlanetGemMoonState>(isReadOnly: true);
            foreach (var (planet, growth, entity) in SystemAPI
                         .Query<RefRO<PlanetState>, RefRO<PlanetGrowthState>>()
                         .WithAll<PlanetTag>()
                         .WithEntityAccess())
            {
                if (planet.ValueRO.Ownership == TeamId.None || planet.ValueRO.PlanetId == 0)
                    continue;

                double lastHit = growth.ValueRO.LastHostilePopulationImpactServerTime;
                if (moons.TryGetComponent(entity, out var moon))
                    lastHit = math.max(lastHit, moon.LastShieldHitServerTime);
                if (turretClocks.TryGetBuffer(entity, out var clocks))
                {
                    for (int i = 0; i < clocks.Length; i++)
                        lastHit = math.max(lastHit, clocks[i].LastDamageServerTime);
                }

                // 0 means "never hit". A hit older than two looks was already handled.
                if (lastHit <= 0d || now - lastHit > LookEverySeconds * 2d)
                    continue;
                if (_lastSent.TryGetValue(planet.ValueRO.PlanetId, out double sent) && now - sent < RepeatSeconds)
                    continue;

                _lastSent[planet.ValueRO.PlanetId] = now;
                hits.Add(planet.ValueRO);
            }

            // --- Warn the owners ---
            if (hits.Length > 0)
            {
                var ecb = new EntityCommandBuffer(Allocator.Temp);
                for (int i = 0; i < hits.Length; i++)
                {
                    TeamRpc.SendToTeam(ecb, state.EntityManager, hits[i].Ownership, new PlanetUnderAttackRpc
                    {
                        PlanetId = hits[i].PlanetId,
                        IsCapital = TeamElimination.IsStandingCapital(hits[i]) ? (byte)1 : (byte)0,
                    });
                }

                ecb.Playback(state.EntityManager);
                ecb.Dispose();
            }

            hits.Dispose();
        }
    }

    /// <summary>
    /// Server helper: sends one message to every player on a team, whether their ship is alive or not.
    /// Unlike comms, it never checks jamming, so use it for game rules and not for chat.
    /// </summary>
    public static class TeamRpc
    {
        /// <summary>
        /// Queues one targeted copy of <paramref name="rpc"/> per in-game connection on
        /// <paramref name="team"/>. Only call it for rare events: it gathers the ship list each time.
        /// </summary>
        public static void SendToTeam<T>(EntityCommandBuffer ecb, EntityManager em, TeamId team, T rpc)
            where T : unmanaged, IRpcCommand
        {
            if (team == TeamId.None)
                return;

            // [NETCODE] A connection does not know its team; the ship it owns does.
            using var ships = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(), ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            using var owners = ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var links = em.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkId>(), ComponentType.ReadOnly<NetworkStreamInGame>());
            using var connections = links.ToEntityArray(Allocator.Temp);
            using var ids = links.ToComponentDataArray<NetworkId>(Allocator.Temp);

            for (int c = 0; c < connections.Length; c++)
            {
                for (int s = 0; s < owners.Length; s++)
                {
                    if (owners[s].NetworkId != ids[c].Value || states[s].Team != team)
                        continue;

                    Entity message = ecb.CreateEntity();
                    ecb.AddComponent(message, rpc);
                    ecb.AddComponent(message, new SendRpcCommandRequest { TargetConnection = connections[c] });
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Client: turns <see cref="PlanetUnderAttackRpc"/> and <see cref="TeamOutRpc"/> into
    /// <see cref="MatchAlertFeed"/> entries. No visuals here; <c>MatchAlertPresenter</c> shows them.
    /// World: ClientSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct MatchAlertRpcClientSystem : ISystem
    {
        /// <summary>Sleeps until any network message is waiting.</summary>
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<ReceiveRpcCommandRequest>();

        /// <summary>Queues each alert, then destroys the message so it cannot play twice.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            foreach (var (rpc, entity) in SystemAPI.Query<RefRO<PlanetUnderAttackRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                MatchAlertFeed.Enqueue(new MatchAlert
                {
                    Kind = MatchAlertKind.PlanetAttacked,
                    PlanetId = rpc.ValueRO.PlanetId,
                    IsCapital = rpc.ValueRO.IsCapital != 0,
                });
                ecb.DestroyEntity(entity);
            }

            foreach (var (rpc, entity) in SystemAPI.Query<RefRO<TeamOutRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                MatchAlertFeed.Enqueue(new MatchAlert
                {
                    Kind = MatchAlertKind.TeamOut,
                    PlanetId = rpc.ValueRO.Team,
                    Team = (TeamId)rpc.ValueRO.Team,
                    OtherTeam = (TeamId)rpc.ValueRO.CapturedBy,
                    Amount = rpc.ValueRO.PlanetsReleased,
                    IsCapital = true,
                });
                ecb.DestroyEntity(entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}

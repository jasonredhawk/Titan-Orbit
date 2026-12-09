using TitanOrbit.Core;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: injured troop transports regain hull points while they are in an
    /// orbit ring owned by their team. Enemy and neutral rings do not heal.
    /// A hit restarts a one-second quiet period so fire in the ring is not
    /// healed on the same tick.
    /// <para>
    /// Parked escorts use the ship's <see cref="ShipOrbitState"/> (the motor
    /// already tested the annulus). In-flight spheres use their own wrapped
    /// position. <c>mapW</c> / <c>mapH</c> come from <see cref="MapStateSingleton"/>.
    /// Parked HP is the ghosted seat byte, so the nameplate follows without a
    /// pose RPC. In-flight HP stays on the server entity until the sphere parks
    /// or the next bullet hit reports it.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(ShipEnsureComponentsSystem))]
    [UpdateAfter(typeof(BulletSimulationSystem))]
    [UpdateAfter(typeof(PeopleTransportSimulationSystem))]
    public partial struct PeopleTransportOrbitRegenSystem : ISystem
    {
        struct PlanetOrbitSample
        {
            public int PlanetId;
            public float3 Position;
            public float Scale;
            public int Level;
            public byte Ownership;
        }

        NativeList<PlanetOrbitSample> _planets;

        /// <summary>One planet list reused each tick. Skip until the map exists.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<MapStateSingleton>();
            _planets = new NativeList<PlanetOrbitSample>(32, Allocator.Persistent);
        }

        /// <summary>Release the planet list.</summary>
        public void OnDestroy(ref SystemState state)
        {
            if (_planets.IsCreated)
                _planets.Dispose();
        }

        /// <summary>Heal parked seats and in-flight spheres that are in a friendly ring.</summary>
        public void OnUpdate(ref SystemState state)
        {
            float dt = SystemAPI.Time.DeltaTime;
            if (dt <= 0f)
                return;
            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) ||
                !ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                return;

            float mapW = map.MapWidth;
            float mapH = map.MapHeight;
            double now = SystemAPI.Time.ElapsedTime;

            _planets.Clear();
            foreach (var (planet, transform) in SystemAPI
                         .Query<RefRO<PlanetState>, RefRO<LocalTransform>>()
                         .WithAll<PlanetTag>())
            {
                _planets.Add(new PlanetOrbitSample
                {
                    PlanetId = planet.ValueRO.PlanetId,
                    Position = transform.ValueRO.Position,
                    Scale = transform.ValueRO.Scale,
                    Level = planet.ValueRO.PlanetLevel,
                    Ownership = (byte)planet.ValueRO.Ownership,
                });
            }

            RegenParked(ref state, now, dt);
            RegenInFlight(ref state, now, dt, mapW, mapH);
        }

        /// <summary>
        /// Seats around a hull. Ring membership is the ship's orbit flag, not a
        /// second distance test — escorts ride that hull.
        /// </summary>
        void RegenParked(ref SystemState state, double now, float dt)
        {
            // GetBuffer, not the query buffer: Add/RemoveAt reallocates, and a
            // foreach copy would keep a stale pointer.
            var em = state.EntityManager;
            foreach (var (ship, orbit, entity) in SystemAPI
                         .Query<RefRO<ShipState>, RefRO<ShipOrbitState>>()
                         .WithAll<ShipTag, PeopleEscortVitalElement, PeopleEscortRegenSample>()
                         .WithEntityAccess())
            {
                if (ship.ValueRO.IsDead || ship.ValueRO.AwaitingTeamSelection)
                    continue;

                var vitals = em.GetBuffer<PeopleEscortVitalElement>(entity);
                var samples = em.GetBuffer<PeopleEscortRegenSample>(entity);
                bool friendly = IsShipInFriendlyOrbit(ship.ValueRO, orbit.ValueRO);
                for (int i = 0; i < vitals.Length; i++)
                {
                    var vital = vitals[i];
                    if (vital.Amount <= 0)
                        continue;

                    // The byte is the combat HP. Caps above 255 cannot be stored.
                    float maxHp = math.min(
                        255f,
                        math.round(PeopleTransportMath.ComputeMaxHealth(vital.Amount)));
                    int sampleIndex = FindSample(samples, vital.SeatId);
                    if (sampleIndex < 0)
                    {
                        samples.Add(new PeopleEscortRegenSample { SeatId = vital.SeatId });
                        sampleIndex = samples.Length - 1;
                    }

                    var sample = samples[sampleIndex];
                    var clock = new PeopleTransportMath.TroopHealthRegenClock
                    {
                        LastDamageTime = sample.LastDamageTime,
                        HealthAtLastPass = sample.HealthAtLastPass,
                        HasSample = sample.HasSample,
                    };
                    // In-flight rows are load reservations. The flying sphere has its own HP.
                    bool heal = friendly && vital.InFlight == 0 && vital.Health > 0;
                    float hp = PeopleTransportMath.StepFriendlyOrbitRegen(
                        vital.Health, maxHp, heal, now, dt, ref clock);
                    sample.LastDamageTime = clock.LastDamageTime;
                    sample.HealthAtLastPass = clock.HealthAtLastPass;
                    sample.HasSample = clock.HasSample;
                    samples[sampleIndex] = sample;

                    if (!heal)
                        continue;
                    byte next = (byte)math.clamp((int)math.round(hp), 1, (int)maxHp);
                    if (next == vital.Health)
                        continue;
                    vital.Health = next;
                    vitals[i] = vital;
                }

                PruneSamples(vitals, samples);
            }
        }

        /// <summary>
        /// Flying spheres, including space drops. Friendly means this position
        /// is inside a ring owned by the sphere's team.
        /// </summary>
        void RegenInFlight(ref SystemState state, double now, float dt, float mapW, float mapH)
        {
            foreach (var (transport, transform) in SystemAPI
                         .Query<RefRW<PeopleTransportState>, RefRO<LocalTransform>>()
                         .WithAll<PeopleTransportTag>())
            {
                ref var hop = ref transport.ValueRW;
                if (hop.Amount <= 0.01f || hop.Health <= 0.01f)
                    continue;

                float3 pos = transform.ValueRO.Position;
                pos.y = 0f;
                bool friendly = IsPositionInFriendlyOrbit(pos, (TeamId)hop.Team, mapW, mapH);
                var clock = new PeopleTransportMath.TroopHealthRegenClock
                {
                    LastDamageTime = hop.LastHealthDropTime,
                    HealthAtLastPass = hop.HealthAtLastRegenPass,
                    HasSample = hop.HasHealthRegenSample,
                };
                hop.Health = PeopleTransportMath.StepFriendlyOrbitRegen(
                    hop.Health,
                    PeopleTransportMath.ComputeMaxHealth(hop.Amount),
                    friendly,
                    now,
                    dt,
                    ref clock);
                hop.LastHealthDropTime = clock.LastDamageTime;
                hop.HealthAtLastRegenPass = clock.HealthAtLastPass;
                hop.HasHealthRegenSample = clock.HasSample;
            }
        }

        bool IsShipInFriendlyOrbit(in ShipState ship, in ShipOrbitState orbit)
        {
            if (ship.Team == TeamId.None || !orbit.InOrbitRing || orbit.OrbitPlanetId == 0)
                return false;

            for (int i = 0; i < _planets.Length; i++)
            {
                if (_planets[i].PlanetId != orbit.OrbitPlanetId)
                    continue;
                return (TeamId)_planets[i].Ownership == ship.Team;
            }

            return false;
        }

        bool IsPositionInFriendlyOrbit(float3 position, TeamId team, float mapW, float mapH)
        {
            if (team == TeamId.None)
                return false;

            for (int i = 0; i < _planets.Length; i++)
            {
                var planet = _planets[i];
                if (PeopleTransportMath.IsInFriendlyOrbitRing(
                        position,
                        team,
                        planet.Position,
                        planet.Scale,
                        planet.Level,
                        (TeamId)planet.Ownership,
                        mapW,
                        mapH))
                    return true;
            }

            return false;
        }

        static int FindSample(DynamicBuffer<PeopleEscortRegenSample> samples, byte seatId)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                if (samples[i].SeatId == seatId)
                    return i;
            }

            return -1;
        }

        static void PruneSamples(
            DynamicBuffer<PeopleEscortVitalElement> vitals,
            DynamicBuffer<PeopleEscortRegenSample> samples)
        {
            for (int i = samples.Length - 1; i >= 0; i--)
            {
                byte seatId = samples[i].SeatId;
                bool live = false;
                for (int v = 0; v < vitals.Length; v++)
                {
                    if (vitals[v].SeatId != seatId)
                        continue;
                    live = true;
                    break;
                }

                if (!live)
                    samples.RemoveAt(i);
            }
        }
    }
}

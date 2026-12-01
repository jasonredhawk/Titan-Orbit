using TitanOrbit.Core;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only: watches for ships whose <see cref="ShipState.IsDead"/> just became true and
    /// adds <see cref="ShipDeathState"/> with a respawn timer. Parked troops are released
    /// as space drops, then cargo and velocity are cleared. Runs before
    /// <see cref="ShipRespawnSystem"/>. Do not also order this before people-transport
    /// dispatch: deposit → death → dispatch → transport sim → planet graph → mining →
    /// deposit is a cycle and the server world never sorts. Dispatch releases any
    /// parked escorts still aboard if it sees the death first.
    /// WithNone&lt;ShipDeathState&gt; ensures this fires exactly once per death.
    /// <para>
    /// [TITAN-ORBIT] Death requires hull <b>and</b> cargo depleted (<c>ShipDamageLogic</c>).
    /// Combat already expelled gems as world entities — do not silently zero leftover cargo here
    /// without a spawn (that was the ECS regression vs NGO). Clamp tiny leftovers only.
    /// </para>
    /// <para>
    /// Also credits <see cref="ShipMatchStats.Kills"/> to the last damager from
    /// <see cref="ShipCombatAttribution"/> (bullet / ram) when the killer is a different team,
    /// and moves half of the victim's match score onto that killer.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(BulletSimulationSystem))]
    [UpdateAfter(typeof(GemDepositSystem))]
    [UpdateBefore(typeof(ShipRespawnSystem))]
    public partial struct ShipDeathRecordingSystem : ISystem
    {
        /// <summary>One-shot death bookkeeping for newly dead ships.</summary>
        public void OnUpdate(ref SystemState state)
        {
            float now = (float)SystemAPI.Time.ElapsedTime;
            uint tick = 0;
            NetworkTime networkTime = default;
            if (SystemAPI.TryGetSingleton<NetworkTime>(out networkTime)
                && networkTime.ServerTick.IsValid)
                tick = networkTime.ServerTick.TickIndexForValidTick;
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            // mapW / mapH from MapStateSingleton. Missing size skips the troop release.
            float hopClock = now;
            float mapW = 0f;
            float mapH = 0f;
            bool haveMap = SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) &&
                           ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight);
            if (haveMap)
            {
                mapW = map.MapWidth;
                mapH = map.MapHeight;
                int hz = PlanetGemMoonOrbitClock.FallbackSimulationHz;
                if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                    hz = math.max(1, tickRate.SimulationTickRate);
                hopClock = PeopleTransportEscortLogic.ReadHopClockSeconds(
                    now, networkTime, hz);
            }

            foreach (var (shipState, kinematics, orbitState, entity) in SystemAPI
                         .Query<RefRW<ShipState>, RefRW<ShipKinematics>, RefRW<ShipOrbitState>>()
                         .WithAll<ShipTag>()
                         .WithNone<ShipDeathState>()
                         .WithEntityAccess())
            {
                if (!shipState.ValueRO.IsDead)
                    continue;

                // --- Dual-resource guard ---
                // Hull-empty with cargo left is not death. Undo a stray IsDead so the wreck
                // VFX does not play and later combat can keep expelling gems.
                if (shipState.ValueRO.CurrentGems > ShipDamageLogic.DeathThreshold)
                {
                    shipState.ValueRW.IsDead = false;
                    continue;
                }

                // --- Kill credit (once per death) ---
                // [TITAN-ORBIT] Prefer enemy kills only — same-team / self / asteroid deaths skip.
                CreditKillToLastDamager(state.EntityManager, entity, shipState.ValueRO.Team);
                ShipHonorStatsLogic.AddDeath(state.EntityManager, entity);

                // --- Death cleanup: stop movement / people (gems should already be empty) ---
                // Clamp only — world gem burst already happened during the killing damage pulses.
                shipState.ValueRW.CurrentGems = 0f;

                // Parked escorts leave as space drops (same pods as hold-X) so allies can
                // rescue them. If dispatch already ran this tick it released them first.
                // Unload hops already in flight keep going in PeopleTransportSimulationSystem.
                if (haveMap)
                {
                    PeopleTransportDispatchSystem.ReleaseParkedTroopsOnDeath(
                        ref ecb, ref state, entity, ref shipState.ValueRW, hopClock, mapW, mapH);
                }

                shipState.ValueRW.CurrentPeople = 0;
                PeopleTransportEscortLogic.ClearAll(state.EntityManager, entity);
                kinematics.ValueRW.Velocity = Unity.Mathematics.float3.zero;
                // Physics hull stays on this ghost until respawn. ShipDeathColliderSystem
                // swaps it to the shared no-collide sphere before the next solver step.
                orbitState.ValueRW.OrbitPlanetId = 0;
                orbitState.ValueRW.InOrbitRing = false;
                orbitState.ValueRW.UsingOrbitMotor = false;
                orbitState.ValueRW.OrbitLocked = false;
                orbitState.ValueRW.IsTransferringPeople = false;

                // --- MEGA death: free the store slot now; keep the MEGA visual until respawn ---
                if (state.EntityManager.HasComponent<MegaShipState>(entity)
                    && state.EntityManager.GetComponentData<MegaShipState>(entity).IsMega)
                {
                    MegaShipStatApplyLogic.ReleaseMegaOccupancy(state.EntityManager, entity);
                }

                PackDeathVfx(state.EntityManager, entity, now, tick, ecb);

                // [TITAN-ORBIT] Earliest an active player may click a friendly planet.
                // A spawned bot, or a player hull the idle brain is flying, is latched
                // here so respawn picks the closest friendly world instead of waiting
                // for a click. The theatrical system may already have stamped that latch
                // if it saw the death first and took the brain off.
                // If the team already owns zero worlds, they are out of the match this death.
                if (!ShipHomeSpawnLogic.TeamOwnsAnyPlanet(state.EntityManager, shipState.ValueRO.Team))
                    shipState.ValueRW.IsEliminated = true;

                bool aiFlown = state.EntityManager.HasComponent<BotShipTag>(entity)
                    || state.EntityManager.HasComponent<TheatricalAutopilotTag>(entity)
                    || state.EntityManager.HasComponent<ShipAutoClosestRespawn>(entity);
                if (!aiFlown
                    && state.EntityManager.HasComponent<ShipInput>(entity)
                    && state.EntityManager.GetComponentData<ShipInput>(entity).TheatricalAutopilot)
                    aiFlown = true;
                if (aiFlown && !state.EntityManager.HasComponent<ShipAutoClosestRespawn>(entity))
                    ecb.AddComponent<ShipAutoClosestRespawn>(entity);

                ecb.AddComponent(entity, new ShipDeathState
                {
                    RespawnAtTime = now + ShipRespawnSystem.RespawnDelaySeconds,
                });
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }

        /// <summary>
        /// Writes <see cref="ShipDeathVfxState.Packed"/> from the last hit impulse + a tick seed
        /// so every client plays the same cosmetic breakup.
        /// </summary>
        static void PackDeathVfx(
            EntityManager em,
            Entity victim,
            float now,
            uint serverTick,
            EntityCommandBuffer ecb)
        {
            uint seed = serverTick != 0 ? serverTick : (uint)math.max(1, (int)(now * 1000f));
            if (em.HasComponent<GhostOwner>(victim))
                seed ^= (uint)em.GetComponentData<GhostOwner>(victim).NetworkId * 747796405u;

            float2 impulse = float2.zero;
            float power = 0f;
            int sourceNet = 0;
            int sourceGhost = 0;
            byte sourceKind = 0;
            float2 sourcePos = float2.zero;
            byte sourceHasPos = 0;
            if (em.HasComponent<ShipCombatAttribution>(victim))
            {
                var attr = em.GetComponentData<ShipCombatAttribution>(victim);
                impulse = attr.LastImpulseXZ;
                power = attr.LastImpulsePower;
                sourceNet = attr.LastDamagerNetworkId;
                sourceGhost = attr.LastSourceGhostId;
                sourceKind = attr.LastSourceKind;
                sourcePos = attr.LastSourcePosXZ;
                sourceHasPos = attr.LastSourceHasPos;
            }

            var vfx = new ShipDeathVfxState
            {
                Packed = ShipDeathVfxState.Pack(seed, impulse, power),
                SourceNetworkId = sourceNet,
                SourceGhostId = sourceGhost,
                SourceKind = sourceKind,
                SourcePosX = sourcePos.x,
                SourcePosZ = sourcePos.y,
                SourceHasPos = sourceHasPos,
            };
            if (em.HasComponent<ShipDeathVfxState>(victim))
                em.SetComponentData(victim, vfx);
            else
                ecb.AddComponent(victim, vfx);
        }

        /// <summary>
        /// Credits one kill to <see cref="ShipCombatAttribution.LastDamagerNetworkId"/> when the
        /// damager is a real other ship on a different team. The killer gains half the victim's
        /// current match score; the victim keeps the other half. Asteroid, suicide, and
        /// same-team deaths do not move score.
        /// </summary>
        static void CreditKillToLastDamager(EntityManager em, Entity victim, TeamId victimTeam)
        {
            // --- Read attribution ---
            if (!em.HasComponent<ShipCombatAttribution>(victim))
                return;

            int killerNetworkId = em.GetComponentData<ShipCombatAttribution>(victim).LastDamagerNetworkId;
            if (killerNetworkId <= 0)
                return;

            // --- Victim's own network id (reject self-kills / suicide credit) ---
            int victimNetworkId = 0;
            if (em.HasComponent<GhostOwner>(victim))
                victimNetworkId = em.GetComponentData<GhostOwner>(victim).NetworkId;
            if (victimNetworkId > 0 && victimNetworkId == killerNetworkId)
                return;

            // --- Prefer different-team kills ---
            // Look up killer ship; skip if same team or unknown.
            if (!TryFindShipByNetworkId(em, killerNetworkId, out Entity killerShip, out TeamId killerTeam))
                return;
            if (victimTeam == TeamId.None || killerTeam == TeamId.None || killerTeam == victimTeam)
                return;

            ShipMatchStatsLogic.TryCreditEnemyKill(em, killerShip, victim);
        }

        /// <summary>
        /// Finds the ship entity owned by <paramref name="networkId"/>.
        /// Rare path (once per death) — ship counts are small.
        /// </summary>
        static bool TryFindShipByNetworkId(
            EntityManager em,
            int networkId,
            out Entity shipEntity,
            out TeamId team)
        {
            shipEntity = Entity.Null;
            team = TeamId.None;
            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner), typeof(ShipState));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                if (owners[i].NetworkId != networkId)
                    continue;
                shipEntity = entities[i];
                team = states[i].Team;
                return true;
            }

            return false;
        }
    }
}

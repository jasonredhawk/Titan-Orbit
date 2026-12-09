using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: respawns destroyed asteroids after a delay at the same pose and gem capacity.
    /// Restores the NGO-era <c>AsteroidRespawnManager</c> behavior (default 30s) under NetCode/ECS.
    /// <para>
    /// Flow: <see cref="AsteroidDestructionSystem"/> enqueues <see cref="PendingAsteroidRespawnElement"/>
    /// → this system telegraphs <see cref="AsteroidRespawnRpc"/>
    /// <c>AsteroidRespawnGrowInSeconds</c> early, then Instantiates the hull when
    /// <c>ElapsedTime</c> is due. Clients grow the mesh in during that lead so a ship
    /// sitting in the slot is not shoved by an invisible rock.
    /// Fresh instances avoid carrying stale destroyed state (same reason the original despawned + respawned).
    /// Instances are not NetCode ghosts — relevancy never streams asteroids (seed-hydrate).
    /// </para>
    /// World: ServerSimulation. Group: SimulationSystemGroup, after destruction.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(AsteroidDestructionSystem))]
    public partial struct AsteroidRespawnSystem : ISystem
    {
        /// <summary>
        /// Ensures the respawn-queue singleton exists and waits for asteroid prefabs.
        /// </summary>
        public void OnCreate(ref SystemState state)
        {
            // --- Respawn queue singleton ---
            // [ECS/DOTS] DynamicBuffer on a tagged entity — not a ghost; server-only bookkeeping.
            AsteroidSpawning.EnsureRespawnQueue(state.EntityManager);
            state.RequireForUpdate<GamePrefabs>();
            state.RequireForUpdate<AsteroidRespawnQueueTag>();
        }

        /// <summary>
        /// Telegraphs each due rock to clients, then Instantiates the authoritative hull when
        /// <c>ElapsedTime</c> hits <see cref="PendingAsteroidRespawnElement.RespawnAtElapsedTime"/>.
        /// The RPC is sent <c>AsteroidRespawnGrowInSeconds</c> early so the hybrid mesh can grow
        /// in before the server hull can shove a ship sitting in the slot.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Prefab + settings ---
            if (!SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs) || prefabs.Asteroid == Entity.Null)
                return;

            float telegraph = AsteroidRespawnGrowInLogic.ResolveDurationSeconds();
            var buffer = SystemAPI.GetSingletonBuffer<PendingAsteroidRespawnElement>();
            double now = SystemAPI.Time.ElapsedTime;

            // --- Collect first ---
            // [ECS/DOTS] Instantiate / CreateEntity invalidates DynamicBuffer handles. Copy
            // telegraph + spawn lists out, patch RpcSent in place, then spawn + send RPCs.
            var telegraphDue = new Unity.Collections.NativeList<PendingAsteroidRespawnElement>(
                8, Unity.Collections.Allocator.Temp);
            var spawnDue = new Unity.Collections.NativeList<PendingAsteroidRespawnElement>(
                8, Unity.Collections.Allocator.Temp);
            for (int i = buffer.Length - 1; i >= 0; i--)
            {
                var pending = buffer[i];
                if (now >= pending.RespawnAtElapsedTime)
                {
                    spawnDue.Add(pending);
                    buffer.RemoveAt(i);
                    continue;
                }

                if (pending.RpcSent != 0)
                    continue;
                if (now < pending.RespawnAtElapsedTime - telegraph)
                    continue;

                pending.RpcSent = 1;
                buffer[i] = pending;
                telegraphDue.Add(pending);
            }

            if (telegraphDue.Length == 0 && spawnDue.Length == 0)
            {
                telegraphDue.Dispose();
                spawnDue.Dispose();
                return;
            }

            var em = state.EntityManager;
            var rpcEcb = new EntityCommandBuffer(Unity.Collections.Allocator.Temp);

            // --- Clients build the mesh (and grow-in) before the server hull exists ---
            for (int i = 0; i < telegraphDue.Length; i++)
                QueueRespawnRpc(rpcEcb, telegraphDue[i]);

            for (int i = 0; i < spawnDue.Length; i++)
            {
                var pending = spawnDue[i];
                AsteroidSpawning.Spawn(
                    em,
                    prefabs.Asteroid,
                    pending.Position,
                    pending.Scale,
                    pending.GemValue,
                    pending.MaxHealth,
                    pending.Size,
                    pending.LayoutSlot);

                // Fallback: Instantiates-on-time when telegraph never fired (duration 0 / first tick).
                if (pending.RpcSent == 0)
                    QueueRespawnRpc(rpcEcb, pending);
            }

            rpcEcb.Playback(em);
            rpcEcb.Dispose();
            telegraphDue.Dispose();
            spawnDue.Dispose();
        }

        /// <summary>Records one <see cref="AsteroidRespawnRpc"/> send entity on <paramref name="ecb"/>.</summary>
        static void QueueRespawnRpc(EntityCommandBuffer ecb, in PendingAsteroidRespawnElement pending)
        {
            Entity rpcEntity = ecb.CreateEntity();
            ecb.AddComponent(rpcEntity, new AsteroidRespawnRpc
            {
                Position = pending.Position,
                Scale = pending.Scale,
                GemValue = pending.GemValue,
                MaxHealth = pending.MaxHealth,
                Size = pending.Size,
                LayoutSlot = pending.LayoutSlot,
            });
            ecb.AddComponent(rpcEntity, new SendRpcCommandRequest());
        }
    }

    /// <summary>
    /// Shared asteroid Instantiates helper for map bootstrap and timed respawn.
    /// Writes <see cref="AsteroidState"/> with full RemainingGems / Health / MaxGems / Size.
    /// Strips ghost identity so <c>DestroyEntity</c> fully deletes the rock (no GhostCleanup hull).
    /// </summary>
    public static class AsteroidSpawning
    {
        /// <summary>
        /// Creates the server-only respawn queue entity if missing.
        /// Safe to call from OnCreate of destruction or respawn systems.
        /// </summary>
        public static void EnsureRespawnQueue(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<AsteroidRespawnQueueTag>());
            if (!query.IsEmptyIgnoreFilter)
                return;

            // --- One singleton for the whole match ---
            Entity queue = em.CreateEntity();
            em.AddComponent<AsteroidRespawnQueueTag>(queue);
            em.AddBuffer<PendingAsteroidRespawnElement>(queue);
        }

        /// <summary>
        /// Instantiates one asteroid at <paramref name="position"/> with uniform scale,
        /// gem capacity, max Health, and designer Size (HP may differ from gems via AsteroidSettings ratios).
        /// Strips NetCode ghost identity — asteroids are seed-hydrated, not streamed.
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="asteroidPrefab">Ghost prefab from <see cref="GamePrefabs.Asteroid"/>.</param>
        /// <param name="position">World position (Y forced to 0).</param>
        /// <param name="uniformScale">LocalTransform scale (map gen uses cmax of non-uniform layout).</param>
        /// <param name="gemValue">Full mineable gem capacity (MaxGems / RemainingGems).</param>
        /// <param name="maxHealth">Full combat Health (may differ from gemValue).</param>
        /// <param name="size">Designer Size for bounce mass / respawn restore. ≤0 derives from maxHealth.</param>
        /// <param name="layoutSlot">Blueprint asteroid index. −1 leaves <see cref="AsteroidLayoutSlot"/> unset.</param>
        /// <returns>New asteroid entity, or Null if the prefab is missing.</returns>
        public static Entity Spawn(
            EntityManager em,
            Entity asteroidPrefab,
            float3 position,
            float uniformScale,
            float gemValue,
            float maxHealth,
            float size = 0f,
            int layoutSlot = -1)
        {
            if (asteroidPrefab == Entity.Null)
                return Entity.Null;

            // --- Pose ---
            // [TITAN-ORBIT] Keep asteroids on the play plane (Y = 0), same as original respawn manager.
            position.y = 0f;
            float scale = math.max(0.01f, uniformScale);
            float gems = math.max(GemEconomyConstants.MinGemSpawnValue, gemValue);
            float health = math.max(1f, maxHealth);

            // --- Designer Size (HP / gems / visual + respawn identity) ---
            // Prefer the explicit Size from map gen / pending respawn. Older callers that only
            // pass MaxHealth recover Size ≈ MaxHealth / HealthPerSize.
            float designerSize = size;
            if (designerSize <= 0f)
            {
                var settings = TitanOrbit.Data.AsteroidSettingsCache.ResolveOrDefault();
                settings.ClampValues();
                designerSize = health / math.max(0.01f, settings.HealthPerSize);
            }
            designerSize = math.max(0.01f, designerSize);

            Entity e = em.Instantiate(asteroidPrefab);
            MatchBodyStamp.Stamp(em, e);
            em.SetComponentData(e, LocalTransform.FromPositionRotationScale(position, quaternion.identity, scale));

            // --- Surface friction from AsteroidSettings (Inspector) ---
            // Prefab bake uses defaults; replace so live Friction edits apply to new rocks.
            // PhysX restitution is 0 — custom ShipCollisionImpulseLogic owns bounce.
            // Do not Dispose the prefab's shared blob — only swap this entity's reference.
            var frictionCollider = AsteroidColliderMaterialLogic.CreateFromSettingsCache();
            if (em.HasComponent<PhysicsCollider>(e))
                em.SetComponentData(e, new PhysicsCollider { Value = frictionCollider });
            else
                em.AddComponentData(e, new PhysicsCollider { Value = frictionCollider });

            // --- Mineable + combat state ---
            // MaxGems / MaxHealth are server-only so destroy→respawn restores both capacities.
            // Size is ghosted so clients predict the same collision mass.
            var asteroidState = new AsteroidState
            {
                RemainingGems = gems,
                Health = health,
                Size = designerSize,
                IsDestroyed = false,
                TerritoryTeam = TeamId.None,
                TerritoryTeamsMask = 0,
                MaxGems = gems,
                MaxHealth = health,
                LastInteractTeam = TeamId.None,
                LastInteractNetworkId = 0,
                MiningYieldRemainder = 0f,
            };
            // [TITAN-ORBIT] Respawn / map-gen used to leave mask 0 until the 1s territory
            // tick — a team-tinted rock killed immediately dumped only red leftovers.
            PlanetConnectionGraphCache.TryStampAsteroidTerritory(position, ref asteroidState);
            if (em.HasComponent<AsteroidState>(e))
                em.SetComponentData(e, asteroidState);
            else
                em.AddComponentData(e, asteroidState);

            if (!em.HasComponent<AsteroidTag>(e))
                em.AddComponent<AsteroidTag>(e);

            // Server-only DoT buffer — first burn hit must not wait on a deferred ECB AddBuffer.
            BulletBankHitEffects.EnsureBurnBuffer(em, e);
            // Per-ship health totals for destroy-gem first dibs. Not a ghost field.
            // Fixed component, not a buffer — combat must not grow a buffer mid-hit.
            AsteroidDamageCredit.Ensure(em, e);

            // --- Not a replicated ghost ---
            // [NETCODE] The prefab is a ghost asset (GhostCollection / bake), but asteroids are
            // not in DefaultRelevancyQuery. Leaving GhostInstance on the server instance made
            // DestroyEntity a delayed GhostCleanup zombie — Unity Physics kept the static hull,
            // the client hid the mesh from HitRpc, and the ship rammed empty space.
            // [TITAN-ORBIT] Same strip the client already runs in ClientLocalMapBodySpawn.
            ClientLocalMapBodySpawn.StripGhostNetworking(em, e);
            AsteroidLayoutSlot.Write(em, e, layoutSlot);

            return e;
        }

        /// <summary>
        /// Enqueues a respawn for a destroyed asteroid (original ScheduleRespawn).
        /// </summary>
        /// <param name="buffer">Pending respawn buffer on the queue singleton.</param>
        /// <param name="position">Destroy pose.</param>
        /// <param name="uniformScale">Scale to restore.</param>
        /// <param name="gemValue">MaxGems to restore (not RemainingGems, which is often 0).</param>
        /// <param name="maxHealth">MaxHealth to restore (not current Health, which is often 0).</param>
        /// <param name="size">Designer Size to restore (bounce mass identity).</param>
        /// <param name="nowElapsed">Current server ElapsedTime.</param>
        /// <param name="delaySeconds">Seconds until spawn (<see cref="AsteroidSettings.RespawnDelaySeconds"/>).</param>
        /// <param name="layoutSlot">Blueprint slot to restore. −1 if the dead rock had none.</param>
        public static void ScheduleRespawn(
            DynamicBuffer<PendingAsteroidRespawnElement> buffer,
            float3 position,
            float uniformScale,
            float gemValue,
            float maxHealth,
            float size,
            double nowElapsed,
            float delaySeconds,
            int layoutSlot = -1)
        {
            position.y = 0f;
            float restoreSize = size;
            if (restoreSize <= 0f)
            {
                var settings = TitanOrbit.Data.AsteroidSettingsCache.ResolveOrDefault();
                settings.ClampValues();
                restoreSize = math.max(1f, maxHealth) / math.max(0.01f, settings.HealthPerSize);
            }

            buffer.Add(new PendingAsteroidRespawnElement
            {
                Position = position,
                Scale = math.max(0.01f, uniformScale),
                GemValue = math.max(GemEconomyConstants.MinGemSpawnValue, gemValue),
                MaxHealth = math.max(1f, maxHealth),
                Size = math.max(0.01f, restoreSize),
                RespawnAtElapsedTime = nowElapsed + math.max(1.0, delaySeconds),
                LayoutSlot = layoutSlot,
            });
        }
    }
}

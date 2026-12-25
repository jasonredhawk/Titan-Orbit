using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Tag on client-only gem entities created from spawn / burst / catch-up RPCs.
    /// These are not NetCode ghosts.
    /// </summary>
    public struct ClientSeedHydratedGem : IComponentData { }

    /// <summary>
    /// Client-only suck-in after the server commits a tractor lock or a hull scoop.
    /// Start pose is fixed; the wing or hull-center target is read live. Cargo is already credited.
    /// </summary>
    public struct GemCapturePresentation : IComponentData
    {
        /// <summary>Gem position when the capture presentation started.</summary>
        public float3 StartPosition;

        /// <summary>Collector ship <c>GhostOwner.NetworkId</c>.</summary>
        public int ShipNetworkId;

        /// <summary>Wing index on that ship. Hull center when the ship has no wings.</summary>
        public byte WingIndex;

        /// <summary>
        /// 1 = close-range hull scoop: skip the tractor deploy hold and pull to ship center.
        /// 0 = tractor suck-in toward <see cref="WingIndex"/>.
        /// </summary>
        public byte ToHullCenter;

        /// <summary>Suck-in length in seconds (beam extend duration, or hull scoop length).</summary>
        public float Duration;

        /// <summary>Seconds elapsed since the capture started on this client.</summary>
        public float Elapsed;
    }

    /// <summary>
    /// Instantiates gem prefabs on the client without registering them as ghosts.
    /// Keys live crystals by <see cref="GemState.SpawnId"/> for consume / tractor / value RPCs.
    /// </summary>
    public static class ClientLocalGemSpawn
    {
        static readonly Dictionary<int, Entity> BySpawnId = new Dictionary<int, Entity>(128);
        static readonly HashSet<int> ConsumedSpawnIds = new HashSet<int>();
        static readonly Dictionary<int, GemTractorLockRpc> PendingLocks = new Dictionary<int, GemTractorLockRpc>(16);
        static readonly GemSpawnRecipe[] BurstScratch = new GemSpawnRecipe[GemExplosionMath.AbsoluteMaxGemCount];
        static readonly List<GemSpawnRecipe> DeferredSpawns = new List<GemSpawnRecipe>(16);
        static readonly List<GemCatchUpRpc> DeferredCatchUps = new List<GemCatchUpRpc>(8);
        static readonly List<DeferredBurst> DeferredBursts = new List<DeferredBurst>(4);

        struct DeferredBurst
        {
            public float3 Origin;
            public float RemainingValue;
            public uint Seed;
            public float SpawnServerTime;
            public GemVisualTint Tint;
            public int ExclusiveClaimNetworkId;
        }

        /// <summary>Removes a despawned gem from the SpawnId map.</summary>
        public static void Unregister(int spawnId)
        {
            if (spawnId != 0)
                BySpawnId.Remove(spawnId);
        }

        /// <summary>Clears the map (world teardown / disconnect).</summary>
        public static void Clear()
        {
            BySpawnId.Clear();
            ConsumedSpawnIds.Clear();
            PendingLocks.Clear();
            DeferredSpawns.Clear();
            DeferredCatchUps.Clear();
            DeferredBursts.Clear();
            GemClientSimStepper.Reset();
        }

        /// <summary>
        /// Holds spawn / burst / catch-up until ServerTick is valid. Integrating against
        /// World.Time parks crystals away from the server gem — shown, but never scooped.
        /// </summary>
        public static void DeferSpawn(in GemSpawnRecipe recipe) => DeferredSpawns.Add(recipe);

        /// <summary>Queues a burst until the network clock is ready.</summary>
        public static void DeferBurst(
            float3 origin,
            float remainingValue,
            uint seed,
            float spawnServerTime,
            GemVisualTint tint,
            int exclusiveClaimNetworkId = 0)
        {
            DeferredBursts.Add(new DeferredBurst
            {
                Origin = origin,
                RemainingValue = remainingValue,
                Seed = seed,
                SpawnServerTime = spawnServerTime,
                Tint = tint,
                ExclusiveClaimNetworkId = exclusiveClaimNetworkId,
            });
        }

        /// <summary>Queues a late-join snapshot until the network clock is ready.</summary>
        public static void DeferCatchUp(in GemCatchUpRpc rpc) => DeferredCatchUps.Add(rpc);

        /// <summary>Hydrates anything deferred once ServerTick exists.</summary>
        public static void FlushDeferred(EntityManager em, Entity gemPrefab, float nowServerTime)
        {
            if (gemPrefab == Entity.Null)
                return;

            for (int i = 0; i < DeferredCatchUps.Count; i++)
                SpawnFromCatchUp(em, gemPrefab, DeferredCatchUps[i]);
            DeferredCatchUps.Clear();

            for (int i = 0; i < DeferredBursts.Count; i++)
            {
                var b = DeferredBursts[i];
                float elapsed = GemClientSimStepper.CoastElapsedSeconds(em, nowServerTime, b.SpawnServerTime);
                SpawnBurst(
                    em, gemPrefab, b.Origin, b.RemainingValue, b.Seed, b.SpawnServerTime, b.Tint,
                    elapsed, b.ExclusiveClaimNetworkId);
            }

            DeferredBursts.Clear();

            for (int i = 0; i < DeferredSpawns.Count; i++)
            {
                var recipe = DeferredSpawns[i];
                float elapsed = GemClientSimStepper.CoastElapsedSeconds(
                    em, nowServerTime, recipe.SpawnServerTime);
                SpawnFromRecipe(em, gemPrefab, recipe, elapsed);
            }

            DeferredSpawns.Clear();
        }

        /// <summary>Looks up a live client gem by recipe id.</summary>
        public static bool TryGet(int spawnId, out Entity entity)
        {
            if (spawnId != 0 && BySpawnId.TryGetValue(spawnId, out entity) && entity != Entity.Null)
                return true;

            entity = Entity.Null;
            return false;
        }

        /// <summary>Hydrates one gem from a spawn recipe. No-op when SpawnId is already live.</summary>
        public static Entity SpawnFromRecipe(
            EntityManager em,
            Entity gemPrefab,
            in GemSpawnRecipe recipe,
            float integrateElapsedSeconds = 0f)
        {
            if (gemPrefab == Entity.Null || recipe.Value <= 0f)
                return Entity.Null;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            if (!GemSpawnMath.TryResolve(recipe, settings, out var resolved))
                return Entity.Null;

            if (ConsumedSpawnIds.Contains(resolved.SpawnId))
                return Entity.Null;
            if (TryGet(resolved.SpawnId, out Entity existing))
                return existing;

            float3 pos = resolved.Position;
            quaternion rot = quaternion.identity;
            float3 vel = resolved.Velocity;
            float3 ang = resolved.AngularVelocity;
            byte phase = GemMotionState.PhaseCoast;
            if (integrateElapsedSeconds > 0.0001f)
            {
                bool haveMap = ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH);
                GemMotionLogic.IntegrateElapsed(
                    ref pos,
                    ref rot,
                    ref vel,
                    ref ang,
                    ref phase,
                    integrateElapsedSeconds,
                    settings.LinearDamping,
                    settings.AngularDamping,
                    settings.StopSpeedThreshold,
                    mapW,
                    mapH,
                    haveMap);
            }

            return InstantiateResolved(em, gemPrefab, resolved, pos, rot, vel, ang, phase);
        }

        /// <summary>Expands a <see cref="GemBurstRpc"/> and hydrates each crystal.</summary>
        public static void SpawnBurst(
            EntityManager em,
            Entity gemPrefab,
            float3 origin,
            float remainingValue,
            uint seed,
            float spawnServerTime,
            GemVisualTint tint,
            float integrateElapsedSeconds = 0f,
            int exclusiveClaimNetworkId = 0)
        {
            origin.y = 0f;
            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            int count = GemBurstExpansion.FillRecipes(
                origin, remainingValue, seed, spawnServerTime, tint, settings, BurstScratch);
            for (int i = 0; i < count; i++)
            {
                var recipe = BurstScratch[i];
                recipe.ExclusiveClaimNetworkId = exclusiveClaimNetworkId;
                SpawnFromRecipe(em, gemPrefab, recipe, integrateElapsedSeconds);
            }
        }

        /// <summary>Hydrates from a late-join snapshot (pose is already current).</summary>
        public static Entity SpawnFromCatchUp(EntityManager em, Entity gemPrefab, in GemCatchUpRpc rpc)
        {
            if (gemPrefab == Entity.Null || rpc.SpawnId == 0 || rpc.Value <= 0f)
                return Entity.Null;
            if (ConsumedSpawnIds.Contains(rpc.SpawnId))
                return Entity.Null;
            if (TryGet(rpc.SpawnId, out Entity existing))
            {
                // Server snapshot is current — snap a live crystal that hydrated from a late
                // spawn/burst with the wrong IntegrateElapsed pose.
                ApplyCatchUpPose(em, existing, rpc);
                return existing;
            }

            var resolved = new GemSpawnResolved
            {
                SpawnId = rpc.SpawnId,
                Position = rpc.Position,
                Scale = rpc.Size > 0.01f ? rpc.Size : math.clamp(math.sqrt(rpc.Value) * 0.2f, 0.2f, 0.5f),
                Velocity = rpc.Velocity,
                AngularVelocity = rpc.AngularVelocity,
                Value = rpc.Value,
                Tint = (GemVisualTint)rpc.IsBonusGem,
                BurstIndex = rpc.BurstIndex,
                SpawnServerTime = rpc.SpawnServerTime,
                ExcludePickupNetworkId = rpc.ExcludePickupNetworkId,
                ExcludePickupUntilServerTime = rpc.ExcludePickupUntilServerTime,
                ExclusiveClaimNetworkId = rpc.ExclusiveClaimNetworkId,
            };

            byte phase = rpc.Phase;
            Entity e = InstantiateResolved(
                em,
                gemPrefab,
                resolved,
                rpc.Position,
                quaternion.identity,
                rpc.Velocity,
                rpc.AngularVelocity,
                phase);

            if (e != Entity.Null && em.HasComponent<GemMotionState>(e))
            {
                var motion = em.GetComponentData<GemMotionState>(e);
                motion.Phase = phase;
                motion.TractorShipId = rpc.TractorShipId;
                motion.TractorWingIndex = rpc.TractorWingIndex;
                motion.TractorLockTick = rpc.TractorLockTick;
                motion.TractorExtendDuration = rpc.TractorExtendDuration;
                em.SetComponentData(e, motion);
            }

            return e;
        }

        /// <summary>Writes a late-join snapshot onto an already-hydrated crystal.</summary>
        static void ApplyCatchUpPose(EntityManager em, Entity e, in GemCatchUpRpc rpc)
        {
            if (!em.Exists(e))
                return;

            float scale = rpc.Size > 0.01f ? rpc.Size : math.clamp(math.sqrt(rpc.Value) * 0.2f, 0.2f, 0.5f);
            if (em.HasComponent<LocalTransform>(e))
            {
                var lt = em.GetComponentData<LocalTransform>(e);
                em.SetComponentData(e, LocalTransform.FromPositionRotationScale(
                    rpc.Position, lt.Rotation, scale));
            }

            if (em.HasComponent<GemState>(e))
            {
                var gem = em.GetComponentData<GemState>(e);
                gem.Value = rpc.Value;
                gem.Size = scale;
                gem.SpawnServerTime = rpc.SpawnServerTime;
                gem.Tint = (GemVisualTint)rpc.IsBonusGem;
                gem.ExcludePickupNetworkId = rpc.ExcludePickupNetworkId;
                gem.ExcludePickupUntilServerTime = rpc.ExcludePickupUntilServerTime;
                gem.ExclusiveClaimNetworkId = rpc.ExclusiveClaimNetworkId;
                em.SetComponentData(e, gem);
            }

            if (em.HasComponent<GemKinematics>(e))
            {
                em.SetComponentData(e, new GemKinematics
                {
                    Velocity = rpc.Velocity,
                    AngularVelocity = rpc.AngularVelocity,
                });
            }

            if (em.HasComponent<GemMotionState>(e))
            {
                var motion = em.GetComponentData<GemMotionState>(e);
                motion.Phase = rpc.Phase;
                motion.BurstIndex = rpc.BurstIndex;
                motion.TractorShipId = rpc.TractorShipId;
                motion.TractorWingIndex = rpc.TractorWingIndex;
                motion.TractorLockTick = rpc.TractorLockTick;
                motion.TractorExtendDuration = rpc.TractorExtendDuration;
                em.SetComponentData(e, motion);
            }
        }

        /// <summary>Applies a leftover value after a partial scoop.</summary>
        public static void ApplyValueChanged(EntityManager em, int spawnId, float remainingValue)
        {
            if (!TryGet(spawnId, out Entity e) || !em.Exists(e))
                return;
            if (!em.HasComponent<GemState>(e) || !em.HasComponent<LocalTransform>(e))
                return;

            if (remainingValue <= 0.001f)
            {
                DestroyLocal(em, e, spawnId);
                return;
            }

            float scale = math.clamp(math.sqrt(remainingValue) * 0.2f, 0.2f, 0.5f);
            var gem = em.GetComponentData<GemState>(e);
            gem.Value = remainingValue;
            gem.Size = scale;
            em.SetComponentData(e, gem);

            var lt = em.GetComponentData<LocalTransform>(e);
            em.SetComponentData(e, LocalTransform.FromPositionRotationScale(lt.Position, lt.Rotation, scale));
        }

        /// <summary>Hull-scoop suck-in length. Short so cargo still feels instant.</summary>
        public const float HullScoopSuckSeconds = 0.22f;

        /// <summary>
        /// Hides and destroys a scooped or expired local gem.
        /// A committed tractor or hull-scoop suck-in keeps the entity until <see cref="FinishCapture"/>.
        /// The spawn id is still recorded so catch-up cannot resurrect the crystal.
        /// </summary>
        public static void Consume(EntityManager em, int spawnId)
        {
            if (spawnId == 0)
                return;
            NoteConsumed(spawnId);
            if (!TryGet(spawnId, out Entity e))
                return;
            if (em.Exists(e) && em.HasComponent<GemCapturePresentation>(e))
                return;
            DestroyLocal(em, e, spawnId);
        }

        /// <summary>
        /// Starts a short pull toward the collector's hull center after a close-range scoop.
        /// Tractor suck-ins already own <see cref="GemCapturePresentation"/> and are left alone.
        /// Thin clients skip it and let <see cref="Consume"/> destroy the crystal immediately.
        /// </summary>
        public static void TryBeginHullScoopPresentation(
            EntityManager em,
            int spawnId,
            int collectorNetworkId)
        {
            if (spawnId == 0 || collectorNetworkId == 0)
                return;
            if (em.WorldUnmanaged.IsThinClient())
                return;
            if (!TryGet(spawnId, out Entity gem) || !em.Exists(gem))
                return;
            if (em.HasComponent<GemCapturePresentation>(gem))
                return;

            float3 start = float3.zero;
            if (em.HasComponent<LocalTransform>(gem))
                start = em.GetComponentData<LocalTransform>(gem).Position;

            em.AddComponentData(gem, new GemCapturePresentation
            {
                StartPosition = start,
                ShipNetworkId = collectorNetworkId,
                WingIndex = 0,
                ToHullCenter = 1,
                Duration = HullScoopSuckSeconds,
                Elapsed = 0f,
            });

            if (em.HasComponent<GemKinematics>(gem))
            {
                var kin = em.GetComponentData<GemKinematics>(gem);
                kin.Velocity = float3.zero;
                em.SetComponentData(gem, kin);
            }
        }

        /// <summary>Destroys a gem after its committed suck-in finishes or the collector leaves view.</summary>
        public static void FinishCapture(EntityManager em, int spawnId)
        {
            if (spawnId == 0)
                return;
            NoteConsumed(spawnId);
            if (!TryGet(spawnId, out Entity e))
                return;
            DestroyLocal(em, e, spawnId);
        }

        static void NoteConsumed(int spawnId)
        {
            ConsumedSpawnIds.Add(spawnId);
            PendingLocks.Remove(spawnId);
        }

        static readonly List<int> CullScratch = new List<int>(32);

        /// <summary>
        /// Drops local crystals outside the padded camera rectangle without marking them consumed.
        /// The server catch-up respawns them if they are still alive when the camera returns.
        /// </summary>
        public static void CullOutsideView(
            EntityManager em,
            float3 center,
            float halfW,
            float halfH,
            float mapW,
            float mapH)
        {
            if (!ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                return;

            CullScratch.Clear();
            foreach (var kv in BySpawnId)
            {
                Entity e = kv.Value;
                if (!em.Exists(e) || !em.HasComponent<LocalTransform>(e))
                {
                    CullScratch.Add(kv.Key);
                    continue;
                }

                // Keep a capturing crystal until the suck-in finishes, even if it crosses
                // the padded view edge while sliding into the hull.
                if (em.HasComponent<GemCapturePresentation>(e))
                    continue;

                float3 pos = em.GetComponentData<LocalTransform>(e).Position;
                if (ViewInterestMath.PointInView(center.x, center.z, halfW, halfH, pos, mapW, mapH, 0f))
                    continue;
                CullScratch.Add(kv.Key);
            }

            for (int i = 0; i < CullScratch.Count; i++)
            {
                int spawnId = CullScratch[i];
                if (!TryGet(spawnId, out Entity e))
                {
                    BySpawnId.Remove(spawnId);
                    continue;
                }

                DestroyLocal(em, e, spawnId);
            }
        }

        /// <summary>Applies a tractor lock / unlock to a live local gem.</summary>
        public static void ApplyTractorLock(EntityManager em, in GemTractorLockRpc rpc)
        {
            if (rpc.SpawnId == 0)
                return;

            // Lock can beat spawn on the wire — keep it until the crystal hydrates.
            if (!TryGet(rpc.SpawnId, out Entity e) || !em.Exists(e))
            {
                if (rpc.TractorShipId == 0)
                    PendingLocks.Remove(rpc.SpawnId);
                else
                    PendingLocks[rpc.SpawnId] = rpc;
                return;
            }

            PendingLocks.Remove(rpc.SpawnId);
            if (!em.HasComponent<GemMotionState>(e))
                return;

            var motion = em.GetComponentData<GemMotionState>(e);
            motion.TractorShipId = rpc.TractorShipId;
            motion.TractorWingIndex = rpc.TractorWingIndex;
            motion.TractorLockTick = rpc.TractorLockTick;
            motion.TractorExtendDuration = rpc.TractorExtendDuration;
            if (rpc.TractorShipId == 0)
            {
                motion.Phase = GemMotionState.PhaseCoast;
            }
            else
            {
                motion.Phase = rpc.Phase;
            }

            em.SetComponentData(e, motion);
            if (rpc.Phase == GemMotionState.PhaseCommitted && rpc.TractorShipId != 0)
                TryBeginCapturePresentation(em, e, rpc);
        }

        /// <summary>
        /// Starts the local suck-in for a committed lock. Thin clients skip it and let
        /// <see cref="Consume"/> destroy the crystal immediately.
        /// </summary>
        public static void TryBeginCapturePresentation(EntityManager em, Entity gem, in GemTractorLockRpc rpc)
        {
            if (rpc.Phase != GemMotionState.PhaseCommitted || rpc.TractorShipId == 0)
                return;
            if (!em.Exists(gem) || em.WorldUnmanaged.IsThinClient())
                return;
            if (em.HasComponent<GemCapturePresentation>(gem))
                return;

            float3 start = float3.zero;
            if (em.HasComponent<LocalTransform>(gem))
                start = em.GetComponentData<LocalTransform>(gem).Position;

            float duration = rpc.TractorExtendDuration;
            if (duration < 0.0001f)
                duration = GemTractorBeamMath.MinExtendDuration;

            em.AddComponentData(gem, new GemCapturePresentation
            {
                StartPosition = start,
                ShipNetworkId = rpc.TractorShipId,
                WingIndex = rpc.TractorWingIndex,
                ToHullCenter = 0,
                Duration = duration,
                Elapsed = 0f,
            });

            if (em.HasComponent<GemKinematics>(gem))
            {
                var kin = em.GetComponentData<GemKinematics>(gem);
                kin.Velocity = float3.zero;
                em.SetComponentData(gem, kin);
            }
        }

        static Entity InstantiateResolved(
            EntityManager em,
            Entity gemPrefab,
            in GemSpawnResolved resolved,
            float3 position,
            quaternion rotation,
            float3 velocity,
            float3 angularVelocity,
            byte phase)
        {
            Entity e = em.Instantiate(gemPrefab);
            MatchBodyStamp.Stamp(em, e);
            ClientLocalMapBodySpawn.StripGhostNetworking(em, e);

            if (!em.HasComponent<ClientSeedHydratedGem>(e))
                em.AddComponent<ClientSeedHydratedGem>(e);

            em.SetComponentData(e, LocalTransform.FromPositionRotationScale(position, rotation, resolved.Scale));
            em.SetComponentData(e, new GemState
            {
                SpawnId = resolved.SpawnId,
                Value = resolved.Value,
                Size = resolved.Scale,
                DepositTeam = TeamId.None,
                SpawnServerTime = resolved.SpawnServerTime,
                Tint = resolved.Tint,
                ExcludePickupNetworkId = resolved.ExcludePickupNetworkId,
                ExcludePickupUntilServerTime = resolved.ExcludePickupUntilServerTime,
                ExclusiveClaimNetworkId = resolved.ExclusiveClaimNetworkId,
                IsConsumed = false,
            });
            em.SetComponentData(e, new GemKinematics
            {
                Velocity = velocity,
                AngularVelocity = angularVelocity,
            });
            em.SetComponentData(e, new GemMotionState
            {
                Phase = phase,
                BurstIndex = resolved.BurstIndex,
                TractorShipId = 0,
                TractorWingIndex = 0,
                TractorLockTick = 0,
                TractorExtendDuration = 0f,
            });

            BySpawnId[resolved.SpawnId] = e;
            GemClientEntityRegistry.NotifyInstantiated(e);
            ClientLocalMapBodySpawn.QueueHybridVisual(em, e);
            if (PendingLocks.TryGetValue(resolved.SpawnId, out var pendingLock))
            {
                PendingLocks.Remove(resolved.SpawnId);
                ApplyTractorLock(em, pendingLock);
            }

            return e;
        }

        static void DestroyLocal(EntityManager em, Entity e, int spawnId)
        {
            Unregister(spawnId);
            GemClientEntityRegistry.NotifyDestroyed(e);
            if (em.Exists(e))
            {
                if (em.HasComponent<GemState>(e))
                {
                    var gem = em.GetComponentData<GemState>(e);
                    gem.IsConsumed = true;
                    em.SetComponentData(e, gem);
                }

                em.DestroyEntity(e);
            }
        }
    }

    /// <summary>
    /// Client gem coast / tractor must step on whole ServerTicks at 1/Hz — the same dt the
    /// server uses. ClientSimulation often runs every render frame with a partial-tick dt,
    /// and that parks crystals off the scoopable server pose.
    /// </summary>
    public static class GemClientSimStepper
    {
        const int MaxCatchUpTicks = 8;
        static uint s_committedTick;

        /// <summary>Drops the latch (disconnect / world teardown).</summary>
        public static void Reset() => s_committedTick = 0;

        /// <summary>
        /// Seconds <see cref="GemClientMotionSystem"/> will still apply this frame.
        /// Hydrate must stop short of this or the new crystal is coasted twice and rests
        /// off the server gem (visible, not scoopable once the burst damps out).
        /// </summary>
        public static float PendingIntegrationSeconds(EntityManager em)
        {
            if (!PlanetGemMoonOrbitClock.TryGetServerTick(em, out uint tick, out int hz))
                return 0f;
            if (s_committedTick == 0 || tick <= s_committedTick)
                return 0f;

            float dt = hz > 0 ? 1f / hz : GemMotionLogic.CatchUpStepSeconds;
            int steps = (int)math.min(tick - s_committedTick, MaxCatchUpTicks);
            return steps * dt;
        }

        /// <summary>
        /// Elapsed coast time for a gem that spawned at <paramref name="spawnServerTime"/>,
        /// stopping before the pending motion steps so this frame does not double-integrate.
        /// </summary>
        public static float CoastElapsedSeconds(EntityManager em, float nowServerTime, float spawnServerTime)
        {
            float elapsed = nowServerTime - spawnServerTime - PendingIntegrationSeconds(em);
            return math.max(0f, elapsed);
        }

        /// <summary>
        /// How many whole sim ticks to integrate this frame. False on the first sample
        /// and when the tick has not moved.
        /// </summary>
        public static bool TryGetSteps(EntityManager em, out int steps, out float dt)
        {
            steps = 0;
            dt = GemMotionLogic.CatchUpStepSeconds;
            if (!PlanetGemMoonOrbitClock.TryGetServerTick(em, out uint tick, out int hz))
                return false;

            dt = hz > 0 ? 1f / hz : GemMotionLogic.CatchUpStepSeconds;
            if (s_committedTick == 0)
            {
                s_committedTick = tick;
                return false;
            }

            if (tick <= s_committedTick)
                return false;

            steps = (int)math.min(tick - s_committedTick, MaxCatchUpTicks);
            return steps > 0;
        }

        /// <summary>Marks <paramref name="em"/>'s current ServerTick as already integrated.</summary>
        public static void Commit(EntityManager em)
        {
            if (PlanetGemMoonOrbitClock.TryGetServerTick(em, out uint tick, out _))
                s_committedTick = tick;
        }
    }
}

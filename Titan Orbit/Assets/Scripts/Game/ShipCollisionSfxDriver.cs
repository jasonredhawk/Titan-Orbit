using System.Collections.Generic;
using TitanOrbit.Audio;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client hull-collision and grind one-shots from classified Unity Physics contacts.
    /// <para>
    /// Ram / wall hits play on contact enter. Asteroid grind plays on the same 4 Hz
    /// metronome as server <c>ShipRammingCollisionDamageSystem</c> while the local hull
    /// is in contact with Thrust held (nose alignment is not required).
    /// Pitch uses the bullet fire-power piano compressed through
    /// <see cref="ShipComponentRammingSuggestions.CollisionSfxPianoAmount"/> so L6 slams
    /// stay audible instead of dropping to a sub-bass rumble.
    /// </para>
    /// Hits on another ship come from <see cref="ShipShipBumpCue"/> instead, on the tick the hulls
    /// really bounce. The physics pair is a sphere around the hull: it touched early on flank
    /// hits, and stayed touching between two quick hits so the second one was silent.
    /// Local predicted contacts own the local hull. Nearby remotes arrive via Sequence-0
    /// <see cref="NotifyRemoteRamPulse"/>. Presentation only — no RPC or ghost fields.
    /// </summary>
    [DefaultExecutionOrder(67010)]
    public sealed class ShipCollisionSfxDriver : MonoBehaviour
    {
        /// <summary>
        /// Same floor as <c>ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed</c> —
        /// soft scrapes stay quiet. Grind does not use this gate.
        /// </summary>
        const float ImpactMinClosingSpeed = 0.35f;

        /// <summary>Absorb a one-tick PhysX flicker so wrap / solve gaps do not double-fire.</summary>
        const float ReplayCooldownSeconds = 0.22f;

        /// <summary>How far a remote Sequence-0 pulse can be and still play (toroidal XZ).</summary>
        const float HearRange = 48f;

        /// <summary>Treat a HitRpc as local when the flash is this close (world XZ).</summary>
        const float LocalMergeRadius = 18f;

        /// <summary>Grind vs ram at the same HP. Below 1 ducks the scrape under a slam.</summary>
        const float GrindVolumeScale = 0.82f;

        struct ContactKey : System.IEquatable<ContactKey>
        {
            public int AIndex;
            public int AVersion;
            public int BIndex;
            public int BVersion;
            public byte Kind;

            public static ContactKey From(in ShipPhysicsContactElement pair)
            {
                int i0 = pair.Ship.Index;
                int v0 = pair.Ship.Version;
                int i1 = pair.Other.Index;
                int v1 = pair.Other.Version;
                if (pair.Kind == ShipPhysicsContactKind.Ship &&
                    (i1 < i0 || (i1 == i0 && v1 < v0)))
                {
                    int ti = i0;
                    int tv = v0;
                    i0 = i1;
                    v0 = v1;
                    i1 = ti;
                    v1 = tv;
                }

                return new ContactKey
                {
                    AIndex = i0,
                    AVersion = v0,
                    BIndex = i1,
                    BVersion = v1,
                    Kind = pair.Kind,
                };
            }

            public bool Equals(ContactKey other) =>
                AIndex == other.AIndex && AVersion == other.AVersion &&
                BIndex == other.BIndex && BVersion == other.BVersion &&
                Kind == other.Kind;

            public override bool Equals(object obj) => obj is ContactKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = AIndex;
                    h = (h * 397) ^ AVersion;
                    h = (h * 397) ^ BIndex;
                    h = (h * 397) ^ BVersion;
                    h = (h * 397) ^ Kind;
                    return h;
                }
            }
        }

        static ShipCollisionSfxDriver s_instance;

        HashSet<ContactKey> _liveLast = new HashSet<ContactKey>(16);
        HashSet<ContactKey> _liveNow = new HashSet<ContactKey>(16);
        readonly Dictionary<ContactKey, float> _nextSfx = new Dictionary<ContactKey, float>(16);
        readonly List<ContactKey> _staleScratch = new List<ContactKey>(8);
        readonly Dictionary<int, float> _remoteNextSfx = new Dictionary<int, float>(8);
        readonly List<int> _staleRemoteScratch = new List<int>(8);

        EntityQuery _queueQuery;
        World _cachedQueryWorld;
        bool _queriesCreated;
        int _lastTickFrame = -1;
        float _nextLocalGrindAt;
        bool _playedLocalAsteroidSfx;
        float _localGrindHeardUntil;

        /// <summary>Last <see cref="ShipShipBumpCue.Serial"/> that was played or skipped.</summary>
        int _bumpSerial;

        /// <summary>Last rock the hull was overlapping. Re-checked by distance every pulse.</summary>
        Entity _grindAsteroid;

        /// <summary>
        /// Sequence-0 ram / grind pulse from <see cref="BulletVfxDriver"/>. Skips the local
        /// hull (predicted contacts already played) and kill booms (explosion SFX owns those).
        /// </summary>
        /// <param name="displayPos">Observer display-space contact (Y flattened).</param>
        /// <param name="damage">Impact or grind-pulse HP — same piano key as bullets.</param>
        /// <param name="isKill">True when the rock died this pulse.</param>
        /// <param name="ownerNetworkId">
        /// Ramming ship. The local hull owns its own grind one-shots from predicted
        /// contacts — replaying this ship's HitRpc after it has flown clear is the
        /// loop that never stops.
        /// </param>
        public static void NotifyRemoteRamPulse(
            float3 displayPos, float damage, bool isKill, int ownerNetworkId = 0)
        {
            if (s_instance == null)
                return;
            s_instance.ApplyRemotePulse(displayPos, damage, isKill, ownerNetworkId);
        }

        /// <summary>[UNITY] Attach next to other client VFX drivers so Play Mode has SFX without scene wiring.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
#if UNITY_SERVER && !UNITY_EDITOR
            return;
#else
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (s_instance != null)
                return;

            var go = new GameObject(nameof(ShipCollisionSfxDriver));
            DontDestroyOnLoad(go);
            s_instance = go.AddComponent<ShipCollisionSfxDriver>();
#endif
        }

        void Awake()
        {
            if (s_instance != null && s_instance != this)
            {
                Destroy(gameObject);
                return;
            }

            s_instance = this;
        }

        void OnDestroy()
        {
            DisposeQueries();
            if (s_instance == this)
                s_instance = null;
        }

        void LateUpdate()
        {
            if (_lastTickFrame == Time.frameCount)
                return;
            _lastTickFrame = Time.frameCount;

            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                ResetLive();
                return;
            }

            TickContacts();
        }

        /// <summary>
        /// Walks this frame's classified contact buffer. Local hull only — remotes use
        /// <see cref="NotifyRemoteRamPulse"/>.
        /// </summary>
        void TickContacts()
        {
            var world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
            {
                ResetLive();
                return;
            }

            EnsureQuery(world);
            if (!_queriesCreated)
            {
                ResetLive();
                return;
            }

            var em = world.EntityManager;
            float now = Time.unscaledTime;
            float pulse = ShipComponentRammingSuggestions.GrindPulseIntervalSeconds;
            var audio = AudioManager.Instance;
            _playedLocalAsteroidSfx = false;

            if (!EcsGameBridge.TryGetLocalShipEntityOnWorld(world, out Entity localShip) ||
                localShip == Entity.Null)
            {
                _grindAsteroid = Entity.Null;
                EndFrame();
                return;
            }

            TickShipBump(em, localShip, audio);

            DynamicBuffer<ShipPhysicsContactElement> pairs = default;
            bool hasPairs = !_queueQuery.IsEmptyIgnoreFilter;
            if (hasPairs)
            {
                Entity queueEntity = _queueQuery.GetSingletonEntity();
                hasPairs = em.HasBuffer<ShipPhysicsContactElement>(queueEntity);
                if (hasPairs)
                    pairs = em.GetBuffer<ShipPhysicsContactElement>(queueEntity);
            }

            if (hasPairs)
            {
                for (int i = 0; i < pairs.Length; i++)
                {
                    ShipPhysicsContactElement pair = pairs[i];
                    if (pair.Kind != ShipPhysicsContactKind.Asteroid &&
                        pair.Kind != ShipPhysicsContactKind.Planet &&
                        pair.Kind != ShipPhysicsContactKind.Moon &&
                        pair.Kind != ShipPhysicsContactKind.Shield)
                        continue;
                    if (pair.Ship != localShip && pair.Other != localShip)
                        continue;

                    bool isAsteroid = pair.Kind == ShipPhysicsContactKind.Asteroid;
                    if (isAsteroid)
                    {
                        Entity rock = pair.Ship == localShip ? pair.Other : pair.Ship;
                        // Physics can keep a stale pair after the hull has left.
                        // Only a real overlap may scrape.
                        if (!AsteroidGrindOverlap.IsAudibleContact(em, localShip, rock))
                            continue;
                        _grindAsteroid = rock;
                    }

                    ContactKey key = ContactKey.From(in pair);
                    if (!_liveNow.Add(key))
                        continue;

                    bool isNew = !_liveLast.Contains(key);
                    bool played = false;

                    if (isNew &&
                        pair.ClosingSpeed >= ImpactMinClosingSpeed &&
                        CanPlay(key, now) &&
                        TryResolveEventDamage(
                            em, pair.Ship, pair.ClosingSpeed, grindPulse: false,
                            out float impactDamage))
                    {
                        if (audio != null)
                            PlayForKind(audio, pair.Kind, impactDamage, grind: false);
                        ScheduleNext(key, now, isAsteroid ? pulse : ReplayCooldownSeconds);
                        if (isAsteroid)
                        {
                            _playedLocalAsteroidSfx = true;
                            _nextLocalGrindAt = now + pulse;
                            _localGrindHeardUntil = now + pulse;
                        }

                        played = true;
                    }

                    if (!played &&
                        isAsteroid &&
                        CanPlay(key, now) &&
                        TryIsLocalGrind(em, pair.Ship, in pair) &&
                        TryResolveEventDamage(
                            em, pair.Ship, pair.ClosingSpeed, grindPulse: true,
                            out float grindDamage))
                    {
                        if (audio != null)
                            PlayForKind(audio, pair.Kind, grindDamage, grind: true);
                        ScheduleNext(key, now, pulse);
                        _playedLocalAsteroidSfx = true;
                        _nextLocalGrindAt = now + pulse;
                        _localGrindHeardUntil = now + pulse;
                    }
                }
            }

            TickLocalGrindFallback(em, localShip, now, pulse, audio);
            EndFrame();
            PruneSchedule(now);
        }

        /// <summary>
        /// Crash sound for the local ship's newest bounce off another ship. Loudness follows how
        /// fast the hulls were closing: by now the ship's own speed is what the bounce left it with.
        /// </summary>
        void TickShipBump(EntityManager em, Entity localShip, AudioManager audio)
        {
            if (_bumpSerial == ShipShipBumpCue.Serial)
                return;
            _bumpSerial = ShipShipBumpCue.Serial;
            float closing = ShipShipBumpCue.ClosingSpeed;
            if (audio == null || closing < ImpactMinClosingSpeed)
                return;
            if (!TryResolveRamPower(em, localShip, out float ramRating, out float baseCruise))
                return;
            PlayForKind(
                audio, ShipPhysicsContactKind.Ship,
                ShipComponentRammingSuggestions.ComputeImpactDamage(ramRating, closing, baseCruise),
                grind: false);
        }

        /// <summary>
        /// One-tick gap while the hull is still on the same rock. InContact is not
        /// used — that flag stays set after fly-away and was keeping the scrape
        /// (and the spark) on during normal flight.
        /// </summary>
        void TickLocalGrindFallback(
            EntityManager em,
            Entity localShip,
            float now,
            float pulse,
            AudioManager audio)
        {
            if (_playedLocalAsteroidSfx || now < _nextLocalGrindAt)
                return;
            if (_grindAsteroid == Entity.Null ||
                !AsteroidGrindOverlap.IsAudibleContact(em, localShip, _grindAsteroid))
            {
                _grindAsteroid = Entity.Null;
                return;
            }
            bool thrust = em.HasComponent<ShipInput>(localShip) &&
                          em.GetComponentData<ShipInput>(localShip).Thrust;
            if (!ShipComponentRammingSuggestions.ShouldGrindAsteroid(thrust))
                return;
            if (audio == null)
                return;
            if (!TryResolveEventDamage(em, localShip, 0f, grindPulse: true, out float grindDamage))
                return;

            PlayForKind(audio, ShipPhysicsContactKind.Asteroid, grindDamage, grind: true);
            _nextLocalGrindAt = now + pulse;
            _localGrindHeardUntil = now + pulse;
        }

        void ApplyRemotePulse(float3 displayPos, float damage, bool isKill, int ownerNetworkId)
        {
            if (isKill || damage <= 0.0001f)
                return;
            if (AudioManager.Instance == null)
                return;
            int localNet = EcsGameBridge.GetLocalNetworkId();
            bool ownShip = ownerNetworkId > 0 && localNet > 0 && ownerNetworkId == localNet;
            // Our scrape comes from hull overlap. Own HitRpcs were still firing in
            // free flight and retriggering the loop whenever the ship was moving.
            if (ownShip)
                return;
            if (IsNearLocalShip(displayPos))
                return;

            displayPos.y = 0f;
            if (!IsWithinHearRange(displayPos))
                return;

            int key = NeighborhoodKey(displayPos);
            float now = Time.unscaledTime;
            if (_remoteNextSfx.TryGetValue(key, out float nextAt) && now < nextAt)
                return;

            float pulse = ShipComponentRammingSuggestions.GrindPulseIntervalSeconds;
            PlayForKind(AudioManager.Instance, ShipPhysicsContactKind.Asteroid, damage, grind: false);
            _remoteNextSfx[key] = now + pulse;
        }

        static bool IsNearLocalShip(float3 displayPos)
        {
            if (!ShipDisplayPose.HasLocalPose)
                return false;
            Vector3 p = ShipDisplayPose.LocalPosition;
            float dx = p.x - displayPos.x;
            float dz = p.z - displayPos.z;
            return dx * dx + dz * dz <= LocalMergeRadius * LocalMergeRadius;
        }

        static bool IsWithinHearRange(float3 displayPos)
        {
            float3 listener = displayPos;
            bool hasListener = false;
            if (ShipDisplayPose.HasLocalPose)
            {
                Vector3 p = ShipDisplayPose.LocalPosition;
                listener = new float3(p.x, 0f, p.z);
                hasListener = true;
            }
            else if (EcsGameBridge.TryGetLocalShipPresentationPosition(out Vector3 ecsPos))
            {
                listener = new float3(ecsPos.x, 0f, ecsPos.z);
                hasListener = true;
            }

            if (!hasListener)
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;
            return ToroidalMapEcs.ToroidalDistance(listener, displayPos, mapW, mapH) <= HearRange;
        }

        static int NeighborhoodKey(float3 displayPos)
        {
            int x = (int)math.floor(displayPos.x / 8f);
            int z = (int)math.floor(displayPos.z / 8f);
            return (x * 73856093) ^ (z * 19349663);
        }

        bool CanPlay(in ContactKey key, float now) =>
            !_nextSfx.TryGetValue(key, out float nextAt) || now >= nextAt;

        void ScheduleNext(in ContactKey key, float now, float cooldown) =>
            _nextSfx[key] = now + math.max(0.05f, cooldown);

        /// <summary>
        /// Same asteroid grind gate as the server: in contact with Thrust held.
        /// Titans grind asteroids with the same ram chip as other ships.
        /// </summary>
        static bool TryIsLocalGrind(
            EntityManager em,
            Entity ship,
            in ShipPhysicsContactElement pair)
        {
            if (!em.Exists(ship))
                return false;

            bool thrust = em.HasComponent<ShipInput>(ship) &&
                          em.GetComponentData<ShipInput>(ship).Thrust;
            return ShipComponentRammingSuggestions.ShouldGrindAsteroid(thrust);
        }

        /// <summary>
        /// Impact burst or one grind pulse — same products as
        /// <c>ShipRammingCollisionDamageSystem</c>.
        /// </summary>
        static bool TryResolveEventDamage(
            EntityManager em,
            Entity ship,
            float closingSpeed,
            bool grindPulse,
            out float damage)
        {
            damage = 0f;
            if (!TryResolveRamPower(em, ship, out float ramRating, out float baseCruise))
                return false;

            if (grindPulse)
            {
                damage = ShipComponentRammingSuggestions.ComputeGrindDamagePerPulse(
                    ramRating, ShipComponentRammingSuggestions.GrindPulseIntervalSeconds);
            }
            else
            {
                // Piano key uses the same current speed as the server hit (pre-solve flight).
                float speed = closingSpeed;
                if (em.HasComponent<ShipPreCollisionVelocity>(ship))
                {
                    float3 pre = em.GetComponentData<ShipPreCollisionVelocity>(ship).Linear;
                    float planar = math.length(new float2(pre.x, pre.z));
                    if (planar > 0.01f)
                        speed = planar;
                }

                damage = ShipComponentRammingSuggestions.ComputeImpactDamage(
                    ramRating, speed, baseCruise);
            }

            return damage > 0.0001f;
        }

        /// <summary>
        /// Family rammingPower × bank mul × Global, plus the stock cruise the ram divides by.
        /// Stock cruise is max speed before Move Speed purchases, after the same mass tax
        /// and territory as the server hit.
        /// </summary>
        static bool TryResolveRamPower(
            EntityManager em,
            Entity ship,
            out float ramRating,
            out float baseCruise)
        {
            ramRating = 0f;
            baseCruise = 0.01f;
            if (!em.Exists(ship) ||
                !em.HasComponent<ShipState>(ship) ||
                !em.HasComponent<ShipMotorConfig>(ship))
                return false;

            var shipState = em.GetComponentData<ShipState>(ship);
            var motor = em.GetComponentData<ShipMotorConfig>(ship);

            float familyRam = motor.RammingPower > 0.001f
                ? motor.RammingPower
                : ShipFamilyDefaultFallbackStats.CreateBaseline().rammingPower;
            int ramBankIndex = 0;
            if (em.HasComponent<ShipLoadoutState>(ship))
            {
                ramBankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    em.GetComponentData<ShipLoadoutState>(ship));
            }

            familyRam *= BulletBankCombatLogic.GetRammingPowerMultiplier(ramBankIndex);
            ramRating = ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(familyRam);

            // Same divisor the server uses so the piano key tracks the HP number.
            float componentSize = motor.HullMassReference > 0f
                ? motor.HullMassReference
                : ShipMassLogic.MinMass;
            float untaxedBase = motor.BaseMaxSpeed > 0.01f ? motor.BaseMaxSpeed : motor.MaxSpeed;
            ShipMobilityResolution.TaxedMotorStats taxed = ShipMobilityResolution.ResolveLiveMotorStats(
                untaxedBase,
                motor.EngineThrust,
                motor.RotationSpeed,
                shipState.CurrentGems,
                shipState.CurrentPeople,
                componentSize,
                skipMassTax: motor.SkipMassTax != 0);
            baseCruise = taxed.MaxSpeed;
            if (em.HasComponent<ShipTerritoryBoostLatch>(ship))
            {
                float territory = em.GetComponentData<ShipTerritoryBoostLatch>(ship).LatchedMult;
                if (territory > 1f)
                    baseCruise *= territory;
            }

            baseCruise = math.max(0.01f, baseCruise);
            return ramRating > 0.0001f;
        }

        static void PlayForKind(AudioManager audio, byte kind, float damage, bool grind)
        {
            float pitch = audio.ResolveFirePowerPitch(
                ShipComponentRammingSuggestions.CollisionSfxPianoAmount(damage));
            float volume = VolumeForDamage(damage, grind);

            if (kind == ShipPhysicsContactKind.Ship)
            {
                audio.PlayShipCollisionSound(pitch, volume);
                return;
            }

            if (kind == ShipPhysicsContactKind.Asteroid)
            {
                audio.PlayAsteroidCollisionSound(pitch, volume);
                return;
            }

            audio.PlayWorldCollisionSound(pitch, volume);
        }

        /// <summary>Soft chips quieter than slams; grind sits under ram at the same HP.</summary>
        static float VolumeForDamage(float damage, bool grind)
        {
            float t = math.saturate((damage - 0.35f) / 12f);
            float volume = math.lerp(0.62f, 0.92f, t);
            if (grind)
                volume *= GrindVolumeScale;
            return volume;
        }

        void EndFrame()
        {
            var tmp = _liveLast;
            _liveLast = _liveNow;
            _liveNow = tmp;
            _liveNow.Clear();
        }

        void ResetLive()
        {
            _liveLast.Clear();
            _liveNow.Clear();
            _grindAsteroid = Entity.Null;
            _bumpSerial = ShipShipBumpCue.Serial;
        }

        void PruneSchedule(float now)
        {
            if (_nextSfx.Count >= 32)
            {
                _staleScratch.Clear();
                foreach (var kv in _nextSfx)
                {
                    if (now - kv.Value > 2f)
                        _staleScratch.Add(kv.Key);
                }

                for (int i = 0; i < _staleScratch.Count; i++)
                    _nextSfx.Remove(_staleScratch[i]);
            }

            if (_remoteNextSfx.Count < 24)
                return;

            _staleRemoteScratch.Clear();
            foreach (var kv in _remoteNextSfx)
            {
                if (now - kv.Value > 2f)
                    _staleRemoteScratch.Add(kv.Key);
            }

            for (int i = 0; i < _staleRemoteScratch.Count; i++)
                _remoteNextSfx.Remove(_staleRemoteScratch[i]);
        }

        void EnsureQuery(World world)
        {
            if (_queriesCreated && _cachedQueryWorld == world)
                return;

            DisposeQueries();
            _queueQuery = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<ShipPhysicsContactQueueTag>());
            _cachedQueryWorld = world;
            _queriesCreated = true;
        }

        /// <summary>
        /// Releases the cached query when the world is still alive.
        /// After world teardown the query is already gone — <c>Dispose()</c> NREs.
        /// </summary>
        void DisposeQueries()
        {
            if (_queriesCreated && _queueQuery != default
                && _cachedQueryWorld != null && _cachedQueryWorld.IsCreated)
            {
                _queueQuery.Dispose();
            }

            _queueQuery = default;
            _queriesCreated = false;
            _cachedQueryWorld = null;
        }
    }

    /// <summary>
    /// True only while the hull is actually on a living asteroid.
    /// Uses the ship the player sees, so a stuck contact flag cannot keep
    /// the scrape and spark on during free flight.
    /// </summary>
    static class AsteroidGrindOverlap
    {
        /// <summary>Pad past hull + rock radii so a resting PhysX contact still counts.</summary>
        const float ContactPad = 0.65f;

        public static bool IsAudibleContact(EntityManager em, Entity ship, Entity asteroid)
        {
            if (!em.Exists(asteroid))
                return false;
            if (em.HasComponent<AsteroidClientCulledTag>(asteroid))
                return false;
            if (em.HasComponent<AsteroidState>(asteroid) &&
                em.GetComponentData<AsteroidState>(asteroid).IsDestroyed)
                return false;
            if (!em.HasComponent<LocalTransform>(asteroid))
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;
            if (!TryShipPose(em, ship, out float3 shipPos, out float shipScale))
                return false;

            var rockLt = em.GetComponentData<LocalTransform>(asteroid);
            float d = ToroidalMapEcs.ToroidalDistance(shipPos, rockLt.Position, mapW, mapH);
            float shipR = math.max(
                HullRadius(em, ship, shipScale),
                BodyCollisionMath.GetShipHullRadiusWorld(shipScale));
            float rockR = BodyCollisionMath.GetAsteroidBodyRadiusWorld(rockLt.Scale);
            return d <= shipR + rockR + ShipComponentRammingSuggestions.GrindOverlapSkin + ContactPad;
        }

        /// <summary>Presentation pose when the proxy exists; otherwise the sim pose.</summary>
        static bool TryShipPose(EntityManager em, Entity ship, out float3 pos, out float scale)
        {
            scale = 1f;
            pos = float3.zero;
            if (em.Exists(ship) && em.HasComponent<LocalTransform>(ship))
                scale = math.max(0.25f, em.GetComponentData<LocalTransform>(ship).Scale);

            if (ShipDisplayPose.HasLocalPose)
            {
                Vector3 p = ShipDisplayPose.LocalPosition;
                pos = new float3(p.x, 0f, p.z);
                return true;
            }

            if (!em.Exists(ship) || !em.HasComponent<LocalTransform>(ship))
                return false;
            pos = em.GetComponentData<LocalTransform>(ship).Position;
            pos.y = 0f;
            return true;
        }

        /// <summary>
        /// Covering-hull radius in world units. Same product as server sticky grind
        /// so presentation stops when damage would stop.
        /// </summary>
        static float HullRadius(EntityManager em, Entity ship, float transformScale)
        {
            if (em.HasComponent<ShipHullColliderState>(ship))
            {
                var hull = em.GetComponentData<ShipHullColliderState>(ship);
                float localR = math.max(
                    hull.AppliedCoveringRadius,
                    math.cmax(new float3(
                        hull.AppliedCoveringExtentX,
                        hull.AppliedCoveringExtentY,
                        hull.AppliedCoveringExtentZ)));
                if (localR > 0.05f)
                    return localR * math.max(0.25f, transformScale);
            }

            return BodyCollisionMath.GetShipHullRadiusWorld(transformScale);
        }
    }
}

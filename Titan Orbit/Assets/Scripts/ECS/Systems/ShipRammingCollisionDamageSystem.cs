using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-authoritative ramming damage from <b>real collisions only</b>:
    /// PhysX collision-event pairs after movers wrap onto the canonical chart.
    /// No proximity skin — flying past an asteroid does not chip hull.
    /// <para>
    /// [TITAN-ORBIT] The RAM chip is grind HP/s. Mass does not scale HP:
    /// grindDps = rating;
    /// impact = rating × (1 + currentSpeed / stockCruise).
    /// Current speed is the ship's planar speed before the physics solve, so OVERDRIVE
    /// counts. Stock cruise is max speed before Move Speed ability purchases, after the
    /// same mass tax and territory. At stock cruise the hit is 2× the chip. Going faster
    /// than that — upgrades or OVERDRIVE — raises the ram. A solver shove is not used.
    /// Asteroid grind pulses only while in contact with Thrust held — nose into the rock is not
    /// required. Coasting along or resting on a rock costs neither side any HP.
    /// Same helpers as the HUD (<see cref="ShipComponentRammingSuggestions"/>).
    /// Bounces use <see cref="ShipMassLogic.ComputeShipMass(float, float, float)"/> elsewhere.
    /// </para>
    /// <para>
    /// Targets: asteroids (impact + grind) and enemy ships (impact on a new pair, then the
    /// same 4 Hz grind chip while the hulls stay in contact).
    /// Titans pass through a field (<see cref="MegaShipCatalog.PlowsAsteroids"/>) — no bounce —
    /// and a moving overlap destroys the rock. They cross it in one tick, so the shared ram
    /// (one chip, then grind only while still touching) left the asteroid standing. The
    /// contact normal often points along the velocity once the center is past the rock, so
    /// closing speed reads ~0; the ship's own speed arms the hit. A stopped overlap does
    /// not destroy the rock. Hull chip on that kill is the ram self-formula capped by the
    /// health the rock still had, so a size-1 asteroid cannot dump a full cruise ram.
    /// Hull/gem rules use <see cref="ShipDamageLogic"/>. Clients do not predict hull damage.
    /// Dead / 0-HP asteroids are ignored even if PhysX still emits a contact (phantom grind).
    /// Each asteroid impact and grind pulse broadcasts <see cref="BulletHitRpc"/> (Sequence 0)
    /// so every client applies Health on seed-hydrated rocks (not ghost-relevant) and culls
    /// kills the same way bullets do. Skipping those pulses made rams look like a tunnel
    /// through an undamaged mesh. Client VFX still throttles the explosion prefab.
    /// Grind pulses at 4 Hz (<see cref="AsteroidSettings.GrindPulseIntervalSeconds"/>):
    /// each pulse applies that interval's ship damage, then spawns one gem worth that pulse's
    /// expelled cargo. Self-chip (impact and grind), including Titans, is the ram formula
    /// capped by the rock's current Health, so a small asteroid cannot dump a full cruise ram
    /// back into the hull.
    /// </para>
    /// </summary>
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderLast = true)]
    [UpdateAfter(typeof(ShipCanonicalWrapSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial struct ShipRammingCollisionDamageSystem : ISystem
    {
        /// <summary>Keep grind sticky this many ticks after the last real collision event.</summary>
        const byte MaxMissedTicks = 3;

        /// <summary>
        /// After an impact, ignore another impact on that same target until this many
        /// seconds have passed. Compound hulls raise several PhysX events per rock, and a
        /// bounce often drops the contact for a few ticks — each one used to apply a full
        /// cruise ram (the stat-sheet hit) again, so one collision showed 250+ damage.
        /// Shared with <see cref="ShipCollisionBounceSystem"/> so an overkill punch-through
        /// uses the same rearm window as this impact.
        /// </summary>
        public const double ImpactRearmSeconds = 0.75;

        /// <summary>Minimum closing speed (u/s) to fire an impact pulse on contact enter.</summary>
        public const float ImpactMinClosingSpeed = 0.35f;

        /// <summary>Require queue + ships.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipTag>();
            state.RequireForUpdate<GamePrefabs>();

            if (!SystemAPI.TryGetSingletonEntity<RamContactQueueTag>(out _))
            {
                var e = state.EntityManager.CreateEntity();
                state.EntityManager.AddComponentData(e, new RamContactQueueTag());
                state.EntityManager.AddBuffer<PendingRamContactElement>(e);
            }
        }

        /// <summary>
        /// Consumes pending real contacts, applies asteroid / enemy-ship damage, updates sticky
        /// grind bookkeeping, then clears the queue.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            if (!SystemAPI.TryGetSingletonBuffer<PendingRamContactElement>(out var queue))
                return;

            if (!SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs))
                return;

            Entity gemPrefab = prefabs.Gem;
            double now = SystemAPI.Time.ElapsedTime;
            float fixedDt = SystemAPI.Time.DeltaTime;
            if (fixedDt <= 0f)
                fixedDt = 1f / 60f;

            float spawnServerTime = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, now);

            // --- Ensure sticky buffers on ships that still lack them ---
            // [ECS/DOTS] WithNone so we do not allocate an ECB every grind tick for ships that
            // already have the buffer (all of them after the first spawn).
            {
                bool anyMissing = false;
                var ensureEcb = new EntityCommandBuffer(Allocator.Temp);
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipRamContactElement>()
                             .WithEntityAccess())
                {
                    ensureEcb.AddBuffer<ShipRamContactElement>(entity);
                    anyMissing = true;
                }

                if (anyMissing)
                    ensureEcb.Playback(state.EntityManager);
                ensureEcb.Dispose();
            }

            // --- Mark which (ship, target) pairs collided this tick ---
            var hitThisTick = new NativeHashSet<long>(math.max(8, queue.Length * 2), Allocator.Temp);
            // One impact per pair per tick. A compound hull can emit several events
            // against the same rock; each one used to be a full ram.
            var impactedThisTick = new NativeHashSet<long>(math.max(8, queue.Length), Allocator.Temp);

            var ecb = new EntityCommandBuffer(Allocator.Temp);

            for (int i = 0; i < queue.Length; i++)
            {
                PendingRamContactElement pending = queue[i];
                if (!TryNormalizePair(ref state, ref pending, out Entity shipEntity, out Entity other,
                        out bool otherIsShip, out float3 normalShipFromOther))
                    continue;

                // Dead rocks must not grind the hull. HitRpc already hid the mesh on clients;
                // a 0-HP server zombie that missed DestroyEntity still raised PhysX contacts and
                // ApplyShipSelfDamage kept pulsing — fly-through + phantom ram damage.
                if (!otherIsShip && IsDeadAsteroid(ref state, other))
                    continue;

                if (!state.EntityManager.HasComponent<ShipState>(shipEntity) ||
                    !state.EntityManager.HasComponent<ShipMotorConfig>(shipEntity) ||
                    !state.EntityManager.HasComponent<ShipInput>(shipEntity) ||
                    !state.EntityManager.HasComponent<LocalTransform>(shipEntity))
                    continue;

                var ship = state.EntityManager.GetComponentData<ShipState>(shipEntity);
                if (ship.IsDead || ship.AwaitingTeamSelection)
                    continue;

                int interactNet = 0;
                if (state.EntityManager.HasComponent<GhostOwner>(shipEntity))
                    interactNet = state.EntityManager.GetComponentData<GhostOwner>(shipEntity).NetworkId;

                // --- Stowed in planetary defense turret: hull is removed from play ---
                if (state.EntityManager.HasComponent<ShipTurretControlState>(shipEntity) &&
                    state.EntityManager.GetComponentData<ShipTurretControlState>(shipEntity).IsControlling)
                    continue;

                if (IsMoonDockImmune(ref state, shipEntity))
                    continue;

                if (!state.EntityManager.HasBuffer<ShipRamContactElement>(shipEntity))
                    continue;

                var motor = state.EntityManager.GetComponentData<ShipMotorConfig>(shipEntity);
                var input = state.EntityManager.GetComponentData<ShipInput>(shipEntity);
                float3 shipPos = state.EntityManager.GetComponentData<LocalTransform>(shipEntity).Position;

                // --- Mobility totalMass + after-tax cruise (mass is bounce / gem spray only) ---
                ResolveMobilityRamInputs(
                    in ship, in motor, out float totalMass, out float taxedAccel,
                    out _, out float taxedBaseCruise);

                // [TITAN-ORBIT] Rating from ShipFamilyDefinition component rammingPower (summed +
                // Extra Level in ShipStatApplyLogic → motor.RammingPower). Fire Power purchases
                // are the ability stand-in — there is no Ramming chip. Not a flat constant.
                float familyRam = motor.RammingPower > 0.001f
                    ? motor.RammingPower
                    : ShipFamilyDefaultFallbackStats.CreateBaseline().rammingPower;
                int ramBankIndex = 0;
                if (state.EntityManager.HasComponent<ShipLoadoutState>(shipEntity))
                    ramBankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                        state.EntityManager.GetComponentData<ShipLoadoutState>(shipEntity));
                familyRam *= BulletBankCombatLogic.GetRammingPowerMultiplier(ramBankIndex);
                float ramRating = ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(familyRam);

                // Approach speed only decides whether this contact is a ram. The HP
                // number uses the ship's own speed before the solve (OVERDRIVE included).
                // A PhysX separation spike is not that speed.
                float closing = ShipComponentRammingSuggestions.ResolveClosingSpeedForDamage(
                    pending.ClosingSpeed,
                    pending.EstimatedImpulse,
                    totalMass);
                float currentSpeed = ReadCurrentSpeed(ref state, shipEntity);
                float baseCruise = ScaleStockCruise(ref state, shipEntity, taxedBaseCruise);

                long key = PackKey(shipEntity, other);
                hitThisTick.Add(key);
                if (otherIsShip)
                    hitThisTick.Add(PackKey(other, shipEntity));

                var contacts = state.EntityManager.GetBuffer<ShipRamContactElement>(shipEntity);
                int contactIndex = FindContact(contacts, other);
                // [TITAN-ORBIT] Impact only on a brand-new pair. WasColliding flicker (sticky miss)
                // used to re-fire impact every few ticks and spray 1-value gems.
                bool isNewContact = contactIndex < 0;

                if (contactIndex < 0)
                {
                    float pulse = ShipComponentRammingSuggestions.GrindPulseIntervalSeconds;
                    contacts.Add(new ShipRamContactElement
                    {
                        Target = other,
                        // First grind waits one pulse so contact-enter impact is the only burst.
                        NextGrindTime = now + pulse,
                        WasColliding = 0,
                        MissedTicks = 0,
                    });
                    contactIndex = contacts.Length - 1;
                }

                var contact = contacts[contactIndex];

                // Titans cross a rock in one tick, so the shared ram chip plus 4 Hz grind
                // never finishes it. A moving overlap deletes the rock. Closing speed is
                // often ~0 once the center is past the rock; the ship's own speed counts.
                // A stopped hull does not erase the field. No grind — they are already through.
                bool titanPlow = !otherIsShip && TitanPassesThroughAsteroids(ref state, shipEntity);
                bool moving = closing >= ImpactMinClosingSpeed || currentSpeed >= ImpactMinClosingSpeed;
                if (titanPlow)
                {
                    if (moving && impactedThisTick.Add(key) && !IsDeadAsteroid(ref state, other))
                    {
                        float remainingHp = ReadAsteroidHealth(ref state, other);
                        if (remainingHp > 0.01f)
                            ApplyAsteroidDamage(ref state, other, remainingHp, ship.Team, interactNet);
                        if (IsDeadAsteroid(ref state, other))
                            AsteroidDeathPhysics.QueueStripColliders(ecb, state.EntityManager, other);

                        float plowVfxMul = MegaShipCatalog.DefaultAsteroidPlowImpactVisualScale;
                        var megaCatalog = MegaShipCatalog.Load();
                        if (megaCatalog != null)
                            plowVfxMul = megaCatalog.GetAsteroidPlowImpactVisualScale();
                        float plowVfxScale = MegaShipCatalog.ComputeAsteroidPlowImpactVisualScale(
                            remainingHp, plowVfxMul);
                        NotifyRamAsteroidHit(
                            ref state, ref ecb, shipEntity, other, normalShipFromOther,
                            math.max(remainingHp, 0.01f), ship.Team, plowVfxScale);

                        float selfDamage = ShipComponentRammingSuggestions.CapCollisionSelfDamageToAsteroidHealth(
                            ShipComponentRammingSuggestions.ComputeImpactSelfDamage(
                                ramRating, currentSpeed, baseCruise),
                            remainingHp);
                        float impactForceN = (totalMass * currentSpeed) / math.max(1e-4f, fixedDt);
                        float intensity = ShipComponentRammingSuggestions.ComputeRamImpactGemExpulsionIntensity(
                            impactForceN, selfDamage);
                        ApplyShipSelfDamage(
                            ref state, ref ship, shipEntity, selfDamage, intensity,
                            gemPrefab, shipPos, spawnServerTime, ecb, now,
                            damagerNetworkId: 0,
                            impulseXZ: new float2(normalShipFromOther.x, normalShipFromOther.z),
                            impulsePower: selfDamage,
                            sourceEntity: other);
                        state.EntityManager.SetComponentData(shipEntity, ship);
                        contact.LastImpactTime = now;
                    }

                    contact.WasColliding = 1;
                    contact.MissedTicks = 0;
                    contacts[contactIndex] = contact;
                    continue;
                }

                // --- Impact on contact enter: chip × (1 + current speed / stock cruise) ---
                // Rearm hold keeps the contact after a short separation so the next PhysX
                // event is not a brand-new pair. impactedThisTick covers extra manifolds
                // in this same step, before that contact write is visible.
                bool approach = closing >= ImpactMinClosingSpeed;
                bool impactReady = isNewContact
                    && approach
                    && impactedThisTick.Add(key);
                if (impactReady)
                {
                    if (!otherIsShip)
                    {
                        float territory = 1f;
                        if (state.EntityManager.HasComponent<ShipTerritoryBoostLatch>(shipEntity))
                        {
                            territory = state.EntityManager.GetComponentData<ShipTerritoryBoostLatch>(shipEntity)
                                .LatchedMult;
                        }

                        float asteroidDamage = ComputeAsteroidImpactDamage(
                            in ship,
                            in motor,
                            currentSpeed,
                            territory,
                            BulletBankCombatLogic.GetRammingPowerMultiplier(ramBankIndex));
                        // Self-chip is the ram formula, but never more than the rock still has.
                        // A killing blow therefore costs the health the rock had left —
                        // including a Titan. A size-1 asteroid must not punch the hull
                        // for a full cruise ram.
                        float selfDamage = ShipComponentRammingSuggestions.CapCollisionSelfDamageToAsteroidHealth(
                            ShipComponentRammingSuggestions.ComputeImpactSelfDamage(
                                ramRating, currentSpeed, baseCruise),
                            ReadAsteroidHealth(ref state, other));

                        // Gem VFX intensity only — not part of the damage product.
                        float impactForceN = (totalMass * currentSpeed) / math.max(1e-4f, fixedDt);
                        float intensity = ShipComponentRammingSuggestions.ComputeRamImpactGemExpulsionIntensity(
                            impactForceN, selfDamage);

                        ApplyAsteroidDamage(ref state, other, asteroidDamage, ship.Team, interactNet);
                        if (IsDeadAsteroid(ref state, other))
                        {
                            // [PHYSICS] Drop the hull this tick so the next physics step cannot
                            // ram an invisible 0-HP zombie while DestroyEntity is still pending.
                            AsteroidDeathPhysics.QueueStripColliders(ecb, state.EntityManager, other);
                        }
                        NotifyRamAsteroidHit(
                            ref state, ref ecb, shipEntity, other, normalShipFromOther,
                            asteroidDamage, ship.Team);
                        // [TITAN-ORBIT] Asteroid self-damage — no player damager (network id 0).
                        ApplyShipSelfDamage(
                            ref state, ref ship, shipEntity, selfDamage, intensity,
                            gemPrefab, shipPos, spawnServerTime, ecb, now,
                            damagerNetworkId: 0,
                            impulseXZ: new float2(normalShipFromOther.x, normalShipFromOther.z),
                            impulsePower: selfDamage,
                            sourceEntity: other);
                        state.EntityManager.SetComponentData(shipEntity, ship);
                        contact.LastImpactTime = now;
                    }
                    else
                    {
                        // Enemy ship: reciprocal hull damage from each ship's ramming power.
                        ApplyShipVsShipImpact(
                            ref state, shipEntity, other, fixedDt,
                            gemPrefab, spawnServerTime, ecb, now);
                        contact.LastImpactTime = now;
                        ship = state.EntityManager.GetComponentData<ShipState>(shipEntity);
                        // Sticky bookkeeping on the other hull too.
                        MarkColliding(ref state, other, shipEntity, now);
                    }
                }
                else if (otherIsShip)
                {
                    MarkColliding(ref state, other, shipEntity, now);
                }

                // Enemy hulls use the same 4 Hz chip as a rock. The impact burst stays
                // once per new pair — repeating it was the stepped hit.
                // [TITAN-ORBIT] A touching pair is handled once per tick, and hitThisTick
                // keeps the quiet-tick pass below off both hulls. Both grinds must run here,
                // or the ship with the higher entity index never hurts the other one.
                if (otherIsShip)
                {
                    // Read both before either chip lands, so a ship killed by this pulse
                    // still deals its own and entity order gives nobody an edge.
                    bool shipGrinds = TryGetShipGrind(
                        ref state, shipEntity, out float shipRating, out float shipAccel);
                    bool otherGrinds = TryGetShipGrind(
                        ref state, other, out float otherRating, out float otherAccel);
                    if (shipGrinds)
                    {
                        TryPulseShipGrind(
                            ref state, shipEntity, other, shipRating, shipAccel,
                            gemPrefab, spawnServerTime, ecb, now, ref contact);
                    }

                    if (otherGrinds)
                    {
                        TryPulseOtherShipGrind(
                            ref state, other, shipEntity, otherRating, otherAccel,
                            gemPrefab, spawnServerTime, ecb, now);
                    }
                }

                // --- Asteroid grind: 4 Hz while in contact with Thrust held ---
                // [TITAN-ORBIT] Nose alignment is not required. A jammed push often has
                // velocity 0 and a glancing forward — those still grind when Thrust is held.
                // Drifting against the rock without Thrust does not.
                // Skip if impact already killed the rock this tick (would double the kill boom).
                if (!otherIsShip &&
                    !IsDeadAsteroid(ref state, other) &&
                    ShipComponentRammingSuggestions.ShouldGrindAsteroid(input.Thrust))
                {
                    TryPulseAsteroidGrind(
                        ref state, ref ship, shipEntity, other, normalShipFromOther,
                        ramRating, taxedAccel,
                        shipPos, gemPrefab, spawnServerTime, ecb, now, ref contact);
                    state.EntityManager.SetComponentData(shipEntity, ship);
                }

                contact.WasColliding = 1;
                contact.MissedTicks = 0;
                contacts[contactIndex] = contact;
            }

            // --- Sticky miss / prune, or keep grinding while still overlapping ---
            // PhysX often goes quiet on a resting contact. Distance overlap keeps the 4 Hz
            // pulse going so the player does not have to yaw to generate new events.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>().WithEntityAccess())
            {
                if (!state.EntityManager.HasBuffer<ShipRamContactElement>(entity))
                    continue;

                var contacts = state.EntityManager.GetBuffer<ShipRamContactElement>(entity);
                for (int c = contacts.Length - 1; c >= 0; c--)
                {
                    var contact = contacts[c];
                    long key = PackKey(entity, contact.Target);
                    if (hitThisTick.Contains(key))
                        continue;

                    bool stillOnRock = !IsDeadAsteroid(ref state, contact.Target)
                                       && IsStillOverlappingAsteroid(ref state, entity, contact.Target);
                    if (stillOnRock)
                    {
                        contact.MissedTicks = 0;
                        contact.WasColliding = 1;
                        TryStickyAsteroidGrind(
                            ref state, entity, contact.Target, gemPrefab, spawnServerTime,
                            ecb, now, ref contact);
                        contacts[c] = contact;
                        continue;
                    }

                    // A quiet physics tick must not drop the pair and turn the next push
                    // into a fresh impact. Overlap keeps the 4 Hz ship chip going.
                    if (IsStillOverlappingEnemyShip(ref state, entity, contact.Target))
                    {
                        contact.MissedTicks = 0;
                        contact.WasColliding = 1;
                        TryStickyShipGrind(
                            ref state, entity, contact.Target, gemPrefab, spawnServerTime,
                            ecb, now, ref contact);
                        contacts[c] = contact;
                        continue;
                    }

                    contact.MissedTicks = (byte)math.min(255, contact.MissedTicks + 1);
                    // Hold the pair through the impact rearm window. Removing it after three
                    // quiet ticks let the next bounce event count as a new ram.
                    bool holdForImpactRearm = contact.LastImpactTime > 0.0
                        && now - contact.LastImpactTime < ImpactRearmSeconds;
                    if (contact.MissedTicks > MaxMissedTicks && !holdForImpactRearm)
                    {
                        contacts.RemoveAt(c);
                        continue;
                    }

                    contact.WasColliding = 0;
                    contacts[c] = contact;
                }
            }

            queue.Clear();
            ecb.Playback(state.EntityManager);
            ecb.Dispose();
            hitThisTick.Dispose();
            impactedThisTick.Dispose();
        }

        /// <summary>
        /// Ensures pending.Ship is a ship and pending.Other is asteroid or enemy ship.
        /// Swaps EntityA/B from the physics event as needed.
        /// </summary>
        static bool TryNormalizePair(
            ref SystemState state,
            ref PendingRamContactElement pending,
            out Entity shipEntity,
            out Entity other,
            out bool otherIsShip,
            out float3 normalShipFromOther)
        {
            shipEntity = Entity.Null;
            other = Entity.Null;
            otherIsShip = false;
            normalShipFromOther = pending.NormalShipFromOther;

            Entity a = pending.Ship;
            Entity b = pending.Other;
            if (a == Entity.Null || b == Entity.Null)
                return false;

            bool aShip = state.EntityManager.HasComponent<ShipTag>(a);
            bool bShip = state.EntityManager.HasComponent<ShipTag>(b);
            bool aRock = state.EntityManager.HasComponent<AsteroidTag>(a);
            bool bRock = state.EntityManager.HasComponent<AsteroidTag>(b);

            if (aShip && bRock)
            {
                shipEntity = a;
                other = b;
                otherIsShip = false;
                // Normal was A-from-B = ship-from-asteroid — already correct.
                return true;
            }

            if (bShip && aRock)
            {
                shipEntity = b;
                other = a;
                otherIsShip = false;
                // Normal was A-from-B = rock-from-ship — flip to ship-from-rock.
                normalShipFromOther = -pending.NormalShipFromOther;
                return true;
            }

            if (aShip && bShip)
            {
                // Process from A's perspective; ship-vs-ship impact applies both sides once
                // using a canonical order (lower index first) to avoid double-processing.
                if (a.Index > b.Index || (a.Index == b.Index && a.Version > b.Version))
                {
                    // Swap so we only handle each unordered pair once (A index <= B).
                    (a, b) = (b, a);
                    normalShipFromOther = -pending.NormalShipFromOther;
                }

                var shipA = state.EntityManager.GetComponentData<ShipState>(a);
                var shipB = state.EntityManager.GetComponentData<ShipState>(b);
                if (shipA.IsDead || shipB.IsDead)
                    return false;
                if (shipA.Team == TeamId.None || shipB.Team == TeamId.None)
                    return false;
                if (shipA.Team == shipB.Team)
                    return false; // friendly — bounce only, no ram damage
                if (TeamTruces.ShipsAtPeace(state.EntityManager, a, shipA.Team, b, shipB.Team))
                    return false; // truce — bounce only too

                shipEntity = a;
                other = b;
                otherIsShip = true;
                return true;
            }

            // Planet / gem / unrelated — ignore.
            return false;
        }

        /// <summary>Reciprocal impact damage between two enemy ships (one unordered pair).</summary>
        static void ApplyShipVsShipImpact(
            ref SystemState state,
            Entity shipA,
            Entity shipB,
            float fixedDt,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now)
        {
            ApplyOneShipOffense(
                ref state, shipA, shipB, fixedDt, gemPrefab, spawnServerTime, ecb, now);
            ApplyOneShipOffense(
                ref state, shipB, shipA, fixedDt, gemPrefab, spawnServerTime, ecb, now);
        }

        /// <summary>Offender's ramming stats deal hull damage to the victim.</summary>
        static void ApplyOneShipOffense(
            ref SystemState state,
            Entity offender,
            Entity victim,
            float fixedDt,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now)
        {
            if (!state.EntityManager.HasComponent<ShipState>(offender) ||
                !state.EntityManager.HasComponent<ShipState>(victim) ||
                !state.EntityManager.HasComponent<ShipMotorConfig>(offender) ||
                !state.EntityManager.HasComponent<LocalTransform>(victim))
                return;

            if (IsMoonDockImmune(ref state, victim))
                return;

            var offShip = state.EntityManager.GetComponentData<ShipState>(offender);
            var offMotor = state.EntityManager.GetComponentData<ShipMotorConfig>(offender);
            var vicShip = state.EntityManager.GetComponentData<ShipState>(victim);

            ResolveMobilityRamInputs(
                in offShip, in offMotor, out float totalMass, out _, out _, out float taxedBaseCruise);
            float ramPower = offMotor.RammingPower;
            int ramBankIndex = 0;
            if (state.EntityManager.HasComponent<ShipLoadoutState>(offender))
                ramBankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    state.EntityManager.GetComponentData<ShipLoadoutState>(offender));
            ramPower *= BulletBankCombatLogic.GetRammingPowerMultiplier(ramBankIndex);
            float ramRating = ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(ramPower);

            // Each offender's hit uses their own speed before the solve, not the shared
            // approach number and not a cruise cap. OVERDRIVE on the offender raises their ram.
            float currentSpeed = ReadCurrentSpeed(ref state, offender);
            float baseCruise = ScaleStockCruise(ref state, offender, taxedBaseCruise);
            float damage = ShipComponentRammingSuggestions.ComputeImpactDamage(
                ramRating, currentSpeed, baseCruise);

            float impactForceN = (totalMass * currentSpeed) / math.max(1e-4f, fixedDt);
            float intensity = ShipComponentRammingSuggestions.ComputeRamImpactGemExpulsionIntensity(
                impactForceN, damage);

            float3 vicPos = state.EntityManager.GetComponentData<LocalTransform>(victim).Position;
            // [TITAN-ORBIT] Credit the offender as last damager for kill stats.
            int offenderNetworkId = 0;
            if (state.EntityManager.HasComponent<GhostOwner>(offender))
                offenderNetworkId = state.EntityManager.GetComponentData<GhostOwner>(offender).NetworkId;

            float2 ramImpulse = float2.zero;
            if (state.EntityManager.HasComponent<LocalTransform>(offender))
            {
                float3 offPos = state.EntityManager.GetComponentData<LocalTransform>(offender).Position;
                if (ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                {
                    float3 off = ToroidalMapEcs.ShortestOffsetXZ(offPos, vicPos, mapW, mapH);
                    ramImpulse = new float2(off.x, off.z);
                }
                else
                {
                    ramImpulse = new float2(vicPos.x - offPos.x, vicPos.z - offPos.z);
                }
            }

            ApplyShipSelfDamage(
                ref state, ref vicShip, victim, damage, intensity,
                gemPrefab, vicPos, spawnServerTime, ecb, now,
                damagerNetworkId: offenderNetworkId,
                impulseXZ: ramImpulse,
                impulsePower: damage,
                sourceEntity: offender);
            state.EntityManager.SetComponentData(victim, vicShip);
        }

        /// <summary>
        /// Impact HP this ship deals to an asteroid at <paramref name="currentPlanarSpeed"/>.
        /// Same product as contact-enter ram: rating × (1 + speed / stock cruise), including
        /// the bullet-bank ramming multiplier, cargo tax, and friendly-territory scale.
        /// Bounce uses this so a punch-through slowdown matches the HP this hit applies.
        /// </summary>
        public static float ComputeAsteroidImpactDamage(
            in ShipState ship,
            in ShipMotorConfig motor,
            float currentPlanarSpeed,
            float territoryLatchedMult,
            float bankRammingMultiplier)
        {
            ResolveAsteroidRamInputs(
                in ship, in motor, territoryLatchedMult, bankRammingMultiplier,
                out float ramRating, out float baseCruise);
            return ShipComponentRammingSuggestions.ComputeImpactDamage(
                ramRating, currentPlanarSpeed, baseCruise);
        }

        /// <summary>
        /// The part of <see cref="ComputeAsteroidImpactDamage"/> that does not depend on speed.
        /// The Burst contact solve gets these two numbers, because the balance assets behind
        /// them are managed objects.
        /// </summary>
        public static void ResolveAsteroidRamInputs(
            in ShipState ship,
            in ShipMotorConfig motor,
            float territoryLatchedMult,
            float bankRammingMultiplier,
            out float ramRating,
            out float baseCruise)
        {
            ResolveMobilityRamInputs(
                in ship, in motor, out _, out _, out _, out float taxedBaseCruise);
            float familyRam = motor.RammingPower > 0.001f
                ? motor.RammingPower
                : ShipFamilyDefaultFallbackStats.CreateBaseline().rammingPower;
            familyRam *= math.max(0f, bankRammingMultiplier);
            ramRating = ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(familyRam);
            baseCruise = taxedBaseCruise;
            if (territoryLatchedMult > 1f)
                baseCruise *= territoryLatchedMult;
            baseCruise = math.max(0.01f, baseCruise);
        }

        /// <summary>
        /// Mobility totalMass + after-tax Accel — same subtractive tax as
        /// <see cref="ShipPhysicsDriveLogic"/> / the speedometer.
        /// </summary>
        /// <param name="ship">Current vitals (gems / people).</param>
        /// <param name="motor">Untaxed chassis baselines + HullMassReference (hull mass from stats).</param>
        /// <param name="totalMass">Hull mass + gems + people. Used for gem-spray intensity and the impulse speed hint, not HP.</param>
        /// <param name="taxedAccel">After-tax acceleration used only for the grind push gate.</param>
        /// <param name="taxedCruise">After-tax MaxSpeed before territory. The live cruise cap, including Move Speed purchases.</param>
        /// <param name="taxedBaseCruise">After-tax cruise with Move Speed purchases removed. The ram divisor before territory.</param>
        static void ResolveMobilityRamInputs(
            in ShipState ship,
            in ShipMotorConfig motor,
            out float totalMass,
            out float taxedAccel,
            out float taxedCruise,
            out float taxedBaseCruise)
        {
            float hullMass = ShipMassLogic.ResolveHullMass(motor.HullMassReference, motor.Mass);

            // [TITAN-ORBIT] Same live tax as drive / speedometer. MEGAs skip it on speed and turn.
            // Hull mass still feeds totalMass for bounce-adjacent intensity. It does not scale HP.
            ShipMobilityResolution.TaxedMotorStats taxed = ShipMobilityResolution.ResolveLiveMotorStats(
                motor.MaxSpeed,
                motor.EngineThrust,
                motor.RotationSpeed,
                ship.CurrentGems,
                ship.CurrentPeople,
                hullMass,
                skipMassTax: motor.SkipMassTax != 0);
            totalMass = taxed.TotalMass;
            taxedAccel = taxed.EngineThrust;
            taxedCruise = taxed.MaxSpeed;

            // Stock cruise uses the same cargo tax so a full-speed ram with no Move Speed
            // purchases lands on exactly 2×. Upgrades raise MaxSpeed above BaseMaxSpeed.
            float untaxedBase = motor.BaseMaxSpeed > 0.01f ? motor.BaseMaxSpeed : motor.MaxSpeed;
            if (math.abs(untaxedBase - motor.MaxSpeed) <= 0.01f)
            {
                taxedBaseCruise = taxedCruise;
            }
            else
            {
                ShipMobilityResolution.TaxedMotorStats taxedBase = ShipMobilityResolution.ResolveLiveMotorStats(
                    untaxedBase,
                    motor.EngineThrust,
                    motor.RotationSpeed,
                    ship.CurrentGems,
                    ship.CurrentPeople,
                    hullMass,
                    skipMassTax: motor.SkipMassTax != 0);
                taxedBaseCruise = taxedBase.MaxSpeed;
            }
        }

        /// <summary>
        /// Friendly-territory multiplier already applied to the live cruise cap.
        /// Stock cruise gets the same scale so the ratio stays 2× at an un-upgraded max.
        /// </summary>
        static float ScaleStockCruise(ref SystemState state, Entity shipEntity, float taxedBaseCruise)
        {
            float scaled = taxedBaseCruise;
            if (state.EntityManager.HasComponent<ShipTerritoryBoostLatch>(shipEntity))
            {
                float territory = state.EntityManager.GetComponentData<ShipTerritoryBoostLatch>(shipEntity).LatchedMult;
                if (territory > 1f)
                    scaled *= territory;
            }

            return math.max(0.01f, scaled);
        }

        /// <summary>
        /// Planar speed the ship was actually flying before this tick's physics solve.
        /// OVERDRIVE is already in that velocity. The contact normal's approach speed is
        /// not used — a fast graze still counts as a fast ram. Falls back to kinematics
        /// only when the pre-collision snapshot is missing.
        /// </summary>
        static float ReadCurrentSpeed(ref SystemState state, Entity shipEntity)
        {
            if (state.EntityManager.HasComponent<ShipPreCollisionVelocity>(shipEntity))
            {
                float3 pre = state.EntityManager.GetComponentData<ShipPreCollisionVelocity>(shipEntity).Linear;
                return math.length(new float2(pre.x, pre.z));
            }

            return ReadPlanarSpeed(ref state, shipEntity);
        }

        /// <summary>Planar XZ speed from kinematics (solver may zero PhysicsVelocity on a jam).</summary>
        static float ReadPlanarSpeed(ref SystemState state, Entity shipEntity)
        {
            if (state.EntityManager.HasComponent<ShipKinematics>(shipEntity))
            {
                float3 v = state.EntityManager.GetComponentData<ShipKinematics>(shipEntity).Velocity;
                return math.length(new float2(v.x, v.z));
            }

            return 0f;
        }

        /// <summary>
        /// Resting overlap after contact events go quiet. Uses the yaw-aligned covering
        /// box (same bevel as the hull collider) so a long Titan does not keep grinding
        /// a rock that is only beside the hull. Falls back to the planar circle before
        /// extents are baked.
        /// </summary>
        static bool IsStillOverlappingAsteroid(ref SystemState state, Entity shipEntity, Entity asteroid)
        {
            if (!state.EntityManager.HasComponent<LocalTransform>(shipEntity) ||
                !state.EntityManager.HasComponent<LocalTransform>(asteroid))
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;

            var shipLt = state.EntityManager.GetComponentData<LocalTransform>(shipEntity);
            var rockLt = state.EntityManager.GetComponentData<LocalTransform>(asteroid);
            float rockR = BodyCollisionMath.GetAsteroidBodyRadiusWorld(rockLt.Scale)
                          + ShipComponentRammingSuggestions.GrindOverlapSkin;
            if (state.EntityManager.HasComponent<ShipHullColliderState>(shipEntity))
            {
                var hull = state.EntityManager.GetComponentData<ShipHullColliderState>(shipEntity);
                if (GemCollectMath.TryMakeHullFootprint(
                        hull.AppliedCoveringExtentX,
                        hull.AppliedCoveringExtentY,
                        hull.AppliedCoveringExtentZ,
                        hull.AppliedCoveringCenterX,
                        hull.AppliedCoveringCenterZ,
                        shipLt.Scale,
                        ShipHullColliderLogic.CoveringBoxBevelFraction,
                        out GemCollectMath.HullCollectFootprint footprint))
                {
                    return GemCollectMath.TryCircleOverlapsHull(
                        rockLt.Position,
                        rockR,
                        shipLt.Position,
                        shipLt.Rotation,
                        footprint,
                        mapW,
                        mapH,
                        out _,
                        out _);
                }
            }

            float d = ToroidalMapEcs.ToroidalDistance(shipLt.Position, rockLt.Position, mapW, mapH);
            float shipR = ReadShipGrindRadius(ref state, shipEntity, shipLt.Scale);
            return d <= shipR + rockR;
        }

        static float ReadShipGrindRadius(ref SystemState state, Entity shipEntity, float transformScale)
        {
            if (state.EntityManager.HasComponent<ShipHullColliderState>(shipEntity))
            {
                var hull = state.EntityManager.GetComponentData<ShipHullColliderState>(shipEntity);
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

        /// <summary>
        /// Sticky-path grind: re-reads motor / input and pulses if the hull is still
        /// thrusting on this rock. Overlap alone does nothing.
        /// </summary>
        static void TryStickyAsteroidGrind(
            ref SystemState state,
            Entity shipEntity,
            Entity asteroid,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now,
            ref ShipRamContactElement contact)
        {
            if (!state.EntityManager.HasComponent<ShipState>(shipEntity) ||
                !state.EntityManager.HasComponent<ShipMotorConfig>(shipEntity) ||
                !state.EntityManager.HasComponent<ShipInput>(shipEntity) ||
                !state.EntityManager.HasComponent<LocalTransform>(shipEntity))
                return;

            var ship = state.EntityManager.GetComponentData<ShipState>(shipEntity);
            if (ship.IsDead || ship.AwaitingTeamSelection)
                return;
            if (state.EntityManager.HasComponent<ShipTurretControlState>(shipEntity) &&
                state.EntityManager.GetComponentData<ShipTurretControlState>(shipEntity).IsControlling)
                return;
            if (IsMoonDockImmune(ref state, shipEntity))
                return;

            var input = state.EntityManager.GetComponentData<ShipInput>(shipEntity);
            if (!ShipComponentRammingSuggestions.ShouldGrindAsteroid(input.Thrust))
                return;

            var motor = state.EntityManager.GetComponentData<ShipMotorConfig>(shipEntity);
            ResolveMobilityRamInputs(
                in ship, in motor, out _, out float taxedAccel, out _, out _);
            float familyRam = motor.RammingPower > 0.001f
                ? motor.RammingPower
                : ShipFamilyDefaultFallbackStats.CreateBaseline().rammingPower;
            int ramBankIndex = 0;
            if (state.EntityManager.HasComponent<ShipLoadoutState>(shipEntity))
                ramBankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    state.EntityManager.GetComponentData<ShipLoadoutState>(shipEntity));
            familyRam *= BulletBankCombatLogic.GetRammingPowerMultiplier(ramBankIndex);
            float ramRating = ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(familyRam);

            float3 shipPos = state.EntityManager.GetComponentData<LocalTransform>(shipEntity).Position;
            float3 normal = float3.zero;
            if (state.EntityManager.HasComponent<LocalTransform>(asteroid) &&
                ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
            {
                float3 rockPos = state.EntityManager.GetComponentData<LocalTransform>(asteroid).Position;
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(rockPos, shipPos, mapW, mapH);
                off.y = 0f;
                if (math.lengthsq(off) > 1e-8f)
                    normal = math.normalize(off);
            }

            TryPulseAsteroidGrind(
                ref state, ref ship, shipEntity, asteroid, normal,
                ramRating, taxedAccel,
                shipPos, gemPrefab, spawnServerTime, ecb, now, ref contact);
            state.EntityManager.SetComponentData(shipEntity, ship);
        }

        /// <summary>One 4 Hz grind pulse if <see cref="ShipRamContactElement.NextGrindTime"/> has elapsed.</summary>
        static void TryPulseAsteroidGrind(
            ref SystemState state,
            ref ShipState ship,
            Entity shipEntity,
            Entity asteroid,
            float3 normalShipFromOther,
            float ramRating,
            float taxedAccel,
            float3 shipPos,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now,
            ref ShipRamContactElement contact)
        {
            if (now < contact.NextGrindTime || IsDeadAsteroid(ref state, asteroid))
                return;

            float pulse = ShipComponentRammingSuggestions.GrindPulseIntervalSeconds;
            float asteroidPulse = ShipComponentRammingSuggestions.ComputeGrindDamagePerPulse(
                ramRating, pulse);
            // Same cap as impact: a nearly-dead or tiny rock only chips the hull for
            // the Health it still has, not a full grind self-pulse.
            float selfPulse = ShipComponentRammingSuggestions.CapCollisionSelfDamageToAsteroidHealth(
                ShipComponentRammingSuggestions.ComputeGrindSelfDamagePerPulse(
                    ramRating, pulse),
                ReadAsteroidHealth(ref state, asteroid));
            float grindIntensity =
                ShipComponentRammingSuggestions.ComputeRamGrindGemExpulsionIntensity(
                    taxedAccel, selfPulse);

            int grindNet = 0;
            if (state.EntityManager.HasComponent<GhostOwner>(shipEntity))
                grindNet = state.EntityManager.GetComponentData<GhostOwner>(shipEntity).NetworkId;
            ApplyAsteroidDamage(ref state, asteroid, asteroidPulse, ship.Team, grindNet);
            if (IsDeadAsteroid(ref state, asteroid))
                AsteroidDeathPhysics.QueueStripColliders(ecb, state.EntityManager, asteroid);

            NotifyRamAsteroidHit(
                ref state, ref ecb, shipEntity, asteroid, normalShipFromOther,
                asteroidPulse, ship.Team);
            ApplyShipSelfDamage(
                ref state, ref ship, shipEntity, selfPulse, grindIntensity,
                gemPrefab, shipPos, spawnServerTime, ecb, now,
                damagerNetworkId: 0,
                impulseXZ: new float2(normalShipFromOther.x, normalShipFromOther.z),
                impulsePower: selfPulse,
                sourceEntity: asteroid);

            contact.NextGrindTime = now + pulse;
        }

        /// <summary>
        /// One 4 Hz chip from this hull into the enemy it is still pushing.
        /// Uses the grind rating, not the contact-enter ram burst.
        /// </summary>
        static void TryPulseShipGrind(
            ref SystemState state,
            Entity offender,
            Entity victim,
            float ramRating,
            float taxedAccel,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now,
            ref ShipRamContactElement contact)
        {
            if (now < contact.NextGrindTime)
                return;
            if (!state.EntityManager.Exists(victim) ||
                !state.EntityManager.HasComponent<ShipState>(victim) ||
                !state.EntityManager.HasComponent<LocalTransform>(victim))
                return;

            var vicShip = state.EntityManager.GetComponentData<ShipState>(victim);
            if (vicShip.IsDead || vicShip.AwaitingTeamSelection || IsMoonDockImmune(ref state, victim))
                return;

            float pulse = ShipComponentRammingSuggestions.GrindPulseIntervalSeconds;
            float damage = ShipComponentRammingSuggestions.ComputeGrindDamagePerPulse(ramRating, pulse);
            if (damage <= 0.01f)
            {
                contact.NextGrindTime = now + pulse;
                return;
            }

            float intensity = ShipComponentRammingSuggestions.ComputeRamGrindGemExpulsionIntensity(
                taxedAccel, damage);
            float3 vicPos = state.EntityManager.GetComponentData<LocalTransform>(victim).Position;
            int offenderNetworkId = 0;
            if (state.EntityManager.HasComponent<GhostOwner>(offender))
                offenderNetworkId = state.EntityManager.GetComponentData<GhostOwner>(offender).NetworkId;

            float2 ramImpulse = float2.zero;
            if (state.EntityManager.HasComponent<LocalTransform>(offender) &&
                ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
            {
                float3 offPos = state.EntityManager.GetComponentData<LocalTransform>(offender).Position;
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(offPos, vicPos, mapW, mapH);
                ramImpulse = new float2(off.x, off.z);
            }

            ApplyShipSelfDamage(
                ref state, ref vicShip, victim, damage, intensity,
                gemPrefab, vicPos, spawnServerTime, ecb, now,
                damagerNetworkId: offenderNetworkId,
                impulseXZ: ramImpulse,
                impulsePower: damage,
                sourceEntity: offender);
            state.EntityManager.SetComponentData(victim, vicShip);
            contact.NextGrindTime = now + pulse;
        }

        /// <summary>
        /// The other hull's chip on a tick the pair is touching. Its pulse timer is in its own
        /// contact buffer, which <see cref="MarkColliding"/> has already filled for this pair.
        /// </summary>
        static void TryPulseOtherShipGrind(
            ref SystemState state,
            Entity offender,
            Entity victim,
            float ramRating,
            float taxedAccel,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now)
        {
            if (!state.EntityManager.HasBuffer<ShipRamContactElement>(offender))
                return;

            var contacts = state.EntityManager.GetBuffer<ShipRamContactElement>(offender);
            int index = FindContact(contacts, victim);
            if (index < 0)
                return;

            var contact = contacts[index];
            TryPulseShipGrind(
                ref state, offender, victim, ramRating, taxedAccel,
                gemPrefab, spawnServerTime, ecb, now, ref contact);
            contacts[index] = contact;
        }

        /// <summary>
        /// Quiet-tick ship grind. Thrusting or moving, then one chip into the other hull.
        /// </summary>
        static void TryStickyShipGrind(
            ref SystemState state,
            Entity shipEntity,
            Entity other,
            Entity gemPrefab,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now,
            ref ShipRamContactElement contact)
        {
            if (!TryGetShipGrind(ref state, shipEntity, out float ramRating, out float taxedAccel))
                return;

            TryPulseShipGrind(
                ref state, shipEntity, other, ramRating, taxedAccel,
                gemPrefab, spawnServerTime, ecb, now, ref contact);
        }

        /// <summary>
        /// True when this hull can grind an enemy it is touching: alive, in play, and thrusting
        /// or moving. Also gives its grind rating and after-tax acceleration.
        /// </summary>
        static bool TryGetShipGrind(
            ref SystemState state,
            Entity shipEntity,
            out float ramRating,
            out float taxedAccel)
        {
            ramRating = 0f;
            taxedAccel = 0f;
            if (!state.EntityManager.HasComponent<ShipState>(shipEntity) ||
                !state.EntityManager.HasComponent<ShipMotorConfig>(shipEntity) ||
                !state.EntityManager.HasComponent<ShipInput>(shipEntity))
                return false;

            var ship = state.EntityManager.GetComponentData<ShipState>(shipEntity);
            if (ship.IsDead || ship.AwaitingTeamSelection)
                return false;
            if (state.EntityManager.HasComponent<ShipTurretControlState>(shipEntity) &&
                state.EntityManager.GetComponentData<ShipTurretControlState>(shipEntity).IsControlling)
                return false;
            if (IsMoonDockImmune(ref state, shipEntity))
                return false;

            var input = state.EntityManager.GetComponentData<ShipInput>(shipEntity);
            if (!ShipComponentRammingSuggestions.ShouldGrindFromMotion(
                    input.Thrust, ReadPlanarSpeed(ref state, shipEntity)))
                return false;

            var motor = state.EntityManager.GetComponentData<ShipMotorConfig>(shipEntity);
            ResolveMobilityRamInputs(in ship, in motor, out _, out taxedAccel, out _, out _);
            float familyRam = motor.RammingPower > 0.001f
                ? motor.RammingPower
                : ShipFamilyDefaultFallbackStats.CreateBaseline().rammingPower;
            int ramBankIndex = 0;
            if (state.EntityManager.HasComponent<ShipLoadoutState>(shipEntity))
                ramBankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    state.EntityManager.GetComponentData<ShipLoadoutState>(shipEntity));
            familyRam *= BulletBankCombatLogic.GetRammingPowerMultiplier(ramBankIndex);
            ramRating = ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(familyRam);
            return true;
        }

        /// <summary>
        /// True when both hulls are live enemies and their toroidal radii still overlap.
        /// Map size comes from <see cref="ToroidalMapEcs"/> — unset size does not count as a hit.
        /// </summary>
        static bool IsStillOverlappingEnemyShip(ref SystemState state, Entity shipEntity, Entity other)
        {
            if (!state.EntityManager.Exists(other) ||
                !state.EntityManager.HasComponent<ShipTag>(other) ||
                !state.EntityManager.HasComponent<ShipState>(shipEntity) ||
                !state.EntityManager.HasComponent<ShipState>(other) ||
                !state.EntityManager.HasComponent<LocalTransform>(shipEntity) ||
                !state.EntityManager.HasComponent<LocalTransform>(other))
                return false;

            var ship = state.EntityManager.GetComponentData<ShipState>(shipEntity);
            var otherShip = state.EntityManager.GetComponentData<ShipState>(other);
            if (ship.IsDead || otherShip.IsDead || ship.Team == otherShip.Team || ship.Team == TeamId.None)
                return false;
            if (TeamTruces.ShipsAtPeace(state.EntityManager, shipEntity, ship.Team, other, otherShip.Team))
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;

            var shipLt = state.EntityManager.GetComponentData<LocalTransform>(shipEntity);
            var otherLt = state.EntityManager.GetComponentData<LocalTransform>(other);
            float d = ToroidalMapEcs.ToroidalDistance(shipLt.Position, otherLt.Position, mapW, mapH);
            float shipR = ReadShipGrindRadius(ref state, shipEntity, shipLt.Scale);
            float otherR = ReadShipGrindRadius(ref state, other, otherLt.Scale);
            return d <= shipR + otherR + ShipComponentRammingSuggestions.GrindOverlapSkin;
        }

        /// <summary>
        /// True for a live Titan that passes through asteroids
        /// (<see cref="MegaShipCatalog.PlowsAsteroids"/>). A moving overlap destroys
        /// the rock instead of using the shared ram chip.
        /// </summary>
        static bool TitanPassesThroughAsteroids(ref SystemState state, Entity shipEntity)
        {
            return MegaShipCatalog.PlowsAsteroids
                   && state.EntityManager.HasComponent<MegaShipState>(shipEntity)
                   && state.EntityManager.GetComponentData<MegaShipState>(shipEntity).IsMega;
        }

        static bool IsMoonDockImmune(ref SystemState state, Entity shipEntity)
        {
            if (!state.EntityManager.HasComponent<ShipMoonDockState>(shipEntity))
                return false;
            var moonDock = state.EntityManager.GetComponentData<ShipMoonDockState>(shipEntity);
            return moonDock.MoonPlanetId != 0 &&
                   moonDock.LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold;
        }

        static int FindContact(DynamicBuffer<ShipRamContactElement> contacts, Entity target)
        {
            for (int i = 0; i < contacts.Length; i++)
            {
                if (contacts[i].Target == target)
                    return i;
            }

            return -1;
        }

        /// <summary>Ensures the peer ship also has a sticky contact entry for this pair.</summary>
        static void MarkColliding(ref SystemState state, Entity shipEntity, Entity target, double now)
        {
            if (!state.EntityManager.HasBuffer<ShipRamContactElement>(shipEntity))
                return;

            var contacts = state.EntityManager.GetBuffer<ShipRamContactElement>(shipEntity);
            int idx = FindContact(contacts, target);
            if (idx < 0)
            {
                float pulse = ShipComponentRammingSuggestions.GrindPulseIntervalSeconds;
                contacts.Add(new ShipRamContactElement
                {
                    Target = target,
                    // Match the owner's first-pulse delay so the enter impact is the only burst.
                    NextGrindTime = now + pulse,
                    WasColliding = 1,
                    MissedTicks = 0,
                });
                return;
            }

            var c = contacts[idx];
            c.WasColliding = 1;
            c.MissedTicks = 0;
            contacts[idx] = c;
        }

        static long PackKey(Entity ship, Entity other) =>
            ((long)ship.Index << 32) ^ (uint)other.Index;

        /// <summary>Current asteroid Health, or 0 when the entity is not a live rock.</summary>
        static float ReadAsteroidHealth(ref SystemState state, Entity asteroid)
        {
            if (!state.EntityManager.HasComponent<AsteroidState>(asteroid))
                return 0f;
            return math.max(0f, state.EntityManager.GetComponentData<AsteroidState>(asteroid).Health);
        }

        /// <summary>
        /// True when this entity is an asteroid that should no longer ram or grind the hull
        /// (already killed this tick, or a leftover 0-HP zombie waiting for DestroyEntity).
        /// </summary>
        static bool IsDeadAsteroid(ref SystemState state, Entity asteroid)
        {
            if (!state.EntityManager.Exists(asteroid))
                return true;
            if (!state.EntityManager.HasComponent<AsteroidState>(asteroid))
                return true;

            var a = state.EntityManager.GetComponentData<AsteroidState>(asteroid);
            return a.IsDestroyed || !(a.Health > 0.01f);
        }

        /// <summary>
        /// Subtracts <paramref name="damage"/> from asteroid Health and flags <c>IsDestroyed</c>
        /// at 0. No-ops on already-dead rocks. Callers then broadcast HitRpc from the new Health
        /// and must <see cref="AsteroidDeathPhysics.QueueStripColliders"/> on kill so the next
        /// physics step cannot ram a 0-HP hull.
        /// </summary>
        static void ApplyAsteroidDamage(
            ref SystemState state,
            Entity asteroid,
            float damage,
            TeamId interactTeam,
            int interactNetworkId)
        {
            if (damage <= 0.0001f || !state.EntityManager.Exists(asteroid))
                return;
            if (!state.EntityManager.HasComponent<AsteroidState>(asteroid))
                return;

            var a = state.EntityManager.GetComponentData<AsteroidState>(asteroid);
            // Already dead — caller still strips the hull if PhysX raised a leftover contact.
            if (a.IsDestroyed || !(a.Health > 0.01f))
                return;

            // --- Apply combat damage ---
            // [TITAN-ORBIT] Health is independent of RemainingGems (AsteroidSettings ratios).
            // Credit is health actually removed, so an overkill finisher does not outrank
            // a ship that already took most of the rock.
            float healthBefore = a.Health;
            a.Health -= damage;
            a.LastInteractTeam = interactTeam;
            a.LastInteractNetworkId = interactNetworkId;
            if (a.Health <= 0f)
            {
                a.Health = 0f;
                a.IsDestroyed = true;
            }

            state.EntityManager.SetComponentData(asteroid, a);
            AsteroidDamageCredit.Record(
                state.EntityManager, asteroid, interactNetworkId, healthBefore - a.Health);
        }

        /// <summary>
        /// Broadcasts a Sequence=0 <see cref="BulletHitRpc"/> so every client plays this ship's
        /// bullet explosion at the ram contact and applies asteroid HP (kill frames cull the hull).
        /// </summary>
        /// <param name="shipEntity">Ramming ship (bank index + cannon scale).</param>
        /// <param name="asteroid">Rock that just took damage.</param>
        /// <param name="normalShipFromOther">Contact normal pointing from the rock toward the ship.</param>
        /// <param name="asteroidDamage">Damage just applied (VFX intensity).</param>
        /// <param name="team">Ramming ship's team.</param>
        /// <param name="visualScaleOverride">
        /// When &gt; 0, use this HitRpc scale instead of cannon fire-power × kill boom.
        /// The live ram path leaves this unset so the boom follows ram damage.
        /// </param>
        static void NotifyRamAsteroidHit(
            ref SystemState state,
            ref EntityCommandBuffer ecb,
            Entity shipEntity,
            Entity asteroid,
            float3 normalShipFromOther,
            float asteroidDamage,
            TeamId team,
            float visualScaleOverride = -1f)
        {
            if (asteroidDamage <= 0.0001f)
                return;
            if (!state.EntityManager.Exists(asteroid) ||
                !state.EntityManager.HasComponent<AsteroidState>(asteroid) ||
                !state.EntityManager.HasComponent<LocalTransform>(asteroid))
                return;

            // --- Health after this pulse (0 = kill) ---
            var asteroidState = state.EntityManager.GetComponentData<AsteroidState>(asteroid);
            float healthAfter = asteroidState.IsDestroyed
                ? 0f
                : math.max(0f, asteroidState.Health);

            // --- Contact on the rock hull (VFX origin) ---
            // [TITAN-ORBIT] Clients apply ram HitRpc with body-radius fit, not the bullet
            // hit-sphere. Sending this surface point keeps grind flashes on the hull; HP apply
            // uses GetAsteroidBodyRadiusWorld so a packed neighbor is not culled instead.
            float3 hitPos = ComputeRamSurfaceHitPosition(
                ref state, asteroid, normalShipFromOther);

            // --- This ship's current bullet bank (B-key cycle) ---
            int bankIndex = 0;
            if (state.EntityManager.HasComponent<ShipLoadoutState>(shipEntity))
                bankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    state.EntityManager.GetComponentData<ShipLoadoutState>(shipEntity));

            float cannonScale = 1f;
            if (state.EntityManager.HasComponent<ShipWeaponConfig>(shipEntity))
            {
                float authored = state.EntityManager.GetComponentData<ShipWeaponConfig>(shipEntity).BulletScale;
                if (authored > 0.1f)
                    cannonScale = authored;
            }

            // --- Visual size from ram damage; finishing blows are a bigger boom ---
            // A positive override skips the cannon scale. The live ram path does not set one.
            float scaleMul;
            if (visualScaleOverride > 0f)
            {
                scaleMul = visualScaleOverride;
            }
            else
            {
                scaleMul = BulletVisualScale.ComputePerShotScale(
                    cannonScale,
                    asteroidDamage,
                    0f);
                if (healthAfter <= 0.01f)
                    scaleMul *= ShipComponentRammingSuggestions.RamKillImpactVisualScale;
            }

            int ownerNet = 0;
            if (state.EntityManager.HasComponent<GhostOwner>(shipEntity))
                ownerNet = state.EntityManager.GetComponentData<GhostOwner>(shipEntity).NetworkId;

            BulletNetNotify.SendRamAsteroidHit(
                ref ecb,
                hitPos,
                asteroidDamage,
                (byte)team,
                bankIndex,
                scaleMul,
                healthAfter,
                AsteroidLayoutSlot.Read(state.EntityManager, asteroid),
                ownerNet);
        }

        /// <summary>
        /// World XZ point on the asteroid hull facing the ship. Uses the PhysX contact normal
        /// and <see cref="BodyCollisionMath.GetAsteroidBodyRadiusWorld"/>.
        /// </summary>
        static float3 ComputeRamSurfaceHitPosition(
            ref SystemState state,
            Entity asteroid,
            float3 normalShipFromOther)
        {
            var lt = state.EntityManager.GetComponentData<LocalTransform>(asteroid);
            float3 pos = lt.Position;
            pos.y = 0f;

            float3 n = normalShipFromOther;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                n = new float3(0f, 0f, 1f);
            else
                n = math.normalize(n);

            float radius = BodyCollisionMath.GetAsteroidBodyRadiusWorld(lt.Scale);
            return pos + n * radius;
        }

        /// <summary>
        /// Applies ramming / grind hull damage to one ship and optionally stamps kill attribution.
        /// Cargo spilled this pulse spawns immediately as one world gem sized to
        /// <see cref="ShipDamageLogic.Result.GemsToExpel"/> (impact and 4 Hz grind share this path).
        /// </summary>
        /// <param name="damagerNetworkId">
        /// Attacker GhostOwner.NetworkId for ship-vs-ship; 0 for asteroid self-damage (no kill credit).
        /// </param>
        static void ApplyShipSelfDamage(
            ref SystemState state,
            ref ShipState ship,
            Entity shipEntity,
            float damage,
            float expulsionIntensity,
            Entity gemPrefab,
            float3 shipPos,
            float spawnServerTime,
            EntityCommandBuffer ecb,
            double now,
            int damagerNetworkId,
            float2 impulseXZ = default,
            float impulsePower = -1f,
            Entity sourceEntity = default)
        {
            if (damage <= 0.0001f || ship.IsDead)
                return;

            float health = ship.Health;
            float gems = ship.CurrentGems;
            bool isDead = ship.IsDead;

            // --- Hull then cargo ---
            // [TITAN-ORBIT] Hull absorbs first. Asteroid self-chips spill only the leftover
            // (damage past remaining HP) so a 10 HP hull hit for 100 loses 10 hull and
            // expels 90 gems, instead of swallowing the whole hit on the hull.
            bool asteroidSelf = damagerNetworkId == 0;
            var result = ShipDamageLogic.ApplyHullAndGemDamage(
                ref health,
                ref gems,
                ref isDead,
                CardEffectQuery.ScaleIncomingDamage(state.EntityManager, shipEntity, damage),
                ship.Team,
                TeamId.None,
                gemExpulsionPerHullDamage: ShipDamageLogic.ExcessDamageGemExpulsionPerHullDamage,
                isImmune: false,
                spillLeftoverDamageOnly: asteroidSelf);

            ship.Health = health;
            ship.CurrentGems = gems;
            ship.IsDead = isDead;

            float hullLost = -result.HealthDelta;
            if (hullLost > 0.0001f)
            {
                TeamId attackerTeam = TeamId.None;
                bool ram = false;
                if (damagerNetworkId > 0
                    && sourceEntity != Entity.Null
                    && state.EntityManager.Exists(sourceEntity)
                    && state.EntityManager.HasComponent<ShipState>(sourceEntity))
                {
                    attackerTeam = state.EntityManager.GetComponentData<ShipState>(sourceEntity).Team;
                    ram = true;
                }

                ShipHonorStatsLogic.RecordHullLoss(
                    state.EntityManager,
                    shipEntity,
                    damagerNetworkId,
                    ship.Team,
                    attackerTeam,
                    hullLost,
                    ram);
            }

            // Fixed-step ElapsedTime can already be older than the 3 second tractor
            // wait, so do not write LastHullDamageTime here. Hull regen stamps the
            // simulation clock from this flag. Cargo spilled after the hull is empty
            // still counts — grinding a rock keeps restarting the beam lockout.
            if ((result.AppliedHullDamage || result.GemsToExpel > 0.0001f) &&
                state.EntityManager.HasComponent<ShipVitalsState>(shipEntity))
            {
                var vitals = state.EntityManager.GetComponentData<ShipVitalsState>(shipEntity);
                vitals.DamageQuietPending = 1;
                state.EntityManager.SetComponentData(shipEntity, vitals);
            }

            // --- Kill attribution + death-impulse ---
            if (result.AppliedHullDamage || result.GemsToExpel > 0.0001f || result.BecameDead)
            {
                float power = impulsePower >= 0f ? impulsePower : damage;
                ShipMatchStatsLogic.SetLastDamager(
                    state.EntityManager,
                    shipEntity,
                    damagerNetworkId,
                    (float)now,
                    impulseXZ,
                    power,
                    sourceEntity);
            }

            if (result.GemsToExpel > 0.0001f)
            {
                // [TITAN-ORBIT] Stamp GhostOwner.NetworkId so this ship cannot reclaim spilled gems
                // until GemExplosionSettings.SelfPickupBlockSeconds elapses.
                int sourceNetworkId = 0;
                if (state.EntityManager.HasComponent<GhostOwner>(shipEntity))
                    sourceNetworkId = state.EntityManager.GetComponentData<GhostOwner>(shipEntity).NetworkId;

                // [TITAN-ORBIT] One gem per pulse/impact — value is this interval's expelled cargo.
                ShipGemExpulsion.SpawnFromDamage(
                    ecb,
                    gemPrefab,
                    shipPos,
                    result.GemsToExpel,
                    expulsionIntensity,
                    salt: (uint)(shipEntity.Index * 73856093) ^ (uint)(now * 1000.0),
                    spawnServerTime,
                    sourceNetworkId,
                    ShipGemExpulsion.ResolveSpillHullRadius(state.EntityManager, shipEntity));
            }
        }
    }
}

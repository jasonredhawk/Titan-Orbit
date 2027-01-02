using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [NETCODE] Core replicated ship vitals and economy state. Ghost — a networked entity copy
    /// replicated to all clients. Fields marked [GhostField] serialize over the network. Read by
    /// movement, combat, HUD, and orbit systems; written by server sim and RPC handlers.
    /// </summary>
    public struct ShipState : IComponentData
    {
        // --- Type members ---
        /// <summary>
        /// [TITAN-ORBIT] Current hull points. Hitting zero alone does not kill — death requires
        /// hull and <see cref="CurrentGems"/> both depleted (<see cref="TitanOrbit.Simulation.ShipDamageLogic"/>).
        /// Clamp (not Interpolate): floating damage reads this field. Interpolated Health
        /// shredded 2-HP turret hits into sub-1 fragments that PollShips dropped.
        /// Quantized to 0.1 so a regen tick is a small delta, not a raw float.
        /// </summary>
        [GhostField(Quantization = 10, Smoothing = SmoothingAction.Clamp)]
        public float Health;

        /// <summary>[TITAN-ORBIT] Maximum hull from chassis stats + attribute upgrades.</summary>
        [GhostField] public float MaxHealth;

        /// <summary>[TITAN-ORBIT] Team assignment; None until player picks a team at spawn.</summary>
        [GhostField] public TeamId Team;

        /// <summary>[TITAN-ORBIT] Upgrade ladder level (1 = starter chassis).</summary>
        [GhostField] public int ShipLevel;

        /// <summary>
        /// [TITAN-ORBIT] Upgrade-tree branch within <see cref="ShipLevel"/> (0-based).
        /// Ghosted on ShipState so clients rebuild the correct hull after moon-store purchases —
        /// <see cref="ShipLoadoutState.BranchIndex"/> alone was not baked on older ship ghosts and
        /// did not reliably replicate, so every client stayed on branch 0.
        /// </summary>
        [GhostField] public int BranchIndex;

        /// <summary>
        /// [TITAN-ORBIT] Bits of L1–L6 upgrade cards this player has already bought.
        /// Bit layout is <see cref="Data.OwnedShipLadder"/>. A set bit swaps back for
        /// free on any owned moon whose planet is at least the level of that
        /// hull. One uint keeps the ghost small. Titans are not stored here.
        /// </summary>
        [GhostField] public uint OwnedLadderMask;

        /// <summary>
        /// [TITAN-ORBIT] Which <see cref="Data.PlanetShipFamilyConfig"/> list index this ship is flying
        /// (0 = AstroEagle home family). Set to the docked planet's <c>ShipFamilyConfigIndex</c> when
        /// buying a hull at a captured neutral so stats / visuals / Orbit Menu match that family's tree —
        /// not always AstroEagle. Ghosted so clients resolve the same chassis as the server.
        /// </summary>
        [GhostField] public byte ShipFamilyConfigIndex;

        /// <summary>
        /// [TITAN-ORBIT] Hull-default <c>BulletVfxBank</c> category copied from the planet where
        /// this family was first taken (or the home world at team spawn). Family assets all
        /// default to Laserbolt (0); the planet roll is what the guns actually start on.
        /// Same-family upgrades and death respawn keep this stamp. B-key may cycle away via
        /// <c>ShipLoadoutState.RuntimeBulletIndex</c>, but ownership and chassis-swap reset
        /// come back to this index. Ghosted so clients own the same default gun.
        /// </summary>
        [GhostField] public byte HullBulletBankIndex;

        /// <summary>
        /// [TITAN-ORBIT] Gems currently stored in the ship cargo hold.
        /// Quantized to 0.1 so a scoop is a small delta, not a raw float.
        /// </summary>
        [GhostField(Quantization = 10)] public float CurrentGems;

        /// <summary>[TITAN-ORBIT] Maximum gem cargo from chassis + wing tractor stats.</summary>
        [GhostField] public float GemCapacity;

        /// <summary>
        /// [TITAN-ORBIT] Weapon energy pool; shots consume this (regen in ShipVitalsRegenSystem).
        /// Quantized to 0.1 so regen is a small delta, not a raw float.
        /// </summary>
        [GhostField(Quantization = 10)] public float CurrentEnergy;

        /// <summary>[TITAN-ORBIT] Maximum energy from chassis stats.</summary>
        [GhostField] public float MaxEnergy;

        /// <summary>[TITAN-ORBIT] Troop units aboard (troop transport gameplay).</summary>
        [GhostField] public int CurrentPeople;

        /// <summary>[TITAN-ORBIT] Troop cap aboard this hull.</summary>
        [GhostField] public int PeopleCapacity;

        /// <summary>
        /// [TITAN-ORBIT] Hull mass without cargo: final stats × <see cref="Data.StatMassRates"/>.
        /// Ghosted so both sides of a bump use one number. A client can miss another player's
        /// card or gear purchase, and a different mass would snap the ships back afterwards.
        /// <see cref="ShipStatApplySystem"/> copies it onto <see cref="ShipMotorConfig"/> there.
        /// 0 until the server first applies this ship's stats.
        /// Quantized to 0.1, the same step the server rounds to.
        /// </summary>
        [GhostField(Quantization = 10)] public float HullMass;

        /// <summary>
        /// [TITAN-ORBIT] True after hull and cargo are both empty; movement and weapons disabled until respawn.
        /// </summary>
        [GhostField] public bool IsDead;

        /// <summary>
        /// [TITAN-ORBIT] True when this player is out of the match: their team lost its capital, so
        /// the ship was destroyed and there is no legal respawn world. Ghosted so dedicated clients
        /// can show the personal game-over overlay and keep the wreckage for the rest of the match.
        /// Server never respawns an eliminated hull.
        /// </summary>
        [GhostField] public bool IsEliminated;

        /// <summary>[TITAN-ORBIT] True at spawn until RequestTeamCommand assigns a team.</summary>
        [GhostField] public bool AwaitingTeamSelection;

        /// <summary>
        /// [TITAN-ORBIT] OVERDRIVE energy lockout (predicted ghost field — client + server share it).
        /// Set when energy hits 0; cleared when Shift is released or energy reaches ≥25% MaxEnergy.
        /// Burst is active only while Shift+Thrust, energy &gt; 0, and this is false.
        /// Replaces the old non-ghosted Engaged latch that desynced bloom/speed.
        /// </summary>
        [GhostField] public bool OverdriveLockout;

        /// <summary>
        /// [TITAN-ORBIT] True while the OVERDRIVE burst is actually applying this tick
        /// (Shift + thrust, energy left, not locked out, not a MEGA). Ghosted so remote
        /// clients can tint nozzle smoke — <see cref="ShipInput"/> is owner commands,
        /// not a snapshot other players receive. Written by <see cref="ShipPhysicsDriveLogic"/>.
        /// </summary>
        [GhostField] public bool OverdriveBurstActive;

        /// <summary>
        /// Regular-ship weapon components are tracking the owner's aim point.
        /// On while Game Manager guns are Point and that point is in front of the
        /// nose, including while the move button is held and while the hull is
        /// gliding. Forward and a cursor behind the ship leave this false.
        /// MEGA hulls leave this false and use gunner slots.
        /// Ghosted so remote clients can yaw the weapon meshes; <see cref="ShipInput"/>
        /// is not on other players' snapshots.
        /// </summary>
        [GhostField] public bool ManualAimActive;

        /// <summary>
        /// World X of the aim point in the same unbounded space as the hull
        /// (<c>hull + AimPlanarDir × AimDistance</c>). Zero when <see cref="ManualAimActive"/> is false.
        /// </summary>
        [GhostField(Quantization = 10)] public float ManualAimWorldX;

        /// <summary>World Z paired with <see cref="ManualAimWorldX"/>.</summary>
        [GhostField(Quantization = 10)] public float ManualAimWorldZ;
    }

    /// <summary>
    /// [ECS/DOTS] Motor tuning derived from chassis stats + capacity tax. Not ghost-serialized —
    /// recomputed on server and client by <see cref="ShipStatApplyLogic"/> when level, branch,
    /// attributes, or equipment change. Read by movement job.
    /// <para>
    /// [TITAN-ORBIT] MaxSpeed / EngineThrust / RotationSpeed are <b>untaxed</b> chassis baselines.
    /// Drive applies the live mass tax from current gems/people + hull mass
    /// (<see cref="TitanOrbit.Data.ShipMobilityResolution"/>).
    /// EngineThrust stores acceleration (world units/s²), not force — no ×10 visibility, no F/m.
    /// ThrustEnergyDrainPerSecond is absolute OVERDRIVE energy/sec = sum over engines of
    /// ExtraSpeedEnergyDrain. OverdriveEnergyDrainMultiplier stays 1
    /// (rate already baked). Normal RMB thrust does not spend energy.
    /// </para>
    /// </summary>
    public struct ShipMotorConfig : IComponentData
    {
        /// <summary>
        /// [TITAN-ORBIT] Untaxed acceleration (world units/s²). Drive divides it by
        /// <c>1 + totalMass × accelSlowdownPerMass</c>, for Titans too.
        /// Field name kept for ghost/serialization stability.
        /// </summary>
        public float EngineThrust;

        /// <summary>[TITAN-ORBIT] Untaxed top speed (world units/s). Drive applies live mass tax.</summary>
        public float MaxSpeed;

        /// <summary>
        /// [TITAN-ORBIT] Untaxed top speed with Move Speed ability purchases at 0.
        /// Ship level, parts, and cards still count. Ram damage divides closing speed by
        /// this (after the same mass tax and territory as live cruise), so a stock
        /// full-cruise ram is 2× the chip and Move Speed purchases push it higher.
        /// Written by <see cref="ShipStatApplyLogic"/> next to <see cref="MaxSpeed"/>.
        /// </summary>
        public float BaseMaxSpeed;

        /// <summary>[TITAN-ORBIT] Untaxed turn rate (°/s) toward aim. Drive applies live mass tax.</summary>
        public float RotationSpeed;

        /// <summary>
        /// [TITAN-ORBIT] Space-brake deceleration magnitude (world units / sec²).
        /// Stamped from <c>ShipSpaceBrakeSettings</c> by stat apply. Drive copies the
        /// live asset on the main thread each tick so Inspector edits do not wait on a re-apply.
        /// This is before mass. Heavier ships stop with less of it.
        /// </summary>
        public float BrakeDeceleration;

        /// <summary>[PHYSICS] Baked stand-in hull mass while <see cref="HullMassReference"/> is still 0.</summary>
        public float Mass;

        /// <summary>[TITAN-ORBIT] How fast excess speed (recoil) bleeds off per second.</summary>
        public float RecoilDecayPerSecond;

        /// <summary>
        /// [PHYSICS] Hull mass without gems or people. The ship's final stats run through
        /// <see cref="Data.StatMassRates"/>. Mass tax, bounces, recoil, and orbit all add cargo
        /// to this one number. Clients take the server's value from <see cref="ShipState.HullMass"/>.
        /// </summary>
        public float HullMassReference;

        /// <summary>
        /// [TITAN-ORBIT] Summed family ramming power at the current ship level. Written by
        /// <see cref="ShipStatApplyLogic"/>; read by asteroid ram/grind damage on the server.
        /// </summary>
        public float RammingPower;

        /// <summary>
        /// [TITAN-ORBIT] Absolute energy spend per second while OVERDRIVE burst is active.
        /// Sum over engines of ExtraSpeedEnergyDrain (e.g. 2 = spend 2 energy/sec).
        /// Normal RMB thrust does not spend energy.
        /// </summary>
        public float ThrustEnergyDrainPerSecond;

        /// <summary>
        /// [TITAN-ORBIT] MaxSpeed × this while OVERDRIVE burst is active
        /// (<see cref="ShipOverdriveTuning.IsBurstActive"/>).
        /// Baked from engine ExtraSpeedPercent × family extraSpeedPercentMul (1 + p).
        /// </summary>
        public float OverdriveSpeedMultiplier;

        /// <summary>
        /// [TITAN-ORBIT] EngineThrust × this while OVERDRIVE burst is active (matches speed mul).
        /// </summary>
        public float OverdriveThrustMultiplier;

        /// <summary>
        /// [TITAN-ORBIT] Kept at 1 — absolute OD drain is already in
        /// <see cref="ThrustEnergyDrainPerSecond"/>. Legacy mul path left for ghost/bake safety.
        /// </summary>
        public float OverdriveEnergyDrainMultiplier;

        /// <summary>
        /// 1 = MEGA hull: skip the cargo + hull mass tax on speed and turn. Acceleration and
        /// brakes still get weaker with mass, the same as every other ship.
        /// Not ghosted — written by chassis apply on server and client.
        /// </summary>
        public byte SkipMassTax;
    }

    /// <summary>
    /// [TITAN-ORBIT] Code fallbacks + shared OVERDRIVE lockout / burst rules for motor, HUD, and scale.
    /// Live speed/drain come from engines × family bonuses baked onto <see cref="ShipMotorConfig"/>.
    /// Formula: speed = 1 + p; drain/sec = ExtraSpeedEnergyDrain (defaults p=0.75, drain=2).
    /// <para>
    /// Lockout hysteresis (one place for sim + presentation):
    /// Shift up → clear lockout; energy ≤ 0 → lockout; energy ≥ 25% MaxEnergy → clear lockout.
    /// Burst = Shift ∧ Thrust ∧ ¬orbit ∧ energy &gt; 0 ∧ ¬lockout.
    /// </para>
    /// </summary>
    public static class ShipOverdriveTuning
    {
        /// <summary>Fallback MaxSpeed multiplier for +75% (1.75).</summary>
        public static float SpeedMultiplier =>
            1f + ShipFamilyOverdriveAbility.DefaultExtraSpeedPercent;

        /// <summary>Fallback EngineThrust multiplier (same as speed).</summary>
        public static float ThrustMultiplier => SpeedMultiplier;

        /// <summary>Fallback absolute OD drain/sec (ExtraSpeedEnergyDrain default = 2).</summary>
        public static float DefaultEnergyDrainPerSecond =>
            ShipFamilyOverdriveAbility.DefaultExtraSpeedEnergyDrain;

        /// <summary>Legacy name — always 1; absolute drain lives on ThrustEnergyDrainPerSecond.</summary>
        public static float EnergyDrainMultiplier => 1f;

        /// <summary>
        /// Fraction of MaxEnergy required to clear lockout / (re)start OVERDRIVE after empty.
        /// </summary>
        public const float OverdriveEngageEnergyFraction = 0.25f;

        /// <summary>Absolute floor so tiny MaxEnergy pools still get hysteresis.</summary>
        public const float OverdriveEngageEnergyAbsoluteMin = 1f;

        /// <summary>Energy required to clear lockout and allow a new burst.</summary>
        public static float EngageEnergyThreshold(float maxEnergy) =>
            math.max(OverdriveEngageEnergyAbsoluteMin, maxEnergy * OverdriveEngageEnergyFraction);

        /// <summary>
        /// Updates <paramref name="lockout"/> from Shift + energy (call every fixed motor tick).
        /// Does not require thrust — lockout clears at ≥25% while Shift is held so the next
        /// thrust frame can burst immediately.
        /// </summary>
        /// <param name="shiftHeld"><see cref="ShipInput.Overdrive"/> (Shift alone).</param>
        /// <param name="currentEnergy">Current energy pool (may be mid-drain this tick).</param>
        /// <param name="maxEnergy">Ship MaxEnergy.</param>
        /// <param name="lockout"><see cref="ShipState.OverdriveLockout"/>.</param>
        public static void StepLockout(
            bool shiftHeld,
            float currentEnergy,
            float maxEnergy,
            ref bool lockout)
        {
            // --- Shift released: always allow a fresh engage later ---
            if (!shiftHeld)
            {
                lockout = false;
                return;
            }

            // --- Empty pool: block until regen hits the engage floor ---
            if (currentEnergy <= 0f)
            {
                lockout = true;
                return;
            }

            // --- Regen (or still above floor): clear lockout so burst can run ---
            if (currentEnergy >= EngageEnergyThreshold(maxEnergy))
                lockout = false;
        }

        /// <summary>
        /// True when OVERDRIVE burst should apply speed/thrust/drain and thruster bloom.
        /// Call <see cref="StepLockout"/> first in the motor so lockout matches this tick's energy.
        /// </summary>
        /// <param name="shiftHeld">Shift held.</param>
        /// <param name="thrustHeld">RMB thrust held.</param>
        /// <param name="useOrbit">Passive orbit motor owns this tick.</param>
        /// <param name="currentEnergy">Energy after lockout step (before or after drain — see motor).</param>
        /// <param name="lockout">Current <see cref="ShipState.OverdriveLockout"/>.</param>
        public static bool IsBurstActive(
            bool shiftHeld,
            bool thrustHeld,
            bool useOrbit,
            float currentEnergy,
            bool lockout)
        {
            return shiftHeld
                && thrustHeld
                && !useOrbit
                && currentEnergy > 0f
                && !lockout;
        }

        /// <summary>Resolves speed mul from motor, falling back to code default when unset (≤ 0).</summary>
        public static float ResolveSpeedMultiplier(in ShipMotorConfig motor) =>
            motor.OverdriveSpeedMultiplier > 0.01f
                ? motor.OverdriveSpeedMultiplier
                : SpeedMultiplier;

        /// <summary>Resolves thrust mul from motor, falling back to code default when unset (≤ 0).</summary>
        public static float ResolveThrustMultiplier(in ShipMotorConfig motor) =>
            motor.OverdriveThrustMultiplier > 0.01f
                ? motor.OverdriveThrustMultiplier
                : ThrustMultiplier;

        /// <summary>Resolves overdrive drain mul from motor (always ~1; absolute rate is on ThrustEnergyDrainPerSecond).</summary>
        public static float ResolveEnergyDrainMultiplier(in ShipMotorConfig motor) =>
            motor.OverdriveEnergyDrainMultiplier > 0.01f
                ? motor.OverdriveEnergyDrainMultiplier
                : EnergyDrainMultiplier;
    }

    /// <summary>
    /// [ECS/DOTS] Cannon stats for <see cref="BulletSimulationSystem"/>. Applied from chassis data;
    /// not individually ghost-serialized (clients infer from replicated ship level).
    /// </summary>
    public struct ShipWeaponConfig : IComponentData
    {
        /// <summary>
        /// [TITAN-ORBIT] Default max travel distance before a bullet expires with no impact VFX.
        /// Matches the original NGO-era design (~30 world units); bank range multipliers scale this.
        /// </summary>
        public const float DefaultBulletMaxDistance = 30f;

        /// <summary>[TITAN-ORBIT] Minimum seconds between shots (HUD / fallback — live fire uses per-mount FireRate).</summary>
        public float FireRate;

        /// <summary>[TITAN-ORBIT] Bullet speed in world units per second.</summary>
        public float BulletSpeed;

        /// <summary>
        /// [TITAN-ORBIT] Average damage per bullet across mounts (HUD / fallback).
        /// Live shots read each <see cref="ShipWeaponMountElement.FirePower"/>.
        /// </summary>
        public float BulletDamage;

        /// <summary>
        /// [TITAN-ORBIT] Average energy per barrel (HUD / fallback). Live spend uses each
        /// mount’s firePower via <see cref="ShipWeaponFireLogic"/>.
        /// </summary>
        public float EnergyCostPerShot;

        /// <summary>
        /// [UNITY] Bullet lifetime in seconds. Prefer distance cull; keep lifetime ≥ distance/speed
        /// so MaxDistance is the primary kill when the shot misses.
        /// </summary>
        public float BulletLifetime;

        /// <summary>
        /// [TITAN-ORBIT] Max travel distance before the bullet is removed with no hit/impact.
        /// Written from family <c>bulletRange</c> (ship-level scaled + <c>bulletRangeMul</c>);
        /// falls back to <see cref="DefaultBulletMaxDistance"/> (~30) when authored range is zero.
        /// </summary>
        public float BulletMaxDistance;

        /// <summary>[TITAN-ORBIT] Fallback muzzle offset when no weapon mount buffer exists.</summary>
        public float MuzzleOffset;

        /// <summary>[TITAN-ORBIT] Authored cannon bullet scale from WeaponConfig.</summary>
        public float BulletScale;

        /// <summary>[TITAN-ORBIT] Level-1 baseline damage for upgrade VFX growth.</summary>
        public float ReferenceBulletDamage;

        /// <summary>[TITAN-ORBIT] Level-1 baseline speed for upgrade VFX growth.</summary>
        public float ReferenceBulletSpeed;

        /// <summary>
        /// [TITAN-ORBIT] Hull-wide fire policy from <c>ShipFamilyDefinition.weaponFireMode</c>.
        /// Not ghosted — written by <see cref="ShipStatApplyLogic"/> on server and client apply paths.
        /// Consumed by <see cref="ShipWeaponFireLogic.TryPlanFire"/>.
        /// </summary>
        public ShipWeaponFireMode FireMode;
    }

    /// <summary>
    /// [ECS/DOTS] Regen rates from ship-family stats; applied server-side each tick by
    /// <see cref="ShipVitalsRegenSystem"/>.
    /// </summary>
    public struct ShipVitalsConfig : IComponentData
    {
        /// <summary>[TITAN-ORBIT] Hull regen per second when not in damage delay.</summary>
        public float HealthRegenPerSecond;

        /// <summary>[TITAN-ORBIT] Energy regen per second.</summary>
        public float EnergyRegenPerSecond;

        /// <summary>
        /// [TITAN-ORBIT] Seconds after hull damage before health regen resumes.
        /// Stamped from <see cref="TitanOrbit.Data.ShipVitalsSettings"/>; the regen system
        /// reads that asset live so Inspector edits apply on the next tick.
        /// </summary>
        public float HealthRegenDelayAfterDamage;
    }

    /// <summary>
    /// [ECS/DOTS] Server-only hull-regen memory. Not replicated — each machine
    /// keeps its own copy, and only the server copy is read by regen.
    /// </summary>
    public struct ShipVitalsState : IComponentData
    {
        /// <summary>
        /// [UNITY] Simulation <c>ElapsedTime</c> of the last hull or cargo loss.
        /// Hull regen stays off for <see cref="ShipVitalsSettings.healthRegenDelayAfterDamage"/>
        /// (1 second). Gem tractor beams stay off for
        /// <see cref="TitanOrbit.Simulation.ShipDamageQuietPeriod.TractorBeamDisableSeconds"/>
        /// (3 seconds). Each new hit restarts both. Hull-collider gem scoop ignores it.
        /// Not ghosted — the client stamps its own copy from replicated Health.
        /// Asteroid ram/grind must not write this from the fixed step; that clock can
        /// already be older than the tractor wait. They set <see cref="DamageQuietPending"/>.
        /// </summary>
        public double LastHullDamageTime;

        /// <summary>
        /// 1 when asteroid or ship ram/grind damaged this hull during the fixed step,
        /// including a cargo spill after hull points are already 0.
        /// <see cref="ShipHullRegenSystem"/> folds it into <see cref="LastHullDamageTime"/>
        /// on the simulation clock and clears it. Not ghosted.
        /// </summary>
        public byte DamageQuietPending;

        /// <summary>
        /// Hull points at the end of the last <see cref="ShipHullRegenSystem"/> pass.
        /// The next pass treats a drop from this value as a hit, even when the
        /// damage system forgot to stamp <see cref="LastHullDamageTime"/>.
        /// </summary>
        public float HealthAtLastRegenPass;

        /// <summary>
        /// 0 until the first regen pass stores <see cref="HealthAtLastRegenPass"/>.
        /// Stops a brand-new ship (sample still 0) from looking like it took damage.
        /// </summary>
        public byte HasHealthSample;

        /// <summary>
        /// Cargo at the last client damage-clock pass. A drop while hull points are
        /// already empty still counts (asteroid grind spilling gems). The server
        /// clock uses <see cref="DamageQuietPending"/> instead. Not ghosted.
        /// </summary>
        public float GemsAtLastSample;

        /// <summary>0 until the client clock has stored <see cref="GemsAtLastSample"/>.</summary>
        public byte HasGemSample;
    }

    /// <summary>
    /// [ECS/DOTS] Energy-queue cursor for multi-cannon fire.
    /// Per-barrel cooldowns live on <see cref="ShipWeaponMountElement.FireCooldown"/>.
    /// <see cref="NextMountIndex"/> is which projectile square may spend energy when the
    /// hull pool cannot pay every armed barrel. That index is ghosted so the arsenal
    /// paints the charging chip. The other fields stay server-local.
    /// </summary>
    public struct ShipWeaponState : IComponentData
    {
        /// <summary>
        /// Seconds left until the current arsenal square finishes energizing.
        /// Counts down only while Fire is held. The shot waits for this and for
        /// enough energy, then the cursor steps and this clock restarts on the next square.
        /// </summary>
        public float FireCooldown;

        /// <summary>
        /// Full energize time of the square now charging (<c>shot cost / regen</c>).
        /// The arsenal bar is <c>1 - FireCooldown / ChargeDuration</c>. Zero means
        /// this square has not started a charge yet.
        /// </summary>
        public float ChargeDuration;

        /// <summary>
        /// [TITAN-ORBIT] Which barrel’s square is charging. After it fires, this
        /// steps to the next armed projectile and wraps from the last weapon to the first.
        /// A full pool resets it to the first projectile so the next short cycle starts there.
        /// </summary>
        [GhostField]
        public int NextMountIndex;

        /// <summary>
        /// Mount that fired last. The energize cursor already stepped to the next
        /// square when the shot was taken, so this is not used to skip a chip.
        /// −1 means nobody has fired yet this hold.
        /// </summary>
        public int LastFiredMountIndex;
    }

    /// <summary>
    /// Gameplay flight velocity. The motor and the shared tick read and write this.
    /// Ghost-serialized so the client uses the same speed the server computed.
    /// <see cref="PhysicsVelocity"/> stays zero so Unity Physics does not move the hull.
    /// </summary>
    public struct ShipKinematics : IComponentData
    {
        /// <summary>[ECS/DOTS] Linear velocity; quantized for network bandwidth.</summary>
        [GhostField(Quantization = 1000)]
        public float3 Velocity;

        /// <summary>
        /// The part of <see cref="Velocity"/> that came from bullet hits and mines. The flight
        /// step fades it by itself, so thrust, brakes, and top speed cannot cancel a hit.
        /// Anything that sets a new velocity (a bounce, a respawn) has to clear it.
        /// </summary>
        [GhostField(Quantization = 1000)]
        public float3 HitPush;

        /// <summary>
        /// Planar formation heading (unit XZ, y unused) shared by parked troops and
        /// equipment drones. Ghosted so a yaw lags the same on every peer. Zero = nose.
        /// </summary>
        [GhostField(Quantization = 1000)]
        public float3 FormationHeading;

        /// <summary>
        /// Planar formation center shared by parked troops and equipment drones.
        /// Ghosted so a move lags the same on every peer.
        /// </summary>
        [GhostField(Quantization = 1000)]
        public float3 FormationOrigin;

        /// <summary>
        /// 1 after <see cref="FormationOrigin"/> has been placed on the hull.
        /// 0 snaps the pack onto the ship (spawn, death, turret stow) instead of
        /// easing in from the world origin.
        /// </summary>
        [GhostField]
        public byte FormationCenterSeeded;

        /// <summary>
        /// How many times another ship has really hit this one. Wraps at 255. A bounce lands on a
        /// slightly different tick on the client and the server, so the client compares this
        /// number to tell whether a server state already holds a bounce it has shown.
        /// </summary>
        [GhostField]
        public byte ShipHits;

        /// <summary>Network id of the ship in the last <see cref="ShipHits"/>. 0 until the first.</summary>
        [GhostField]
        public int LastShipHitBy;

        /// <summary>
        /// Yaw the flight step added this tick, in radians. The contact solve of the same tick
        /// reads it to work out how hard the turning hull presses on what it touches. Written
        /// again every tick, so it is not sent.
        /// </summary>
        public float TurnStep;
    }

    /// <summary>[ECS/DOTS] Marker — entity is a player or AI starship (used in queries across all ship systems).</summary>
    public struct ShipTag : IComponentData { }

    /// <summary>
    /// [NETCODE] Client-only tag on the connection-owned ship. Used by input and presentation systems
    /// to find "my ship" without scanning GhostOwner every frame in MonoBehaviour code.
    /// </summary>
    public struct LocalPlayerShipTag : IComponentData { }
}

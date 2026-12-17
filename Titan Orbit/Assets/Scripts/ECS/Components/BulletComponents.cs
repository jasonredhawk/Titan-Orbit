using TitanOrbit.Data;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] Server-authoritative bullet simulation state stored in a singleton buffer on the
    /// entity tagged with <see cref="ActiveBulletsTag"/>. Each element is one live projectile advanced
    /// by <see cref="BulletSimulationSystem"/>. Not ghost-replicated — clients see tracers from
    /// <see cref="BulletSpawnRpc"/> / <see cref="BulletVfxBridge"/> (see <c>BulletVfxDriver</c>).
    /// </summary>
    public struct BulletElement : IBufferElementData
    {
        // --- Type members ---
        /// <summary>[ECS/DOTS] Logical toroidal position this tick (ECS sim space).</summary>
        public float3 Position;

        /// <summary>[ECS/DOTS] World-units-per-second velocity vector on the XZ plane.</summary>
        public float3 Velocity;

        /// <summary>
        /// [TITAN-ORBIT] Maximum travel distance before despawn.
        /// Metric: Euclidean path length summed from per-tick <c>|vel|*dt</c> steps on unbounded
        /// flight (not toroidal wrap distance). Planetary defense uses
        /// <c>PlanetaryDefenseAimMath.ComputeBulletMaxDistance</c> (engage range, or longer when
        /// the lead intercept sits past acquisition — otherwise fleeing/crossing ships were culled).
        /// </summary>
        public float MaxDistance;

        /// <summary>
        /// [UNITY] Seconds until automatic despawn.
        /// [TITAN-ORBIT] When ≤ 0, lifetime cull is disabled — only <see cref="MaxDistance"/>
        /// (and hits) end the shot. Planetary defense uses 0; ship guns keep a positive timer.
        /// </summary>
        public float Lifetime;

        /// <summary>[TITAN-ORBIT] Damage applied on hit (ships, moons, asteroids).</summary>
        public float Damage;

        /// <summary>[NETCODE] Shooter's network id for kill attribution and friendly-fire rules.</summary>
        public int OwnerNetworkId;

        /// <summary>[TITAN-ORBIT] Shooter team as byte (cast to <see cref="Core.TeamId"/>).</summary>
        public byte OwnerTeam;

        /// <summary>[TITAN-ORBIT] Monotonic shot id for client VFX deduplication.</summary>
        public uint Sequence;

        /// <summary>[TITAN-ORBIT] Distance traveled since spawn (Euclidean step sum on unbounded flight).</summary>
        public float Traveled;

        /// <summary>[UNITY] Seconds since spawn.</summary>
        public float Age;

        /// <summary>[TITAN-ORBIT] <see cref="BulletVfxBank"/> category for spawn/hit VFX (from loadout).</summary>
        public int BankIndex;

        /// <summary>[TITAN-ORBIT] Per-shot visual scale carried to impact VFX.</summary>
        public float ScaleMultiplier;

        /// <summary>
        /// Fire Power Extra Levels on the shooter at fire time:
        /// <c>shipLevel + Fire Power purchases</c>. Scales bank abilities.
        /// Fighter and mining drones stamp the same count as a scale-1 gun.
        /// </summary>
        public int FirePowerExtraLevels;

        /// <summary>
        /// Gameplay strength vs the same authored bullet type. Ship, planetary defense,
        /// and fighter / mining drones use 1 (drones via
        /// <c>DroneSwarmLogic.DroneFirePowerScale</c>) so burn, heal, pull, and blast
        /// match that bullet type. 0 is treated as 1. Visual scale is separate
        /// (<see cref="ScaleMultiplier"/>).
        /// </summary>
        public float StrengthScale;

        /// <summary>
        /// [TITAN-ORBIT] Collision / damage mask. Ship guns use <see cref="BulletDamageFilter.Everything"/>;
        /// mining drones use <see cref="BulletDamageFilter.AsteroidsOnly"/>; fighters use
        /// <see cref="BulletDamageFilter.ShipsOnly"/>; planetary defense uses
        /// <see cref="BulletDamageFilter.ShipsAndTransports"/> (aim ships/transports;
        /// rocks and drones in the beam still collide).
        /// </summary>
        public BulletDamageFilter DamageFilter;

        /// <summary>
        /// [TITAN-ORBIT] 1 = store homing rocket. Each tick steers toward the closest enemy
        /// ship or turret at <see cref="TurnSpeedDeg"/>. 0 = straight gun / drone / PD shot.
        /// </summary>
        public byte Homing;

        /// <summary>Max yaw rate in degrees per second while <see cref="Homing"/> is set.</summary>
        public float TurnSpeedDeg;

        /// <summary>
        /// Toroidal search radius. Closest enemy ship or turret inside this bubble is locked.
        /// Empty bubble = fly straight. 0 is sanitized to a positive default (never whole-map).
        /// </summary>
        public float AcquireRange;

        /// <summary>
        /// Last raw lock point (the chosen target's current position). Sticky targeting
        /// uses this — never a lagged/smoothed point, or the rocket can turn back toward
        /// a ship it already passed.
        /// </summary>
        public float3 HomingLockPos;

        /// <summary>1 when <see cref="HomingLockPos"/> is a live lock.</summary>
        public byte HomingHasLock;

        /// <summary>
        /// Planet ghost id for planetary-defense shots. 0 for ship guns / rockets.
        /// Server-only — this buffer is not ghosted.
        /// </summary>
        public int SourceGhostId;

        /// <summary><see cref="DeathVfxSourceKind"/> hint (Turret on PD pads). 0 = infer at hit.</summary>
        public byte SourceKind;

        /// <summary>
        /// Muzzle / pad XZ at fire time. Planetary-defense shots stamp the turret so the
        /// death camera can frame the gun instead of the planet. Zero for ship guns.
        /// </summary>
        public float2 SourceOriginXZ;
    }

    /// <summary>
    /// [ECS/DOTS] One-shot spawn notification written by <see cref="BulletSimulationSystem"/> and
    /// consumed by <see cref="BulletPresentationSystem"/> to create cosmetic tracer entities.
    /// </summary>
    public struct BulletSpawnEventElement : IBufferElementData
    {
        /// <summary>[ECS/DOTS] Muzzle world position at fire time.</summary>
        public float3 SpawnPosition;

        /// <summary>[ECS/DOTS] Initial bullet velocity.</summary>
        public float3 Velocity;

        /// <summary>
        /// [UNITY] Tracer lifetime in seconds.
        /// [TITAN-ORBIT] ≤ 0 = distance-only (no age cull); see <see cref="BulletElement.Lifetime"/>.
        /// </summary>
        public float Lifetime;

        /// <summary>
        /// [TITAN-ORBIT] Max travel distance for cosmetic tracer (Euclidean path sum, same as sim).
        /// </summary>
        public float MaxDistance;

        /// <summary>[TITAN-ORBIT] Display damage value (cosmetic; server sim owns real damage).</summary>
        public float Damage;

        /// <summary>[TITAN-ORBIT] Shooter team for tracer color.</summary>
        public byte OwnerTeam;

        /// <summary>[TITAN-ORBIT] Shot sequence for VFX deduplication.</summary>
        public uint Sequence;

        /// <summary>[TITAN-ORBIT] Index into weapon VFX bank for muzzle/tracer style.</summary>
        public int BankIndex;

        /// <summary>[TITAN-ORBIT] Authored scale multiplier for tracer mesh.</summary>
        public float ScaleMultiplier;
    }

    /// <summary>
    /// [ECS/DOTS] Hit notification for client VFX (impact sparks). Written when a cosmetic tracer
    /// intersects geometry in presentation systems.
    /// </summary>
    public struct BulletHitEventElement : IBufferElementData
    {
        /// <summary>[ECS/DOTS] World position of impact.</summary>
        public float3 HitPosition;

        /// <summary>[TITAN-ORBIT] Damage value for impact VFX intensity.</summary>
        public float Damage;

        /// <summary>[TITAN-ORBIT] Shooter team for impact color.</summary>
        public byte OwnerTeam;

        /// <summary>[TITAN-ORBIT] Index into weapon VFX bank for impact style.</summary>
        public int BankIndex;

        /// <summary>[TITAN-ORBIT] Authored scale multiplier for impact VFX.</summary>
        public float ScaleMultiplier;
    }

    /// <summary>
    /// [ECS/DOTS] Tag on the singleton entity that owns all bullet buffers. Required by bullet sim
    /// and presentation systems to find the active bullet collection.
    /// </summary>
    public struct ActiveBulletsTag : IComponentData { }

    /// <summary>
    /// [HYBRID] Marks a tracer entity whose positions are already in client display/world space
    /// (not logical ECS toroidal space). Used by hybrid VFX bridges.
    /// </summary>
    public struct BulletTracerDisplaySpace : IComponentData { }

    /// <summary>
    /// [ECS/DOTS] Cosmetic bullet tracer — presentation-only entity advanced by tracer update systems.
    /// Does not deal authoritative damage; server sim uses <see cref="BulletElement"/>.
    /// </summary>
    public struct BulletTracerState : IComponentData
    {
        /// <summary>[ECS/DOTS] Current tracer position.</summary>
        public float3 Position;

        /// <summary>[ECS/DOTS] Spawn position for trail rendering.</summary>
        public float3 SpawnPosition;

        /// <summary>[ECS/DOTS] Tracer velocity.</summary>
        public float3 Velocity;

        /// <summary>
        /// [UNITY] Seconds until tracer despawns.
        /// [TITAN-ORBIT] May be +∞ when spawn Lifetime was ≤ 0 (distance-only PD shots).
        /// </summary>
        public float RemainingLifetime;

        /// <summary>[TITAN-ORBIT] Max distance before tracer despawn (Euclidean path sum).</summary>
        public float MaxDistance;

        /// <summary>[UNITY] Base tracer mesh scale.</summary>
        public float Scale;

        /// <summary>[TITAN-ORBIT] Authored scale multiplier from weapon config.</summary>
        public float ScaleMultiplier;

        /// <summary>[TITAN-ORBIT] Display damage for VFX sizing.</summary>
        public float Damage;

        /// <summary>[TITAN-ORBIT] Shooter team for color.</summary>
        public byte OwnerTeam;

        /// <summary>[TITAN-ORBIT] VFX bank index for tracer style.</summary>
        public int BankIndex;
    }
}

using TitanOrbit.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] Query filter tag — server ghost people-transport projectile (combat / delivery).
    /// Client float VFX uses <see cref="PeopleTransportPresentationTag"/> instead (RPC / VFX bridge).
    /// </summary>
    public struct PeopleTransportTag : IComponentData { }

    /// <summary>
    /// Server-only in-flight people transport (combat + delivery). Not a ghost — clients Instantiates
    /// VFX from <see cref="PeopleTransportSpawnRpc"/> (including late-join catch-up) and magnet
    /// toward the live ship. End-of-life is <see cref="PeopleTransportPoseRpc"/> (Consumed / Destroyed / Returned).
    /// Bullet hits use this entity’s <see cref="Unity.Transforms.LocalTransform"/> on the server.
    /// </summary>
    public struct PeopleTransportState : IComponentData
    {
        // --- Type members ---
        /// <summary>
        /// Matches <see cref="PeopleTransportSpawnRpc.Sequence"/> so clients can apply pose/end RPCs
        /// to the correct VFX flight.
        /// </summary>
        public uint Sequence;

        /// <summary>[TITAN-ORBIT] Population units remaining in this transport capsule.</summary>
        public float Amount;

        /// <summary>[TITAN-ORBIT] Hull points — transport can be shot down mid-flight.</summary>
        public float Health;

        /// <summary>[ECS/DOTS] World-units-per-second velocity on the XZ plane.</summary>
        public float3 Velocity;

        /// <summary>[ECS/DOTS] Toroidal spawn position for trail VFX and min-travel checks.</summary>
        public float3 SpawnPosition;

        /// <summary>NetworkTime seconds when this hop spawned (closed-form t = now − this).</summary>
        public float SpawnTime;

        /// <summary>[TITAN-ORBIT] Target cruise speed in world units per second.</summary>
        public float CruiseSpeed;

        /// <summary>
        /// Destination ship network id; 0 when transport is unload (planet-bound).
        /// </summary>
        public int TargetShipNetworkId;

        /// <summary>[TITAN-ORBIT] Source planet <see cref="PlanetState.PlanetId"/>.</summary>
        public int SourcePlanetId;

        /// <summary>
        /// Destination planet <see cref="PlanetState.PlanetId"/>.
        /// <see cref="PeopleTransportConstants.SpaceDropPlanetId"/> (-1) is not a planet:
        /// the sphere was dropped in open space and rests at <see cref="AdriftAnchor"/>.
        /// </summary>
        public int TargetPlanetId;

        /// <summary>Source ship network id when launched from a ship cargo hold.</summary>
        public int SourceShipNetworkId;

        /// <summary>[TITAN-ORBIT] 1 = loading population from planet onto ship; 0 = unloading toward target.</summary>
        public byte IsLoad;

        /// <summary>[TITAN-ORBIT] Owning team as byte (cast to <see cref="TeamId"/>).</summary>
        public byte Team;

        /// <summary>
        /// Escort seat this hop homes on. A new load parks here on consume.
        /// A merge load homes on the parked capsule it joins and does not own the seat.
        /// Unload hops launch from this seat.
        /// </summary>
        public byte SeatId;

        /// <summary>
        /// 1 when this load reserved a new in-flight seat. Abort and shot-down
        /// must free that seat. 0 when the hop is joining a parked capsule —
        /// removing <see cref="SeatId"/> would delete the escort it is flying into.
        /// </summary>
        public byte OwnsSeat;

        /// <summary>
        /// Crew committed ahead of this load when its seat was chosen: people
        /// already aboard plus earlier planet→ship hops. The next sphere uses a
        /// higher total, so it does not chase a capsule those hops are about to
        /// fill. Shrinks when an earlier hop is shot down or sent home.
        /// </summary>
        public int SeatClaimPeople;

        /// <summary>
        /// Planet <see cref="PlanetState.Ownership"/> when this unload launched.
        /// Capture flips ownership and recalls leftover hops to the source ship.
        /// </summary>
        public byte TargetOwnerAtSpawn;

        /// <summary>
        /// 1 after the hop turned around (load → source planet, unload → source ship).
        /// </summary>
        public byte Returning;

        /// <summary>
        /// 1 once this unload has been far enough from its slot that coming home
        /// is a real rejoin, not the spawn frame.
        /// </summary>
        public byte ReturnArmed;

        /// <summary>Drone-style offset from the current home (slot or planet anchor).</summary>
        public float3 FormationOffset;

        /// <summary>Offset-space velocity. World speed is derived after each step.</summary>
        public float3 FormationVelocity;

        /// <summary>Previous home used to cancel slot motion while a target is held.</summary>
        public float3 FormationPrevIdle;

        /// <summary>1 after the offset has been seeded so the sphere does not teleport.</summary>
        public byte FormationReady;

        /// <summary>
        /// <see cref="PeopleTransportEscortLogic.TroopAnchorSlot"/> or
        /// <see cref="PeopleTransportEscortLogic.TroopAnchorPlanet"/>.
        /// A change rebases the offset so the world position stays continuous.
        /// </summary>
        public byte FormationAnchor;

        /// <summary>
        /// World XZ where a hold-X or death-released space drop comes to rest. Wrapped
        /// into the map rectangle. Ignored for planet hops (<see cref="TargetPlanetId"/> ≥ 0).
        /// </summary>
        public float3 AdriftAnchor;

        /// <summary>
        /// Hop-clock seconds when <see cref="SourceShipNetworkId"/> may scoop this pod.
        /// Other friendly hulls may scoop as soon as they overlap it. Enemy hulls may
        /// scoop only after <see cref="PeopleTransportConstants.TroopDropTeamBoundSeconds"/>.
        /// </summary>
        public float AdriftScoopReadyTime;

        /// <summary>
        /// Server-only elapsed time of the last HP drop. Friendly-orbit regen waits
        /// this out. Not replicated — parked seats publish HP on
        /// <see cref="PeopleEscortVitalElement.Health"/>.
        /// </summary>
        public double LastHealthDropTime;

        /// <summary>Server-only HP at the end of the previous regen pass.</summary>
        public float HealthAtLastRegenPass;

        /// <summary>1 after <see cref="HealthAtLastRegenPass"/> has been written once.</summary>
        public byte HasHealthRegenSample;
    }

    /// <summary>
    /// Status byte on <see cref="PeopleTransportPoseRpc"/> — client VFX lifecycle.
    /// </summary>
    public static class PeopleTransportPoseStatus
    {
        /// <summary>Unused for voyage orbs. Load hops magnet locally; do not stream Active poses.</summary>
        public const byte Active = 0;

        /// <summary>
        /// Active pose with <c>Velocity.y</c> set to this value is a seat change, not a
        /// position snap. <c>Position.y</c> is <c>seatId + 1</c>. Clients must not flatten
        /// that Y before the VFX driver reads it.
        /// </summary>
        public const float SeatRetargetVelocityY = -2f;

        /// <summary>Delivered to the intended target (ship for load, planet for unload).</summary>
        public const byte Consumed = 1;

        /// <summary>Shot down or aborted — client despawns without +N.</summary>
        public const byte Destroyed = 2;

        /// <summary>
        /// Hop refunded to its origin (load → source planet, unload → source ship).
        /// Client shows +N on that origin, never on the aborted destination.
        /// </summary>
        public const byte Returned = 3;
    }

    /// <summary>
    /// [HYBRID] Client-local (non-ghost) tag for cosmetic people-transport floats.
    /// Created from <see cref="PeopleTransportSpawnRpc"/> / in-process VFX bridge — never waits on GhostSpawn.
    /// </summary>
    public struct PeopleTransportPresentationTag : IComponentData { }

    /// <summary>
    /// [HYBRID] Presentation-only flight state on the client. Magnet-steered by
    /// <c>PeopleTransportVisualSyncSystem</c>; drawn by <c>EcsWorldVisualizer</c>.
    /// </summary>
    public struct PeopleTransportPresentation : IComponentData
    {
        /// <summary>Population amount (visual scale).</summary>
        public float Amount;

        /// <summary>Current planar velocity.</summary>
        public float3 Velocity;

        /// <summary>Spawn position (for min-travel before arrive despawn).</summary>
        public float3 SpawnPosition;

        /// <summary>Baked destination from server (always valid for magnet).</summary>
        public float3 TargetPosition;

        /// <summary>Cruise speed for magnet steering.</summary>
        public float CruiseSpeed;

        /// <summary>Load destination ship network id (optional live retarget).</summary>
        public int TargetShipNetworkId;

        /// <summary>1 = load, 0 = unload.</summary>
        public byte IsLoad;

        /// <summary>Team tint byte.</summary>
        public byte Team;

        /// <summary>Seconds until auto-despawn (cosmetic lifetime).</summary>
        public float RemainingLifetime;

        /// <summary>Dedupe key from server spawn sequence.</summary>
        public uint Sequence;
    }

    /// <summary>
    /// Ghosted troop-escort seats on the starship (≤12). Pose is derived
    /// (<c>EvaluateEscortSwarmPose</c> + lagged <c>ShipKinematics.FormationHeading</c> /
    /// <c>FormationOrigin</c>, the same frame equipment drones use); only HP / amount / in-flight travel on the wire.
    /// Sent to predicted owners too — otherwise the local ship never sees parked escorts
    /// after a load hop is consumed (Same as equipment / drones).
    /// </summary>
    [InternalBufferCapacity(16)]
    public struct PeopleEscortVitalElement : IBufferElementData
    {
        [GhostField] public byte SeatId;

        /// <summary>
        /// Combat hull points. Full is 4 per person, so a Titan seat of 115 people holds
        /// 460. This was a byte once: every seat past 63 people stuck at 255 and its bar
        /// could never fill. Write it through <c>PeopleTransportEscortLogic.PackSeatHealth</c>.
        /// </summary>
        [GhostField] public ushort Health;

        [GhostField] public byte Amount;
        [GhostField] public byte InFlight;
    }

    /// <summary>
    /// Server-only quiet-period sample for one escort seat. Not ghosted — a damage
    /// timestamp on the wire would dirty the ship ghost every hit. Regen itself
    /// publishes through <see cref="PeopleEscortVitalElement.Health"/>.
    /// </summary>
    [InternalBufferCapacity(16)]
    public struct PeopleEscortRegenSample : IBufferElementData
    {
        public byte SeatId;
        public byte HasSample;
        public float HealthAtLastPass;
        public double LastDamageTime;
    }
}

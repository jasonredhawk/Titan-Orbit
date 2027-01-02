using TitanOrbit.Core;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>Minimap icon category for ECS-synced world blips.</summary>
    public enum MinimapBlipKind
    {
        // --- World entity categories for minimap icons ---
        Ship,
        Planet,
        HomePlanet,
        Asteroid,
        GemMoon,
    }

    /// <summary>
    /// Hidden world-space anchor used as a blip key for ECS entities on the minimap.
    /// <see cref="MinimapEcsEntitySync"/> creates/updates these from ghost state; blip
    /// renderers read Kind, Team, IsMega, chassis, cargo, and match stats for icon shape and badges.
    /// [HYBRID] bridge between ECS entities and UGUI/minimap presentation — does not drive simulation.
    /// </summary>
    public sealed class MinimapBlipAnchor : MonoBehaviour
    {
        // --- Blip classification ---
        /// <summary>Which minimap sprite/layout to use.</summary>
        public MinimapBlipKind Kind;

        /// <summary>Team tint for ships and owned planets.</summary>
        public TeamId Team;

        /// <summary>True when ship ghost is in death state.</summary>
        public bool IsDead;

        /// <summary>True for the local player's ship blip.</summary>
        public bool IsLocalPlayer;

        /// <summary>
        /// True while this hull is a purchased MEGA (from <c>MegaShipState.IsMega</c>).
        /// Minimap draws a solid team-color triangle instead of
        /// the regular X so every client can spot capital ships without opening a nameplate.
        /// </summary>
        public bool IsMega;

        /// <summary>True when player has not picked a team yet.</summary>
        public bool AwaitingTeamSelection;

        // --- Ship identity (for silhouette lookup) ---
        /// <summary>[TITAN-ORBIT] Upgrade ladder level from <c>ShipState.ShipLevel</c>.</summary>
        public int ShipLevel;

        /// <summary>[TITAN-ORBIT] Branch within the level from <c>ShipState.BranchIndex</c>.</summary>
        public int BranchIndex;

        /// <summary>
        /// [TITAN-ORBIT] Catalog index of a Titan hull (<c>MegaShipState.CatalogIndex</c>).
        /// Meaningful only when <see cref="IsMega"/> is true — index 0 is a real Titan.
        /// The leaderboard uses this to print that hull's name.
        /// </summary>
        public ushort MegaCatalogIndex;

        /// <summary>
        /// [TITAN-ORBIT] True after a live ghost or a scoreboard packet copied branch, family,
        /// and Titan index. A position-only packet has level and the Titan flag, but not which
        /// hull, so the leaderboard shows the level alone until this is set.
        /// </summary>
        public bool HullIdentityKnown;

        /// <summary>
        /// [TITAN-ORBIT] Index into <c>PlanetShipFamilyConfig.families</c>.
        /// Ships copy <c>ShipState.ShipFamilyConfigIndex</c>; planets copy
        /// <c>PlanetState.ShipFamilyConfigIndex</c> so the minimap hover tip can name the family.
        /// </summary>
        public byte ShipFamilyConfigIndex;

        /// <summary>
        /// [TITAN-ORBIT] <c>BulletVfxBank</c> category. Planets copy
        /// <c>PlanetState.BulletBankIndex</c>. Ships copy <c>ShipState.HullBulletBankIndex</c>
        /// when <see cref="HullGunKnown"/> is set. The leaderboard prints that gun
        /// beside the pilot name.
        /// </summary>
        public byte BulletBankIndex;

        /// <summary>
        /// True after a live ship ghost copied <c>HullBulletBankIndex</c>. Roster
        /// packets do not carry the gun, so the leaderboard omits it until then.
        /// </summary>
        public bool HullGunKnown;

        // --- Ship vitals / cargo (live hold — not match scores) ---
        /// <summary>[TITAN-ORBIT] Current hull points (<c>ShipState.Health</c>).</summary>
        public float Health;

        /// <summary>[TITAN-ORBIT] Max hull (<c>ShipState.MaxHealth</c>).</summary>
        public float MaxHealth;

        /// <summary>
        /// [TITAN-ORBIT] Live gem count copied from the ghost this blip tracks.
        /// Ships: cargo in the hold (<c>ShipState.CurrentGems</c>).
        /// Planets and home worlds: the surface reservoir (<c>PlanetState.CurrentGems</c>),
        /// which the leaderboard gem bar reads. The cap is not stored here — it comes from
        /// this world's level and body scale via <c>EcsGameBridge.GetPlanetLevelGemCap</c>.
        /// </summary>
        public float CurrentGems;

        /// <summary>[TITAN-ORBIT] Max gem cargo (<c>ShipState.GemCapacity</c>).</summary>
        public float GemCapacity;

        /// <summary>[TITAN-ORBIT] Troops currently aboard (<c>ShipState.CurrentPeople</c>).</summary>
        public int CurrentPeople;

        /// <summary>[TITAN-ORBIT] Troop cap (<c>ShipState.PeopleCapacity</c>).</summary>
        public int PeopleCapacity;

        // --- Match-long scores (ghosted ShipMatchStats) ---
        /// <summary>[TITAN-ORBIT] Cumulative kills this match.</summary>
        public int Kills;

        /// <summary>[TITAN-ORBIT] Cumulative gems deposited this match.</summary>
        public int GemsDeposited;

        /// <summary>[TITAN-ORBIT] Cumulative troops delivered this match.</summary>
        public int PeopleDelivered;

        /// <summary>[TITAN-ORBIT] Cumulative gems given away that teammates then used.</summary>
        public int GemsShared;

        /// <summary>
        /// [TITAN-ORBIT] Ghosted match score. Gems and troops add points; an enemy kill
        /// moves half of this value to the killer and leaves this ship with the other half.
        /// </summary>
        public int Score;

        /// <summary>
        /// [TITAN-ORBIT] Yaw in degrees around world Y from <c>LocalTransform.Rotation</c>,
        /// used to rotate the ship silhouette so facing is readable on the minimap.
        /// </summary>
        public float YawDegrees;

        /// <summary>
        /// [NETCODE] Owner <c>GhostOwner.NetworkId</c> — stable tie-break for top-of-team badges.
        /// </summary>
        public int OwnerNetworkId;

        /// <summary>
        /// [NETCODE] Spawned-bot job mask from <c>BotAiFocus.Mask</c>. 0 means the
        /// classic four jobs. Player hulls stay 0. The leaderboard paints this;
        /// it does not gather ship entities itself.
        /// </summary>
        public byte AiFocus;

        // --- Planet / body stats for label and scale ---
        /// <summary>Planet level for ring/label display (also = defense slot count when owned).</summary>
        public int PlanetLevel;

        /// <summary>
        /// [TITAN-ORBIT] Bit <c>i</c> set when planetary-defense slot <c>i</c> has an active turret
        /// (<c>TurretLevel &gt; 0</c>). Minimap draws a filled dot for set bits and a ring for empty pads.
        /// </summary>
        public byte DefenseTurretBuiltMask;

        /// <summary>Rounded population for planet blip label.</summary>
        public int Population;

        /// <summary>World body radius scale for blip size.</summary>
        public float BodySize;

        /// <summary>Stable planet id for connection lines UI.</summary>
        public int PlanetId;

        /// <summary>True when asteroid is depleted.</summary>
        public bool IsDestroyed;

        /// <summary>Gem moon shield visual radius for blip scale.</summary>
        public float MoonVisualSize;

        /// <summary>True for team home world planets.</summary>
        public bool IsHomePlanet;

        /// <summary>ECS entity this blip tracks — used for add/remove sync. Null entity for roster-only dots.</summary>
        public Entity SourceEntity;

        /// <summary>
        /// [TITAN-ORBIT] True when this dot comes from the off-screen roster, not a live ship ghost.
        /// The corner minimap hides these. The expanded map draws them once a position packet arrives.
        /// The leaderboard still counts them.
        /// </summary>
        public bool IsRosterOnly;

        /// <summary>
        /// [TITAN-ORBIT] True after a position packet placed this roster dot. Until then the expanded
        /// map does not draw it (the transform would sit at the origin).
        /// </summary>
        public bool HasMapPosition;

        /// <summary>Displayed spot when the latest full-map sample arrived. The X lerps from here.</summary>
        public Vector3 MapLerpFrom;

        /// <summary>Latest full-map sample. The X lerps toward this.</summary>
        public Vector3 MapLerpTo;

        /// <summary><see cref="Time.unscaledTime"/> when <see cref="MapLerpTo"/> was stored.</summary>
        public float MapLerpStartTime;
    }

}

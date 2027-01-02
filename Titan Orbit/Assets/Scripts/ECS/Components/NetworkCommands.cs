using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [NETCODE] RPC commands (Remote Procedure Calls) — one-shot network messages outside ghost
    /// replication. Each struct implements <c>IRpcCommand</c>; clients send requests, server systems
    /// validate and reply. Handlers: <see cref="TeamManagementSystem"/>,
    /// <see cref="RejoinShipManagementSystem"/>, <see cref="ShipRespawnSystem"/>,
    /// <see cref="PlayerNameServerSystem"/>, <see cref="ShipAccentColorsServerSystem"/>,
    /// moon orbit store systems, attribute upgrade systems, and
    /// <see cref="BetaFeedbackServerSystem"/> (beta field notes).
    /// Ghost replication handles continuous state; RPCs handle discrete player actions.
    /// Adding a command changes the NetCode protocol: client and Linux headless must rebuild together.
    /// </summary>

    /// <summary>
    /// [NETCODE] Client requests a team assignment at spawn. Handled by <see cref="TeamManagementSystem"/>.
    /// </summary>
    public struct RequestTeamCommand : IRpcCommand
    {
        // --- Type members ---
        /// <summary>[NETCODE] Sending player's network id (server validates against connection).</summary>
        public int NetworkId;

        /// <summary>[TITAN-ORBIT] Requested team as byte (cast to <see cref="Core.TeamId"/>).</summary>
        public byte RequestedTeam;
    }

    /// <summary>
    /// [NETCODE] Server confirms or rejects team choice; client reads in <see cref="TeamChoiceResultClientSystem"/>.
    /// <para>
    /// [TITAN-ORBIT] <see cref="SpawnPosition"/> travels with the ack for logs / diagnostics.
    /// Join Team does <b>not</b> Instantiates a client predicted hull — GhostReceive delivers
    /// the server ship at this pose. Keep these fields: changing the RPC layout requires a
    /// matching Linux headless rebuild.
    /// </para>
    /// </summary>
    public struct TeamChoiceResultRpc : IRpcCommand
    {
        /// <summary>[NETCODE] Target player's network id.</summary>
        public int NetworkId;

        /// <summary>[TITAN-ORBIT] Team actually assigned (may differ if request was invalid).</summary>
        public byte AssignedTeam;

        /// <summary>[STANDARD] 1 = success, 0 = failure.</summary>
        public byte Success;

        /// <summary>
        /// [TITAN-ORBIT] 1 when <see cref="SpawnPosition"/> is the server home-ring spawn.
        /// 0 on failure, or when an older server omitted the pose (client finds the ring itself).
        /// </summary>
        public byte HasSpawnPos;

        /// <summary>
        /// [TITAN-ORBIT] Unbounded world spawn on the home orbit ring (same value the server
        /// wrote to the ship <c>LocalTransform</c>). Ignored when <see cref="HasSpawnPos"/> is 0.
        /// </summary>
        public float3 SpawnPosition;

        /// <summary>[TITAN-ORBIT] Human-readable rejection or confirmation message for lobby UI.</summary>
        public FixedString128Bytes Message;
    }

    /// <summary>
    /// [NETCODE] Client publishes a stable player id after GoInGame so the server can
    /// restore that player's ship for this match only. NetworkId comes from the connection,
    /// not this payload. Adding fields changes RPC layout: client and Linux headless must
    /// rebuild together.
    /// </summary>
    public struct SetSessionPlayerIdCommand : IRpcCommand
    {
        /// <summary>UGS player id, or a local guid when auth is not signed in.</summary>
        public FixedString128Bytes PlayerId;
    }

    /// <summary>
    /// [NETCODE] Server → one client: this match still has their ship, gear, and cargo.
    /// The hull itself was destroyed on leave so a recycled NetworkId cannot fly it.
    /// Handled by <see cref="SessionShipOfferClientSystem"/>.
    /// </summary>
    public struct SessionShipOfferRpc : IRpcCommand
    {
        /// <summary>Summary the continue / start-fresh screen shows.</summary>
        public ShipState Ship;
    }

    /// <summary>
    /// [NETCODE] Client publishes the Main Menu display name after GoInGame.
    /// Server: <see cref="PlayerNameServerSystem"/> (NetworkId comes from the connection, not this
    /// payload — clients cannot spoof another player's name). Adding fields changes RPC layout:
    /// client and Linux headless must rebuild together.
    /// </summary>
    public struct SetPlayerNameCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] UTF-8 display name (length capped by FixedString64).</summary>
        public FixedString64Bytes DisplayName;

        /// <summary>
        /// Filename-stable badge id from Badge (N).png. 0 = none.
        /// Adding fields changes RPC layout: client and Linux headless must rebuild together.
        /// </summary>
        public int BadgeId;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: one player's display name for nameplates and leaderboards.
    /// The match-singleton <see cref="PlayerNameElement"/> buffer is not a ghost (runtime entity,
    /// not a ghost prefab), so names travel on this RPC instead of snapshot replication.
    /// Late joiners get a one-shot dump tagged with <see cref="PlayerNameRosterSent"/>.
    /// </summary>
    public struct PlayerNameAnnounceRpc : IRpcCommand
    {
        /// <summary>[NETCODE] Owner connection id (GhostOwner.NetworkId on that player's ship).</summary>
        public int NetworkId;

        /// <summary>[TITAN-ORBIT] Sanitized UTF-8 display name.</summary>
        public FixedString64Bytes DisplayName;

        /// <summary>Filename-stable badge id from Badge (N).png. 0 = none.</summary>
        public int BadgeId;
    }

    /// <summary>
    /// [NETCODE] Client requests contributed-gem balance at a home planet orbit store.
    /// </summary>
    public struct RequestContributedGemsCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] <see cref="PlanetState.PlanetId"/> of the home planet store.</summary>
        public int HomePlanetId;
    }

    /// <summary>
    /// [NETCODE] Server replies with the requesting player's contributed gem total at the home planet.
    /// </summary>
    public struct ContributedGemsResultRpc : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Spendable contributed gem balance.</summary>
        public float Amount;
    }

    /// <summary>
    /// [NETCODE] Client toggles auto-deposit gems while docked at a moon. Server writes
    /// <see cref="ShipDepositIntent.WantDepositGems"/>.
    /// </summary>
    public struct SetWantDepositGemsCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Desired deposit toggle state.</summary>
        public bool WantDeposit;
    }

    /// <summary>
    /// [NETCODE] Client toggles Damage vs Heal bullets from the Orbit Menu.
    /// Server writes <see cref="ShipLoadoutState.HealingBulletsActive"/>.
    /// </summary>
    public struct SetHealingBulletsCommand : IRpcCommand
    {
        /// <summary>True = fire the shared EnergySpheres heal bank.</summary>
        public bool HealingActive;
    }

    /// <summary>
    /// [NETCODE] Client publishes Colorize Color2 / Color3 / Emission1–3 and thruster
    /// style after GoInGame or when the player paints / picks jets. Server writes
    /// <see cref="ShipAccentColors"/> on the owned ship ghost. Color1 is not in this
    /// payload — it stays the team material.
    /// Adding fields changes RPC layout: client and Linux headless must rebuild together.
    /// </summary>
    public struct SetShipAccentColorsCommand : IRpcCommand
    {
        /// <summary>0 = use baked Colorize accents; 1 = apply the packed colors.</summary>
        public byte HasCustom;

        /// <summary>Packed RGBA for Color2.</summary>
        public uint Color2Packed;

        /// <summary>Packed RGBA for Color3.</summary>
        public uint Color3Packed;

        /// <summary>Packed RGBA for Emission1.</summary>
        public uint EmissionPacked;

        /// <summary>Packed RGBA for Emission2.</summary>
        public uint Emission2Packed;

        /// <summary>Packed RGBA for Emission3.</summary>
        public uint Emission3Packed;

        /// <summary>1 when the owner picked a thruster style / color.</summary>
        public byte ThrusterCustom;

        /// <summary>0 V1, 1 V2, 2 V3, 3 Soft.</summary>
        public byte ThrusterStyle;

        /// <summary>Packed RGBA for the locked flame tint.</summary>
        public uint ThrusterColorPacked;

        /// <summary>1 = flame follows match team Color1; 0 = locked picker color.</summary>
        public byte ThrusterFollowTeam;

        /// <summary>1 when lifetime stops were edited after the Color-well seed.</summary>
        public byte ThrusterLifeCustom;

        /// <summary>Packed RGBA for Color-over-Lifetime stop 0.</summary>
        public uint ThrusterLife0Packed;

        /// <summary>Packed RGBA for Color-over-Lifetime stop 1.</summary>
        public uint ThrusterLife1Packed;

        /// <summary>Packed RGBA for Color-over-Lifetime stop 2.</summary>
        public uint ThrusterLife2Packed;

        /// <summary>Packed RGBA for Color-over-Lifetime stop 3.</summary>
        public uint ThrusterLife3Packed;
    }

    /// <summary>
    /// [NETCODE] Client requests to take control of a built planetary defense turret pad.
    /// Server validates zone / team / occupancy, then sets <see cref="ShipTurretControlState"/>
    /// and <see cref="PlanetaryDefenseSlotElement.OccupiedByNetworkId"/>. Exit is not an RPC —
    /// server ejects when <see cref="ShipInput.Thrust"/> is held while controlling.
    /// </summary>
    public struct EnterPlanetaryDefenseTurretCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Stable <see cref="PlanetState.PlanetId"/> hosting the pad.</summary>
        public int PlanetId;

        /// <summary>[TITAN-ORBIT] 0-based defense slot index on that planet.</summary>
        public byte SlotIndex;
    }

    /// <summary>
    /// [NETCODE] Client purchases a ship upgrade at an orbit station store. Server validates gems,
    /// level prerequisites, and branch availability.
    /// </summary>
    public struct PurchaseShipUpgradeCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Planet id of the store moon.</summary>
        public int StorePlanetId;

        /// <summary>[TITAN-ORBIT] Target ship level after purchase.</summary>
        public int TargetLevel;

        /// <summary>[TITAN-ORBIT] Index into ship family upgrade branch array.</summary>
        public int TargetBranchIndex;
    }

    /// <summary>
    /// [NETCODE] Client purchases a non-ship store item at a home planet moon store
    /// (drones / rockets / mines — not ship-family components).
    /// </summary>
    public struct PurchaseStoreItemCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Home planet id hosting the store.</summary>
        public int HomePlanetId;

        /// <summary>[TITAN-ORBIT] Opaque item type id from store catalog.</summary>
        public int ItemType;
    }

    /// <summary>
    /// [NETCODE] Client purchases a ship-family extra component by stable component id.
    /// Fills one equipment slot; server validates gems, empty slot, and catalog entry.
    /// </summary>
    public struct PurchaseStoreComponentCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Home planet id hosting the store.</summary>
        public int HomePlanetId;

        /// <summary>[TITAN-ORBIT] Stable component id from ShipFamilyDefinition (e.g. Engine_02).</summary>
        public FixedString64Bytes ComponentId;
    }

    /// <summary>
    /// [NETCODE] Client pays for a card spin at the docked store planet (three weighted offers).
    /// </summary>
    public struct CardSpinCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Planet id of the moon store where the player is docked.</summary>
        public int StorePlanetId;
    }

    /// <summary>
    /// [NETCODE] Client takes one card from the current spin offer into an empty card slot (spin already paid).
    /// </summary>
    public struct TakeSpinCardCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Planet id of the docked store (ownership / origin checks).</summary>
        public int StorePlanetId;

        /// <summary>[TITAN-ORBIT] Stable card id that must be in the server pending offer.</summary>
        public FixedString64Bytes CardId;
    }

    /// <summary>
    /// [NETCODE] Client removes an equipped upgrade card at the given slot index (free discard).
    /// </summary>
    public struct RemoveEquippedCardCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Index into the ship's EquippedCardElement buffer.</summary>
        public int SlotIndex;
    }

    /// <summary>
    /// [NETCODE] Client sells an equipped store item / component at the given slot index.
    /// The server removes the row and credits half the gems spent at purchase.
    /// </summary>
    public struct RemoveEquippedEquipmentCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Index into the ship's EquippedEquipmentElement buffer.</summary>
        public int SlotIndex;
    }

    /// <summary>
    /// [NETCODE] Server → purchasing client: three card ids from a paid spin (empty string = empty slot).
    /// </summary>
    public struct CardSpinOfferRpc : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Offer slot 0 stable card id.</summary>
        public FixedString64Bytes CardId0;

        /// <summary>[TITAN-ORBIT] Offer slot 1 stable card id.</summary>
        public FixedString64Bytes CardId1;

        /// <summary>[TITAN-ORBIT] Offer slot 2 stable card id.</summary>
        public FixedString64Bytes CardId2;

        /// <summary>[STANDARD] 1 = offer filled, 0 = spin failed / empty pool.</summary>
        public byte Success;
    }

    /// <summary>[NETCODE] Server success/failure reply for orbit store purchases.</summary>
    public struct OrbitStoreResultRpc : IRpcCommand
    {
        /// <summary>[STANDARD] 1 = purchase succeeded, 0 = rejected.</summary>
        public byte Success;

        /// <summary>[TITAN-ORBIT] Failure reason or confirmation text for orbit UI.</summary>
        public FixedString128Bytes Message;
    }

    /// <summary>
    /// [NETCODE] Client buys a stat attribute upgrade (speed, health, etc.) from HUD upgrade panel.
    /// </summary>
    public struct PurchaseAttributeUpgradeCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Index into ship attribute upgrade table.</summary>
        public int AttributeIndex;
    }

    /// <summary>
    /// [NETCODE] Client zeros one bottom-bar ability. No gem refund. Server validates in
    /// <see cref="ShipAttributeUpgradeLogic.TryResetForNetworkId"/>.
    /// </summary>
    public struct ResetAttributeUpgradeCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Index into ship attribute upgrade table (0–9).</summary>
        public int AttributeIndex;
    }

    /// <summary>
    /// [NETCODE] Client reconnected to a match that still has their ship — resume control without
    /// re-picking team. Handled by <see cref="RejoinShipManagementSystem"/>.
    /// </summary>
    public struct ResumeExistingShipCommand : IRpcCommand { }

    /// <summary>
    /// [NETCODE] This client lost its link and came straight back by itself. The server puts it
    /// back in the hull that is waiting in the world, where it was and with its cargo, or
    /// resumes the saved ship at home when that time has run out. Resent until
    /// <see cref="RejoinShipResultRpc"/> arrives. Handled by <see cref="RejoinShipManagementSystem"/>.
    /// The numbers are only for the server log: nobody can read a phone browser's console.
    /// </summary>
    public struct ReconnectShipCommand : IRpcCommand
    {
        /// <summary>What the client noticed. A <c>ClientReconnectFlow.DropCause</c> value.</summary>
        public byte Cause;

        /// <summary>How many joins it took to get back in.</summary>
        public byte Attempts;

        /// <summary>Seconds with no server update before the client gave the old link up.</summary>
        public float SilentSeconds;

        /// <summary>Seconds the page was hidden just before the drop. 0 when it stayed in front.</summary>
        public float HiddenSeconds;

        /// <summary>Seconds from giving up the old link to being back in the match.</summary>
        public float OutageSeconds;
    }

    /// <summary>
    /// [NETCODE] Client wants a new ship and team; server destroys the persisted ship and clears
    /// CommandTarget. Handled by <see cref="RejoinShipManagementSystem"/>.
    /// </summary>
    public struct AbandonShipForRejoinCommand : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Client is leaving to the main menu. Server destroys that connection's hull
    /// immediately and frees a titan (MEGA) bay. Handled by <see cref="OrphanPlayerShipCleanupSystem"/>.
    /// </summary>
    public struct LeaveMatchDespawnShipCommand : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Dead player picks a friendly planet on the expanded minimap after the 10s
    /// death beat. Server: <see cref="ShipRespawnSystem"/> validates ownership + timer, then
    /// teleports the hull into that planet's interior rings. Adding fields changes RPC layout:
    /// client and Linux headless must rebuild together.
    /// </summary>
    public struct RequestRespawnPlanetCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Stable <see cref="PlanetState.PlanetId"/> the player clicked.</summary>
        public int PlanetId;

        /// <summary>
        /// 1 = keep cards + equipment through this respawn (player watched a rewarded ad
        /// or owns remove-ads). 0 = server clears the whole loadout. Adding this field
        /// changes RPC layout — client and Linux headless must rebuild together.
        /// </summary>
        public byte KeepLoadout;
    }

    /// <summary>
    /// [NETCODE] Client claims the match-only +1 loadout slot after a rewarded ad
    /// (or remove-ads instant grant). Server sets <see cref="ShipLoadoutState.LoadoutBonusSlots"/>
    /// to 1 once. Empty payload — the watch already happened on the client.
    /// </summary>
    public struct ClaimRewardedBonusSlotCommand : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Client reports a completed rewarded ad for one planet's orbit store.
    /// Server records <see cref="PlanetId"/> on the connection for this match only,
    /// and only while that ship is fully docked there. One ad unlocks ships, gear,
    /// and cards on that planet. A different planet needs its own ad. Adding this
    /// command changes RPC layout — client and Linux headless must rebuild together.
    /// </summary>
    public struct UnlockPlanetStoreCommand : IRpcCommand
    {
        /// <summary>[TITAN-ORBIT] Stable <see cref="PlanetState.PlanetId"/> the ad unlocked.</summary>
        public int PlanetId;
    }

    /// <summary>
    /// [NETCODE] Server response to resume/abandon rejoin choice. Handled by
    /// <see cref="RejoinShipResultClientSystem"/>.
    /// </summary>
    public struct RejoinShipResultRpc : IRpcCommand
    {
        /// <summary>[STANDARD] 1 = action succeeded, 0 = rejected.</summary>
        public byte Success;

        /// <summary>[TITAN-ORBIT] 1 = resume existing ship, 2 = abandon for fresh team pick.</summary>
        public byte Choice;

        /// <summary>[TITAN-ORBIT] Team assigned after abandon (only meaningful for choice 2).</summary>
        public byte AssignedTeam;

        /// <summary>[TITAN-ORBIT] Status message for rejoin dialog UI.</summary>
        public FixedString128Bytes Message;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: spawn a cosmetic people-transport float.
    /// Ghost Instantiates are too slow under MaxSendChunks/Instantiates caps for ~1s flights;
    /// clients create local VFX from this RPC (see PeopleTransportSpawnRpcClientSystem).
    /// <para>
    /// Wire size stays 62 bytes (includes <see cref="TargetPosition"/>). The seeded escort seat
    /// rides in <see cref="SpawnPosition"/>.y as <c>seatId + 1</c> (0 = unknown) so the layout hash
    /// does not change. Client and Linux headless must share this layout — hash mismatch triggers
    /// RpcSystem skip (TitanOrbit patch) or disconnect.
    /// </para>
    /// </summary>
    public struct PeopleTransportSpawnRpc : IRpcCommand
    {
        /// <summary>Monotonic id for host queue + RPC dedupe.</summary>
        public uint Sequence;

        /// <summary>
        /// World spawn position on XZ. Y carries the seeded escort seat as
        /// <c>seatId + 1</c> (0 = unknown) so the 62-byte layout stays put.
        /// The VFX driver reads the seat, then flattens Y. Do not clear Y before that.
        /// </summary>
        public float3 SpawnPosition;

        /// <summary>
        /// Baked destination at spawn time (ship hull or planet surface).
        /// Clients fly toward this even if ship/planet lookups fail — prevents instant despawn.
        /// Y carries the transport's live hull points so a damaged escort does not
        /// spawn the descent sphere at full health. The VFX driver reads Y, then flattens it.
        /// 0 means full HP (older packets). XZ is the destination. Do not clear Y before the driver.
        /// </summary>
        public float3 TargetPosition;

        /// <summary>Initial planar velocity.</summary>
        public float3 Velocity;

        /// <summary>Cruise speed for magnet steering.</summary>
        public float CruiseSpeed;

        /// <summary>Population amount (drives visual scale).</summary>
        public float Amount;

        /// <summary>Load destination ship network id (0 for unload).</summary>
        public int TargetShipNetworkId;

        /// <summary>Source planet id (load / fallback).</summary>
        public int SourcePlanetId;

        /// <summary>Unload destination planet id.</summary>
        public int TargetPlanetId;

        /// <summary>1 = planet→ship load, 0 = ship→planet unload.</summary>
        public byte IsLoad;

        /// <summary>Owning team as byte.</summary>
        public byte Team;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: people-transport end-of-life (Consumed / Destroyed / Returned).
    /// Load hops magnet locally toward the live ship ghost — there is no per-tick Active stream.
    /// Wire layout must match Linux headless.
    /// </summary>
    public struct PeopleTransportPoseRpc : IRpcCommand
    {
        /// <summary>Same id as <see cref="PeopleTransportSpawnRpc.Sequence"/>.</summary>
        public uint Sequence;

        /// <summary>End pose (snap / despawn). Unused for voyage swarm seats.</summary>
        public float3 Position;

        /// <summary>Server planar velocity at end (VFX facing).</summary>
        public float3 Velocity;

        /// <summary>
        /// <see cref="PeopleTransportPoseStatus"/> — Active / Consumed / Destroyed / Returned.
        /// </summary>
        public byte Status;

        /// <summary>Live hull points so the client nameplate can show damage mid-flight.</summary>
        public float Health;
    }

    /// <summary>
    /// [NETCODE] Server → one client: up to 8 troop spheres that are loading or unloading.
    /// Every team is included. This is a minimap dot only — it does not spawn a world mesh.
    /// World meshes use <see cref="PeopleTransportSpawnRpc"/>: once at launch if the
    /// path crosses the camera, and again from enter-view catch-up if you arrive later.
    /// Several packets share one <see cref="Generation"/> when more than 8 hops are in the air.
    /// A packet with <see cref="Count"/> 0 clears the client's list.
    /// </summary>
    public struct TroopHopBlipRpc : IRpcCommand
    {
        /// <summary>Flush id. Packets from an older flush are ignored.</summary>
        public byte Generation;

        /// <summary>Index of this packet inside the flush (0-based).</summary>
        public byte PacketIndex;

        /// <summary>How many packets belong to this flush.</summary>
        public byte PacketCount;

        /// <summary>Live hops in this packet (0–8).</summary>
        public byte Count;

        /// <summary>Transport sequence, slot 0. Matches the world-mesh flight when both exist.</summary>
        public uint S0;
        /// <summary>World X, slot 0.</summary>
        public float X0;
        /// <summary>World Z, slot 0.</summary>
        public float Z0;
        /// <summary>Team byte, slot 0.</summary>
        public byte Team0;

        /// <summary>Transport sequence, slot 1.</summary>
        public uint S1;
        /// <summary>World X, slot 1.</summary>
        public float X1;
        /// <summary>World Z, slot 1.</summary>
        public float Z1;
        /// <summary>Team byte, slot 1.</summary>
        public byte Team1;

        /// <summary>Transport sequence, slot 2.</summary>
        public uint S2;
        /// <summary>World X, slot 2.</summary>
        public float X2;
        /// <summary>World Z, slot 2.</summary>
        public float Z2;
        /// <summary>Team byte, slot 2.</summary>
        public byte Team2;

        /// <summary>Transport sequence, slot 3.</summary>
        public uint S3;
        /// <summary>World X, slot 3.</summary>
        public float X3;
        /// <summary>World Z, slot 3.</summary>
        public float Z3;
        /// <summary>Team byte, slot 3.</summary>
        public byte Team3;

        /// <summary>Transport sequence, slot 4.</summary>
        public uint S4;
        /// <summary>World X, slot 4.</summary>
        public float X4;
        /// <summary>World Z, slot 4.</summary>
        public float Z4;
        /// <summary>Team byte, slot 4.</summary>
        public byte Team4;

        /// <summary>Transport sequence, slot 5.</summary>
        public uint S5;
        /// <summary>World X, slot 5.</summary>
        public float X5;
        /// <summary>World Z, slot 5.</summary>
        public float Z5;
        /// <summary>Team byte, slot 5.</summary>
        public byte Team5;

        /// <summary>Transport sequence, slot 6.</summary>
        public uint S6;
        /// <summary>World X, slot 6.</summary>
        public float X6;
        /// <summary>World Z, slot 6.</summary>
        public float Z6;
        /// <summary>Team byte, slot 6.</summary>
        public byte Team6;

        /// <summary>Transport sequence, slot 7.</summary>
        public uint S7;
        /// <summary>World X, slot 7.</summary>
        public float X7;
        /// <summary>World Z, slot 7.</summary>
        public float Z7;
        /// <summary>Team byte, slot 7.</summary>
        public byte Team7;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: spawn a cosmetic bullet tracer (muzzle + in-flight).
    /// Bullets are not ghosts — <see cref="BulletSimulationSystem"/> owns damage; clients draw via
    /// <see cref="BulletVfxBridge"/> / <c>BulletVfxDriver</c>. Wire layout must match Linux headless.
    /// </summary>
    public struct BulletSpawnRpc : IRpcCommand
    {
        /// <summary>Monotonic shot id (host bridge + RPC dedupe).</summary>
        public uint Sequence;

        /// <summary>Muzzle world position at fire time (logical / unbounded XZ).</summary>
        public float3 SpawnPosition;

        /// <summary>Initial planar velocity (includes ship velocity).</summary>
        public float3 Velocity;

        /// <summary>Tracer lifetime in seconds.</summary>
        public float Lifetime;

        /// <summary>Max travel distance before cosmetic despawn.</summary>
        public float MaxDistance;

        /// <summary>Display damage (impact VFX intensity; server owns real damage).</summary>
        public float Damage;

        /// <summary>Extra Level fire power (pre-bank) for the per-weapon pitch piano.</summary>
        public float FirePowerLive;

        /// <summary>Catalog / unique-component base fire power (top C for this gun / cannon / rocket / sniper).</summary>
        public float FirePowerBase;

        /// <summary>Catalog Per Extra Level. 0 on MEGA unique weapons and PD / drones.</summary>
        public float FirePowerPerExtra;

        /// <summary>Shooter team as byte.</summary>
        public byte OwnerTeam;

        /// <summary>Shooter network id (anticipation adopt / local mute).</summary>
        public int OwnerNetworkId;

        /// <summary>Index into <c>BulletVfxBank</c> categories.</summary>
        public int BankIndex;

        /// <summary>Per-shot visual scale multiplier.</summary>
        public float ScaleMultiplier;

        /// <summary>
        /// Weapon mount index for this shot (0-based). Local clients reproject
        /// the tracer onto the matching live barrel so multi-cannon volleys do not snap to muzzle 0.
        /// Use <c>-1</c> for non-weapon origins (drone swarm) so VFX keep server SpawnPosition.
        /// </summary>
        public int MountIndex;

        /// <summary>
        /// [TITAN-ORBIT] Collision filter for cosmetic prediction (mining vs rocks, fighters vs ships).
        /// Must match server <see cref="BulletElement.DamageFilter"/>.
        /// </summary>
        public byte DamageFilter;

        /// <summary>1 = homing rocket tracer (client steers with the same turn cap).</summary>
        public byte Homing;

        /// <summary>Max yaw rate in degrees per second for homing tracers.</summary>
        public float TurnSpeedDeg;

        /// <summary>Toroidal search radius. 0 is sanitized to a positive default (never whole-map).</summary>
        public float AcquireRange;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: impact VFX when an authoritative bullet hits.
    /// Wire size is 60 bytes — do not add fields (SizeInChunk mismatch aborts the whole
    /// RpcSystem ECB and breaks asteroid occupancy / ram). Troop HP rides unused
    /// asteroid/PD slots when those hits are idle: see <see cref="UnpackTroop"/>.
    /// A ship hit's push rides the same slots: see <see cref="TryUnpackShipPush"/>.
    /// </summary>
    public struct BulletHitRpc : IRpcCommand
    {
        /// <summary>Same id as <see cref="BulletSpawnRpc.Sequence"/>. 0 = ram/grind (no tracer).</summary>
        public uint Sequence;

        /// <summary>World hit position (logical / unbounded XZ).</summary>
        public float3 HitPosition;

        /// <summary>
        /// Damage this impact actually dealt, after the bullet type's vs-asteroid /
        /// vs-ship / vs-moon row and before card resist. Impact VFX and the damage
        /// float both read this. The spawn packet still carries the unscaled shot.
        /// </summary>
        public float Damage;

        /// <summary>Shooter team as byte.</summary>
        public byte OwnerTeam;

        /// <summary>Index into <c>BulletVfxBank</c> categories.</summary>
        public int BankIndex;

        /// <summary>Per-shot visual scale multiplier.</summary>
        public float ScaleMultiplier;

        /// <summary>
        /// Asteroid <see cref="AsteroidState.Health"/> after this hit, or &lt; 0 when the impact
        /// was not an asteroid (planet / ship / moon / transport / planetary defense).
        /// [TITAN-ORBIT] Clients must not guess HP Left from lagging ghost Health — use this.
        /// 0 means the rock was killed this hit (hide proxy immediately).
        /// </summary>
        public float AsteroidHealthAfter;

        /// <summary>
        /// Stable <see cref="PlanetState.PlanetId"/> when this hit damaged a planetary-defense
        /// turret slot; 0 when the impact was not PD.
        /// <para>
        /// [TITAN-ORBIT] Live turret HP is <b>this field</b>, applied on the client by
        /// <see cref="PlanetaryDefenseClientHealthSync"/> — the same HitRpc channel asteroids
        /// use. Planet ghost <see cref="PlanetaryDefenseSlotElement.Health"/> is layout seed
        /// only; it is not the combat HP stream.
        /// </para>
        /// </summary>
        public int PlanetaryDefensePlanetId;

        /// <summary>
        /// Slot index in the planet’s <see cref="PlanetaryDefenseSlotElement"/> buffer when
        /// <see cref="PlanetaryDefensePlanetId"/> &gt; 0; ignored otherwise.
        /// </summary>
        public byte PlanetaryDefenseSlotIndex;

        /// <summary>
        /// Turret slot Health after this hit when <see cref="PlanetaryDefensePlanetId"/> &gt; 0;
        /// 0 means the turret was destroyed this hit (slot reset to empty). Use &lt; 0 only when
        /// not a PD impact (PlanetId already 0 — field unused).
        /// </summary>
        public float PlanetaryDefenseHealthAfter;

        /// <summary>
        /// Shooter NetworkId for orphan-tracer reconcile when Sequence was never bound.
        /// Ram/grind (Sequence 0) carries the ramming ship so the local client does not
        /// replay its own grind SFX. 0 when the shooter is unknown (burn ticks).
        /// </summary>
        public int OwnerNetworkId;

        /// <summary>
        /// Weapon mount that fired this shot (−1 when unknown / non-weapon).
        /// Lets clients destroy the matching anticipation without a 12u nearest-fallback.
        /// </summary>
        public int MountIndex;

        /// <summary>
        /// Blueprint asteroid slot for O(1) client HP apply. −1 = not an asteroid / unknown.
        /// Same index as <see cref="AsteroidOccupancyRpc"/> bit i and <see cref="AsteroidLayoutSlot"/>.
        /// When <see cref="AsteroidHealthAfter"/> is unused (&lt; 0) and
        /// <see cref="PlanetaryDefensePlanetId"/> is 0: &gt; 0 = troop escort ship NetworkId;
        /// ≤ −2 = load-flight sequence packed as <c>-1 - sequence</c>.
        /// </summary>
        public int AsteroidLayoutSlot;

        /// <summary>
        /// Reads packed troop HP from unused asteroid/PD slots. No-op when this RPC is
        /// an asteroid or planetary-defense hit.
        /// </summary>
        public void UnpackTroop(
            out int troopShipNetworkId,
            out byte troopSeatId,
            out float troopHealthAfter,
            out uint troopSequence)
        {
            troopShipNetworkId = 0;
            troopSeatId = 0;
            troopHealthAfter = -1f;
            troopSequence = 0;
            if (AsteroidHealthAfter >= 0f || PlanetaryDefensePlanetId > 0)
                return;

            if (AsteroidLayoutSlot > 0)
            {
                troopShipNetworkId = AsteroidLayoutSlot;
                troopSeatId = PlanetaryDefenseSlotIndex;
                troopHealthAfter = PlanetaryDefenseHealthAfter;
            }
            else if (AsteroidLayoutSlot <= -2)
            {
                troopSequence = (uint)(-AsteroidLayoutSlot - 1);
                troopHealthAfter = PlanetaryDefenseHealthAfter;
            }
        }

        /// <summary>
        /// Packs troop HP into unused asteroid/PD slots. Caller must not also mark this
        /// RPC as an asteroid or PD hit.
        /// </summary>
        public void PackTroop(int troopShipNetworkId, byte troopSeatId, float troopHealthAfter, uint troopSequence)
        {
            if (AsteroidHealthAfter >= 0f || PlanetaryDefensePlanetId > 0)
                return;
            if (troopShipNetworkId > 0)
            {
                AsteroidLayoutSlot = troopShipNetworkId;
                PlanetaryDefenseSlotIndex = troopSeatId;
                PlanetaryDefenseHealthAfter = troopHealthAfter;
            }
            else if (troopSequence != 0)
            {
                AsteroidLayoutSlot = -1 - (int)troopSequence;
                PlanetaryDefenseHealthAfter = troopHealthAfter;
            }
        }

        /// <summary>
        /// Packs the velocity a ship hit added into the unused asteroid/PD slots.
        /// A negative <see cref="PlanetaryDefensePlanetId"/> marks it. No-op when the slots
        /// already carry an asteroid, PD, or troop hit.
        /// </summary>
        /// <param name="shipNetworkId">Hull that was pushed.</param>
        /// <param name="push">Planar velocity the server added.</param>
        /// <param name="firstTick">First server tick whose flight step starts with the push.</param>
        public void PackShipPush(int shipNetworkId, float3 push, uint firstTick)
        {
            float speed = math.length(push.xz);
            if (shipNetworkId <= 0 || speed <= 1e-4f)
                return;
            if (AsteroidHealthAfter >= 0f || PlanetaryDefensePlanetId != 0 || AsteroidLayoutSlot != -1)
                return;

            PlanetaryDefensePlanetId = -shipNetworkId;
            PlanetaryDefenseSlotIndex = (byte)firstTick;
            PlanetaryDefenseHealthAfter = math.atan2(push.x, push.z);
            // Stays below zero, which every reader takes as "not an asteroid".
            AsteroidHealthAfter = -1f - speed;
        }

        /// <summary>
        /// Reads a push stored by <see cref="PackShipPush"/> and puts the borrowed slots back
        /// to "unused", so the rest of the hit handling sees a plain ship hit.
        /// </summary>
        /// <param name="firstTickLow">
        /// Low byte of the first pushed tick. The caller knows the current tick, and a hit
        /// is never 128 ticks away from it.
        /// </param>
        public bool TryUnpackShipPush(out int shipNetworkId, out float3 push, out byte firstTickLow)
        {
            shipNetworkId = 0;
            push = float3.zero;
            firstTickLow = 0;
            if (PlanetaryDefensePlanetId >= 0)
                return false;

            shipNetworkId = -PlanetaryDefensePlanetId;
            firstTickLow = PlanetaryDefenseSlotIndex;
            float speed = math.max(0f, -1f - AsteroidHealthAfter);
            math.sincos(PlanetaryDefenseHealthAfter, out float x, out float z);
            push = new float3(x * speed, 0f, z * speed);

            PlanetaryDefensePlanetId = 0;
            PlanetaryDefenseSlotIndex = 0;
            PlanetaryDefenseHealthAfter = -1f;
            AsteroidHealthAfter = -1f;
            return math.all(math.isfinite(push));
        }
    }

    /// <summary>
    /// [NETCODE] Server → all clients: one team is the only color left on the map.
    /// Neutral worlds may remain. <see cref="MatchStateSingleton"/> is not a ghost, so
    /// clients never see <c>WinningTeam</c> unless this RPC (or the host in-process
    /// mirror) writes it. Opens the congrats card. Wire layout must match Linux headless.
    /// </summary>
    public struct MatchWonRpc : IRpcCommand
    {
        /// <summary>Winning team as a byte (<see cref="TeamId"/>).</summary>
        public byte WinningTeam;

        /// <summary>Server match clock in seconds at the moment the win was decided.</summary>
        public float MatchTimer;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: one ship's match-end honor totals.
    /// Sent once per scored ship when the match is won, plus a zero-id trailer
    /// when nobody scored. Not a ghost. Wire layout must match Linux headless.
    /// </summary>
    public struct MatchHonorPlayerRpc : IRpcCommand
    {
        /// <summary>Broadcast id. A new value replaces the previous match's roster.</summary>
        public int Token;

        /// <summary>How many player rows this broadcast contains. 0 is the empty trailer.</summary>
        public int RosterCount;

        /// <summary>Ship <see cref="GhostOwner.NetworkId"/>. 0 is the empty trailer.</summary>
        public int NetworkId;

        /// <summary>Team as a byte (<see cref="TeamId"/>).</summary>
        public byte Team;

        public int AsteroidsDestroyed;
        public int PlanetsCaptured;
        public float GemsGifted;
        public float DamageTaken;
        public int Deaths;
        public float DamageDealt;
        public float HealingDone;
        public float GemsMined;
        public int LargestDeposit;
        public int TroopsStolen;
        public float RamDamage;

        /// <summary>Network id of the first enemy kill. 0 if nobody scored a kill.</summary>
        public int FirstBloodNetworkId;

        /// <summary>Network id of the capture that last changed ownership. 0 if none.</summary>
        public int MatchPointNetworkId;
    }

    /// <summary>
    /// [NETCODE] Server → clients still on the congrats card: the finished match is closed
    /// and the next game is published. The card stays up until this arrives, then the
    /// client disconnects and the main menu is allowed on screen.
    /// Wire layout must match Linux headless.
    /// </summary>
    public struct MatchCloseCompletedRpc : IRpcCommand
    {
    }

    /// <summary>
    /// [NETCODE] Server → all clients: planet ownership flipped (capture or starting claim).
    /// Planet ghosts use low Importance / MaxSendRate under MaxSendChunks caps, so territory
    /// lines would lag several seconds on ghost snapshots alone. Clients apply this immediately
    /// (optimistic) and rebuild the connection graph / minimap without waiting for the ghost.
    /// Wire layout must match Linux headless.
    /// </summary>
    public struct PlanetOwnershipChangedRpc : IRpcCommand
    {
        /// <summary>Stable <see cref="PlanetState.PlanetId"/>.</summary>
        public int PlanetId;

        /// <summary>New owning team as byte (<see cref="TeamId"/>).</summary>
        public byte Team;

        /// <summary>Population after the flip (0 on capture).</summary>
        public int Population;

        /// <summary>Planet level at flip time (fingerprint / bonuses).</summary>
        public int PlanetLevel;

        /// <summary>
        /// Player who delivered the most troops during this capture (0 = starting claim / unknown).
        /// Immediate client label — do not wait on the rate-limited planet ghost.
        /// </summary>
        public int TopContributorNetworkId;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: a world's link bonus changed.
    /// Capturing one planet retargets crew on every corner of the new triangles.
    /// Those neighbors are not in <see cref="PlanetOwnershipChangedRpc"/>, and the
    /// planet ghost is rate-limited, so CREW would stay on the old cap while LINK
    /// already showed the new total. Wire layout must match Linux headless.
    /// </summary>
    public struct PlanetLinkCrewRpc : IRpcCommand
    {
        /// <summary>Stable <see cref="PlanetState.PlanetId"/>.</summary>
        public int PlanetId;

        /// <summary>Crew after the link change (the new cap when the world was already full).</summary>
        public int Population;

        /// <summary>Flat per-link bonus fraction written to <c>PlanetGrowthState</c> (0.20 × links).</summary>
        public float BonusFraction;

        /// <summary>
        /// Troops that left because the world lost a link and its limit shrank. 0 when nothing was
        /// lost. Clients show it as "-27" over the planet, so cutting links is visible.
        /// </summary>
        public int CrewLost;
    }

    /// <summary>
    /// [NETCODE] Server → clients: news about a truce between two teams. Offers and refusals only
    /// reach those two teams. Sent by <see cref="TeamTruceSystem"/>. Wire layout must match Linux
    /// headless.
    /// </summary>
    public struct TruceRpc : IRpcCommand
    {
        /// <summary>First team of the pair, as a <see cref="TeamId"/> byte.</summary>
        public byte TeamA;

        /// <summary>Second team of the pair.</summary>
        public byte TeamB;

        /// <summary><see cref="TrucePhase"/> byte.</summary>
        public byte Phase;

        /// <summary>
        /// Team that offered, refused or ended it. 0 when no team did. For
        /// <see cref="TrucePhase.AlreadyAllied"/> the team that already has a truce.
        /// </summary>
        public byte By;

        /// <summary>1 = a reminder for players who just joined. No banner, no sound.</summary>
        public byte Quiet;

        /// <summary>Seconds until the offer closes or the truce ends. 0 = no countdown.</summary>
        public float Seconds;
    }

    /// <summary>
    /// [NETCODE] Client → server: a truce button. The server checks the sender's team and seat.
    /// </summary>
    public struct TruceCommand : IRpcCommand
    {
        /// <summary>The other team, as a <see cref="TeamId"/> byte.</summary>
        public byte OtherTeam;

        /// <summary>0 = offer or accept. 1 = refuse, cancel or end.</summary>
        public byte End;
    }

    /// <summary>
    /// [NETCODE] Server → one player: news about a truce between them and one other player. Sent by
    /// <see cref="PlayerTruceSystem"/> to those two only. Wire layout must match Linux headless.
    /// </summary>
    public struct PlayerTruceRpc : IRpcCommand
    {
        /// <summary>Network id of the other player.</summary>
        public int OtherNetworkId;

        /// <summary><see cref="TrucePhase"/> byte.</summary>
        public byte Phase;

        /// <summary>Who did it. 0 = nobody (time ran out, or someone left), 1 = you, 2 = the other player.</summary>
        public byte By;

        /// <summary>Seconds until the offer closes or the truce ends. 0 = no countdown.</summary>
        public float Seconds;
    }

    /// <summary>[NETCODE] Client → server: a player truce button.</summary>
    public struct PlayerTruceCommand : IRpcCommand
    {
        /// <summary>Network id of the other player.</summary>
        public int OtherNetworkId;

        /// <summary>0 = offer or accept. 1 = refuse, take back or end.</summary>
        public byte End;
    }

    /// <summary>
    /// [NETCODE] Server → one team: one of the orders their commanders gave, and how it is going. A
    /// team can have several at once, and each one is its own message. Sent when it changes and every
    /// few seconds by <see cref="TeamObjectiveSystem"/>. Wire layout must match Linux headless.
    /// </summary>
    public struct TeamObjectiveRpc : IRpcCommand
    {
        /// <summary><see cref="BotTeamOrder.Id"/>. The reward and cancel buttons send it back.</summary>
        public int OrderId;

        /// <summary>1 to 4: the number shown on the list and the minimap. Never 0.</summary>
        public byte Number;

        /// <summary>AI ships working on this order right now.</summary>
        public byte AiShips;

        /// <summary>1 when the player receiving this is close enough to count as helping.</summary>
        public byte YouHelp;

        /// <summary><see cref="TeamObjectiveStatus"/> byte.</summary>
        public byte Status;

        /// <summary><see cref="BotTaskKind"/> byte. The same task the AI ships are flying.</summary>
        public byte Task;

        /// <summary><see cref="BotUpgradeNoun"/> when the task is Upgrade.</summary>
        public byte UpgradeTarget;

        /// <summary>Teammates near the goal planet right now, AI ships included.</summary>
        public byte Helping;

        /// <summary>Ships on the team.</summary>
        public byte TeamSize;

        /// <summary>Goal planet, or 0 for a goal with no planet, such as "Mine gems".</summary>
        public int PlanetId;

        /// <summary>Ship to follow or protect. 0 when unused.</summary>
        public int SubjectNetworkId;

        /// <summary>Player who gave the order.</summary>
        public int CommanderNetworkId;

        /// <summary>Seconds until the goal ends by itself.</summary>
        public float SecondsLeft;

        /// <summary>Gems players have put on this goal, all together.</summary>
        public int Reward;

        /// <summary>Gems this player was just paid. Only set with the Done status.</summary>
        public int YourShare;
    }

    /// <summary>
    /// [NETCODE] Client → server: a button on one of my team's orders. Either put
    /// <see cref="TeamObjectiveRules.RewardStep"/> gems from my own bank on it, or call it off. The
    /// server sets the amount and checks who may cancel, so a client cannot cheat with either.
    /// </summary>
    public struct TeamOrderCommand : IRpcCommand
    {
        /// <summary>Order the player was looking at. Ignored when that order is already over.</summary>
        public int OrderId;

        /// <summary>0 = add gems. 1 = cancel, which only the player who gave the order may do.</summary>
        public byte Cancel;
    }

    /// <summary>
    /// [NETCODE] Server → the owning team only: enemies are hitting one of your planets (its moon, its
    /// turrets, or by landing troops). Repeats at most every few seconds per planet while it lasts.
    /// Sent by <see cref="PlanetAttackAlertSystem"/>. Wire layout must match Linux headless.
    /// </summary>
    public struct PlanetUnderAttackRpc : IRpcCommand
    {
        /// <summary>Stable <see cref="PlanetState.PlanetId"/>.</summary>
        public int PlanetId;

        /// <summary>1 when this is the team's standing capital, which earns the siren. 0 = minimap flash only.</summary>
        public byte IsCapital;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: a team lost its capital and is out of the match. Its other
    /// planets just turned neutral (each one also arrives as <see cref="PlanetOwnershipChangedRpc"/>).
    /// Sent by <see cref="CaptureSystem"/>. Wire layout must match Linux headless.
    /// </summary>
    public struct TeamOutRpc : IRpcCommand
    {
        /// <summary>The fallen team (<see cref="TeamId"/>). Its capital has the same number as planet id.</summary>
        public byte Team;

        /// <summary>Team that captured the capital.</summary>
        public byte CapturedBy;

        /// <summary>How many other planets turned neutral.</summary>
        public byte PlanetsReleased;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: an asteroid was destroyed (bullet / mine / ram).
    /// Asteroids are not ghost-relevant under seed-hydrate — clients must destroy their local
    /// body immediately. HitRpc alone is not enough (mining/ram have no HitRpc; surface hits
    /// can miss a fixed MatchRadius). Wire layout must match Linux headless.
    /// </summary>
    public struct AsteroidDestroyedRpc : IRpcCommand
    {
        /// <summary>World position of the destroyed rock (Y forced to 0 on apply).</summary>
        public float3 Position;

        /// <summary>
        /// Uniform LocalTransform scale at destroy time — clients match with
        /// <c>AsteroidHitRadius(scale)</c> so large rocks are not missed.
        /// </summary>
        public float Scale;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: an asteroid respawned after destroy.
    /// Asteroids are not ghost-relevant under seed-hydrate join — clients spawn a local body.
    /// Wire layout must match Linux headless.
    /// </summary>
    public struct AsteroidRespawnRpc : IRpcCommand
    {
        /// <summary>World position (Y forced to 0 on apply).</summary>
        public float3 Position;

        /// <summary>Uniform LocalTransform scale.</summary>
        public float Scale;

        /// <summary>Full gem capacity.</summary>
        public float GemValue;

        /// <summary>Full Health.</summary>
        public float MaxHealth;

        /// <summary>Designer Size for bounce mass.</summary>
        public float Size;

        /// <summary>
        /// Blueprint asteroid slot to restore on the client Instantiates. −1 = unknown
        /// (client falls back to pose match and cannot O(1) HitRpc that rock).
        /// </summary>
        public int LayoutSlot;
    }

    /// <summary>
    /// [NETCODE] Server → joining client: which seed-layout asteroid slots are currently alive.
    /// Bit i = 1 means the rock at blueprint asteroid index i still exists (or has respawned).
    /// Late joiners seed-hydrate t=0 then SoftDestroy dead slots. 16 ulongs cover 1024 rocks.
    /// </summary>
    public struct AsteroidOccupancyRpc : IRpcCommand
    {
        /// <summary>Match seed — ignore if it does not match the latched recipe.</summary>
        public uint MatchSeed;

        /// <summary>How many asteroid slots the bitmask describes (bits beyond this are unused).</summary>
        public int SlotCount;

        /// <summary>
        /// Occupancy words: slot i is alive when bit (i % 64) in word (i / 64) is 1.
        /// 16 ulongs = 1024 slots. IRpcCommand cannot carry a NativeArray, so the mask is flattened.
        /// </summary>
        public ulong Bits0;
        /// <summary>Occupancy word 1 (slots 64–127). See <see cref="Bits0"/>.</summary>
        public ulong Bits1;
        /// <summary>Occupancy word 2 (slots 128–191). See <see cref="Bits0"/>.</summary>
        public ulong Bits2;
        /// <summary>Occupancy word 3 (slots 192–255). See <see cref="Bits0"/>.</summary>
        public ulong Bits3;
        /// <summary>Occupancy word 4 (slots 256–319). See <see cref="Bits0"/>.</summary>
        public ulong Bits4;
        /// <summary>Occupancy word 5 (slots 320–383). See <see cref="Bits0"/>.</summary>
        public ulong Bits5;
        /// <summary>Occupancy word 6 (slots 384–447). See <see cref="Bits0"/>.</summary>
        public ulong Bits6;
        /// <summary>Occupancy word 7 (slots 448–511). See <see cref="Bits0"/>.</summary>
        public ulong Bits7;
        /// <summary>Occupancy word 8 (slots 512–575). See <see cref="Bits0"/>.</summary>
        public ulong Bits8;
        /// <summary>Occupancy word 9 (slots 576–639). See <see cref="Bits0"/>.</summary>
        public ulong Bits9;
        /// <summary>Occupancy word 10 (slots 640–703). See <see cref="Bits0"/>.</summary>
        public ulong Bits10;
        /// <summary>Occupancy word 11 (slots 704–767). See <see cref="Bits0"/>.</summary>
        public ulong Bits11;
        /// <summary>Occupancy word 12 (slots 768–831). See <see cref="Bits0"/>.</summary>
        public ulong Bits12;
        /// <summary>Occupancy word 13 (slots 832–895). See <see cref="Bits0"/>.</summary>
        public ulong Bits13;
        /// <summary>Occupancy word 14 (slots 896–959). See <see cref="Bits0"/>.</summary>
        public ulong Bits14;
        /// <summary>Occupancy word 15 (slots 960–1023). See <see cref="Bits0"/>.</summary>
        public ulong Bits15;
    }

    /// <summary>Server connection tag: occupancy RPC already queued for this joiner.</summary>
    public struct AsteroidOccupancySent : IComponentData { }

    /// <summary>Server connection tag: in-flight people-transport SpawnRpcs dumped once at join.</summary>
    public struct PeopleTransportCatchUpSent : IComponentData { }

    /// <summary>
    /// Server connection buffer: troop sequences this client was already sent a
    /// <see cref="PeopleTransportSpawnRpc"/> for. Enter-view catch-up skips these
    /// so a hop you are watching does not get a spawn packet every tick.
    /// Not a ghost — the client never reads it.
    /// </summary>
    public struct PeopleTransportNotifiedSequence : IBufferElementData
    {
        /// <summary>Same id as <see cref="PeopleTransportSpawnRpc.Sequence"/>.</summary>
        public uint Sequence;
    }

    /// <summary>
    /// [NETCODE] Client → server: hold-S comms sentence. Payload is keyword <b>indices</b>
    /// into <c>ShipCommsKeywordCatalog</c> — never strings. The server reads the owner from
    /// <see cref="ReceiveRpcCommandRequest.SourceConnection"/> (this struct has no NetworkId
    /// so a client cannot spoof another ship). <see cref="TeamOnly"/> is a channel request;
    /// the server looks up the speaker's team and targets those connections. Adding fields
    /// changes RPC layout: client and Linux headless must rebuild together.
    /// </summary>
    public struct ShipCommsCommand : IRpcCommand
    {
        /// <summary>How many words there are (1–3). Slots after this are ignored.</summary>
        public byte Count;

        /// <summary>First keyword index. Required when <see cref="Count"/> ≥ 1.</summary>
        public byte K0;

        /// <summary>Second keyword index. Ignored when <see cref="Count"/> is 1.</summary>
        public byte K1;

        /// <summary>Third keyword index. Ignored when <see cref="Count"/> is under 3.</summary>
        public byte K2;

        /// <summary>
        /// Audience request: 0 = All, 1 = Team, 2 = Commander. The server re-reads the
        /// speaker's <c>ShipState.Team</c> and earned command seat — this byte is a request,
        /// not a team id or title the client can spoof. Field name stayed <c>TeamOnly</c>
        /// so older clients still deserialize the same RPC layout.
        /// </summary>
        public byte TeamOnly;

        /// <summary>1 when <see cref="WaypointX"/> / <see cref="WaypointZ"/> is a map ping.</summary>
        public byte HasWaypoint;

        /// <summary>World X of the optional minimap ping (canonical torus rectangle).</summary>
        public float WaypointX;

        /// <summary>World Z of the optional minimap ping (canonical torus rectangle).</summary>
        public float WaypointZ;

        /// <summary>
        /// 0 = none, 1 = minimap ping, 2 = asteroid, 3 = planet, 4 = moon,
        /// 5 = pad, 6 = turret, 7 = gem.
        /// Coords live in <see cref="WaypointX"/> / <see cref="WaypointZ"/> when 1, 2, or 7.
        /// Moon / planet / pad / turret also use <see cref="PlanetId"/>.
        /// </summary>
        public byte FocusKind;

        /// <summary>Resolved "You" / pointed ship. 0 when the sentence has no player lock.</summary>
        public int YouNetworkId;

        /// <summary>Resolved planet id for "Orange Planet" / Base. 0 when unused.</summary>
        public int PlanetId;

        /// <summary>1 when this is an order for the whole team. The server decides, whatever the client says.</summary>
        public byte Everyone;

        public float MeX; public float MeZ;
        public float YouX; public float YouZ;
        public byte GroupCount;
        public float G0X; public float G0Z;
        public float G1X; public float G1Z;
        public float G2X; public float G2Z;
        public float G3X; public float G3Z;
        public float G4X; public float G4Z;
        public float G5X; public float G5Z;
        public float G6X; public float G6Z;
        public float G7X; public float G7Z;
    }

    /// <summary>
    /// [NETCODE] Server → clients: one player's sentence of up to three words. Presentation-only
    /// on the client (<c>ShipCommsInbox</c> → chips above the hull). Not a ghost field —
    /// the sentence is ephemeral and must not pay snapshot bandwidth every tick.
    /// Team-only rows are targeted per connection; All rows use TargetConnection Null.
    /// </summary>
    public struct ShipCommsRpc : IRpcCommand
    {
        /// <summary>[NETCODE] Speaker's GhostOwner.NetworkId (from the connection, not the client).</summary>
        public int NetworkId;

        /// <summary>How many words there are (1–3).</summary>
        public byte Count;

        /// <summary>First keyword index. See <see cref="ShipCommsCommand.K0"/>.</summary>
        public byte K0;

        /// <summary>Second keyword index. See <see cref="ShipCommsCommand.K1"/>.</summary>
        public byte K1;

        /// <summary>Third keyword index. See <see cref="ShipCommsCommand.K2"/>.</summary>
        public byte K2;

        /// <summary>
        /// Audience the server accepted: 0 = All, 1 = Team, 2 = Commander. Clients use
        /// it for chip chrome (white / team color / command gold), not for filtering —
        /// enemies never receive the RPC.
        /// </summary>
        public byte TeamOnly;

        /// <summary>1 when this callout includes a minimap world ping.</summary>
        public byte HasWaypoint;

        /// <summary>World X of the optional minimap ping.</summary>
        public float WaypointX;

        /// <summary>World Z of the optional minimap ping.</summary>
        public float WaypointZ;

        /// <summary>0 = none, 1 = ping, 2 = asteroid, 3 = planet, 4 = moon, 5 = pad, 6 = turret, 7 = gem.</summary>
        public byte FocusKind;

        /// <summary>Resolved "You" ship NetworkId. 0 when unused.</summary>
        public int YouNetworkId;

        /// <summary>Resolved planet id. 0 when unused.</summary>
        public int PlanetId;

        /// <summary>1 when this is an order for the whole team. The server decides, whatever the client says.</summary>
        public byte Everyone;

        public float MeX; public float MeZ;
        public float YouX; public float YouZ;
        public byte GroupCount;
        public float G0X; public float G0Z;
        public float G1X; public float G1Z;
        public float G2X; public float G2Z;
        public float G3X; public float G3Z;
        public float G4X; public float G4Z;
        public float G5X; public float G5Z;
        public float G6X; public float G6Z;
        public float G7X; public float G7Z;
    }

    /// <summary>
    /// [NETCODE] Per-connection last successful comms send time. Written by
    /// <c>ShipCommsServerSystem</c> so a client cannot flood the match. Not a ghost.
    /// </summary>
    public struct ShipCommsCooldown : IComponentData
    {
        /// <summary>[ECS/DOTS] <c>SystemAPI.Time.ElapsedTime</c> of the last accepted send.</summary>
        public double LastSendElapsed;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: one loose gem (mining, combat/ram spill, V-dump, moon drain).
    /// Clients hydrate a local entity from this recipe — gems are not ghost-replicated.
    /// Adding fields changes RPC layout: client and Linux headless must rebuild together.
    /// </summary>
    public struct GemSpawnRpc : IRpcCommand
    {
        /// <summary>Stable id from <c>GemSpawnMath.ComputeSpawnId</c>.</summary>
        public int SpawnId;

        /// <summary>Spawn origin (Y forced to 0 on apply).</summary>
        public float3 Position;

        /// <summary>Gem value (size / pickup / pitch).</summary>
        public float Value;

        /// <summary>RNG salt (heading, offset, tumble).</summary>
        public uint Salt;

        /// <summary>ServerTick-timeline seconds when the gem spawned.</summary>
        public float SpawnServerTime;

        /// <summary>Bit 0 = burst, bit 1 = yellow triangle, bit 2 = blue top-miner. See <c>GemSpawnRecipe</c>.</summary>
        public byte Flags;

        /// <summary>Asteroid-burst slot (0 for mining / combat nuggets).</summary>
        public byte BurstIndex;

        /// <summary>0..1 launch hardness for damage expulsion.</summary>
        public float BurstIntensity;

        /// <summary>Spilling ship NetworkId, or 0.</summary>
        public int ExcludePickupNetworkId;

        /// <summary>When that ship may collect again (0 = none).</summary>
        public float ExcludePickupUntilServerTime;

        /// <summary>Voluntary dump heading; zero = random XZ.</summary>
        public float3 LaunchDir;

        /// <summary>Extra world velocity (usually ship velocity on V-dump).</summary>
        public float3 AddVelocity;

        /// <summary>
        /// Burst / nudge speed multiplier. Damage spills carry the hull-size ratio here.
        /// V-dump suppresses this; throw speed is in AddVelocity.
        /// </summary>
        public float LaunchSpeedMul;

        /// <summary>
        /// 1 when this crystal is cargo spilled by damage. Clients then use
        /// Damage Expulsion Power Min and Max on Gem Explosion Settings.
        /// Appended so older fields keep their layout.
        /// </summary>
        public byte UseDamageExpelPower;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: asteroid destroy leftover as a seed (1–10 gems).
    /// One RPC replaces N ghost Instantiates. Bonus yield is a second burst (different seed).
    /// </summary>
    public struct GemBurstRpc : IRpcCommand
    {
        /// <summary>Asteroid center (Y forced to 0 on apply).</summary>
        public float3 Origin;

        /// <summary>Total leftover (or bonus) value to chord-split.</summary>
        public float RemainingValue;

        /// <summary>Deterministic burst seed (<c>hash(entityIndex, pos)</c> on the server).</summary>
        public uint Seed;

        /// <summary>ServerTick-timeline seconds for the whole burst.</summary>
        public float SpawnServerTime;

        /// <summary>
        /// Crystal tint for this burst: 0 = red leftover, 1 = yellow triangle, 2 = blue top-miner.
        /// <see cref="TitanOrbit.Simulation.GemVisualTint"/>. Yellow and blue are separate RPCs.
        /// </summary>
        public byte IsBonus;

        /// <summary>
        /// Ship that dealt the most health damage to the destroyed asteroid.
        /// 0 = anyone may pull. Clients dim every other ship for
        /// <c>DestroyClaimExclusiveSeconds</c>.
        /// </summary>
        public int ExclusiveClaimNetworkId;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: this SpawnId was scooped into cargo or expired.
    /// Hide and destroy locally. Pickup fields drive the per-tint collect sting and the
    /// hull-center suck-in; expiry leaves <see cref="CollectorNetworkId"/> at 0 so no
    /// collect sound or scoop animation plays.
    /// </summary>
    public struct GemConsumedRpc : IRpcCommand
    {
        /// <summary>Recipe SpawnId of the scooped or expired crystal.</summary>
        public int SpawnId;

        /// <summary>
        /// Scooping ship <c>GhostOwner.NetworkId</c>. 0 means the crystal expired
        /// (no cargo, no collect sound).
        /// </summary>
        public int CollectorNetworkId;

        /// <summary>
        /// Crystal colour: 0 regular, 1 yellow team/territory, 2 blue commander miner
        /// (<see cref="TitanOrbit.Simulation.GemVisualTint"/>).
        /// </summary>
        public byte Tint;

        /// <summary>Cargo actually added. 0 on expiry. May be less than the crystal when the hold is nearly full.</summary>
        public float Amount;
    }

    /// <summary>
    /// [NETCODE] Legacy partial-scoop notice. Pickup no longer emits this — a scoop destroys
    /// the crystal and sends <see cref="GemConsumedRpc"/>. Kept so in-flight packets still decode.
    /// </summary>
    public struct GemValueChangedRpc : IRpcCommand
    {
        /// <summary>Recipe SpawnId.</summary>
        public int SpawnId;

        /// <summary>Value remaining after the old partial take.</summary>
        public float RemainingValue;
    }

    /// <summary>
    /// [NETCODE] Server → all clients: tractor lock or unlock. Not a per-tick pose stream.
    /// TractorShipId 0 = unlocked (return to coast).
    /// </summary>
    public struct GemTractorLockRpc : IRpcCommand
    {
        /// <summary>Recipe SpawnId.</summary>
        public int SpawnId;

        /// <summary>Locking ship NetworkId, or 0 to unlock.</summary>
        public int TractorShipId;

        /// <summary>Primary wing index (ignored when unlocked).</summary>
        public byte TractorWingIndex;

        /// <summary>ServerTick index when deploy started (0 = unlocked).</summary>
        public uint TractorLockTick;

        /// <summary>Beam extend duration in seconds at lock time.</summary>
        public float TractorExtendDuration;

        /// <summary>
        /// <c>GemMotionState</c> phase at send. <see cref="GemMotionState.PhaseCommitted"/> means
        /// the lock already credited cargo; the client plays the suck-in and does not simulate a chase.
        /// </summary>
        public byte Phase;
    }

    /// <summary>
    /// [NETCODE] Server → one joining connection: current snapshot of one live gem
    /// (pose already integrated; value is whatever cargo is still in that crystal).
    /// </summary>
    public struct GemCatchUpRpc : IRpcCommand
    {
        /// <summary>Recipe SpawnId.</summary>
        public int SpawnId;

        /// <summary>Current wrapped logical pose.</summary>
        public float3 Position;

        /// <summary>Current velocity.</summary>
        public float3 Velocity;

        /// <summary>Current tumble.</summary>
        public float3 AngularVelocity;

        /// <summary>Current remaining value.</summary>
        public float Value;

        /// <summary>Current visual scale.</summary>
        public float Size;

        /// <summary>Original spawn time (lifetime / shrink).</summary>
        public float SpawnServerTime;

        /// <summary>Coast / Tractor / Idle.</summary>
        public byte Phase;

        /// <summary>Burst slot (presentation only).</summary>
        public byte BurstIndex;

        /// <summary>
        /// Crystal tint: 0 = red, 1 = yellow triangle, 2 = blue top-miner
        /// (<see cref="TitanOrbit.Simulation.GemVisualTint"/>).
        /// </summary>
        public byte IsBonusGem;

        /// <summary>Spilling ship NetworkId, or 0.</summary>
        public int ExcludePickupNetworkId;

        /// <summary>Self-pickup block end time, or 0.</summary>
        public float ExcludePickupUntilServerTime;

        /// <summary>Active tractor ship, or 0.</summary>
        public int TractorShipId;

        /// <summary>Primary wing when tractored.</summary>
        public byte TractorWingIndex;

        /// <summary>Deploy lock tick.</summary>
        public uint TractorLockTick;

        /// <summary>Deploy extend duration.</summary>
        public float TractorExtendDuration;

        /// <summary>
        /// Asteroid-destroy first-dibs ship, or 0. Late joiners need this so reserved
        /// gems stay dim until the window ends.
        /// </summary>
        public int ExclusiveClaimNetworkId;
    }

    /// <summary>Server connection tag: live-gem catch-up RPCs dumped once.</summary>
    public struct GemCatchUpSent : IComponentData { }

    /// <summary>
    /// [NETCODE] Client → server: the ground rectangle the gameplay camera can see, plus whether
    /// the full minimap is open. The server stores this on the connection and does not recompute
    /// cameras. Sent when the view moves, not every tick. Layout changes need a headless rebuild.
    /// </summary>
    public struct ViewInterestCommand : IRpcCommand
    {
        /// <summary>Look-at point on the XZ ground plane (world units).</summary>
        public float3 Center;

        /// <summary>Half the visible ground width (world units).</summary>
        public float HalfWidth;

        /// <summary>Half the visible ground height (world units).</summary>
        public float HalfHeight;

        /// <summary>1 when the expanded map, death picker, or comms dock is open.</summary>
        public byte FullMap;
    }

    /// <summary>
    /// [NETCODE] Server → one client: up to 8 ship positions for the expanded minimap.
    /// No rotation, weapons, health, or troop counts. Several packets share one
    /// <see cref="Generation"/> when more than 8 ships exist.
    /// </summary>
    public struct ShipBlipSnapshotRpc : IRpcCommand
    {
        /// <summary>Flush id. Packets from an older flush are ignored.</summary>
        public byte Generation;

        /// <summary>Index of this packet inside the flush (0-based).</summary>
        public byte PacketIndex;

        /// <summary>How many packets belong to this flush.</summary>
        public byte PacketCount;

        /// <summary>Live slots in this packet (0–8).</summary>
        public byte Count;

        /// <summary>Ship network id, slot 0.</summary>
        public int N0;
        /// <summary>World X, slot 0.</summary>
        public float X0;
        /// <summary>World Z, slot 0.</summary>
        public float Z0;
        /// <summary>Team byte, slot 0.</summary>
        public byte Team0;
        /// <summary>Ship level, slot 0.</summary>
        public byte Level0;
        /// <summary>Mega / dead / awaiting-team bits, slot 0.</summary>
        public byte Flags0;

        /// <summary>Ship network id, slot 1.</summary>
        public int N1;
        /// <summary>World X, slot 1.</summary>
        public float X1;
        /// <summary>World Z, slot 1.</summary>
        public float Z1;
        /// <summary>Team byte, slot 1.</summary>
        public byte Team1;
        /// <summary>Ship level, slot 1.</summary>
        public byte Level1;
        /// <summary>Mega / dead / awaiting-team bits, slot 1.</summary>
        public byte Flags1;

        /// <summary>Ship network id, slot 2.</summary>
        public int N2;
        /// <summary>World X, slot 2.</summary>
        public float X2;
        /// <summary>World Z, slot 2.</summary>
        public float Z2;
        /// <summary>Team byte, slot 2.</summary>
        public byte Team2;
        /// <summary>Ship level, slot 2.</summary>
        public byte Level2;
        /// <summary>Mega / dead / awaiting-team bits, slot 2.</summary>
        public byte Flags2;

        /// <summary>Ship network id, slot 3.</summary>
        public int N3;
        /// <summary>World X, slot 3.</summary>
        public float X3;
        /// <summary>World Z, slot 3.</summary>
        public float Z3;
        /// <summary>Team byte, slot 3.</summary>
        public byte Team3;
        /// <summary>Ship level, slot 3.</summary>
        public byte Level3;
        /// <summary>Mega / dead / awaiting-team bits, slot 3.</summary>
        public byte Flags3;

        /// <summary>Ship network id, slot 4.</summary>
        public int N4;
        /// <summary>World X, slot 4.</summary>
        public float X4;
        /// <summary>World Z, slot 4.</summary>
        public float Z4;
        /// <summary>Team byte, slot 4.</summary>
        public byte Team4;
        /// <summary>Ship level, slot 4.</summary>
        public byte Level4;
        /// <summary>Mega / dead / awaiting-team bits, slot 4.</summary>
        public byte Flags4;

        /// <summary>Ship network id, slot 5.</summary>
        public int N5;
        /// <summary>World X, slot 5.</summary>
        public float X5;
        /// <summary>World Z, slot 5.</summary>
        public float Z5;
        /// <summary>Team byte, slot 5.</summary>
        public byte Team5;
        /// <summary>Ship level, slot 5.</summary>
        public byte Level5;
        /// <summary>Mega / dead / awaiting-team bits, slot 5.</summary>
        public byte Flags5;

        /// <summary>Ship network id, slot 6.</summary>
        public int N6;
        /// <summary>World X, slot 6.</summary>
        public float X6;
        /// <summary>World Z, slot 6.</summary>
        public float Z6;
        /// <summary>Team byte, slot 6.</summary>
        public byte Team6;
        /// <summary>Ship level, slot 6.</summary>
        public byte Level6;
        /// <summary>Mega / dead / awaiting-team bits, slot 6.</summary>
        public byte Flags6;

        /// <summary>Ship network id, slot 7.</summary>
        public int N7;
        /// <summary>World X, slot 7.</summary>
        public float X7;
        /// <summary>World Z, slot 7.</summary>
        public float Z7;
        /// <summary>Team byte, slot 7.</summary>
        public byte Team7;
        /// <summary>Ship level, slot 7.</summary>
        public byte Level7;
        /// <summary>Mega / dead / awaiting-team bits, slot 7.</summary>
        public byte Flags7;
    }

    /// <summary>
    /// [NETCODE] Server → one client: up to 4 scoreboard rows. No positions.
    /// Keeps the leaderboard and top-of-team dots when the ship ghost is off-screen.
    /// Each row also carries branch, family, and Titan catalog index so the board can
    /// name the hull without the ghost.
    /// </summary>
    public struct ShipRosterSnapshotRpc : IRpcCommand
    {
        /// <summary>Flush id. Packets from an older flush are ignored.</summary>
        public byte Generation;

        /// <summary>Index of this packet inside the flush (0-based).</summary>
        public byte PacketIndex;

        /// <summary>How many packets belong to this flush.</summary>
        public byte PacketCount;

        /// <summary>Live slots in this packet (0–4).</summary>
        public byte Count;

        /// <summary>Ship network id, slot 0.</summary>
        public int N0;
        /// <summary>Team byte, slot 0.</summary>
        public byte Team0;
        /// <summary>Ship level, slot 0.</summary>
        public byte Level0;
        /// <summary>Mega / dead / awaiting-team bits, slot 0.</summary>
        public byte Flags0;
        /// <summary>Upgrade-tree branch, slot 0. With family and level this names the hull.</summary>
        public byte Branch0;
        /// <summary>Ship family config index, slot 0. 0 is the home family.</summary>
        public byte Family0;
        /// <summary>Titan catalog index when the mega flag is set, slot 0. Otherwise 0.</summary>
        public ushort Mega0;
        /// <summary>Match kills, slot 0.</summary>
        public int Kills0;
        /// <summary>Gems deposited, slot 0.</summary>
        public int Gems0;
        /// <summary>People delivered, slot 0.</summary>
        public int People0;
        /// <summary>Gems given away that teammates used, slot 0.</summary>
        public int Shared0;
        /// <summary>Match score, slot 0.</summary>
        public int Score0;

        /// <summary>Ship network id, slot 1.</summary>
        public int N1;
        /// <summary>Team byte, slot 1.</summary>
        public byte Team1;
        /// <summary>Ship level, slot 1.</summary>
        public byte Level1;
        /// <summary>Mega / dead / awaiting-team bits, slot 1.</summary>
        public byte Flags1;
        /// <summary>Upgrade-tree branch, slot 1. With family and level this names the hull.</summary>
        public byte Branch1;
        /// <summary>Ship family config index, slot 1. 0 is the home family.</summary>
        public byte Family1;
        /// <summary>Titan catalog index when the mega flag is set, slot 1. Otherwise 0.</summary>
        public ushort Mega1;
        /// <summary>Match kills, slot 1.</summary>
        public int Kills1;
        /// <summary>Gems deposited, slot 1.</summary>
        public int Gems1;
        /// <summary>People delivered, slot 1.</summary>
        public int People1;
        /// <summary>Gems given away that teammates used, slot 1.</summary>
        public int Shared1;
        /// <summary>Match score, slot 1.</summary>
        public int Score1;

        /// <summary>Ship network id, slot 2.</summary>
        public int N2;
        /// <summary>Team byte, slot 2.</summary>
        public byte Team2;
        /// <summary>Ship level, slot 2.</summary>
        public byte Level2;
        /// <summary>Mega / dead / awaiting-team bits, slot 2.</summary>
        public byte Flags2;
        /// <summary>Upgrade-tree branch, slot 2. With family and level this names the hull.</summary>
        public byte Branch2;
        /// <summary>Ship family config index, slot 2. 0 is the home family.</summary>
        public byte Family2;
        /// <summary>Titan catalog index when the mega flag is set, slot 2. Otherwise 0.</summary>
        public ushort Mega2;
        /// <summary>Match kills, slot 2.</summary>
        public int Kills2;
        /// <summary>Gems deposited, slot 2.</summary>
        public int Gems2;
        /// <summary>People delivered, slot 2.</summary>
        public int People2;
        /// <summary>Gems given away that teammates used, slot 2.</summary>
        public int Shared2;
        /// <summary>Match score, slot 2.</summary>
        public int Score2;

        /// <summary>Ship network id, slot 3.</summary>
        public int N3;
        /// <summary>Team byte, slot 3.</summary>
        public byte Team3;
        /// <summary>Ship level, slot 3.</summary>
        public byte Level3;
        /// <summary>Mega / dead / awaiting-team bits, slot 3.</summary>
        public byte Flags3;
        /// <summary>Upgrade-tree branch, slot 3. With family and level this names the hull.</summary>
        public byte Branch3;
        /// <summary>Ship family config index, slot 3. 0 is the home family.</summary>
        public byte Family3;
        /// <summary>Titan catalog index when the mega flag is set, slot 3. Otherwise 0.</summary>
        public ushort Mega3;
        /// <summary>Match kills, slot 3.</summary>
        public int Kills3;
        /// <summary>Gems deposited, slot 3.</summary>
        public int Gems3;
        /// <summary>People delivered, slot 3.</summary>
        public int People3;
        /// <summary>Gems given away that teammates used, slot 3.</summary>
        public int Shared3;
        /// <summary>Match score, slot 3.</summary>
        public int Score3;
    }

    /// <summary>
    /// [NETCODE] Server → one client: a mine whose owner ship is off-screen but the mine
    /// itself is inside the camera view. <see cref="Visible"/> 0 removes it without an explosion.
    /// </summary>
    public struct MineVisibleRpc : IRpcCommand
    {
        /// <summary>1 = show or refresh, 0 = silent hide.</summary>
        public byte Visible;

        /// <summary>Same id as <see cref="DeployedMineElement.Sequence"/>.</summary>
        public uint Sequence;

        /// <summary>Owner ship network id.</summary>
        public int OwnerNetworkId;

        /// <summary>Logical world position (Y unused).</summary>
        public float3 Position;

        /// <summary>Owner team byte.</summary>
        public byte OwnerTeam;

        /// <summary>Store purchase level.</summary>
        public int ItemLevel;

        /// <summary>Fuse end time on the server clock.</summary>
        public double ExpireTime;

        /// <summary>Place time on the server clock.</summary>
        public double PlaceTime;

        /// <summary>Fuse HP at place.</summary>
        public int MaxHealth;

        /// <summary>Center damage.</summary>
        public float Damage;

        /// <summary>Bomb mesh scale.</summary>
        public float VisualScale;

        /// <summary>Burst VFX scale.</summary>
        public float ExplosionVfxScale;
    }

    /// <summary>
    /// [NETCODE] Client → server: this connection is a signed-in Unity account
    /// (Google or username/password), not a guest guid. The connection itself is
    /// the identity. Handled by <see cref="OrbitUnlockedGiftServerSystem"/>.
    /// </summary>
    public struct SessionDurableAccountCommand : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Server → one client: this player's Unity id is on the admin gift list.
    /// The gift button stays hidden until this arrives.
    /// </summary>
    public struct GiftAdminAccessRpc : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Client → server: an admin opened the gift list and wants the
    /// current match roster once. <see cref="RequestId"/> is echoed on each reply
    /// so a second refresh does not mix with the first.
    /// </summary>
    public struct RequestGiftRosterCommand : IRpcCommand
    {
        /// <summary>Client-chosen id for this open or refresh. Not a player id.</summary>
        public byte RequestId;
    }

    /// <summary>
    /// [NETCODE] Server → the admin who asked: one person currently in the match.
    /// <see cref="Count"/> 0 means the match has no connections to list.
    /// </summary>
    public struct GiftRosterEntryRpc : IRpcCommand
    {
        /// <summary>Same value as <see cref="RequestGiftRosterCommand.RequestId"/>.</summary>
        public byte RequestId;

        /// <summary>Index of this row, starting at 0.</summary>
        public byte Index;

        /// <summary>How many rows belong to this request. 0 when the match is empty.</summary>
        public byte Count;

        /// <summary>Connection network id the gift command should name.</summary>
        public int NetworkId;

        /// <summary>Nameplate name. Empty when that player has not sent one yet.</summary>
        public FixedString64Bytes DisplayName;

        /// <summary>1 when this connection has a signed-in Unity account. 0 for a guest.</summary>
        public byte SignedIn;
    }

    /// <summary>
    /// [NETCODE] Client → server: gift Orbit Unlocked to the connection with this network id.
    /// The server resolves that id to a Unity player id. Clients never send the player id.
    /// </summary>
    public struct GiftOrbitUnlockedCommand : IRpcCommand
    {
        /// <summary>Network id from <see cref="GiftRosterEntryRpc"/>.</summary>
        public int TargetNetworkId;
    }

    /// <summary>
    /// [NETCODE] Server → the admin who clicked Gift.
    /// Status 0 failed, 1 granted, 2 already unlocked, 3 another gift is still sending.
    /// </summary>
    public struct GiftOrbitUnlockedResultRpc : IRpcCommand
    {
        /// <summary>Network id that was gifted, or the one the click named.</summary>
        public int TargetNetworkId;

        /// <summary>0 failed, 1 granted, 2 already unlocked, 3 still sending.</summary>
        public byte Status;
    }

    /// <summary>
    /// [NETCODE] Server → the gifted player only. Their client reads Cloud Save
    /// and turns on the same unlock a purchase would.
    /// </summary>
    public struct OrbitUnlockedGiftedRpc : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Client → server: gift the beta-tester item to this connection.
    /// Same rules as <see cref="GiftOrbitUnlockedCommand"/>: an allowlisted admin,
    /// and the server resolves the Unity player id. Clients never send that id.
    /// </summary>
    public struct GiftBetaTesterCommand : IRpcCommand
    {
        /// <summary>Network id from <see cref="GiftRosterEntryRpc"/>.</summary>
        public int TargetNetworkId;
    }

    /// <summary>
    /// [NETCODE] Server → the admin who clicked BETA.
    /// Status bytes match <see cref="OrbitUnlockedGiftServerSystem"/>:
    /// 0 failed, 1 granted, 2 already owned, 3 another gift is still sending.
    /// </summary>
    public struct GiftBetaTesterResultRpc : IRpcCommand
    {
        /// <summary>Network id that was gifted, or the one the click named.</summary>
        public int TargetNetworkId;

        /// <summary>0 failed, 1 granted, 2 already owned, 3 still sending.</summary>
        public byte Status;
    }

    /// <summary>
    /// [NETCODE] Server → the gifted player only. Their client reads Cloud Save
    /// and shows the Escape BETA button.
    /// </summary>
    public struct BetaTesterGiftedRpc : IRpcCommand { }

    /// <summary>
    /// [NETCODE] Client → server: the beta menu's toggle bits.
    /// Ignored unless this connection has been verified as a beta tester.
    /// <see cref="BetaTesterClientFlags"/> is the bit layout.
    /// </summary>
    public struct SetBetaTesterTogglesCommand : IRpcCommand
    {
        /// <summary>Requested bits. The server masks to the known flags.</summary>
        public byte Flags;
    }

    /// <summary>
    /// [NETCODE] Server → one client: whether this connection owns beta tester,
    /// and which toggle bits purchases will honor. Prices stay normal until this arrives.
    /// </summary>
    public struct BetaTesterSessionRpc : IRpcCommand
    {
        /// <summary>1 when this connection may use beta features. 0 otherwise.</summary>
        public byte Owned;

        /// <summary>Confirmed toggle bits. Zero when <see cref="Owned"/> is 0.</summary>
        public byte Flags;
    }

    /// <summary>
    /// [NETCODE] Client → server: the NOTES screen opened and wants the saved log.
    /// <see cref="RequestId"/> is echoed on each reply so a second open does not
    /// mix rows with the first. Handled by <see cref="BetaFeedbackServerSystem"/>.
    /// </summary>
    public struct RequestBetaFeedbackListCommand : IRpcCommand
    {
        /// <summary>Client-chosen id for this open or refresh. Not a player id.</summary>
        public byte RequestId;
    }

    /// <summary>
    /// [NETCODE] Client → server: one field note. The hull snapshot was taken on the
    /// client when the NOTES screen opened (ship, gun, level, added ability levels).
    /// There is no clock field — that snapshot is the stamp. The server appends a line
    /// to BetaFeedback.log only when this connection owns the beta-tester item.
    /// </summary>
    public struct SubmitBetaFeedbackCommand : IRpcCommand
    {
        /// <summary>Nameplate name at send time.</summary>
        public FixedString64Bytes PlayerName;

        /// <summary>Family and chassis the player owned when the screen opened.</summary>
        public FixedString128Bytes ShipName;

        /// <summary>Gun they were firing (B-key bank, or the heal bank).</summary>
        public FixedString64Bytes GunName;

        /// <summary>Upgrade-ladder level. 0 means they had no hull.</summary>
        public int ShipLevel;

        /// <summary>Branch within that ship level (0-based).</summary>
        public int BranchIndex;

        /// <summary>
        /// Ability purchases above zero, such as "Fire Power 2, Move Speed 1".
        /// "none" when they had not added any.
        /// </summary>
        public FixedString512Bytes Abilities;

        /// <summary>What they typed. May be empty — a snapshot alone is still a note.</summary>
        public FixedString512Bytes Note;
    }

    /// <summary>
    /// [NETCODE] Client → server: remove one saved note by id.
    /// The server rewrites BetaFeedback.log without that line.
    /// </summary>
    public struct DeleteBetaFeedbackCommand : IRpcCommand
    {
        /// <summary>Id from <see cref="BetaFeedbackEntryRpc.Id"/>.</summary>
        public int Id;
    }

    /// <summary>
    /// [NETCODE] Server → the client who asked for the log: one saved note.
    /// Index 0 is the newest of this batch. <see cref="Count"/> is how many rows
    /// belong to <see cref="RequestId"/> (not the full file, which can be older).
    /// </summary>
    public struct BetaFeedbackEntryRpc : IRpcCommand
    {
        /// <summary>Same value as <see cref="RequestBetaFeedbackListCommand.RequestId"/>.</summary>
        public byte RequestId;

        /// <summary>Index of this row in the batch, starting at 0 (newest first).</summary>
        public int Index;

        /// <summary>How many rows belong to this request.</summary>
        public int Count;

        /// <summary>Stable id used by <see cref="DeleteBetaFeedbackCommand"/>.</summary>
        public int Id;

        /// <summary>Name stored with the note.</summary>
        public FixedString64Bytes PlayerName;

        /// <summary>Hull name stored with the note.</summary>
        public FixedString128Bytes ShipName;

        /// <summary>Gun name stored with the note.</summary>
        public FixedString64Bytes GunName;

        /// <summary>Ship level stored with the note.</summary>
        public int ShipLevel;

        /// <summary>Branch stored with the note.</summary>
        public int BranchIndex;

        /// <summary>Added ability levels stored with the note.</summary>
        public FixedString512Bytes Abilities;

        /// <summary>Typed note. May be empty.</summary>
        public FixedString512Bytes Note;
    }

    /// <summary>
    /// [NETCODE] Server → the client who asked for the log: the batch is finished.
    /// <see cref="Total"/> is every line in the file. <see cref="Shown"/> is how many
    /// <see cref="BetaFeedbackEntryRpc"/> rows were sent (the newest slice).
    /// Total −1 means the server checkbox is off, so nothing was read.
    /// </summary>
    public struct BetaFeedbackListDoneRpc : IRpcCommand
    {
        /// <summary>Same value as <see cref="RequestBetaFeedbackListCommand.RequestId"/>.</summary>
        public byte RequestId;

        /// <summary>Rows sent in this batch.</summary>
        public int Shown;

        /// <summary>Lines in the file, or −1 when field notes are off on the server.</summary>
        public int Total;
    }

    /// <summary>
    /// [NETCODE] Server → the client who sent or deleted a note.
    /// Status: 1 saved, 2 deleted, 3 server checkbox off, 4 id not in the file, 5 file full.
    /// </summary>
    public struct BetaFeedbackMutationResultRpc : IRpcCommand
    {
        /// <summary>1 saved, 2 deleted, 3 off, 4 missing, 5 file full.</summary>
        public byte Status;

        /// <summary>New id after a save, or the id the delete named.</summary>
        public int Id;
    }

    /// <summary>
    /// [NETCODE] Server → the owning client, once when a ship↔ship contact starts.
    /// Carries the other hull's pre-collision velocity and mass so resim can run
    /// the same velocity impulse. It does not correct position. Not sent again on
    /// later ticks of that overlap.
    /// </summary>
    public struct ShipShipContactSampleRpc : IRpcCommand
    {
        /// <summary><see cref="GhostOwner.NetworkId"/> of the other hull.</summary>
        public int OtherNetworkId;

        /// <summary>Other hull's planar velocity at contact, before the bounce impulse.</summary>
        public float3 OtherVelocity;

        /// <summary>Hull + cargo mass of the other ship, for its half of the bounce impulse.</summary>
        public float OtherMass;
    }

    /// <summary>
    /// [NETCODE] A command-seat player turns one AI job on or off for the whole team.
    /// The server writes that one mask onto <see cref="BotAiFocus"/> for every spawned
    /// bot on the speaker's team, and remembers it for the next spawn. Clients see the
    /// byte through ghost replication — this RPC is the click, not the ongoing state.
    /// Adding fields changes the protocol: client and Linux headless rebuild together.
    /// Handled by <see cref="BotAiFocusServerSystem"/>.
    /// </summary>
    public struct SetBotAiFocusCommand : IRpcCommand
    {
        /// <summary>
        /// Unused. Per-ship clicks are rejected. Kept so the RPC layout stays put.
        /// </summary>
        public int TargetNetworkId;

        /// <summary>One <see cref="TheatricalAiFocus"/> bit. All / None is rejected.</summary>
        public byte Bit;

        /// <summary>1 turns the bit on. 0 turns it off. Clearing the last bit idles the fleet.</summary>
        public byte On;

        /// <summary>
        /// Must be 1. The bit applies to every spawned bot on the speaker's team.
        /// 0 is rejected so one hull cannot keep its own mask.
        /// </summary>
        public byte ApplyAll;
    }

    /// <summary>
    /// [NETCODE] The orbit menu's auto-purchase marks. One branch per tree level,
    /// 2 through 7. <see cref="AiUpgradeRoute.Unset"/> means that level is not on
    /// the path. Handled by <see cref="AiUpgradeRouteServerSystem"/>.
    /// </summary>
    public struct SetAiUpgradeRouteCommand : IRpcCommand
    {
        /// <summary>Level 2 branch, or <see cref="AiUpgradeRoute.Unset"/>.</summary>
        public byte B2;
        /// <summary>Level 3 branch, or <see cref="AiUpgradeRoute.Unset"/>.</summary>
        public byte B3;
        /// <summary>Level 4 branch, or <see cref="AiUpgradeRoute.Unset"/>.</summary>
        public byte B4;
        /// <summary>Level 5 branch, or <see cref="AiUpgradeRoute.Unset"/>.</summary>
        public byte B5;
        /// <summary>Level 6 branch, or <see cref="AiUpgradeRoute.Unset"/>.</summary>
        public byte B6;
        /// <summary>Level 7 branch, or <see cref="AiUpgradeRoute.Unset"/>.</summary>
        public byte B7;
        /// <summary>
        /// Planet whose tree these marks were pinned on. 0 means no moon yet.
        /// Autopilot buys on this world so the family matches the cards.
        /// </summary>
        public int StorePlanetId;
    }
}

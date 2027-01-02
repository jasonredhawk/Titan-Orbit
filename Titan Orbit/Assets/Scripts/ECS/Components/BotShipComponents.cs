using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only marker on an AI hull. Not ghosted. Orphan cleanup and the bot brain
    /// key off this so a hull with no player connection is not destroyed.
    /// </summary>
    public struct BotShipTag : IComponentData
    {
    }

    /// <summary>
    /// Server-only marker on a player hull whose owner is in idle theatrical mode.
    /// The bot brain flies this ship. It is not a spawned bot: the real
    /// <see cref="GhostOwner"/> stays, so orphan cleanup, roster slots, and
    /// relevancy keep treating it as that player.
    /// </summary>
    public struct TheatricalAutopilotTag : IComponentData
    {
    }

    /// <summary>
    /// Server-only latch: this hull died while AI was flying it (a spawned bot, or the
    /// owner's idle theatrical brain). Respawn goes to the closest friendly planet.
    /// An active player hull never gets this, so they still pick the world.
    /// Not ghosted — the death plaque reads the local camera latch instead.
    /// </summary>
    public struct ShipAutoClosestRespawn : IComponentData
    {
    }

    /// <summary>
    /// Ghosted hull override. Commander material orders leave <see cref="Active"/> at 0
    /// and copy paint onto <see cref="ShipAccentColors"/> instead, so the mesh stays
    /// this ship's own hull. Combat stats stay on <see cref="ShipState"/>.
    /// <para>
    /// [NETCODE] Baked on the ship ghost. A runtime-only add does not replicate.
    /// </para>
    /// </summary>
    public struct BotShipLook : IComponentData
    {
        /// <summary>1 would replace the mesh. Material orders keep this 0.</summary>
        [GhostField] public byte Active;

        /// <summary>PlanetShipFamilyConfig index of the commander's ship.</summary>
        [GhostField] public byte FamilyIndex;

        /// <summary>Commander upgrade-tree level used only for the mesh.</summary>
        [GhostField] public int Level;

        /// <summary>Commander branch used only for the mesh.</summary>
        [GhostField] public int BranchIndex;

        /// <summary>1 when the commander is flying a MEGA hull.</summary>
        [GhostField] public byte Mega;

        /// <summary>MEGA catalog index when <see cref="Mega"/> is 1.</summary>
        [GhostField] public ushort MegaCatalogIndex;
    }

    /// <summary>
    /// Which jobs a spawned AI hull is allowed to pick. One byte, five bits, the
    /// same flags as <see cref="TheatricalAiFocus"/>. The leaderboard paints this
    /// ghost, and <see cref="BotShipBrainSystem"/> reads it on the server.
    /// <para>
    /// [NETCODE] Baked on the ship ghost next to <see cref="BotShipLook"/>. A
    /// component added only at runtime does not replicate, so every client would
    /// keep showing the default mask. Player hulls carry the byte too and leave
    /// it at <see cref="TheatricalAiFocusRules.Classic"/>; only a <see cref="BotShipTag"/>
    /// hull is flown from it. A zero byte means every job is off and the hull idles.
    /// Spawn copies <see cref="TeamBotAiFocusRoster"/> when a commander has set one,
    /// otherwise Classic, which is non-zero, so a new bot does not start idle.
    /// </para>
    /// </summary>
    public struct BotAiFocus : IComponentData
    {
        /// <summary>
        /// Bit mask of <see cref="TheatricalAiFocus"/>. 0 is idle. Spawn copies the
        /// team's shared mask, or Classic when a commander has not set one yet.
        /// Later writes come from <c>SetBotAiFocusCommand</c>, always for the whole team.
        /// </summary>
        [GhostField] public byte Mask;
    }

    /// <summary>
    /// One job mask per playable team. Server only — not a ghost. The leaderboard
    /// reads the same byte off any bot on that team. A new bot copies it at spawn
    /// so the fleet cannot drift back to per-ship toggles.
    /// </summary>
    public struct TeamBotAiFocusRoster : IComponentData
    {
        public byte MaskA;
        public byte MaskB;
        public byte MaskC;
        public byte MaskD;
        public byte MaskE;

        /// <summary>Bit 0 is Team A. Set once a commander has written that team.</summary>
        public byte Written;
    }

    /// <summary>Read and write <see cref="TeamBotAiFocusRoster"/> by <see cref="TeamId"/>.</summary>
    public static class TeamBotAiFocusRosterMath
    {
        /// <summary>
        /// True when a commander has saved a mask for <paramref name="team"/>.
        /// Otherwise <paramref name="mask"/> is Classic and the caller may copy a live bot.
        /// </summary>
        public static bool TryRead(in TeamBotAiFocusRoster roster, TeamId team, out byte mask)
        {
            int bit = TeamBit(team);
            if (bit < 0 || (roster.Written & (1 << bit)) == 0)
            {
                mask = (byte)TheatricalAiFocusRules.Classic;
                return false;
            }

            mask = Raw(in roster, bit);
            return true;
        }

        /// <summary>Stores one mask and marks that team as commander-written.</summary>
        public static void Write(ref TeamBotAiFocusRoster roster, TeamId team, byte mask)
        {
            int bit = TeamBit(team);
            if (bit < 0)
                return;

            switch (bit)
            {
                case 0: roster.MaskA = mask; break;
                case 1: roster.MaskB = mask; break;
                case 2: roster.MaskC = mask; break;
                case 3: roster.MaskD = mask; break;
                default: roster.MaskE = mask; break;
            }

            roster.Written |= (byte)(1 << bit);
        }

        static int TeamBit(TeamId team)
        {
            int index = (int)team - (int)TeamId.TeamA;
            if (index < 0 || index > 4)
                return -1;
            return index;
        }

        static byte Raw(in TeamBotAiFocusRoster roster, int bit)
        {
            switch (bit)
            {
                case 0: return roster.MaskA;
                case 1: return roster.MaskB;
                case 2: return roster.MaskC;
                case 3: return roster.MaskD;
                default: return roster.MaskE;
            }
        }
    }

    /// <summary>
    /// What the brain is doing this decision. Server-only — not a ghost field.
    /// </summary>
    public enum BotTaskKind : byte
    {
        None = 0,
        Mine = 1,
        Deposit = 2,
        /// <summary>
        /// Dock a friendly moon. <see cref="BotShipBrain.UpgradeNoun"/> says whether
        /// that landing buys the next hull or raises the planet level. A turret
        /// upgrade uses <see cref="FundTurret"/> instead.
        /// </summary>
        Upgrade = 3,
        LoadTroops = 4,
        UnloadTroops = 5,
        /// <summary>
        /// Commander capture order: bring troops to the named planet until it is ours. A ship with troops
        /// aboard goes at once, and an empty one loads first. While on it, the ship's own task is
        /// <see cref="LoadTroops"/> or <see cref="UnloadTroops"/>.
        /// </summary>
        Transport = 6,
        Attack = 7,
        Defend = 8,
        Follow = 9,
        Hold = 10,
        /// <summary>Fly to a ping and stop. Does not mine or peel off to fight.</summary>
        Advance = 11,
        /// <summary>Scoop loose gems from a rock or ship this hull just destroyed.</summary>
        Collect = 12,
        /// <summary>
        /// Sit still on a defense pad so cargo funds that turret, then moon-dock the rest.
        /// </summary>
        FundTurret = 13,
        /// <summary>
        /// Commander regroup order: come to the named friendly planet, load troops there and wait with
        /// the others. While on it, the ship's own task is <see cref="LoadTroops"/>, and then
        /// <see cref="Hold"/>.
        /// </summary>
        Regroup = 14,
    }

    /// <summary>
    /// Attack intercept. Server-only, advanced with distance and clock compares.
    /// <see cref="None"/> when this hull is not fighting a ship.
    /// </summary>
    public enum BotEngagePhase : byte
    {
        None = 0,
        /// <summary>No live target yet. The next scan names one and starts an approach.</summary>
        Acquire = 1,
        /// <summary>Outside gun range. Close while the nose stays on the lead.</summary>
        Approach = 2,
        /// <summary>In range. Face the lead, hold distance, and keep firing.</summary>
        Commit = 3,
        /// <summary>Left the gun band or sat in a ring. Break the ring, then resume the same target.</summary>
        Reevaluate = 4,
    }

    /// <summary>
    /// Where a troop drop on a world with living turrets has got to. Rewritten every tick
    /// of the unload. Server-only.
    /// </summary>
    public enum BotDropPhase : byte
    {
        /// <summary>Flying to the drop spot, or not dropping on a defended world.</summary>
        None = 0,
        /// <summary><see cref="BotShipBrain.TurretSlot"/> covers the drop spot and has to go first.</summary>
        ClearingTurret = 1,
        /// <summary>In the ring at an open spot, launching.</summary>
        Dropping = 2,
    }

    /// <summary>
    /// Server-only task memory for one AI ship. Re-decided about twice a second.
    /// Steering reads <see cref="Goal"/> every tick.
    /// </summary>
    public struct BotShipBrain : IComponentData
    {
        public BotTaskKind Task;
        /// <summary>
        /// Ship or planet while <see cref="Task"/> is <see cref="BotTaskKind.Upgrade"/>.
        /// <see cref="BotUpgradeNoun"/>. The aim end copies this so self-comms can say
        /// Ship vs Planet the way Mining says Asteroid. Server-only.
        /// </summary>
        public byte UpgradeNoun;
        /// <summary>World time when the next asteroid / planet scan may run.</summary>
        public float NextDecisionTime;
        public float3 Goal;
        /// <summary>
        /// Mine tasks: distance from the rock center where the hull should stop
        /// (visual surface plus a small gap). 0 for every other task.
        /// </summary>
        public float GoalRadius;
        /// <summary>Wreck position while <see cref="BotTaskKind.Collect"/> is gathering that burst.</summary>
        public float3 CollectOrigin;
        public int GoalPlanetId;
        /// <summary>
        /// Ship to follow or attack. While mining or scooping, the enemy guns are
        /// on. Cleared when that hull leaves secondary range. 0 when unused.
        /// </summary>
        public int GoalNetworkId;
        /// <summary>
        /// Ranks bought on this mining outing. Cleared on landing so the deposit
        /// itself does not buy. Before hull level 6 this stays at 1 after the one
        /// rank that helps the next haul. At level 6 it counts toward a full pass
        /// of all ten abilities.
        /// </summary>
        public byte AttributeBoughtWhileLanded;
        /// <summary>1 after this hull died. The next mining outing may buy one health rank, then this clears.</summary>
        public byte WantsHealthRank;
        /// <summary>1 after the guns ran the energy bar dry. The next outing may buy energy regen, then this clears.</summary>
        public byte WantsEnergyRegen;
        /// <summary>1 after the guns fired with energy to spare. Used once gem capacity is already caught up.</summary>
        public byte WantsOffenseRank;
        /// <summary>
        /// 1 while this hull is attacking or on the way to a capture. Deposits then
        /// leave <see cref="BotGemReserve"/> aboard. 0 on a funding landing, and the
        /// whole hold goes into the moon.
        /// </summary>
        public byte KeepGemBuffer;
        /// <summary>
        /// World time before this hull may buy or replace gear again. 0 while it is
        /// not docked, so the next landing checks the store immediately.
        /// </summary>
        public float GearNextTry;
        /// <summary>
        /// 1 after a hull purchase at the home moon failed because the bank could not pay
        /// and the cargo hold was already empty. Cleared when another deposit starts, so a
        /// short bank does not pull the ship off a rock every decision.
        /// </summary>
        public byte LevelBuyBlocked;
        /// <summary>1 while this hull is gathering or delivering troops to capture a planet.</summary>
        public byte SeekTroops;
        /// <summary>
        /// 1 after this hull has left to unload on <see cref="CapturePlanetId"/>.
        /// Stays set if a fight retasks the ship, so the drop resumes with whoever is still aboard.
        /// </summary>
        public byte DeliverTroops;
        /// <summary>Planet <see cref="SeekTroops"/> is trying to take. 0 when capture is not the task.</summary>
        public int CapturePlanetId;
        /// <summary>
        /// People this hull boards before it leaves for <see cref="CapturePlanetId"/>.
        /// A shared capture fills this hold; teammates carry the rest of the garrison.
        /// </summary>
        public int CapturePeopleNeeded;
        /// <summary>World time when <see cref="Task"/> or the people count last changed.</summary>
        public float TaskClock;
        /// <summary>People aboard when <see cref="TaskClock"/> was stamped.</summary>
        public int PeopleSnapshot;
        /// <summary>
        /// 1 while the last tick was thrusting toward the hold. Stays 0 until the hull
        /// drifts out again, so thrust does not flip every tick at the stop radius.
        /// 2 is a dock-brake latch: thrust stays off until the moon is reached or it
        /// drifts out of brake range, so a long nose does not pulse into the rock.
        /// </summary>
        public byte ThrustHeld;
        /// <summary>Attack intercept phase. <see cref="BotEngagePhase.None"/> when not fighting a ship.</summary>
        public BotEngagePhase EngagePhase;
        /// <summary>World time when <see cref="EngagePhase"/> must advance. 0 when unused.</summary>
        public float EngageDeadline;
        /// <summary>
        /// +1 or -1 weave side for the current fight heading. 0 until the first
        /// jink. A new weave timer may flip it, so two hulls do not lock into
        /// the same circle.
        /// </summary>
        public sbyte ApproachSide;
        /// <summary>World time when the current fight weave or jink ends. 0 when unused.</summary>
        public float CombatWeaveUntil;
        /// <summary>Radians the current fight heading is meant to sit off the lead.</summary>
        public float CombatWeaveBias;
        /// <summary>Radians the fight heading currently sits off the lead, eased toward <see cref="CombatWeaveBias"/>.</summary>
        public float CombatWeaveBiasNow;
        /// <summary>1 while the current weave is a short jink. 0 while the nose is lining up to fire.</summary>
        public byte CombatWeaveJink;
        /// <summary>
        /// +1 or -1 while this hull is skirting an asteroid. Holds the side when both
        /// tangents score almost the same, so the nose does not flip across the rock.
        /// 0 when the path to the goal is clear.
        /// </summary>
        public sbyte AvoidSide;
        /// <summary>
        /// World time until <see cref="EvadeSide"/> stays put. 0 when this hull is
        /// only on the orbit bias. A new bullet does not flip the side before this.
        /// </summary>
        public float EvadeUntil;
        /// <summary>
        /// +1 or -1 drift side while a bullet is dodged. 0 when the nose is only
        /// on the orbit bias. The drift stays a few degrees off the lead.
        /// </summary>
        public sbyte EvadeSide;
        /// <summary>
        /// Missed approach windows on the current target. A living hull is not
        /// dropped because of this.
        /// </summary>
        public byte EngageTries;
        /// <summary>Ship the next acquire skips. 0 when unused.</summary>
        public int AvoidNetworkId;
        /// <summary>World time when <see cref="AvoidNetworkId"/> expires.</summary>
        public float AvoidUntil;
        /// <summary>
        /// World time until a living attack or secondary target may be replaced by a closer hull.
        /// A dead, landed, or out-of-leash ship does not wait this out. 0 when unused.
        /// </summary>
        public float CombatStickUntil;
        /// <summary>
        /// Friendly world this ship is still raising after a capture. 0 when it is not
        /// securing one. Kept across death so the haul resumes on the same planet.
        /// </summary>
        public int InvestPlanetId;
        /// <summary>
        /// <see cref="InvestPlanetId"/>'s level when the secure started. The ship stays
        /// until the world is above this (or already 6), garrisoned, and has a turret.
        /// </summary>
        public byte InvestBaselineLevel;
        /// <summary>
        /// 1 while this ship is upgrading and must not start a new capture. 0 once the
        /// brain has put it on one, or when there is nothing left to upgrade. An unload
        /// already in the ring still finishes.
        /// </summary>
        public byte FundBeforeCapture;
        /// <summary>
        /// World time before this ship may start another capture while it still has
        /// upgrades to pay for. Pushed forward while a capture runs, so the wait begins
        /// when the capture ends. Kept across death. Not ghosted.
        /// </summary>
        public float CaptureRestUntil;
        /// <summary>
        /// World time this ship joined its current capture. A capture that drags on
        /// hands the ship back to upgrading. Unused when it is not capturing. Not ghosted.
        /// </summary>
        public float CaptureStartedAt;
        /// <summary>
        /// 1 after this haul already finished its pad visit. Cleared when the hold is
        /// empty so the next haul can raise a turret again.
        /// </summary>
        public byte TurretBeatPaid;
        /// <summary>Cargo aboard when this haul started sitting on the pad. 0 while still closing.</summary>
        public float TurretGemsAtSit;
        /// <summary>World time the hull first sat inside the pad. 0 while still closing.</summary>
        public float TurretSitSince;
        /// <summary>Pad index this haul is funding. Kept so a later scan does not switch pads mid-sit.</summary>
        public byte TurretSlot;
        /// <summary>Turret level on <see cref="TurretSlot"/> when the sit began. A higher level ends the sit.</summary>
        public byte TurretLevelAtSit;
        /// <summary>Defended world <see cref="DropAngle"/> was picked for. 0 when there is no drop spot.</summary>
        public int DropPlanetId;
        /// <summary>
        /// Radians around <see cref="DropPlanetId"/> where this hull means to unload. Fixed on
        /// the planet, so flying round to shoot one turret does not move the drop.
        /// </summary>
        public float DropAngle;
        /// <summary>World time <see cref="DropAngle"/> is next compared with other spots.</summary>
        public float DropPlanNext;
        /// <summary>Progress of that drop.</summary>
        public BotDropPhase DropPhase;
        /// <summary>
        /// 1 when bots on this team may buy a titan. Every human on the team already
        /// flies one, or the team has no human. Recomputed each tick from the ship
        /// list. Not ghosted. Cleared when Upgrade is off.
        /// </summary>
        public byte TeamTitansOpen;
        /// <summary>
        /// Owned world this bot is raising or buying so it can take that world's titan.
        /// 0 when it is not on that errand. Recomputed when the brain chooses. Not ghosted.
        /// </summary>
        public int TitanErrandPlanetId;
        /// <summary>1 when <see cref="TitanErrandPlanetId"/> can sell the titan right now.</summary>
        public byte TitanErrandReady;
        /// <summary>
        /// 1 once <see cref="GoalLevel6Branch"/> has been rolled. Kept across death and
        /// idle park so a half-built ladder is not abandoned for a new target.
        /// </summary>
        public byte GoalLevel6Chosen;
        /// <summary>
        /// Upgrade-tree branch (0–5) of the level-6 hull this ship is buying toward.
        /// Each bot rolls one reachable branch once. Later purchases only take a step
        /// that can still arrive there.
        /// </summary>
        public byte GoalLevel6Branch;
        /// <summary>
        /// <see cref="BotTeamOrder.Id"/> of the team order this hull was given by
        /// <see cref="BotOrderSplit"/>, or 0. Each AI ship works on one team order at a time.
        /// </summary>
        public int AssignedOrderId;
        /// <summary>
        /// <see cref="BotTeamOrder.Id"/> of a team order this hull has already finished.
        /// 0 when it has not finished one.
        /// </summary>
        public int FinishedOrderId;
        /// <summary>
        /// <see cref="BotTeamOrder.ExpireTime"/> of that finished order. Giving the same order again
        /// keeps its id but moves this time, so the ship goes back to work.
        /// </summary>
        public float FinishedOrderExpireTime;
        /// <summary>
        /// <see cref="BotTeamOrder.Id"/> of the last errand (an order for a few circled ships) this
        /// hull finished. Kept apart from <see cref="FinishedOrderId"/>, so finishing a team order
        /// afterwards does not send the ship back to its old errand.
        /// </summary>
        public int FinishedErrandId;
        /// <summary>
        /// 1 while this hull is finishing spheres already in flight before it leaves a
        /// friendly world that can no longer pack a full load. People transport must
        /// not launch another partial during that wait. 2 while an ordered ship has enough
        /// of a crew and is about to leave: nothing more is launched to it at all. 0 otherwise.
        /// </summary>
        public byte PausePartialLoad;
        /// <summary>
        /// 1 while afterburn is held on a long run. Stays 1 until energy falls through
        /// the floor or the goal is close, so the Shift flag does not flicker each tick.
        /// 0 when this hull is at cruise.
        /// </summary>
        public byte OverdriveHeld;
        /// <summary>
        /// World time when this hull started sitting still with no open asteroid heading.
        /// 0 when it is moving, a heading is clear, or it is already pushing through.
        /// </summary>
        public float AsteroidIdleSince;
        /// <summary>
        /// 1 after <see cref="AsteroidIdleSince"/> has lasted three seconds with every
        /// heading blocked. Stays 1 until a heading clears, so the hull keeps firing
        /// and thrusting through the rock on the goal line.
        /// </summary>
        public byte AsteroidPushThrough;
        /// <summary>
        /// 1 while a parked hull is getting out of the way of a friendly moon. Stays set until
        /// the hull is well clear of the moon's path, so the nose does not flip back and forth.
        /// </summary>
        public byte ClearingMoon;
        /// <summary>
        /// Last <see cref="TheatricalAiFocus"/> mask applied to this hull.
        /// The theatrical panel writes the live value on <see cref="ShipInput.TheatricalFocus"/>
        /// every tick. A difference retasks immediately instead of waiting out the
        /// half-second scan. Not ghosted.
        /// </summary>
        public byte AppliedTheatricalFocus;
        /// <summary>
        /// How far an Attack task may chase past gun range. 0 is a normal intercept.
        /// 1 is the theatrical pin: keep the quarry anywhere on the torus. 2 is a
        /// spawned bot seeking nearby: drop the quarry past AttackNearbyRange.
        /// Cleared when the task leaves Attack, or when the fight is already in gun range.
        /// Not ghosted.
        /// </summary>
        public byte TheatricalHunt;
        /// <summary>
        /// Drift, loop, and throttle memory for <see cref="ShipSteeringLogic"/>. It is what
        /// stops a hull from circling its goal. Cleared while parked, landed, or docking.
        /// Not ghosted.
        /// </summary>
        public ShipSteeringMemory Steering;

        /// <summary>
        /// Fresh task memory that still remembers the level-6 hull this ship is unlocking
        /// and the theatrical priority already applied, so a clear does not look like a new pin.
        /// </summary>
        public BotShipBrain ClearedKeepingGoal()
        {
            return new BotShipBrain
            {
                GoalLevel6Chosen = GoalLevel6Chosen,
                GoalLevel6Branch = GoalLevel6Branch,
                AssignedOrderId = AssignedOrderId,
                AppliedTheatricalFocus = AppliedTheatricalFocus,
                InvestPlanetId = InvestPlanetId,
                InvestBaselineLevel = InvestBaselineLevel,
                CaptureRestUntil = CaptureRestUntil,
                WantsHealthRank = WantsHealthRank,
                WantsEnergyRegen = WantsEnergyRegen,
                WantsOffenseRank = WantsOffenseRank,
                KeepGemBuffer = KeepGemBuffer,
            };
        }
    }

    /// <summary>
    /// What an Upgrade sentence is improving. Ship buys the next hull. Planet raises
    /// that world's level. Turret sits on a defense pad. Not ghosted.
    /// </summary>
    public static class BotUpgradeNoun
    {
        /// <summary>Buy the next hull at the moon that can sell it. Bare "Upgrade" means this.</summary>
        public const byte Ship = 0;
        /// <summary>Deposit gems to raise a friendly planet.</summary>
        public const byte Planet = 1;
        /// <summary>Fund the weakest turret pad on a friendly planet.</summary>
        public const byte Turret = 2;
    }

    /// <summary>
    /// One live commander order. <see cref="Task"/> None means no order, and the bots
    /// use their default program. Not ghosted.
    /// <para>
    /// [ECS/DOTS] A dynamic buffer is a small list that lives on an entity. Every team's orders
    /// share the one list next to <see cref="BotTeamOrders"/>.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] There are two kinds. A team order is for everyone: players see it on screen and
    /// <see cref="BotOrderSplit"/> shares the AI ships out between them. An errand
    /// (<see cref="LimitAudience"/> 1) is only for the ships a player circled.
    /// </para>
    /// </summary>
    [InternalBufferCapacity(8)]
    public struct BotTeamOrder : IBufferElementData
    {
        /// <summary>Unique for the whole match and always growing, so a higher id is a newer order. 0 = none.</summary>
        public int Id;
        /// <summary>Team that must follow this order.</summary>
        public TeamId Team;
        /// <summary>1 to 4: the number players see on the order list and the minimap. 0 on an errand.</summary>
        public byte Number;
        public BotTaskKind Task;
        /// <summary>
        /// <see cref="BotUpgradeNoun"/> when <see cref="Task"/> is <see cref="BotTaskKind.Upgrade"/>.
        /// 0 on every other order, which is also the ship noun.
        /// </summary>
        public byte UpgradeTarget;
        /// <summary>The one AI ship an errand is for. 0 when the order is for the whole team.</summary>
        public int AudienceNetworkId;
        /// <summary>1 = an errand for <see cref="AudienceNetworkId"/> only. 0 = the whole team.</summary>
        public byte LimitAudience;
        /// <summary>Ship to follow, defend, or attack. 0 when unused.</summary>
        public int SubjectNetworkId;
        /// <summary>Player who sent the Comms Matrix sentence. 0 when unused.</summary>
        public int CommanderNetworkId;
        public int PlanetId;
        public float WaypointX;
        public float WaypointZ;
        public byte HasWaypoint;
        public float ExpireTime;

        public float3 Waypoint => new float3(WaypointX, 0f, WaypointZ);

        public bool IsActive(float now) => Task != BotTaskKind.None && now < ExpireTime;

        /// <summary>True when this hull should follow the order.</summary>
        public bool Includes(int networkId)
        {
            if (networkId <= 0)
                return false;
            if (LimitAudience == 0)
                return true;
            return networkId == AudienceNetworkId;
        }
    }

    /// <summary>
    /// The one entity that holds every live <see cref="BotTeamOrder"/>, in a buffer beside this
    /// component. Written when a commander's Comms Matrix sentence is accepted. Server only.
    /// </summary>
    public struct BotTeamOrders : IComponentData
    {
        /// <summary>Id of the newest order. The next one gets this plus one.</summary>
        public int LastId;
    }

    /// <summary>
    /// Synthetic <see cref="GhostOwner.NetworkId"/> band for AI ships.
    /// Real NetCode connection ids stay far below <see cref="First"/>.
    /// Troop transfer and the gem bank require a non-zero id, and this band
    /// is how command-seat code skips bots without a ghosted tag.
    /// </summary>
    public static class BotShipIds
    {
        public const int First = 1_000_000;
        public const int MaxPerTeam = TitanOrbitDebugFlags.AiShipsPerTeamCap;
        public const int TeamCount = 5;

        public static bool IsBot(int networkId) =>
            networkId >= First && networkId < First + TeamCount * MaxPerTeam;

        /// <summary>Stable id for <paramref name="team"/> slot 0..<see cref="MaxPerTeam"/>.</summary>
        public static int ForSlot(TeamId team, int slot)
        {
            int teamIndex = (int)team - 1;
            return First + teamIndex * MaxPerTeam + slot;
        }
    }

    /// <summary>
    /// Where an AI ship's aim line ends. Baked on every ship ghost so the fields
    /// replicate. A player hull stays at <see cref="Task"/> 0 until theatrical
    /// autopilot is flying it, and returns to 0 when they take the stick back.
    /// The server writes this only when the target changes, not every tick — a
    /// chased ship is an id, and the client reads that hull's live pose.
    /// </summary>
    public struct BotShipAim : IComponentData
    {
        /// <summary>0 hides the line. Otherwise <see cref="BotTaskKind"/> (stroke color).</summary>
        [GhostField] public byte Task;

        /// <summary>
        /// <see cref="BotShipAimLogic.EndShip"/>, planet, moon, or world point.
        /// 0 when <see cref="Task"/> is 0.
        /// </summary>
        [GhostField] public byte End;

        /// <summary>Hull the line ends on. 0 when <see cref="End"/> is not a ship.</summary>
        [GhostField] public int TargetNetworkId;

        /// <summary>Planet or moon the line ends on. 0 when unused.</summary>
        [GhostField] public int PlanetId;

        /// <summary>World X of a rock, gem, or ping. Ignored unless <see cref="End"/> is a point.</summary>
        [GhostField(Quantization = 10, Smoothing = SmoothingAction.Clamp)] public float PointX;

        /// <summary>World Z of a rock, gem, or ping. Ignored unless <see cref="End"/> is a point.</summary>
        [GhostField(Quantization = 10, Smoothing = SmoothingAction.Clamp)] public float PointZ;

        /// <summary>Body radius at a point end, so the stroke stops on the rock. 0 when unused.</summary>
        [GhostField(Quantization = 10, Smoothing = SmoothingAction.Clamp)] public float PointRadius;
    }

    /// <summary>
    /// Copies <see cref="BotShipBrain"/> into <see cref="BotShipAim"/> when the
    /// target identity changes. Point ends (a drifting gem) wait until they move
    /// about 1.5 units so a scoop does not dirty the ghost every tick.
    /// </summary>
    public static class BotShipAimLogic
    {
        public const byte EndShip = 1;
        public const byte EndPlanet = 2;
        public const byte EndMoon = 3;
        public const byte EndPoint = 4;

        /// <summary>Gem / ping drift that is still the same line end.</summary>
        const float PointMoveSlack = 1.5f;

        public static void Clear(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship) || !em.HasComponent<BotShipAim>(ship))
                return;
            if (em.GetComponentData<BotShipAim>(ship).Task == 0)
                return;
            em.SetComponentData(ship, default(BotShipAim));
        }

        public static void Write(EntityManager em, Entity ship, in BotShipBrain brain)
        {
            if (!em.Exists(ship) || !em.HasComponent<BotShipAim>(ship))
                return;

            BotShipAim next = FromBrain(brain);
            BotShipAim current = em.GetComponentData<BotShipAim>(ship);
            if (Matches(current, next))
                return;
            em.SetComponentData(ship, next);
        }

        static BotShipAim FromBrain(in BotShipBrain brain)
        {
            if (brain.Task == BotTaskKind.None)
                return default;

            var aim = new BotShipAim { Task = (byte)brain.Task };
            // Attack and Follow chase a hull. A ping with no hull stays a world point
            // (BuildInput flies to Goal, not GoalPlanetId, until a ship is named).
            bool shipEnd = (brain.Task == BotTaskKind.Attack || brain.Task == BotTaskKind.Follow)
                           && brain.GoalNetworkId != 0;
            if (shipEnd)
            {
                aim.End = EndShip;
                aim.TargetNetworkId = brain.GoalNetworkId;
                return aim;
            }

            // The pad is a point on the ring, not the planet center.
            if (brain.Task == BotTaskKind.FundTurret)
            {
                aim.End = EndPoint;
                aim.PointX = brain.Goal.x;
                aim.PointZ = brain.Goal.z;
                aim.PointRadius = 0.6f;
                aim.PlanetId = brain.GoalPlanetId;
                return aim;
            }

            bool place = brain.GoalPlanetId != 0
                         && brain.Task != BotTaskKind.Attack
                         && brain.Task != BotTaskKind.Mine
                         && brain.Task != BotTaskKind.Collect;
            if (place)
            {
                // A planet upgrade still docks the moon, but the line names the world.
                // A hull buy keeps the moon end so the sentence can say Ship.
                bool moon = brain.Task == BotTaskKind.Deposit ||
                            (brain.Task == BotTaskKind.Upgrade &&
                             brain.UpgradeNoun != BotUpgradeNoun.Planet);
                aim.End = moon ? EndMoon : EndPlanet;
                aim.PlanetId = brain.GoalPlanetId;
                return aim;
            }

            aim.End = EndPoint;
            aim.PointX = brain.Goal.x;
            aim.PointZ = brain.Goal.z;
            aim.PointRadius = brain.Task == BotTaskKind.Mine
                ? math.max(0.5f, brain.GoalRadius)
                : 0.6f;
            return aim;
        }

        /// <summary>
        /// True when both aims name the same task and target. Point ends inside
        /// <see cref="PointMoveSlack"/> still match, so a drifting gem is one order.
        /// </summary>
        public static bool SameTarget(in BotShipAim a, in BotShipAim b) => Matches(a, b);

        static bool Matches(in BotShipAim a, in BotShipAim b)
        {
            if (a.Task != b.Task || a.End != b.End
                || a.TargetNetworkId != b.TargetNetworkId
                || a.PlanetId != b.PlanetId)
                return false;
            if (a.End != EndPoint)
                return true;

            float dx = a.PointX - b.PointX;
            float dz = a.PointZ - b.PointZ;
            if (dx * dx + dz * dz > PointMoveSlack * PointMoveSlack)
                return false;
            return math.abs(a.PointRadius - b.PointRadius) <= 0.35f;
        }
    }

    /// <summary>
    /// Client copy of teammate AI aim lines. Filled once per frame by
    /// <see cref="BotShipAimLineClientSystem"/>. The Comms Matrix drawer reads
    /// this — it does not gather entities.
    /// </summary>
    public struct BotShipAimLine
    {
        public int NetworkId;
        public TeamId Team;
        public byte Task;
        public byte End;
        public int TargetNetworkId;
        public int PlanetId;
        public float PointX;
        public float PointZ;
        public float PointRadius;
    }

    /// <summary>Fixed slots for <see cref="BotShipAimLine"/>. 5 teams × 12 ships.</summary>
    public static class BotShipAimLines
    {
        public const int Max = 64;
        public static int Count;
        public static readonly BotShipAimLine[] Slots = new BotShipAimLine[Max];
    }

    /// <summary>
    /// One AI self-order waiting for the Comms Matrix presenter. The client aim
    /// walk pushes these. Keyword bytes are filled later, on the main thread.
    /// </summary>
    public struct BotSelfCommsNotice
    {
        public int NetworkId;
        public BotShipAim Aim;
    }

    /// <summary>
    /// Fixed ring of <see cref="BotSelfCommsNotice"/>. Presentation only — not a ghost
    /// and not an RPC. The presenter drains it into <see cref="ShipCommsInbox"/>.
    /// </summary>
    public static class BotSelfCommsNotices
    {
        public const int Max = 8;

        public static int Count;
        public static readonly BotSelfCommsNotice[] Slots = new BotSelfCommsNotice[Max];

        static int s_Head;

        public static void Clear()
        {
            for (int i = 0; i < Max; i++)
                Slots[i] = default;
            Count = 0;
            s_Head = 0;
        }

        public static bool TryPush(in BotSelfCommsNotice notice)
        {
            if (Count >= Max || notice.NetworkId <= 0 || notice.Aim.Task == 0)
                return false;
            int index = (s_Head + Count) % Max;
            Slots[index] = notice;
            Count++;
            return true;
        }

        public static bool TryPop(out BotSelfCommsNotice notice)
        {
            if (Count <= 0)
            {
                notice = default;
                return false;
            }

            notice = Slots[s_Head];
            Slots[s_Head] = default;
            s_Head = (s_Head + 1) % Max;
            Count--;
            return true;
        }
    }

    /// <summary>
    /// Last aim each teammate bot already spoke, plus a change still waiting for a
    /// free speech slot. Keyed by <see cref="NetworkId"/>. Fixed 64, no alloc.
    /// </summary>
    public struct BotSelfCommsMemorySlot
    {
        public int NetworkId;
        public BotShipAim Spoken;
        public byte HasSpoken;
        public byte Pending;
        public BotShipAim PendingAim;
        public double NextSameVerbTime;
        public int SeenStamp;
    }

    /// <summary>Slots for <see cref="BotSelfCommsMemorySlot"/>.</summary>
    public static class BotSelfCommsMemory
    {
        public const int Max = 64;

        /// <summary>New attack target: wait this long so a dogfight does not restart the chips on every lock.</summary>
        public const double SameVerbCooldownSeconds = 2.0;

        /// <summary>New chip rows started per frame, so a squad does not spawn every canvas at once.</summary>
        public const int SpeaksPerFrame = 2;

        public static readonly BotSelfCommsMemorySlot[] Slots = new BotSelfCommsMemorySlot[Max];

        public static void Clear()
        {
            for (int i = 0; i < Max; i++)
                Slots[i] = default;
        }
    }

    /// <summary>
    /// Cargo an AI hull keeps aboard while it is attacking or flying out to capture.
    /// Death needs both hull and gems empty, so that reserve is extra health after
    /// the hull breaks. A funding landing deposits the whole hold. The reserve is
    /// kept only while <see cref="BotShipBrain.KeepGemBuffer"/> is set.
    /// </summary>
    public static class BotGemReserve
    {
        /// <summary>
        /// About a third of the hold, and at least four gems per hull level.
        /// Never more than half the hold. A tiny hold keeps nothing.
        /// </summary>
        public static float HealthFloor(in ShipState ship)
        {
            float cap = ship.GemCapacity;
            if (cap <= 1f)
                return 0f;
            float floor = math.max(4f * math.max(1, ship.ShipLevel), cap * 0.35f);
            float half = cap * 0.5f;
            if (floor > half)
                floor = half;
            return floor;
        }

        /// <summary>True when cargo is still above the health floor.</summary>
        public static bool HasSpendable(in ShipState ship) =>
            ship.CurrentGems > HealthFloor(in ship) + 0.05f;

        /// <summary>
        /// Spawned bots and a player hull on theatrical autopilot keep the floor.
        /// A player depositing by hand can still empty the hold.
        /// </summary>
        public static bool KeepsFloor(EntityManager em, Entity ship) =>
            em.HasComponent<BotShipTag>(ship) || em.HasComponent<TheatricalAutopilotTag>(ship);

        /// <summary>
        /// Shrinks a deposit or pad chunk so an attack or capture haul cannot spend
        /// its health reserve. A funding landing, and any hull that is not an AI
        /// ship, gets the chunk unchanged.
        /// </summary>
        public static float ClampSpend(EntityManager em, Entity ship, in ShipState state, float chunk)
        {
            if (!KeepsFloor(em, ship))
                return chunk;
            if (!em.HasComponent<BotShipBrain>(ship) ||
                em.GetComponentData<BotShipBrain>(ship).KeepGemBuffer == 0)
                return chunk;
            float spare = state.CurrentGems - HealthFloor(in state);
            if (chunk > spare)
                chunk = spare;
            if (chunk < 0f)
                chunk = 0f;
            return chunk;
        }
    }
}

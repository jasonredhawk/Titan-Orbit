using TitanOrbit;
using TitanOrbit.Core;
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
    /// What the brain is doing this decision. Server-only — not a ghost field.
    /// </summary>
    public enum BotTaskKind : byte
    {
        None = 0,
        Mine = 1,
        Deposit = 2,
        Upgrade = 3,
        LoadTroops = 4,
        UnloadTroops = 5,
        /// <summary>Commander transport order: unload if carrying, otherwise load.</summary>
        Transport = 6,
        Attack = 7,
        Defend = 8,
        Follow = 9,
        Hold = 10,
        /// <summary>Fly to a ping and stop. Does not mine or peel off to fight.</summary>
        Advance = 11,
        /// <summary>Scoop loose gems from a rock this ship just destroyed.</summary>
        Collect = 12,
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
    /// Server-only task memory for one AI ship. Re-decided about twice a second.
    /// Steering reads <see cref="Goal"/> every tick.
    /// </summary>
    public struct BotShipBrain : IComponentData
    {
        public BotTaskKind Task;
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
        /// 1 after this landing already bought one helpful ability (gem capacity,
        /// firepower, move speed, or energy regen). Cleared on takeoff so the next
        /// haul can skim a different stat. The rest of the hold still deposits.
        /// </summary>
        public byte AttributeBoughtWhileLanded;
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
        /// </summary>
        public byte ThrustHeld;
        /// <summary>Attack intercept phase. <see cref="BotEngagePhase.None"/> when not fighting a ship.</summary>
        public BotEngagePhase EngagePhase;
        /// <summary>World time when <see cref="EngagePhase"/> must advance. 0 when unused.</summary>
        public float EngageDeadline;
        /// <summary>
        /// +1 or -1 orbit side for the whole engagement. 0 until the first approach.
        /// Stays put while that hull is alive, so the nose does not swap sides.
        /// </summary>
        public sbyte ApproachSide;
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
        /// <see cref="BotTeamOrder.ExpireTime"/> of a commander order this hull has
        /// already finished. A later sentence has a new time, so it retasks this ship.
        /// 0 when this hull has not finished the current order.
        /// </summary>
        public float FinishedOrderExpireTime;
        /// <summary>Task that <see cref="FinishedOrderExpireTime"/> finished. Unused when that time is 0.</summary>
        public BotTaskKind FinishedOrderTask;
        /// <summary>
        /// 1 while this hull is finishing spheres already in flight before it leaves a
        /// friendly world that can no longer pack a full load. People transport must
        /// not launch another partial during that wait. 0 otherwise.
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
        /// Last <see cref="TheatricalAiFocus"/> mask applied to this hull.
        /// The theatrical panel writes the live value on <see cref="ShipInput.TheatricalFocus"/>
        /// every tick. A difference retasks immediately instead of waiting out the
        /// half-second scan. Not ghosted.
        /// </summary>
        public byte AppliedTheatricalFocus;
        /// <summary>
        /// 1 while this theatrical hull is hunting a ship past gun range because
        /// Attack is on and the other toggled jobs had nothing to do. Cleared when
        /// the task leaves Attack, or when the fight is already inside gun range.
        /// Not ghosted.
        /// </summary>
        public byte TheatricalHunt;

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
                AppliedTheatricalFocus = AppliedTheatricalFocus,
            };
        }
    }

    /// <summary>
    /// One team's current commander override. <see cref="Task"/> None means the bots
    /// use their default program. Not ghosted.
    /// </summary>
    public struct BotTeamOrder
    {
        public BotTaskKind Task;
        /// <summary>First circled bot, or 0 when <see cref="LimitAudience"/> is 0 (every bot).</summary>
        public int AudienceNetworkId;
        /// <summary>Other circled bots. 0 when that slot is empty.</summary>
        public int AudienceA;
        public int AudienceB;
        public int AudienceC;
        public int AudienceD;
        /// <summary>1 = only the listed network ids. 0 = every bot on the team.</summary>
        public byte LimitAudience;
        /// <summary>Ship to follow, escort, or attack. 0 when unused.</summary>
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
            return networkId == AudienceNetworkId
                   || networkId == AudienceA
                   || networkId == AudienceB
                   || networkId == AudienceC
                   || networkId == AudienceD;
        }
    }

    /// <summary>
    /// Per-world commander orders, one slot per playable team. Written when a seated
    /// commander’s Comms Matrix sentence is accepted.
    /// </summary>
    public struct BotTeamOrders : IComponentData
    {
        public BotTeamOrder A;
        public BotTeamOrder B;
        public BotTeamOrder C;
        public BotTeamOrder D;
        public BotTeamOrder E;

        public BotTeamOrder Get(TeamId team)
        {
            switch (team)
            {
                case TeamId.TeamA: return A;
                case TeamId.TeamB: return B;
                case TeamId.TeamC: return C;
                case TeamId.TeamD: return D;
                case TeamId.TeamE: return E;
                default: return default;
            }
        }

        public void Set(TeamId team, in BotTeamOrder order)
        {
            switch (team)
            {
                case TeamId.TeamA: A = order; break;
                case TeamId.TeamB: B = order; break;
                case TeamId.TeamC: C = order; break;
                case TeamId.TeamD: D = order; break;
                case TeamId.TeamE: E = order; break;
            }
        }
    }

    /// <summary>
    /// One hull's fleet-command task. Server-only. <see cref="Task"/> <see cref="BotTaskKind.None"/>
    /// means this hull still uses the theatrical toggles and the shared Comms team order.
    /// A new fleet order replaces it. Clear and death put <see cref="Task"/> back to None.
    /// It does not expire, and it does not mark itself finished when a hold fills or a planet flips.
    /// The brain re-applies it on each decision. Not ghosted — clients read the live job from
    /// <see cref="BotShipAim"/>.
    /// </summary>
    public struct BotStandingOrder : IComponentData
    {
        public BotTaskKind Task;
        public int PlanetId;
        public float WaypointX;
        public float WaypointZ;
        public byte HasWaypoint;
        /// <summary>Ship to attack or defend. 0 when the order is a place.</summary>
        public int SubjectNetworkId;

        public float3 Waypoint => new float3(WaypointX, 0f, WaypointZ);

        /// <summary>
        /// Shape <c>ApplyOrder</c> already understands. Audience and expiry are unused there.
        /// </summary>
        public BotTeamOrder AsOrder()
        {
            return new BotTeamOrder
            {
                Task = Task,
                PlanetId = PlanetId,
                WaypointX = WaypointX,
                WaypointZ = WaypointZ,
                HasWaypoint = HasWaypoint,
                SubjectNetworkId = SubjectNetworkId,
            };
        }
    }

    /// <summary>Writes and clears <see cref="BotStandingOrder"/> without adding a second brain path.</summary>
    public static class BotStandingOrders
    {
        /// <summary>
        /// Drops a lasting task. The component stays so the next order is not a structural add
        /// on a hull that already carried one. No-op when the hull has no order.
        /// </summary>
        public static void Clear(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship) || !em.HasComponent<BotStandingOrder>(ship))
                return;
            if (em.GetComponentData<BotStandingOrder>(ship).Task == BotTaskKind.None)
                return;
            em.SetComponentData(ship, default(BotStandingOrder));
        }

        /// <summary>
        /// Stores <paramref name="order"/> and wakes the brain this tick.
        /// <see cref="BotShipBrain.NextDecisionTime"/> is zeroed so the new task does not
        /// wait out the half-second scan. The component is added the first time only.
        /// </summary>
        public static void Write(EntityManager em, Entity ship, in BotStandingOrder order)
        {
            if (!em.Exists(ship))
                return;

            if (em.HasComponent<BotStandingOrder>(ship))
                em.SetComponentData(ship, order);
            else
                em.AddComponentData(ship, order);

            if (!em.HasComponent<BotShipBrain>(ship))
                return;
            BotShipBrain brain = em.GetComponentData<BotShipBrain>(ship);
            brain.NextDecisionTime = 0f;
            em.SetComponentData(ship, brain);
        }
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

        /// <summary>
        /// Program pin from the leaderboard grid. Bit 7
        /// (<see cref="TheatricalAiFocusRules.ExplicitFlag"/>) means a commander set it.
        /// The low five bits are <see cref="TheatricalAiFocus"/>. Zero with the flag off
        /// means "not set": bots keep the classic program. Cleared aim lines keep this
        /// byte so a finished job does not forget the toggles.
        /// </summary>
        [GhostField] public byte Focus;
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
            BotShipAim current = em.GetComponentData<BotShipAim>(ship);
            if (current.Task == 0)
                return;
            // The aim line goes away. The program pin stays — a finished haul is not
            // a request to turn every toggle back to the default.
            byte focus = current.Focus;
            var cleared = default(BotShipAim);
            cleared.Focus = focus;
            em.SetComponentData(ship, cleared);
        }

        /// <summary>
        /// Stores a commander program without touching the aim line. No-op when the
        /// ghost already has this byte, so a repeat click does not dirty the snapshot.
        /// </summary>
        public static void WriteFocus(EntityManager em, Entity ship, byte focus)
        {
            if (!em.Exists(ship) || !em.HasComponent<BotShipAim>(ship))
                return;

            BotShipAim aim = em.GetComponentData<BotShipAim>(ship);
            if (aim.Focus == focus)
                return;
            aim.Focus = focus;
            em.SetComponentData(ship, aim);
        }

        public static void Write(EntityManager em, Entity ship, in BotShipBrain brain)
        {
            if (!em.Exists(ship) || !em.HasComponent<BotShipAim>(ship))
                return;

            BotShipAim next = FromBrain(brain);
            BotShipAim current = em.GetComponentData<BotShipAim>(ship);
            // FromBrain builds a fresh aim. Keep the pin or the next task change
            // would broadcast Focus = 0 and the grid would snap back to classic.
            next.Focus = current.Focus;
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

            bool place = brain.GoalPlanetId != 0
                         && brain.Task != BotTaskKind.Attack
                         && brain.Task != BotTaskKind.Mine
                         && brain.Task != BotTaskKind.Collect;
            if (place)
            {
                bool moon = brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade;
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
}

using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Turns a Comms Matrix sentence into an order on the server, and keeps the list of live orders
    /// tidy: who may have how many, and which one makes room for a new one. What counts as an order
    /// is decided by <see cref="ShipCommsMeaning"/>.
    /// <para>
    /// [TITAN-ORBIT] Several commanders can lead at once. Each command seat keeps one team order
    /// running, so a team has at most <see cref="TeamObjectiveRules.MaxOrders"/>. The AI ships are
    /// shared out between them by <see cref="BotOrderSplit"/>.
    /// </para>
    /// </summary>
    public static class BotShipOrderLogic
    {
        /// <summary>
        /// Most errands (orders for one chosen AI ship) one team can have running. The oldest makes
        /// room for a new one. A safety limit, well above what a team of ten needs.
        /// </summary>
        const int MaxErrands = 8;

        /// <summary>
        /// How long a Comms Matrix sentence keeps retasking the team. 3 minutes.
        /// A hull that has already finished the objective leaves early
        /// (<see cref="BotShipBrainSystem"/> marks <c>FinishedOrderId</c>).
        /// </summary>
        public const float OrderLifetimeSeconds = 180f;

        /// <summary>Creates the entity that holds the order list, once per world.</summary>
        public static void EnsureSingleton(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<BotTeamOrders>());
            if (query.CalculateEntityCount() != 0)
                return;

            Entity singleton = em.CreateEntity();
            em.AddComponentData(singleton, new BotTeamOrders());
            em.AddBuffer<BotTeamOrder>(singleton);
        }

        /// <summary>
        /// Copies every live order into a plain array. A copy stays valid while the caller spawns or
        /// changes entities, which would break a direct view of the buffer.
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <returns>All teams' orders. Empty when there are none. The caller disposes it.</returns>
        public static NativeArray<BotTeamOrder> CopyOrders(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<BotTeamOrders>());
            if (query.CalculateEntityCount() != 1)
                return new NativeArray<BotTeamOrder>(0, Allocator.Temp);
            return em.GetBuffer<BotTeamOrder>(query.GetSingletonEntity(), true).ToNativeArray(Allocator.Temp);
        }

        /// <summary>Takes one order off the list. Its AI ships are shared out again at the next look.</summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="orderId">Order to remove. Unknown ids are ignored.</param>
        public static void Remove(EntityManager em, int orderId)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadWrite<BotTeamOrders>());
            if (query.CalculateEntityCount() != 1)
                return;

            var orders = em.GetBuffer<BotTeamOrder>(query.GetSingletonEntity());
            for (int i = orders.Length - 1; i >= 0; i--)
            {
                if (orders[i].Id == orderId)
                    orders.RemoveAt(i);
            }
        }

        /// <summary>
        /// Adds the speaker's order when the sentence is one. News, questions and talk change nothing.
        /// <para>
        /// "You" with an AI teammate chosen gives that one ship an errand. Every other order is for the
        /// whole team. Both need <paramref name="isCommander"/>.
        /// </para>
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="catalog">Word list the sentence points into.</param>
        /// <param name="team">Speaker's team.</param>
        /// <param name="speakerNetworkId">Who is speaking.</param>
        /// <param name="speakerPos">Where the speaker's ship is. Used when the sentence has no place.</param>
        /// <param name="sentence">The checked message.</param>
        /// <param name="now">Server time in seconds.</param>
        /// <param name="isCommander">True when the speaker holds a command seat.</param>
        /// <param name="orderLimit">How many team orders this speaker may keep running at once.</param>
        /// <returns>True when the whole team got the order. The message then goes out in gold.</returns>
        public static bool TryApply(
            EntityManager em,
            ShipCommsKeywordCatalog catalog,
            TeamId team,
            int speakerNetworkId,
            float3 speakerPos,
            in ShipCommsCommand sentence,
            float now,
            bool isCommander,
            int orderLimit)
        {
            if (catalog == null || team == TeamId.None)
                return false;

            using var query = em.CreateEntityQuery(ComponentType.ReadWrite<BotTeamOrders>());
            if (query.CalculateEntityCount() != 1)
                return false;

            if (!TryBuild(em, catalog, team, speakerNetworkId, speakerPos, sentence, now, isCommander, out BotTeamOrder order))
                return false;

            Place(em, query.GetSingletonEntity(), order, now, orderLimit);
            return order.LimitAudience == 0;
        }

        /// <summary>Puts a finished order on the list and makes room for it when needed.</summary>
        static void Place(EntityManager em, Entity holder, BotTeamOrder order, float now, int orderLimit)
        {
            var counter = em.GetComponentData<BotTeamOrders>(holder);
            var orders = em.GetBuffer<BotTeamOrder>(holder);

            if (order.LimitAudience != 0)
            {
                KeepNewest(orders, order.Team, 0, errands: true, MaxErrands - 1);
            }
            else
            {
                // --- Same job again ---
                // Two commanders asking for the same thing is one order with more time, not two halves.
                for (int i = 0; i < orders.Length; i++)
                {
                    BotTeamOrder live = orders[i];
                    if (live.Team != order.Team || live.LimitAudience != 0 || !live.IsActive(now) || !SameJob(live, order))
                        continue;
                    live.ExpireTime = order.ExpireTime;
                    live.WaypointX = order.WaypointX;
                    live.WaypointZ = order.WaypointZ;
                    orders[i] = live;
                    return;
                }

                // --- Make room ---
                // A commander's newest word wins over their own older ones. Other commanders' orders
                // stay, unless the team is full because an old commander lost their seat.
                KeepNewest(orders, order.Team, order.CommanderNetworkId, errands: true, 0);
                KeepNewest(orders, order.Team, order.CommanderNetworkId, errands: false, math.max(1, orderLimit) - 1);
                KeepNewest(orders, order.Team, 0, errands: false, TeamObjectiveRules.MaxOrders - 1);
                order.Number = LowestFreeNumber(orders, order.Team);
            }

            counter.LastId++;
            order.Id = counter.LastId;
            orders.Add(order);
            em.SetComponentData(holder, counter);
        }

        /// <summary>Removes a team's oldest orders until no more than <paramref name="keep"/> are left.</summary>
        /// <param name="orders">The live list, oldest first, because new orders are always added last.</param>
        /// <param name="team">Only this team's orders count.</param>
        /// <param name="commander">Only this player's orders count, or 0 for everyone's.</param>
        /// <param name="errands">True looks at errands, false at team orders.</param>
        /// <param name="keep">How many may stay.</param>
        static void KeepNewest(
            DynamicBuffer<BotTeamOrder> orders, TeamId team, int commander, bool errands, int keep)
        {
            for (int i = orders.Length - 1; i >= 0; i--)
            {
                BotTeamOrder live = orders[i];
                bool isErrand = live.LimitAudience != 0;
                if (live.Team != team || isErrand != errands
                    || (commander != 0 && live.CommanderNetworkId != commander))
                    continue;
                if (keep > 0)
                    keep--;
                else
                    orders.RemoveAt(i);
            }
        }

        /// <summary>First number from 1 up that no order of this team is using.</summary>
        static byte LowestFreeNumber(DynamicBuffer<BotTeamOrder> orders, TeamId team)
        {
            for (byte number = 1; number < TeamObjectiveRules.MaxOrders; number++)
            {
                bool taken = false;
                for (int i = 0; i < orders.Length; i++)
                    taken |= orders[i].Team == team && orders[i].Number == number;
                if (!taken)
                    return number;
            }

            return TeamObjectiveRules.MaxOrders;
        }

        /// <summary>
        /// True when two team orders ask for the same thing. Planet orders match by planet, and
        /// "mine gems" is the same whoever says it. An order that is only a spot on the map belongs
        /// to its commander, so pointing somewhere else moves that order instead of adding one.
        /// </summary>
        static bool SameJob(in BotTeamOrder a, in BotTeamOrder b)
        {
            if (a.Task != b.Task || a.UpgradeTarget != b.UpgradeTarget || a.PlanetId != b.PlanetId)
                return false;
            if (a.Task == BotTaskKind.Follow)
                return a.SubjectNetworkId == b.SubjectNetworkId;
            if (a.PlanetId != 0 || a.Task == BotTaskKind.Mine || a.Task == BotTaskKind.Deposit
                || a.Task == BotTaskKind.Upgrade)
                return true;
            return a.CommanderNetworkId == b.CommanderNetworkId && a.SubjectNetworkId == b.SubjectNetworkId;
        }

        /// <summary>
        /// Works out who the order is for and what it is about. False when the sentence is not an order,
        /// when this speaker may not give it, or when it makes no sense (capture our own planet).
        /// </summary>
        static bool TryBuild(
            EntityManager em,
            ShipCommsKeywordCatalog catalog,
            TeamId team,
            int speakerNetworkId,
            float3 speakerPos,
            in ShipCommsCommand sentence,
            float now,
            bool isCommander,
            out BotTeamOrder order)
        {
            order = default;
            ShipCommsMeaning meaning = ShipCommsMeaning.Read(
                catalog, team, sentence.Count, sentence.K0, sentence.K1, sentence.K2);
            BotTaskKind task = TaskFor(meaning.Order);
            if (task == BotTaskKind.None)
                return false;

            // --- Who is it for ---
            // A ship the server flies for an idle player counts as an AI ship here.
            int chosen = sentence.YouNetworkId;
            bool planetIsOurs = TryFindPlanet(em, sentence.PlanetId, out Entity planet) &&
                                em.GetComponentData<PlanetState>(planet).Ownership == team;
            CommsAudience audience = meaning.AudienceFor(
                chosen, IsCommandableHull(em, chosen), IsLivingTeammate(em, chosen, team),
                sentence.PlanetId, planetIsOurs, isCommander);
            if (audience == CommsAudience.Nobody)
                return false;
            bool errand = audience == CommsAudience.OneShip;

            // --- What an upgrade is about ---
            // A team levels up a planet. One ship told to upgrade buys its own next ship, unless the
            // sentence names a planet. "Turret" always means the turrets.
            byte upgrade = 0;
            if (task == BotTaskKind.Upgrade)
            {
                upgrade = meaning.NamesTurret ? BotUpgradeNoun.Turret
                    : errand && !meaning.NamesPlace ? BotUpgradeNoun.Ship
                    : BotUpgradeNoun.Planet;
                // Turrets cannot go above the planet's level. With nothing left to build there is no
                // order, only a message. The card says so before it is sent.
                if (upgrade == BotUpgradeNoun.Turret && (planet == Entity.Null || PlanetTurrets.AllAtCap(em, planet)))
                    return false;
            }

            // Attacking our own planet means "fight there", which is Defend.
            if (task == BotTaskKind.Attack && planetIsOurs)
                task = BotTaskKind.Defend;

            bool hasWaypoint = sentence.HasWaypoint != 0 &&
                               IsFinite(sentence.WaypointX) &&
                               IsFinite(sentence.WaypointZ);

            // --- Which ship is it about ---
            // "Follow You" is about that ship and "Attack Enemy" is about the enemy ship that was
            // pointed at. Otherwise it is about the speaker, unless a place was given to defend.
            int subject = speakerNetworkId;
            if (!errand && meaning.IsAboutShip(chosen))
                subject = chosen;
            else if (task == BotTaskKind.Defend && !meaning.AboutMe && (hasWaypoint || sentence.PlanetId > 0))
                subject = 0;

            order = new BotTeamOrder
            {
                Team = team,
                Task = task,
                UpgradeTarget = upgrade,
                AudienceNetworkId = errand ? chosen : 0,
                LimitAudience = errand ? (byte)1 : (byte)0,
                SubjectNetworkId = subject,
                CommanderNetworkId = speakerNetworkId,
                PlanetId = sentence.PlanetId,
                WaypointX = hasWaypoint ? sentence.WaypointX : speakerPos.x,
                WaypointZ = hasWaypoint ? sentence.WaypointZ : speakerPos.z,
                HasWaypoint = 1,
                ExpireTime = now + OrderLifetimeSeconds,
            };
            return true;
        }

        /// <summary>Finds a planet by its id. A short loop, run only when someone gives an order.</summary>
        static bool TryFindPlanet(EntityManager em, int planetId, out Entity planet)
        {
            planet = Entity.Null;
            if (planetId <= 0)
                return false;
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<PlanetTag>(), ComponentType.ReadOnly<PlanetState>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var planets = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].PlanetId != planetId)
                    continue;
                planet = entities[i];
                return true;
            }

            return false;
        }

        /// <summary>The AI task behind each order word. Capture means bringing troops.</summary>
        static BotTaskKind TaskFor(CommsOrder order)
        {
            switch (order)
            {
                case CommsOrder.Attack: return BotTaskKind.Attack;
                case CommsOrder.Capture: return BotTaskKind.Transport;
                case CommsOrder.Defend: return BotTaskKind.Defend;
                case CommsOrder.Mine: return BotTaskKind.Mine;
                case CommsOrder.Upgrade: return BotTaskKind.Upgrade;
                case CommsOrder.Follow: return BotTaskKind.Follow;
                default: return BotTaskKind.None;
            }
        }

        /// <summary>
        /// Spawned bots, and player hulls the server is flying because their owner
        /// is in idle theatrical mode. An active human is not commandable.
        /// </summary>
        static bool IsCommandableHull(EntityManager em, int networkId)
        {
            if (networkId <= 0)
                return false;
            if (BotShipIds.IsBot(networkId))
                return true;

            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<TheatricalAutopilotTag>());
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            for (int i = 0; i < owners.Length; i++)
            {
                if (owners[i].NetworkId == networkId)
                    return true;
            }

            return false;
        }

        static bool IsLivingTeammate(EntityManager em, int networkId, TeamId team)
        {
            if (networkId <= 0)
                return false;

            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            for (int i = 0; i < owners.Length; i++)
            {
                if (owners[i].NetworkId != networkId)
                    continue;
                return !states[i].IsDead &&
                       !states[i].AwaitingTeamSelection &&
                       states[i].Team == team;
            }

            return false;
        }

        static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}

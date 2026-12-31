using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client → server messages for leaders: give an order by pointing at a planet, put gems on an
    /// order, cancel one, and answer truces. The server checks everything again (seat, jamming, balance).
    /// <para>
    /// [TITAN-ORBIT] An order from here is an ordinary Comms Matrix sentence, so AI ships, chat words
    /// and the callout lines all react as if the commander had typed it. It only saves the typing.
    /// </para>
    /// </summary>
    public static class TeamObjectiveRpcClient
    {
        /// <summary>
        /// True when the local player may order the whole team: they hold a command seat, or nobody on
        /// the team has earned one yet. Same rule as <c>ShipCommsServerSystem</c>.
        /// </summary>
        public static bool MayOrderTeam()
        {
            if (!EcsGameBridge.TryGetLocalShipState(out ShipState ship) || ship.IsDead || ship.AwaitingTeamSelection)
                return false;
            if (ShipTopOfTeamRoles.HoldsCommandSeat(ship.Team, EcsGameBridge.GetLocalNetworkId()))
                return true;
            return !ShipTopOfTeamRoles.TryGet(ship.Team, out ShipTopOfTeamRoles.Ids ids)
                   || (ids.KillerNetworkId == 0 && ids.MinerNetworkId == 0
                       && ids.TransporterNetworkId == 0 && ids.QuartermasterNetworkId == 0);
        }

        /// <summary>Sends "[Everyone] verb Planet" locked to one planet.</summary>
        /// <param name="verb">A Comms Matrix task word: Attack, Capture, Defend or Upgrade.</param>
        /// <param name="planetId">Planet the player clicked.</param>
        /// <param name="planetPosition">Its world position, for the callout line.</param>
        /// <returns>False while jammed, or when a word is missing from the catalog.</returns>
        public static bool TryOrder(string verb, int planetId, Vector3 planetPosition)
        {
            ShipCommsKeywordCatalog words = ShipCommsKeywordCatalog.LoadDefault();
            if (words == null || planetId <= 0 || !MayOrderTeam() ||
                !words.TryGetIndex(verb, out byte task) || !words.TryGetIndex("Planet", out byte planet))
                return false;

            int localId = EcsGameBridge.GetLocalNetworkId();
            var order = new ShipCommsInbox.Callout
            {
                NetworkId = localId,
                Count = 2,
                K0 = task,
                K1 = planet,
                TeamOnly = (byte)TeamCommanderRules.Sanitize((byte)ShipCommsChannel.Team),
                HasWaypoint = 1,
                WaypointX = planetPosition.x,
                WaypointZ = planetPosition.z,
                FocusKind = ShipCommsInbox.FocusKind.Planet,
                PlanetId = planetId,
            };

            // "Everyone" is a command-deck word: it earns the gold frame, but only from a seat.
            if (EcsGameBridge.TryGetLocalShipState(out ShipState ship) &&
                ShipTopOfTeamRoles.HoldsCommandSeat(ship.Team, localId) &&
                words.TryGetIndex("Everyone", out byte everyone))
            {
                order.Count = 3;
                order.K0 = everyone;
                order.K1 = task;
                order.K2 = planet;
                order.Everyone = 1;
                order.TeamOnly = (byte)ShipCommsChannel.Commander;
            }

            if (!ShipCommsRpcClient.TrySend(order))
                return false;

            // Show the speaker their own words at once, like the matrix does.
            ShipCommsInbox.Enqueue(order);
            return true;
        }

        /// <summary>Asks the server to move one step of gems from the player's bank onto an order.</summary>
        public static bool TryAddReward(int orderId) =>
            orderId > 0 && Send(new TeamOrderCommand { OrderId = orderId });

        /// <summary>
        /// Asks the server to call off an order. It only agrees when the local player gave it. Works
        /// while jammed: this is a button, not a message to the team.
        /// </summary>
        public static bool TryCancel(int orderId) =>
            orderId > 0 && Send(new TeamOrderCommand { OrderId = orderId, Cancel = 1 });

        /// <summary>Offers or accepts a truce, or with <paramref name="end"/> refuses, cancels or ends one.</summary>
        public static bool TryTruce(TeamId other, bool end) =>
            Send(new TruceCommand { OtherTeam = (byte)other, End = end ? (byte)1 : (byte)0 });

        /// <summary>Sends one command by whichever route this session uses.</summary>
        static bool Send<T>(in T command) where T : unmanaged, IRpcCommand
        {
            if (EcsGameBridge.IsLocalHost() && TryEnqueueLocalHost(command))
                return true;

            // [NETCODE] Dedicated / Relay: a normal RPC. A null target means "my server".
            World world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;
            Entity entity = world.EntityManager.CreateEntity();
            world.EntityManager.AddComponentData(entity, command);
            world.EntityManager.AddComponentData(entity, new SendRpcCommandRequest { TargetConnection = Entity.Null });
            return true;
        }

        /// <summary>Local Host: hands the command straight to the server world, without a network trip.</summary>
        static bool TryEnqueueLocalHost<T>(in T command) where T : unmanaged, IRpcCommand
        {
            World server = EcsGameBridge.ServerWorld;
            int networkId = EcsGameBridge.GetLocalNetworkId();
            if (server == null || !server.IsCreated || networkId <= 0)
                return false;

            EntityManager em = server.EntityManager;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkId>(), ComponentType.ReadOnly<NetworkStreamInGame>());
            using var connections = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            for (int i = 0; i < connections.Length; i++)
            {
                if (em.GetComponentData<NetworkId>(connections[i]).Value != networkId)
                    continue;
                Entity rpc = em.CreateEntity();
                em.AddComponentData(rpc, command);
                em.AddComponentData(rpc, new ReceiveRpcCommandRequest { SourceConnection = connections[i] });
                return true;
            }

            return false;
        }
    }
}

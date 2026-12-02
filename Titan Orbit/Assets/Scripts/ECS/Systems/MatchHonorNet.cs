using System.Collections.Generic;
using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// One pilot's honor totals, copied at the win. The congrats card reads this.
    /// Not a ghost and not ticked.
    /// </summary>
    public struct MatchHonorRow
    {
        public int NetworkId;
        public TeamId Team;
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
    }

    /// <summary>
    /// Client (and host in-process) copy of the win roster. A new broadcast token
    /// replaces the previous match. The card waits until <see cref="Token"/> moves.
    /// </summary>
    public static class MatchHonorRoster
    {
        static readonly List<MatchHonorRow> Rows = new List<MatchHonorRow>(32);

        static int _token;
        static int _expected;
        static int _nextToken = 1;

        public static bool HasArrived { get; private set; }

        public static int Token => _token;

        public static int FirstBloodNetworkId { get; private set; }

        public static int MatchPointNetworkId { get; private set; }

        public static int Count => Rows.Count;

        /// <summary>
        /// [UNITY] Domain Reload off: a previous Play Mode's roster would still
        /// look "arrived" on the next congrats card.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode() => Clear();

        public static void Clear()
        {
            Rows.Clear();
            _token = 0;
            _expected = 0;
            HasArrived = false;
            FirstBloodNetworkId = 0;
            MatchPointNetworkId = 0;
        }

        public static MatchHonorRow Get(int index) => Rows[index];

        /// <summary>Host path. The in-process client reads this the same frame the server wins.</summary>
        public static void Begin(
            int token,
            int firstBloodNetworkId,
            int matchPointNetworkId,
            List<MatchHonorRow> rows)
        {
            _token = token;
            _expected = rows != null ? rows.Count : 0;
            FirstBloodNetworkId = firstBloodNetworkId;
            MatchPointNetworkId = matchPointNetworkId;
            Rows.Clear();
            if (rows != null)
            {
                for (int i = 0; i < rows.Count; i++)
                    Rows.Add(rows[i]);
            }

            HasArrived = true;
        }

        /// <summary>One roster RPC. A new token drops the previous match's rows.</summary>
        public static void Accept(in MatchHonorPlayerRpc rpc)
        {
            if (rpc.Token != _token)
            {
                Rows.Clear();
                _token = rpc.Token;
                _expected = rpc.RosterCount;
            }

            FirstBloodNetworkId = rpc.FirstBloodNetworkId;
            MatchPointNetworkId = rpc.MatchPointNetworkId;

            if (rpc.NetworkId > 0)
                Upsert(rpc);

            HasArrived = _expected <= 0 || Rows.Count >= _expected;
        }

        /// <summary>Next non-zero broadcast id. 0 means "no roster yet" on the card.</summary>
        public static int NextToken()
        {
            int token = _nextToken++;
            if (_nextToken == 0)
                _nextToken = 1;
            if (token == 0)
                token = _nextToken++;
            return token;
        }

        static void Upsert(in MatchHonorPlayerRpc rpc)
        {
            var row = new MatchHonorRow
            {
                NetworkId = rpc.NetworkId,
                Team = (TeamId)rpc.Team,
                AsteroidsDestroyed = rpc.AsteroidsDestroyed,
                PlanetsCaptured = rpc.PlanetsCaptured,
                GemsGifted = rpc.GemsGifted,
                DamageTaken = rpc.DamageTaken,
                Deaths = rpc.Deaths,
                DamageDealt = rpc.DamageDealt,
                HealingDone = rpc.HealingDone,
                GemsMined = rpc.GemsMined,
                LargestDeposit = rpc.LargestDeposit,
                TroopsStolen = rpc.TroopsStolen,
                RamDamage = rpc.RamDamage,
            };

            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].NetworkId != rpc.NetworkId)
                    continue;
                Rows[i] = row;
                return;
            }

            Rows.Add(row);
        }
    }

    /// <summary>
    /// Copies every teamed ship's honor totals once, when the match is won.
    /// Host writes <see cref="MatchHonorRoster"/> in process. Everyone else gets
    /// <see cref="MatchHonorPlayerRpc"/>.
    /// </summary>
    public static class MatchHonorNet
    {
        static readonly List<MatchHonorRow> Gather = new List<MatchHonorRow>(32);

        public static void Broadcast(EntityManager serverEm)
        {
            ShipHonorStatsLogic.Latch latch = ShipHonorStatsLogic.CopyLatch();
            Gather.Clear();

            using var query = serverEm.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<ShipHonorStats>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var honors = query.ToComponentDataArray<ShipHonorStats>(Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                if (states[i].Team == TeamId.None || states[i].AwaitingTeamSelection)
                    continue;

                int networkId = owners[i].NetworkId;
                if (networkId <= 0)
                    continue;

                ShipHonorStats stats = honors[i];
                bool any = stats.AsteroidsDestroyed > 0
                    || stats.PlanetsCaptured > 0
                    || stats.GemsGifted > 0.0001f
                    || stats.DamageTaken > 0.0001f
                    || stats.Deaths > 0
                    || stats.DamageDealt > 0.0001f
                    || stats.HealingDone > 0.0001f
                    || stats.GemsMined > 0.0001f
                    || stats.LargestDeposit > 0
                    || stats.TroopsStolen > 0
                    || stats.RamDamage > 0.0001f
                    || networkId == latch.FirstBloodNetworkId
                    || networkId == latch.MatchPointNetworkId;
                if (!any)
                    continue;

                Gather.Add(new MatchHonorRow
                {
                    NetworkId = networkId,
                    Team = states[i].Team,
                    AsteroidsDestroyed = stats.AsteroidsDestroyed,
                    PlanetsCaptured = stats.PlanetsCaptured,
                    GemsGifted = stats.GemsGifted,
                    DamageTaken = stats.DamageTaken,
                    Deaths = stats.Deaths,
                    DamageDealt = stats.DamageDealt,
                    HealingDone = stats.HealingDone,
                    GemsMined = stats.GemsMined,
                    LargestDeposit = stats.LargestDeposit,
                    TroopsStolen = stats.TroopsStolen,
                    RamDamage = stats.RamDamage,
                });
            }

            int token = MatchHonorRoster.NextToken();
            if (ClientServerBootstrap.ClientWorld != null && ClientServerBootstrap.ClientWorld.IsCreated)
            {
                MatchHonorRoster.Begin(
                    token,
                    latch.FirstBloodNetworkId,
                    latch.MatchPointNetworkId,
                    Gather);
            }

            if (Gather.Count == 0)
            {
                Send(serverEm, token, latch, default, 0);
                return;
            }

            for (int i = 0; i < Gather.Count; i++)
                Send(serverEm, token, latch, Gather[i], Gather.Count);
        }

        static void Send(
            EntityManager em,
            int token,
            ShipHonorStatsLogic.Latch latch,
            MatchHonorRow row,
            int rosterCount)
        {
            Entity rpcEntity = em.CreateEntity();
            em.AddComponentData(rpcEntity, new MatchHonorPlayerRpc
            {
                Token = token,
                RosterCount = rosterCount,
                NetworkId = row.NetworkId,
                Team = (byte)row.Team,
                AsteroidsDestroyed = row.AsteroidsDestroyed,
                PlanetsCaptured = row.PlanetsCaptured,
                GemsGifted = row.GemsGifted,
                DamageTaken = row.DamageTaken,
                Deaths = row.Deaths,
                DamageDealt = row.DamageDealt,
                HealingDone = row.HealingDone,
                GemsMined = row.GemsMined,
                LargestDeposit = row.LargestDeposit,
                TroopsStolen = row.TroopsStolen,
                RamDamage = row.RamDamage,
                FirstBloodNetworkId = latch.FirstBloodNetworkId,
                MatchPointNetworkId = latch.MatchPointNetworkId,
            });
            em.AddComponentData(rpcEntity, new SendRpcCommandRequest { TargetConnection = Entity.Null });
        }
    }

    /// <summary>
    /// Client: folds <see cref="MatchHonorPlayerRpc"/> into <see cref="MatchHonorRoster"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct MatchHonorPlayerRpcClientSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ReceiveRpcCommandRequest>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (rpc, rpcEntity) in SystemAPI
                         .Query<RefRO<MatchHonorPlayerRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                MatchHonorRoster.Accept(rpc.ValueRO);
                ecb.DestroyEntity(rpcEntity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}

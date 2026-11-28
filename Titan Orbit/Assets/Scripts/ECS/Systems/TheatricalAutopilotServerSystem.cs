using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Attaches the bot brain to a player hull while <see cref="ShipInput.TheatricalAutopilot"/>
    /// is set, and takes it off when thrust (or death) clears the flag. Does not add
    /// <see cref="BotShipTag"/> — that marker is for spawned bots and would skip
    /// orphan cleanup. Runs after NetCode copies the command into <see cref="ShipInput"/>
    /// and before <see cref="BotShipBrainSystem"/>, so the thrust-down tick is the
    /// player's input with no brain write on top. Map size is not read here.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(BotShipBrainSystem))]
    public partial struct TheatricalAutopilotServerSystem : ISystem
    {
        /// <summary>Wait until a hull can carry a command.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipInput>();
        }

        /// <summary>
        /// One pass over player hulls. Spawned bots already own a brain and are skipped.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var grant = new NativeList<Entity>(8, Allocator.Temp);
            var revoke = new NativeList<Entity>(8, Allocator.Temp);

            foreach (var (input, ship, owner, entity) in SystemAPI
                         .Query<RefRO<ShipInput>, RefRO<ShipState>, RefRO<GhostOwner>>()
                         .WithAll<ShipTag>()
                         .WithNone<Prefab, BotShipTag>()
                         .WithEntityAccess())
            {
                if (BotShipIds.IsBot(owner.ValueRO.NetworkId))
                    continue;

                bool want = input.ValueRO.TheatricalAutopilot
                            && !ship.ValueRO.IsDead
                            && !ship.ValueRO.AwaitingTeamSelection
                            && ship.ValueRO.Team != TeamId.None;
                bool has = em.HasComponent<TheatricalAutopilotTag>(entity);
                if (want && (!has || !em.HasComponent<BotShipBrain>(entity)))
                    grant.Add(entity);
                else if (!want && (has || em.HasComponent<BotShipBrain>(entity)))
                    revoke.Add(entity);
            }

            for (int i = 0; i < grant.Length; i++)
                Grant(em, grant[i]);

            for (int i = 0; i < revoke.Length; i++)
                Revoke(em, revoke[i]);

            grant.Dispose();
            revoke.Dispose();
        }

        /// <summary>Marks the hull and gives it task memory if this is the first theatrical tick.</summary>
        static void Grant(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship))
                return;
            if (!em.HasComponent<TheatricalAutopilotTag>(ship))
                em.AddComponent<TheatricalAutopilotTag>(ship);
            if (!em.HasComponent<BotShipBrain>(ship))
                em.AddComponentData(ship, new BotShipBrain());
        }

        /// <summary>
        /// Drops the brain. Deposit intent follows the player's command on this tick
        /// so an AI deposit flag does not stick, and a toggle they already had comes back.
        /// </summary>
        static void Revoke(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship))
                return;

            if (em.HasComponent<ShipDepositIntent>(ship) && em.HasComponent<ShipInput>(ship))
            {
                bool wantDeposit = em.GetComponentData<ShipInput>(ship).WantDepositGems;
                em.SetComponentData(ship, new ShipDepositIntent { WantDepositGems = wantDeposit });
            }

            if (em.HasComponent<BotShipBrain>(ship))
                em.RemoveComponent<BotShipBrain>(ship);
            if (em.HasComponent<TheatricalAutopilotTag>(ship))
                em.RemoveComponent<TheatricalAutopilotTag>(ship);
            // The last self-order stays on the ghost until this clear. The player
            // is flying again, so the aim line and the keyword sentence stop.
            BotShipAimLogic.Clear(em, ship);
        }
    }
}

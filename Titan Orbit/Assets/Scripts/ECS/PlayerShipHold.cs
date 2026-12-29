using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Owner ids for hulls whose player dropped and may be back in a moment.
    /// NetCode hands a freed <see cref="NetworkId"/> to the next joiner, so a hull that stays
    /// in the world must not keep it. Real connections count up from 1 and AI hulls use
    /// <see cref="BotShipIds"/>; this range is past both.
    /// </summary>
    public static class HeldShipIds
    {
        public const int First = 2_000_000;
        const int Span = 1_000_000;

        static int s_next;

        public static bool IsHeld(int networkId) => networkId >= First && networkId < First + Span;

        /// <summary>A fresh id. It wraps after a million holds, long after the first one expired.</summary>
        public static int Next()
        {
            int id = First + s_next;
            s_next = (s_next + 1) % Span;
            return id;
        }
    }

    /// <summary>
    /// Server-only tag on a hull whose player dropped. The ship stays where it was, can still
    /// be shot, and waits for the same player until <see cref="ReleaseAtElapsed"/>.
    /// Removed with the hull. Not a ghost.
    /// </summary>
    public struct HeldPlayerShip : IComponentData
    {
        /// <summary>Server world elapsed seconds when the hull is saved and removed.</summary>
        public double ReleaseAtElapsed;
    }

    /// <summary>
    /// Keeps a dropped player's hull in the world for a short time, then hands it back.
    /// A quick reconnect returns to the same place with the same hold. When the time runs
    /// out the hull leaves through the ordinary disconnect path, which saves gear and drops
    /// cargo. The main-menu leave RPC never comes through here.
    /// </summary>
    public static class PlayerShipHold
    {
        /// <summary>
        /// Seconds after the server gives up on a connection. The transport already waited up
        /// to 30 seconds before that, so a phone that went silent has about 90 in total.
        /// </summary>
        public const double HoldSeconds = 60.0;

        /// <summary>
        /// Least time left once the player is back in the match. Their map still has to finish
        /// loading before the client can take a ship, and that is slow on a phone.
        /// </summary>
        const double ReturnGraceSeconds = 30.0;

        /// <summary>
        /// Moves <paramref name="ship"/> onto a held owner id and starts its clock.
        /// </summary>
        /// <param name="em">Server entity manager.</param>
        /// <param name="ship">Hull whose connection is gone.</param>
        /// <param name="now">Server world elapsed seconds.</param>
        /// <returns>False when this hull has nobody to wait for. The caller removes it as before.</returns>
        public static bool TryHold(EntityManager em, Entity ship, double now)
        {
            if (!em.Exists(ship) || !em.HasComponent<GhostOwner>(ship) || !em.HasComponent<ShipState>(ship))
                return false;

            int oldId = em.GetComponentData<GhostOwner>(ship).NetworkId;
            if (oldId <= 0 || HeldShipIds.IsHeld(oldId) || BotShipIds.IsBot(oldId))
                return false;
            // No stable player id means nobody can prove this hull is theirs. A finished match
            // has already dropped every binding, so it lands here too.
            if (!MatchPlayerShipStore.TryGetPlayerId(oldId, out _))
                return false;

            ShipState shipState = em.GetComponentData<ShipState>(ship);
            if (shipState.Team == TeamId.None || shipState.AwaitingTeamSelection || shipState.IsEliminated)
                return false;

            // One waiting hull per player.
            ReleaseForPlayer(em, oldId);

            // The pad is freed by owner id, so leave it before that id changes.
            ReadMapSize(em, out float mapW, out float mapH);
            PlanetaryDefenseTurretControlLogic.ExitTurret(em, ship, mapW, mapH);

            int heldId = HeldShipIds.Next();
            em.SetComponentData(ship, new GhostOwner { NetworkId = heldId });
            MegaShipPlanetLogic.TransferOccupancy(em, oldId, heldId);
            RekeyTroopHops(em, oldId, heldId);
            MatchPlayerShipStore.MoveBinding(oldId, heldId);
            CopyRosterName(em, oldId, heldId);
            StopRepeatedInput(em, ship);

            var hold = new HeldPlayerShip { ReleaseAtElapsed = now + HoldSeconds };
            if (em.HasComponent<HeldPlayerShip>(ship))
                em.SetComponentData(ship, hold);
            else
                em.AddComponentData(ship, hold);

            Debug.Log(
                "[PlayerShipHold] Holding ship for dropped networkId=" + oldId +
                " heldId=" + heldId + " seconds=" + HoldSeconds + ".");
            return true;
        }

        /// <summary>True while a held hull still has time left and a player who could claim it.</summary>
        public static bool IsWaiting(EntityManager em, Entity ship, int heldId, double now)
        {
            return em.HasComponent<HeldPlayerShip>(ship) &&
                   now < em.GetComponentData<HeldPlayerShip>(ship).ReleaseAtElapsed &&
                   MatchPlayerShipStore.TryGetPlayerId(heldId, out _);
        }

        /// <summary>
        /// The player is connected again and still loading. Called for each player id message,
        /// and a client sends only a few of those, so this cannot keep a hull here for good.
        /// </summary>
        public static void KeepForReturningPlayer(EntityManager em, int networkId, double now)
        {
            if (!TryFindForPlayer(em, networkId, out Entity ship, out _))
                return;

            var hold = em.GetComponentData<HeldPlayerShip>(ship);
            hold.ReleaseAtElapsed = math.max(hold.ReleaseAtElapsed, now + ReturnGraceSeconds);
            em.SetComponentData(ship, hold);
        }

        /// <summary>Finds the hull waiting for the player on this connection.</summary>
        public static bool TryFindForPlayer(EntityManager em, int networkId, out Entity ship, out int heldId)
        {
            ship = Entity.Null;
            if (!MatchPlayerShipStore.TryFindHeldId(networkId, out heldId))
                return false;

            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<HeldPlayerShip>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            for (int i = 0; i < owners.Length; i++)
            {
                if (owners[i].NetworkId != heldId)
                    continue;
                ship = entities[i];
                return true;
            }

            return false;
        }

        /// <summary>
        /// Ends the wait early: the hull is saved and removed the way an ordinary disconnect
        /// does it. Used when the player comes back by hand (Continue, or Start fresh), which
        /// sends them home without cargo.
        /// </summary>
        /// <returns>True when a hull was waiting.</returns>
        public static bool ReleaseForPlayer(EntityManager em, int networkId)
        {
            if (!MatchPlayerShipStore.TryFindHeldId(networkId, out int heldId))
                return false;

            PlayerShipExit.DespawnOwner(em, heldId, releaseRoster: true);
            ForgetRosterName(em, heldId);
            return true;
        }

        /// <summary>
        /// Gives the waiting hull to a new connection, in place, with its gems and troops.
        /// </summary>
        /// <remarks>
        /// The returning client gets a new ghost it owns from the first snapshot, the same way
        /// Join Team and Continue deliver one. Changing the owner on the live ghost would ask
        /// that client to switch a remote ship to a predicted one mid-join, which nothing else
        /// in this game does.
        /// </remarks>
        public static bool TryHandOver(
            EntityManager em,
            Entity connection,
            int networkId,
            Entity held,
            int heldId,
            double orbitElapsed,
            out Entity ship,
            out ShipState shipState,
            out float3 position)
        {
            ship = Entity.Null;
            shipState = default;
            position = float3.zero;
            if (!em.Exists(held) || !MatchPlayerShipStore.TryReadLive(em, held, out MatchPlayerShipSnapshot snapshot))
                return false;

            LocalTransform oldPose = em.GetComponentData<LocalTransform>(held);
            if (!PlayerShipSpawn.TrySpawn(
                    em, connection, networkId, snapshot.Ship.Team, orbitElapsed, out ship, out _))
                return false;

            // The bay moves first, so the restore below finds it already in this player's name.
            MegaShipPlanetLogic.TransferOccupancy(em, heldId, networkId);
            RekeyTroopHops(em, heldId, networkId);
            float gems = snapshot.Ship.CurrentGems;
            int people = snapshot.Ship.CurrentPeople;
            MatchPlayerShipStore.ApplyToSpawnedShip(em, ship, snapshot, networkId);

            // ApplyToSpawnedShip empties the hold on purpose. This hull never left the world,
            // so nothing was banked and the cargo is still the player's.
            shipState = em.GetComponentData<ShipState>(ship);
            shipState.CurrentGems = math.clamp(gems, 0f, math.max(0f, shipState.GemCapacity));
            shipState.CurrentPeople = math.clamp(people, 0, math.max(0, shipState.PeopleCapacity));
            em.SetComponentData(ship, shipState);

            position = oldPose.Position;
            LocalTransform pose = em.GetComponentData<LocalTransform>(ship);
            pose.Position = oldPose.Position;
            pose.Rotation = oldPose.Rotation;
            em.SetComponentData(ship, pose);
            if (em.HasComponent<PhysicsVelocity>(ship))
                em.SetComponentData(ship, PhysicsVelocity.Zero);

            // A wreck keeps its respawn clock. Without it, death is recorded a second time.
            if (em.HasComponent<ShipDeathState>(held))
                em.AddComponentData(ship, em.GetComponentData<ShipDeathState>(held));
            if (em.HasComponent<ShipAutoClosestRespawn>(held))
                em.AddComponent<ShipAutoClosestRespawn>(ship);

            // The spawn helper aimed the send priority at the home planet.
            if (em.HasComponent<GhostConnectionPosition>(connection))
            {
                em.SetComponentData(connection, new GhostConnectionPosition
                {
                    Position = position,
                    Rotation = quaternion.identity,
                });
            }

            em.DestroyEntity(held);
            MatchPlayerShipStore.Unbind(heldId);
            MatchPlayerShipStore.RemoveForNetworkId(networkId);
            ForgetRosterName(em, heldId);
            Debug.Log(
                "[PlayerShipHold] Returned held ship heldId=" + heldId + " to networkId=" + networkId +
                " at " + position + ".");
            return true;
        }

        /// <summary>
        /// Lets go of the stick. With no new command the server repeats the last one it got,
        /// so a player who dropped while thrusting would keep flying into whatever was ahead,
        /// and one who dropped while firing would keep shooting.
        /// </summary>
        /// <remarks>
        /// Writes a command instead of clearing the buffer. The press counters have to carry
        /// over: if the link recovers, the next command is compared with this one, and a zero
        /// there would read as every rocket and mine press of the match happening at once.
        /// </remarks>
        /// <returns>True when something was held down and is now released.</returns>
        public static bool StopRepeatedInput(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship) || !em.HasBuffer<InputBufferData<ShipInput>>(ship))
                return false;

            using var timeQuery = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>());
            if (!timeQuery.TryGetSingleton(out NetworkTime time) || !time.ServerTick.IsValid)
                return false;

            var commands = em.GetBuffer<InputBufferData<ShipInput>>(ship);
            if (!commands.GetDataAtTick(time.ServerTick, out InputBufferData<ShipInput> last))
                return false;

            ShipInput input = last.InternalInput;
            if (!input.Thrust && !input.Overdrive && !input.DisableSpaceBrakes &&
                !input.WantExpelGems && !input.WantDropTroops && !input.WantDepositGems &&
                !input.TheatricalAutopilot && !input.FireHeld)
                return false;

            input.Thrust = false;
            input.Overdrive = false;
            input.DisableSpaceBrakes = false;
            input.WantExpelGems = false;
            input.WantDropTroops = false;
            input.WantDepositGems = false;
            input.TheatricalAutopilot = false;
            input.FireHeld = false;
            commands.AddCommandData(new InputBufferData<ShipInput>
            {
                Tick = time.ServerTick,
                InternalInput = input,
            });
            return true;
        }

        /// <summary>Troop spheres in flight name their ship by owner id. Point them at the new one.</summary>
        static void RekeyTroopHops(EntityManager em, int fromId, int toId)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadWrite<PeopleTransportState>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                var hop = em.GetComponentData<PeopleTransportState>(entities[i]);
                bool changed = false;
                if (hop.TargetShipNetworkId == fromId)
                {
                    hop.TargetShipNetworkId = toId;
                    changed = true;
                }

                if (hop.SourceShipNetworkId == fromId)
                {
                    hop.SourceShipNetworkId = toId;
                    changed = true;
                }

                if (changed)
                    em.SetComponentData(entities[i], hop);
            }
        }

        static void ReadMapSize(EntityManager em, out float mapW, out float mapH)
        {
            mapW = 0f;
            mapH = 0f;
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<MapStateSingleton>());
            if (!query.TryGetSingleton(out MapStateSingleton map))
                return;
            mapW = map.MapWidth;
            mapH = map.MapHeight;
        }

        /// <summary>Other players keep reading the same name over the waiting ship.</summary>
        static void CopyRosterName(EntityManager em, int fromId, int toId)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadWrite<PlayerNameElement>());
            if (query.CalculateEntityCount() != 1)
                return;

            var names = em.GetBuffer<PlayerNameElement>(query.GetSingletonEntity());
            PlayerNameElement row = default;
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].NetworkId == fromId)
                    row = names[i];
            }

            if (row.NetworkId != fromId || row.DisplayName.IsEmpty)
                return;

            row.NetworkId = toId;
            names.Add(row);
            PlayerNameRosterCache.Upsert(toId, row.DisplayName, row.BadgeId);

            // Structural changes come last. They would invalidate the buffer above.
            Entity announce = em.CreateEntity();
            em.AddComponentData(announce, new PlayerNameAnnounceRpc
            {
                NetworkId = toId,
                DisplayName = row.DisplayName,
                BadgeId = row.BadgeId,
            });
            em.AddComponentData(announce, new SendRpcCommandRequest { TargetConnection = Entity.Null });
        }

        /// <summary>Drops the borrowed name row so late joiners are not told about it.</summary>
        public static void ForgetRosterName(EntityManager em, int heldId)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadWrite<PlayerNameElement>());
            if (query.CalculateEntityCount() != 1)
                return;

            var names = em.GetBuffer<PlayerNameElement>(query.GetSingletonEntity());
            for (int i = names.Length - 1; i >= 0; i--)
            {
                if (names[i].NetworkId == heldId)
                    names.RemoveAt(i);
            }
        }
    }
}

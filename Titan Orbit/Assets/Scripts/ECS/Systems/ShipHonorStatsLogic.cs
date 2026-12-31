using System.Collections.Generic;
using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only adds for <see cref="ShipHonorStats"/>. Callers already hold the ship
    /// entity or a network id from the event they just applied. A network-id lookup
    /// uses a cache filled on a miss, not a ship gather on every hit.
    /// </summary>
    public static class ShipHonorStatsLogic
    {
        /// <summary>First enemy kill, and the contributor of the latest capture.</summary>
        public struct Latch
        {
            public int FirstBloodNetworkId;
            public int MatchPointNetworkId;
        }

        static readonly Dictionary<int, Entity> Ships = new Dictionary<int, Entity>(32);

        static Latch _latch;

        /// <summary>
        /// [UNITY] Domain Reload off: the cache and the first-blood latch would
        /// otherwise outlive Play Mode.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode() => ClearMatch();

        /// <summary>New game. Drops the ship cache and the first-blood / match-point latch.</summary>
        public static void ClearMatch()
        {
            Ships.Clear();
            _latch = default;
        }

        public static Latch CopyLatch() => _latch;

        /// <summary>First successful enemy kill this match. Later kills do not move it.</summary>
        public static void TryMarkFirstBlood(int networkId)
        {
            if (networkId <= 0 || _latch.FirstBloodNetworkId > 0)
                return;
            _latch.FirstBloodNetworkId = networkId;
        }

        /// <summary>Latest capturing unload's siege leader. The win reads whoever is left here.</summary>
        public static void SetMatchPoint(int networkId)
        {
            if (networkId <= 0)
                return;
            _latch.MatchPointNetworkId = networkId;
        }

        public static void AddAsteroidDestroyed(EntityManager em, int networkId)
        {
            if (!TryWritable(em, networkId, out Entity ship, out ShipHonorStats stats))
                return;
            stats.AsteroidsDestroyed += 1;
            em.SetComponentData(ship, stats);
        }

        public static void AddPlanetCaptured(EntityManager em, int networkId)
        {
            if (!TryWritable(em, networkId, out Entity ship, out ShipHonorStats stats))
                return;
            stats.PlanetsCaptured += 1;
            em.SetComponentData(ship, stats);
        }

        /// <summary>
        /// Pays a giver after a teammate used their gems: their giving total goes up, and the
        /// points a moon deposit would have paid are added to their score. A giver who has
        /// left the match is skipped.
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="giverNetworkId">Player who dropped the gems.</param>
        /// <param name="gems">Gems the teammate just used.</param>
        public static void PayGiver(EntityManager em, int giverNetworkId, float gems)
        {
            if (gems <= 0.0001f)
                return;
            if (!TryWritable(em, giverNetworkId, out Entity ship, out ShipHonorStats honors))
                return;
            if (!em.HasComponent<ShipMatchStats>(ship))
                return;

            // --- Whole gems only ---
            // The small nudge stops 0.999999 from hiding a gem that was really used.
            float owed = honors.SharedRemainder + gems;
            int whole = (int)math.floor(owed + 0.001f);
            honors.SharedRemainder = math.max(0f, owed - whole);
            honors.GemsGifted += gems;
            em.SetComponentData(ship, honors);

            var stats = em.GetComponentData<ShipMatchStats>(ship);
            stats.GemsShared = WholeGems(honors.GemsGifted);
            stats.Score += TeamCommanderRules.ScoreForGems(math.max(0, whole));
            em.SetComponentData(ship, stats);
        }

        /// <summary>
        /// Lowers a pilot's own giving total after they used gems that teammates gave them.
        /// <para>
        /// [TITAN-ORBIT] The Quartermaster seat is for the player who gives the most <i>more than
        /// they get</i>. Two friends who swap full holds and bank each other's gems both end at 0,
        /// so trading back and forth cannot earn the seat. The score is not touched: it never paid
        /// extra for a swap.
        /// </para>
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="ship">Ship that used the gems.</param>
        /// <param name="gems">How many of the gems it used were gifts.</param>
        public static void ChargeReceiver(EntityManager em, Entity ship, float gems)
        {
            if (gems <= 0.0001f)
                return;
            if (!TryWritable(em, ship, out ShipHonorStats honors))
                return;
            honors.GemsGifted -= gems;
            em.SetComponentData(ship, honors);
            if (!em.HasComponent<ShipMatchStats>(ship))
                return;

            var stats = em.GetComponentData<ShipMatchStats>(ship);
            stats.GemsShared = WholeGems(honors.GemsGifted);
            em.SetComponentData(ship, stats);
        }

        /// <summary>
        /// Whole gems in a giving total, rounded down, below 0 for someone who got more than they gave.
        /// The small nudge stops 0.999999 from hiding a gem that was really used.
        /// </summary>
        static int WholeGems(float balance) => (int)math.floor(balance + 0.001f);

        public static void AddGemsMined(EntityManager em, Entity ship, float value)
        {
            if (value <= 0.0001f)
                return;
            if (!TryWritable(em, ship, out ShipHonorStats stats))
                return;
            stats.GemsMined += value;
            em.SetComponentData(ship, stats);
        }

        /// <summary>
        /// Adds one moon-deposit chunk to the open haul and keeps
        /// <see cref="ShipHonorStats.LargestDeposit"/> when this sit-down is
        /// the biggest of the match. A haul is the whole unload, so a 1200-gem
        /// hold deposited as many small beats still counts as 1200.
        /// <see cref="CloseDepositHaul"/> must run when that sit-down ends,
        /// or the next landing would keep adding onto this total.
        /// </summary>
        /// <param name="gems">Gems moved on this beat. Zero and negative are ignored.</param>
        public static void AddDepositHaul(EntityManager em, Entity ship, float gems)
        {
            if (gems <= 0.0001f)
                return;
            if (!TryWritable(em, ship, out ShipHonorStats stats))
                return;

            // --- Running total for this sit-down ---
            // Round once so fractional leftovers become one whole-gem haul,
            // instead of dropping a fraction on every beat.
            stats.OpenHaulGems += gems;
            int haul = (int)math.round(stats.OpenHaulGems);
            if (haul > stats.LargestDeposit)
                stats.LargestDeposit = haul;
            em.SetComponentData(ship, stats);
        }

        /// <summary>
        /// Ends the open unload. The best total is already on
        /// <see cref="ShipHonorStats.LargestDeposit"/>, so this only zeros the
        /// running sum. No write when the ship is not mid-deposit.
        /// </summary>
        public static void CloseDepositHaul(EntityManager em, Entity ship)
        {
            if (!TryWritable(em, ship, out ShipHonorStats stats))
                return;
            if (stats.OpenHaulGems <= 0.0001f)
                return;
            stats.OpenHaulGems = 0f;
            em.SetComponentData(ship, stats);
        }

        public static void AddTroopsStolen(EntityManager em, Entity ship, int people)
        {
            if (people <= 0)
                return;
            if (!TryWritable(em, ship, out ShipHonorStats stats))
                return;
            stats.TroopsStolen += people;
            em.SetComponentData(ship, stats);
        }

        public static void AddDeath(EntityManager em, Entity ship)
        {
            if (!TryWritable(em, ship, out ShipHonorStats stats))
                return;
            stats.Deaths += 1;
            em.SetComponentData(ship, stats);
        }

        /// <summary>
        /// Health the hull actually lost. Enemy attackers also gain damage dealt.
        /// <paramref name="ram"/> adds that same amount to ram damage.
        /// </summary>
        public static void RecordHullLoss(
            EntityManager em,
            Entity victim,
            int attackerNetworkId,
            TeamId victimTeam,
            TeamId attackerTeam,
            float healthLost,
            bool ram)
        {
            if (healthLost <= 0.0001f)
                return;

            if (TryWritable(em, victim, out ShipHonorStats taken))
            {
                taken.DamageTaken += healthLost;
                em.SetComponentData(victim, taken);
                Remember(em, victim);
            }

            bool enemy = attackerNetworkId > 0
                && attackerTeam != TeamId.None
                && victimTeam != TeamId.None
                && attackerTeam != victimTeam;
            if (!enemy)
                return;
            if (!TryWritable(em, attackerNetworkId, out Entity attacker, out ShipHonorStats dealt))
                return;

            dealt.DamageDealt += healthLost;
            if (ram)
                dealt.RamDamage += healthLost;
            em.SetComponentData(attacker, dealt);
        }

        /// <summary>Heal that landed on a different pilot. Self-heals and zero amounts are ignored.</summary>
        public static void RecordHeal(
            EntityManager em,
            int healerNetworkId,
            int targetNetworkId,
            float amount)
        {
            if (amount <= 0.0001f || healerNetworkId <= 0 || healerNetworkId == targetNetworkId)
                return;
            if (!TryWritable(em, healerNetworkId, out Entity ship, out ShipHonorStats stats))
                return;
            stats.HealingDone += amount;
            em.SetComponentData(ship, stats);
        }

        static void Remember(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship) || !em.HasComponent<GhostOwner>(ship))
                return;
            int networkId = em.GetComponentData<GhostOwner>(ship).NetworkId;
            if (networkId > 0)
                Ships[networkId] = ship;
        }

        static bool TryWritable(EntityManager em, Entity ship, out ShipHonorStats stats)
        {
            stats = default;
            if (ship == Entity.Null || !em.Exists(ship) || !em.HasComponent<ShipHonorStats>(ship))
                return false;
            stats = em.GetComponentData<ShipHonorStats>(ship);
            return true;
        }

        static bool TryWritable(
            EntityManager em,
            int networkId,
            out Entity ship,
            out ShipHonorStats stats)
        {
            ship = Entity.Null;
            stats = default;
            if (!TryResolve(em, networkId, out ship))
                return false;
            return TryWritable(em, ship, out stats);
        }

        /// <summary>
        /// Cached network id to ship. A miss rebuilds the map once from ships that
        /// already have <see cref="ShipHonorStats"/> — not on every bullet.
        /// </summary>
        static bool TryResolve(EntityManager em, int networkId, out Entity ship)
        {
            ship = Entity.Null;
            if (networkId <= 0)
                return false;

            if (Ships.TryGetValue(networkId, out ship) && IsLive(em, ship, networkId))
                return true;

            Rebuild(em);
            if (!Ships.TryGetValue(networkId, out ship) || !IsLive(em, ship, networkId))
            {
                ship = Entity.Null;
                return false;
            }

            return true;
        }

        static bool IsLive(EntityManager em, Entity ship, int networkId)
        {
            return em.Exists(ship)
                && em.HasComponent<ShipHonorStats>(ship)
                && em.HasComponent<GhostOwner>(ship)
                && em.GetComponentData<GhostOwner>(ship).NetworkId == networkId;
        }

        static void Rebuild(EntityManager em)
        {
            Ships.Clear();
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipHonorStats>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                int id = owners[i].NetworkId;
                if (id > 0)
                    Ships[id] = entities[i];
            }
        }
    }
}

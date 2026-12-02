using Unity.Collections;
using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] Server-side contributed gem ledger (orbit-store currency).
    /// One buffer for the match, keyed by player network id — not by planet.
    /// Depositing at a captured capital or at another team's former home used to
    /// write a different planet buffer, and the menu then read 0 from the old one.
    /// Not ghost-replicated. Clients request balance via <see cref="RequestContributedGemsCommand"/>.
    /// </summary>
    public static class ContributedGemsLogic
    {
        /// <summary>
        /// The match ledger entity. Creates it on first use and copies any gem rows
        /// still sitting on home planets (the old per-planet bank) so an in-progress
        /// match does not drop a balance that was stored on a world that later changed hands.
        /// Call once per server tick before iterating ships or RPC entities — creating
        /// the entity mid-query is a structural change.
        /// </summary>
        public static Entity GetOrCreateLedger(EntityManager em)
        {
            using var query = em.CreateEntityQuery(typeof(PlayerContributedGemsLedger));
            if (query.IsEmptyIgnoreFilter)
            {
                Entity created = em.CreateEntity();
                em.AddComponentData(created, new PlayerContributedGemsLedger());
                em.AddBuffer<ContributedGemsElement>(created);
                MigratePlanetRows(em, created);
                em.SetComponentData(created, new PlayerContributedGemsLedger { Migrated = 1 });
                return created;
            }

            Entity ledger = query.GetSingletonEntity();
            PlayerContributedGemsLedger tag = em.GetComponentData<PlayerContributedGemsLedger>(ledger);
            if (tag.Migrated == 0)
            {
                if (!em.HasBuffer<ContributedGemsElement>(ledger))
                    em.AddBuffer<ContributedGemsElement>(ledger);
                MigratePlanetRows(em, ledger);
                tag.Migrated = 1;
                em.SetComponentData(ledger, tag);
            }

            return ledger;
        }

        /// <summary>
        /// Reads the match total without creating the ledger. Safe from UI on the local host.
        /// Before the first server tick copies planet rows, this sums every home-planet row
        /// for <paramref name="networkId"/> so a split balance still shows as one total.
        /// Returns false when this world has no ledger and no home planets yet.
        /// </summary>
        public static bool TryReadForPlayer(EntityManager em, int networkId, out float amount)
        {
            amount = 0f;
            if (networkId <= 0)
                return false;

            using var ledgerQuery = em.CreateEntityQuery(typeof(PlayerContributedGemsLedger));
            if (!ledgerQuery.IsEmptyIgnoreFilter)
            {
                Entity ledger = ledgerQuery.GetSingletonEntity();
                if (em.HasBuffer<ContributedGemsElement>(ledger) &&
                    em.GetComponentData<PlayerContributedGemsLedger>(ledger).Migrated != 0)
                {
                    amount = Get(em, ledger, networkId);
                    return true;
                }
            }

            using var planets = em.CreateEntityQuery(typeof(HomePlanetTag), typeof(ContributedGemsElement));
            if (planets.IsEmptyIgnoreFilter)
                return false;

            using var entities = planets.ToEntityArray(Allocator.Temp);
            float sum = 0f;
            for (int i = 0; i < entities.Length; i++)
                sum += Get(em, entities[i], networkId);
            amount = sum;
            return true;
        }

        /// <summary>This player's spendable contributed gems, whichever moon they are on.</summary>
        public static float GetForPlayer(EntityManager em, int networkId)
        {
            if (networkId <= 0)
                return 0f;
            return Get(em, GetOrCreateLedger(em), networkId);
        }

        /// <summary>Adds a deposit to this player's match total.</summary>
        public static void AddForPlayer(EntityManager em, int networkId, float amount)
        {
            if (networkId <= 0 || amount <= 0f)
                return;
            Add(em, GetOrCreateLedger(em), networkId, amount);
        }

        /// <summary>Spends from this player's match total. False when the total is short.</summary>
        public static bool TrySpendForPlayer(EntityManager em, int networkId, float cost)
        {
            if (networkId <= 0 || cost <= 0f)
                return false;
            return TrySpend(em, GetOrCreateLedger(em), networkId, cost);
        }

        /// <summary>Puts gems back on this player's match total after a failed purchase.</summary>
        public static void RefundForPlayer(EntityManager em, int networkId, float amount) =>
            AddForPlayer(em, networkId, amount);

        /// <summary>
        /// Moves every home-planet contributed-gem row onto <paramref name="ledger"/> and
        /// clears those planet buffers. A captured home used to keep the only copy of the total.
        /// </summary>
        static void MigratePlanetRows(EntityManager em, Entity ledger)
        {
            using var query = em.CreateEntityQuery(
                typeof(HomePlanetTag),
                typeof(ContributedGemsElement));
            if (query.IsEmptyIgnoreFilter)
                return;

            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                Entity planet = entities[i];
                if (planet == ledger || !em.HasBuffer<ContributedGemsElement>(planet))
                    continue;

                // Copy first. Add() grabs the ledger buffer and invalidates this handle.
                // Not a using-variable: NativeArray's indexer cannot write through a readonly struct.
                DynamicBuffer<ContributedGemsElement> buffer = em.GetBuffer<ContributedGemsElement>(planet);
                var copy = new NativeArray<ContributedGemsElement>(buffer.Length, Allocator.Temp);
                try
                {
                    for (int r = 0; r < buffer.Length; r++)
                        copy[r] = buffer[r];

                    for (int r = 0; r < copy.Length; r++)
                    {
                        if (copy[r].NetworkId > 0 && copy[r].Amount > 0f)
                            Add(em, ledger, copy[r].NetworkId, copy[r].Amount);
                    }
                }
                finally
                {
                    copy.Dispose();
                }

                em.GetBuffer<ContributedGemsElement>(planet).Clear();
            }
        }

        /// <summary>
        /// [TITAN-ORBIT] Reads a player's contributed balance at a home planet (0 if none or invalid id).
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="homePlanetEntity">Home planet entity with ContributedGemsElement buffer.</param>
        /// <param name="networkId">Player network id.</param>
        /// <returns>Spendable contributed gem balance.</returns>
        public static float Get(EntityManager em, Entity homePlanetEntity, int networkId)
        {
            // --- Guard invalid inputs ---
            if (networkId <= 0 || !em.HasBuffer<ContributedGemsElement>(homePlanetEntity))
                return 0f;

            // --- Linear search by network id ---
            var buffer = em.GetBuffer<ContributedGemsElement>(homePlanetEntity);
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i].NetworkId == networkId)
                    return buffer[i].Amount;
            }

            return 0f;
        }

        /// <summary>
        /// [TITAN-ORBIT] Increments contributed gems (deposit) for a player at a home planet.
        /// Creates buffer entry if this player has no row yet.
        /// </summary>
        public static void Add(EntityManager em, Entity homePlanetEntity, int networkId, float amount)
        {
            // --- Guard invalid deposit ---
            if (networkId <= 0 || amount <= 0f)
                return;

            // --- Ensure buffer exists ---
            if (!em.HasBuffer<ContributedGemsElement>(homePlanetEntity))
                em.AddBuffer<ContributedGemsElement>(homePlanetEntity);

            var buffer = em.GetBuffer<ContributedGemsElement>(homePlanetEntity);
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i].NetworkId != networkId)
                    continue;

                // --- Update existing row ---
                var entry = buffer[i];
                entry.Amount += amount;
                buffer[i] = entry;
                return;
            }

            // --- New player row ---
            buffer.Add(new ContributedGemsElement { NetworkId = networkId, Amount = amount });
        }

        /// <summary>
        /// [TITAN-ORBIT] Atomically deducts cost if balance sufficient; returns false on insufficient funds.
        /// </summary>
        /// <returns>True if deduction succeeded.</returns>
        public static bool TrySpend(EntityManager em, Entity homePlanetEntity, int networkId, float cost)
        {
            if (networkId <= 0 || cost <= 0f || !em.HasBuffer<ContributedGemsElement>(homePlanetEntity))
                return false;

            var buffer = em.GetBuffer<ContributedGemsElement>(homePlanetEntity);
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i].NetworkId != networkId)
                    continue;
                if (buffer[i].Amount < cost)
                    return false;

                // --- Deduct in place ---
                var entry = buffer[i];
                entry.Amount -= cost;
                buffer[i] = entry;
                return true;
            }

            return false;
        }

        /// <summary>
        /// [TITAN-ORBIT] Restores gems after a failed purchase or admin correction. Delegates to Add.
        /// </summary>
        public static void Refund(EntityManager em, Entity homePlanetEntity, int networkId, float amount) =>
            Add(em, homePlanetEntity, networkId, amount);
    }
}

#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Fills a <see cref="ShipFamilyBalanceRankCatalog"/>: one row for every ship prefab
    /// in every family folder, and one for every Titan.
    /// <para>
    /// Family stats use the same Extra Level and all-gun damage path as the Orbit Menu power bar,
    /// with every ability maxed. Titans use their catalog stats and each gun's own bullet type.
    /// Which ships are cut comes from <see cref="ShipFamilyShipAuditor"/>, the same check the
    /// upgrade tree uses.
    /// </para>
    /// </summary>
    public static class ShipFamilyBalanceRankBuilder
    {
        /// <summary>Unity project path of the shared worksheet asset.</summary>
        public const string CatalogAssetPath =
            "Assets/Prefabs/Ships/ShipFamilyBalanceRankCatalog.asset";

        /// <summary><see cref="ShipFamilyBalanceRankRow.familyId"/> used by Titan rows.</summary>
        public const string TitanFamilyId = "MEGA";

        const string FamilySearchFolder = "Assets/Prefabs/Ships";
        const string ProgressTitle = "Checking Ships";

        /// <summary>One listed ship between the "what is it" pass and the "how strong is it" pass.</summary>
        sealed class PendingShip
        {
            public ShipFamilyDefinition family;
            public ShipFamilyListedShip listed;
            public GameObject prefab;
            public ShipFamilyShipAudit audit;
            public ShipFamilyShipStatus status;
            public int treeIndex;
            public int price;
        }

        /// <summary>Loads the worksheet asset, or creates it. Does not check any ships.</summary>
        public static ShipFamilyBalanceRankCatalog FindOrCreateCatalog()
        {
            // [UNITY] AssetDatabase paths start at the Unity project root (the Titan Orbit folder).
            var existing = AssetDatabase.LoadAssetAtPath<ShipFamilyBalanceRankCatalog>(CatalogAssetPath);
            if (existing != null)
                return existing;

            string[] guids = AssetDatabase.FindAssets("t:ShipFamilyBalanceRankCatalog");
            if (guids.Length > 0)
            {
                var found = AssetDatabase.LoadAssetAtPath<ShipFamilyBalanceRankCatalog>(
                    AssetDatabase.GUIDToAssetPath(guids[0]));
                if (found != null)
                    return found;
            }

            var created = ScriptableObject.CreateInstance<ShipFamilyBalanceRankCatalog>();
            AssetDatabase.CreateAsset(created, CatalogAssetPath);
            Debug.Log("[ShipFamilyBalanceRank] Created " + CatalogAssetPath);
            return created;
        }

        /// <summary>Every family asset under Prefabs/Ships that has a Family Id, sorted by id.</summary>
        public static List<ShipFamilyDefinition> FindFamilies()
        {
            var families = new List<ShipFamilyDefinition>();
            foreach (string guid in AssetDatabase.FindAssets(
                         "t:ShipFamilyDefinition", new[] { FamilySearchFolder }))
            {
                var family = AssetDatabase.LoadAssetAtPath<ShipFamilyDefinition>(
                    AssetDatabase.GUIDToAssetPath(guid));
                if (family != null && !string.IsNullOrWhiteSpace(family.familyId))
                    families.Add(family);
            }

            families.Sort((a, b) => string.CompareOrdinal(a.familyId, b.familyId));
            return families;
        }

        /// <summary>
        /// Checks every family and every Titan and saves the worksheet. Shows a progress bar.
        /// </summary>
        /// <returns>False when the user cancelled, which leaves the old rows in place.</returns>
        public static bool RefreshSnapshot(ShipFamilyBalanceRankCatalog catalog)
        {
            if (catalog == null)
                return false;

            var regular = new List<ShipFamilyBalanceRankRow>(512);
            List<ShipFamilyBalanceRankRow> titans;
            try
            {
                // --- Pass 1: what is each ship, and where does it stand ---
                List<ShipFamilyDefinition> families = FindFamilies();
                var pending = new List<PendingShip>(512);
                for (int f = 0; f < families.Count; f++)
                {
                    if (EditorUtility.DisplayCancelableProgressBar(
                            ProgressTitle, families[f].familyId, 0.5f * f / families.Count))
                        return false;
                    CollectShips(families[f], pending);
                }

                // --- Pass 2: stats, now that we know what each level's ships cost ---
                float[] levelPrices = MeasureLevelPrices(pending, null, null);
                for (int i = 0; i < pending.Count; i++)
                {
                    if (i % 20 == 0 && EditorUtility.DisplayCancelableProgressBar(
                            ProgressTitle, pending[i].listed.prefabName, 0.5f + 0.4f * i / pending.Count))
                        return false;
                    regular.Add(BuildFamilyRow(pending[i], levelPrices));
                }

                EditorUtility.DisplayProgressBar(ProgressTitle, "Titans", 0.95f);
                titans = BuildTitanRows();
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            Undo.RecordObject(catalog, "Check All Ships");
            catalog.regularRows = regular;
            catalog.megaRows = titans;
            Stamp(catalog);
            AssetDatabase.SaveAssetIfDirty(catalog);
            Debug.Log($"[ShipFamilyBalanceRank] Checked {regular.Count} family ships and {titans.Count} Titans.");
            return true;
        }

        /// <summary>
        /// Checks one family again and swaps in its new rows. Quick enough to run whenever the
        /// inspector notices a saved change. Leaves the worksheet unsaved, like any other edit.
        /// </summary>
        public static void RefreshFamily(ShipFamilyBalanceRankCatalog catalog, ShipFamilyDefinition family)
        {
            if (catalog == null || family == null)
                return;

            var pending = new List<PendingShip>(64);
            CollectShips(family, pending);
            float[] levelPrices = MeasureLevelPrices(pending, catalog.regularRows, family.familyId);

            var rows = new List<ShipFamilyBalanceRankRow>(catalog.regularRows.Count + pending.Count);
            for (int i = 0; i < catalog.regularRows.Count; i++)
            {
                ShipFamilyBalanceRankRow row = catalog.regularRows[i];
                if (row != null && !string.Equals(row.familyId, family.familyId, StringComparison.Ordinal))
                    rows.Add(row);
            }

            for (int i = 0; i < pending.Count; i++)
                rows.Add(BuildFamilyRow(pending[i], levelPrices));

            catalog.regularRows = rows;
            Stamp(catalog);
        }

        /// <summary>
        /// True when the folder or a saved prefab no longer matches this family's rows.
        /// </summary>
        public static bool IsFamilyOutOfDate(ShipFamilyBalanceRankCatalog catalog, ShipFamilyDefinition family)
        {
            if (catalog == null || family == null)
                return false;

            var hashByGuid = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < catalog.regularRows.Count; i++)
            {
                ShipFamilyBalanceRankRow row = catalog.regularRows[i];
                if (row != null && string.Equals(row.familyId, family.familyId, StringComparison.Ordinal))
                    hashByGuid[row.prefabGuid ?? string.Empty] = row.checkedHash;
            }

            List<string> folder = ShipFamilyShipListUtility.FindFolderPrefabGuids(family);
            if (folder.Count != hashByGuid.Count)
                return true;

            string familyHash = HashAsset(AssetDatabase.GetAssetPath(family));
            for (int i = 0; i < folder.Count; i++)
            {
                if (!hashByGuid.TryGetValue(folder[i], out string hash)
                    || !string.Equals(hash, HashShip(folder[i], familyHash), StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        static void Stamp(ShipFamilyBalanceRankCatalog catalog)
        {
            catalog.lastRefreshRowCount = catalog.regularRows.Count + catalog.megaRows.Count;
            catalog.lastRefreshedLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            EditorUtility.SetDirty(catalog);
        }

        /// <summary>
        /// [UNITY] The dependency hash changes when the file, or a part prefab nested in it, is saved.
        /// </summary>
        static string HashAsset(string path) => AssetDatabase.GetAssetDependencyHash(path).ToString();

        static string HashShip(string guid, string familyHash) =>
            HashAsset(AssetDatabase.GUIDToAssetPath(guid)) + "|" + familyHash;

        /// <summary>Pass 1 for one family: sync its Ship List, count parts, find each tree slot.</summary>
        static void CollectShips(ShipFamilyDefinition family, List<PendingShip> dest)
        {
            ShipFamilyShipListUtility.SyncShipList(family);
            family.InvalidateComponentStatsLookup();
            ShipFamilyPartCalcProfileSet profileSet = ShipFamilyDefinitionEditor.ResolveProfileSet(family);

            for (int i = 0; i < family.shipList.Count; i++)
            {
                ShipFamilyListedShip listed = family.shipList[i];
                GameObject prefab = ShipFamilyShipListUtility.LoadPrefab(listed);
                ShipFamilyShipAudit audit = ShipFamilyShipAuditor.Audit(prefab, family, profileSet);
                int treeIndex = ShipFamilyShipListUtility.FindTreeIndex(family, prefab);
                dest.Add(new PendingShip
                {
                    family = family,
                    listed = listed,
                    prefab = prefab,
                    audit = audit,
                    treeIndex = treeIndex,
                    status = ShipFamilyShipListUtility.ResolveStatus(listed, audit, treeIndex),
                    price = StatGemPricing.PriceFamilyPrefab(prefab, family, shipLevel: 1),
                });
            }
        }

        /// <summary>
        /// Median level-1 price of the ships at each tree level, across families. A ship with no
        /// slot is judged at the level whose price is closest to its own.
        /// </summary>
        /// <param name="pending">Ships just collected.</param>
        /// <param name="otherRows">Worksheet rows to add, or null.</param>
        /// <param name="skipFamilyId">Family in <paramref name="otherRows"/> to skip, since it is in pending.</param>
        static float[] MeasureLevelPrices(
            List<PendingShip> pending, List<ShipFamilyBalanceRankRow> otherRows, string skipFamilyId)
        {
            var prices = new List<float>[ShipFamilyPowerBarNorm.MegaTreeLevel];
            for (int level = 0; level < prices.Length; level++)
                prices[level] = new List<float>();

            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].status == ShipFamilyShipStatus.InGame)
                    prices[ShipFamilyShipListUtility.GetLevelForSlot(pending[i].treeIndex)].Add(pending[i].price);
            }

            for (int i = 0; otherRows != null && i < otherRows.Count; i++)
            {
                ShipFamilyBalanceRankRow row = otherRows[i];
                if (row != null
                    && row.status == ShipFamilyShipStatus.InGame
                    && row.gemPrice > 0
                    && row.treeLevel > 0 && row.treeLevel < prices.Length
                    && !string.Equals(row.familyId, skipFamilyId, StringComparison.Ordinal))
                    prices[row.treeLevel].Add(row.gemPrice);
            }

            var medians = new float[prices.Length];
            for (int level = 1; level < prices.Length; level++)
                medians[level] = ShipFamilyBalanceReport.Median(prices[level]);
            return medians;
        }

        /// <summary>Level whose typical price is closest to this one. Compared as ratios.</summary>
        static int GuessLevel(int price, float[] levelPrices)
        {
            int best = 1;
            float bestGap = float.MaxValue;
            for (int level = 1; level < levelPrices.Length; level++)
            {
                if (levelPrices[level] <= 0f)
                    continue;
                float gap = Mathf.Abs(Mathf.Log(Mathf.Max(1f, price) / levelPrices[level]));
                if (gap >= bestGap)
                    continue;
                bestGap = gap;
                best = level;
            }

            return best;
        }

        /// <summary>Pass 2 for one ship: its stats at its level with every ability maxed.</summary>
        static ShipFamilyBalanceRankRow BuildFamilyRow(PendingShip ship, float[] levelPrices)
        {
            ShipFamilyShipAudit audit = ship.audit;
            var row = new ShipFamilyBalanceRankRow
            {
                familyId = ship.family.familyId,
                chassisId = ship.listed.chassisId,
                displayName = ShipFamilyShipListUtility.GetDisplayName(ship.listed),
                prefabGuid = ship.listed.prefabGuid,
                checkedHash = HashShip(
                    ship.listed.prefabGuid, HashAsset(AssetDatabase.GetAssetPath(ship.family))),
                status = ship.status,
                leaveOut = ship.listed.leaveOut,
                treeIndex = ship.treeIndex,
                gemPrice = ship.price,
                partCount = audit.partCount,
                weaponPartCount = audit.weaponCount,
                engineCount = audit.engineCount,
                thrusterCount = audit.thrusterCount,
                cockpitCount = audit.cockpitCount,
                wingCount = audit.wingCount,
                tailCount = audit.tailCount,
                cutReason = audit.CutReason ?? string.Empty,
                unlistedParts = audit.unlistedParts,
                misnamedParts = audit.misnamedParts,
                misnamedPartCount = audit.misnamedPartCount,
                family = ship.family,
                prefab = ship.prefab,
            };

            if (audit.IsOnePieceModel)
                return row;

            int slotLevel = ShipFamilyShipListUtility.GetLevelForSlot(ship.treeIndex);
            row.levelIsGuess = slotLevel == 0;
            row.treeLevel = slotLevel > 0 ? slotLevel : GuessLevel(ship.price, levelPrices);

            ShipAbilityLevelCounts maxed = ShipAbilityLevelCounts.Maxed(row.treeLevel);
            if (!ShipFamilyStatsCalculator.TrySumFromPrefab(
                    ship.prefab, ship.family, row.treeLevel, in maxed,
                    out ShipComponentAbilityStats stats,
                    out ShipFamilyStatsCalculator.SumResult raw))
                return row;

            // --- Damage: every gun, then the family bonus, then the bullet type ---
            row.gunCount = CountFiringGuns(in raw, row.treeLevel, in maxed);
            row.hullDps = ShipWeaponDpsMath.ApplyFamilyOffenseMuls(
                ShipWeaponDpsMath.SumAllGunDps(
                    raw.MatchedComponentIds, raw.PerComponentStats, row.treeLevel, in maxed),
                ship.family);
            TryReadBank(
                BulletBankProfileUtility.ResolveBankIndexForFamily(ship.family),
                out row.bankName, out float damageMul, out float rateMul);
            row.bankDps = row.hullDps * damageMul * rateMul;

            CopyStats(row, ShipFamilyPowerScoreBreakdown.FromEvaluatedHull(stats, row.hullDps));
            FindDefaultedStats(raw, row.treeLevel, in maxed, row.defaultedStats);
            return row;
        }

        /// <summary>
        /// Weapon parts that do damage. Launchers and ammo boxes are named like weapons, but some
        /// have no Fire Power. Each part goes through the game's own damage sum by itself, so this
        /// always agrees with what fires.
        /// </summary>
        static int CountFiringGuns(
            in ShipFamilyStatsCalculator.SumResult raw, int level, in ShipAbilityLevelCounts abilities)
        {
            var id = new string[1];
            var stats = new ShipComponentAbilityStats[1];
            int guns = 0;
            for (int i = 0; i < raw.MatchedComponentIds.Count; i++)
            {
                id[0] = raw.MatchedComponentIds[i];
                stats[0] = raw.PerComponentStats[i];
                if (ShipWeaponDpsMath.SumAllGunDps(id, stats, level, in abilities) > 0.01f)
                    guns++;
            }

            return guns;
        }

        /// <summary>
        /// Lists stats that no part supplies. The game fills those from the family default, so the
        /// ship flies but the number is not coming from its model.
        /// </summary>
        static void FindDefaultedStats(
            in ShipFamilyStatsCalculator.SumResult raw,
            int level,
            in ShipAbilityLevelCounts abilities,
            List<string> dest)
        {
            // Same sum the live ship uses, but before ApplyStatFallbacks hides the zeros.
            ShipComponentAbilityStats own = ShipComponentExtraLevelMath.AggregateAndEvaluate(
                raw.MatchedComponentIds, raw.PerComponentStats, level, in abilities);
            AddIfZero(own.healthCap, "health", dest);
            AddIfZero(own.healthRegen, "health regen", dest);
            AddIfZero(own.energyCap, "energy", dest);
            AddIfZero(own.energyRegen, "energy regen", dest);
            AddIfZero(own.moveSpeed, "move speed", dest);
            AddIfZero(own.accelerationCap, "acceleration", dest);
            AddIfZero(own.turnSpeed, "turn speed", dest);
            AddIfZero(own.maxGems, "gem storage", dest);
            AddIfZero(own.maxPeople, "troop storage", dest);
        }

        static void AddIfZero(float value, string label, List<string> dest)
        {
            if (value <= 0f)
                dest.Add(label);
        }

        static void CopyStats(ShipFamilyBalanceRankRow row, in ShipFamilyPowerScoreBreakdown stats)
        {
            row.firePower = stats.firePower;
            row.fireRate = stats.fireRate;
            row.healthCap = stats.healthCap;
            row.healthRegen = stats.healthRegen;
            row.energyCap = stats.energyCap;
            row.energyRegen = stats.energyRegen;
            row.moveSpeed = stats.moveSpeed;
            row.turnSpeed = stats.turnSpeed;
            row.bulletSpeed = stats.bulletSpeed;
        }

        /// <summary>
        /// One row per Titan. A Titan with no working gun cannot enter a match, so it is listed as
        /// cut instead of being hidden. The same goes for Titans the designer excluded.
        /// </summary>
        static List<ShipFamilyBalanceRankRow> BuildTitanRows()
        {
            var rows = new List<ShipFamilyBalanceRankRow>();
            MegaShipCatalog catalog = LoadMegaCatalog();
            if (catalog?.entries == null)
                return rows;

            for (int i = 0; i < catalog.entries.Count; i++)
            {
                if (!catalog.TryGetEntry(i, out MegaShipCatalogEntry entry) || entry == null)
                    continue;

                bool armed = catalog.IsArmed(entry);
                ShipFamilyPowerScoreBreakdown stats = catalog.GetPowerBreakdown(i);
                var row = new ShipFamilyBalanceRankRow
                {
                    familyId = TitanFamilyId,
                    chassisId = MegaShipCatalog.FormatChassisId(i),
                    displayName = catalog.GetDisplayName(i),
                    prefabGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(entry.prefab)),
                    treeLevel = ShipFamilyPowerBarNorm.MegaTreeLevel,
                    treeIndex = i,
                    leaveOut = entry.leaveOut,
                    status = entry.leaveOut ? ShipFamilyShipStatus.LeftOut
                        : armed ? ShipFamilyShipStatus.InGame : ShipFamilyShipStatus.MissingParts,
                    cutReason = armed ? string.Empty : "no weapon",
                    hullDps = stats.GetDisplayDps(),
                    prefab = entry.prefab,
                    megaCatalog = catalog,
                };
                CopyStats(row, in stats);
                CountTitanParts(catalog, entry, row);
                rows.Add(row);
            }

            return rows;
        }

        /// <summary>
        /// Counts a Titan's parts and adds up damage gun by gun, because each Titan gun can fire a
        /// different bullet type.
        /// </summary>
        static void CountTitanParts(
            MegaShipCatalog catalog, MegaShipCatalogEntry entry, ShipFamilyBalanceRankRow row)
        {
            var bankNames = new List<string>(4);
            for (int i = 0; entry.componentCounts != null && i < entry.componentCounts.Count; i++)
            {
                MegaShipComponentCount count = entry.componentCounts[i];
                if (count == null || count.count <= 0 || string.IsNullOrEmpty(count.displayName)
                    || !catalog.TryGetUniqueComponent(count.displayName, out MegaShipComponentEntry part)
                    || part == null)
                    continue;

                row.partCount += count.count;
                if (ShipFamilyPartTypes.IsEngineProfile(part.partType))
                    row.engineCount += count.count;
                else if (ShipFamilyPartTypes.IsThrusterProfile(part.partType))
                    row.thrusterCount += count.count;
                else if (string.Equals(part.partType, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase))
                    row.cockpitCount += count.count;
                else if (string.Equals(part.partType, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase))
                    row.wingCount += count.count;
                else if (ShipFamilyPartTypes.IsTurn(part.partType))
                    row.tailCount += count.count;

                if (!part.isWeapon && !ShipFamilyPartTypes.IsWeapon(part.partType))
                    continue;
                if (part.stats.firePower <= 0.01f)
                    continue;

                row.gunCount += count.count;
                row.weaponPartCount += count.count;
                TryReadBank(
                    catalog.ResolveWeaponBankIndex(part),
                    out string bankName, out float damageMul, out float rateMul);
                if (!string.IsNullOrEmpty(bankName) && !bankNames.Contains(bankName))
                    bankNames.Add(bankName);
                for (int copy = 0; copy < count.count; copy++)
                {
                    MegaShipPartStats gun = catalog.ResolveGunStats(part.stats, part.partType, count.GetScale(copy));
                    row.biggestShot = Mathf.Max(row.biggestShot, gun.firePower);
                    row.bankDps += damageMul * rateMul
                        * ShipFamilyPowerScoreBreakdown.ComputeSustainedDps(gun.firePower, gun.fireRate);
                }
            }

            row.bankName = string.Join(", ", bankNames);
        }

        /// <summary>
        /// Reads a bullet type's name and its damage and fire-rate multipliers. An unset (0)
        /// multiplier means 1, the same as in combat.
        /// </summary>
        static void TryReadBank(int bankIndex, out string name, out float damageMul, out float rateMul)
        {
            name = string.Empty;
            damageMul = 1f;
            rateMul = 1f;

            var bank = BulletVfxBank.LoadDefault();
            if (bank == null)
                return;

            if (bank.TryGetCategoryName(bankIndex, out string category) && !string.IsNullOrEmpty(category))
                name = category;
            if (!bank.TryGetProfile(bankIndex, out BulletBankProfile profile) || profile == null)
                return;

            BulletBankStatModifiers modifiers = profile.statModifiers;
            damageMul = modifiers.firePowerMultiplier > 0f ? modifiers.firePowerMultiplier : 1f;
            rateMul = modifiers.fireRateMultiplier > 0f ? modifiers.fireRateMultiplier : 1f;
        }

        /// <summary>Resources first, the same as play mode, then a project search.</summary>
        internal static MegaShipCatalog LoadMegaCatalog()
        {
            MegaShipCatalog loaded = MegaShipCatalog.Load();
            if (loaded != null)
                return loaded;

            string[] guids = AssetDatabase.FindAssets("t:MegaShipCatalog");
            return guids.Length == 0
                ? null
                : AssetDatabase.LoadAssetAtPath<MegaShipCatalog>(AssetDatabase.GUIDToAssetPath(guids[0]));
        }
    }
}
#endif

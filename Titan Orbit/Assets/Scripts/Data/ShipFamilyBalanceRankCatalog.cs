using System;
using System.Collections.Generic;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// The one asset to open for ship families: ships, parts, and part types all have a tab here.
    /// It also stores the editor worksheet that lists every ship in every family folder, plus every Titan, with
    /// what each one is missing and how strong it is. The custom inspector shows one family at a
    /// time so a designer can find a broken or unfair ship, open it, and fix it.
    /// <para>
    /// [TITAN-ORBIT] Combat, NetCode, and the Orbit Menu never read this asset. It lives outside
    /// Resources, so it does not ship with the game either.
    /// </para>
    /// Filled by editor builder <c>ShipFamilyBalanceRankBuilder</c> and drawn by
    /// <c>ShipFamilyBalanceRankCatalogEditor</c>.
    /// </summary>
    [CreateAssetMenu(
        fileName = "ShipFamilyBalanceRankCatalog",
        menuName = "Titan Orbit/Ship Family Balance Rank Catalog")]
    public class ShipFamilyBalanceRankCatalog : ScriptableObject
    {
        /// <summary>When Check All Ships last finished (local editor clock). Empty until then.</summary>
        [Tooltip("Set by Check All Ships. Not used in play mode.")]
        public string lastRefreshedLocal;

        /// <summary>How many family + Titan rows the worksheet holds.</summary>
        public int lastRefreshRowCount;

        /// <summary>
        /// A ship is too strong at this many times the power of a typical ship of its level.
        /// </summary>
        [Tooltip("Too strong at this many times a typical ship of the same level.")]
        [Range(1.1f, 4f)]
        public float tooStrongAt = 1.5f;

        /// <summary>
        /// A ship is too weak at this fraction of the power of a typical ship of its level.
        /// </summary>
        [Tooltip("Too weak at this fraction of a typical ship of the same level.")]
        [Range(0.1f, 0.9f)]
        public float tooWeakAt = 0.6f;

        /// <summary>One row per ship prefab in every family folder, usable or not.</summary>
        public List<ShipFamilyBalanceRankRow> regularRows = new List<ShipFamilyBalanceRankRow>();

        /// <summary>
        /// One row per Titan. Kept apart so Titans are only compared with other Titans.
        /// </summary>
        public List<ShipFamilyBalanceRankRow> megaRows = new List<ShipFamilyBalanceRankRow>();
    }

    /// <summary>Where a ship stands with the upgrade tree.</summary>
    public enum ShipFamilyShipStatus
    {
        /// <summary>In one of the 21 slots, with the parts it needs. Players can buy it.</summary>
        InGame = 0,

        /// <summary>No weapon, or neither an engine nor a thruster. The tree cuts it.</summary>
        MissingParts = 1,

        /// <summary>A single merged mesh with no separate parts, so it can have no stats.</summary>
        OnePieceModel = 2,

        /// <summary>On the tree list, but after the last slot the game can show.</summary>
        PastLastSlot = 3,

        /// <summary>Has the parts it needs, but nobody put it in the tree.</summary>
        NotInTree = 4,

        /// <summary>The designer chose to leave it out.</summary>
        LeftOut = 5,
    }

    /// <summary>
    /// One ship on the worksheet: who it is, where it stands, which parts it has, and its stats
    /// at its tree level with every ability maxed.
    /// </summary>
    [Serializable]
    public class ShipFamilyBalanceRankRow
    {
        /// <summary>Family id (<c>AstroEagle</c>) or <c>MEGA</c> for Titans.</summary>
        public string familyId;

        /// <summary>Tree chassis id (<c>SpaceExcalibur_16</c>, <c>MEGA_007</c>). Empty if never in a tree.</summary>
        public string chassisId;

        /// <summary>Orbit Menu name.</summary>
        public string displayName;

        /// <summary>[UNITY] Asset GUID of the prefab. The inspector matches rows by this.</summary>
        public string prefabGuid;

        /// <summary>
        /// Fingerprint of the prefab and family when the row was made. A different fingerprint
        /// means someone saved a change, so the inspector checks the family again.
        /// </summary>
        public string checkedHash;

        public ShipFamilyShipStatus status;

        /// <summary>
        /// Copy of the designer's choice to exclude this ship. The real one is on the family's ship
        /// list or the Titan catalog. A family ship can be excluded and still <c>InGame</c>, until
        /// its upgrade tree is rebuilt.
        /// </summary>
        public bool leaveOut;

        /// <summary>0-based tree slot, or -1 when the ship is not on the tree list.</summary>
        public int treeIndex = -1;

        /// <summary>
        /// Level the stats were worked out at: 1 to 6, or 7 for Titans. 0 when a ship has no parts.
        /// </summary>
        public int treeLevel;

        /// <summary>
        /// True when the ship has no tree slot, so <see cref="treeLevel"/> is a guess from its price.
        /// </summary>
        public bool levelIsGuess;

        /// <summary>Gem price at level 1. The tree sorts by this.</summary>
        public int gemPrice;

        // --- Parts ---
        public int partCount;

        /// <summary>Weapon parts on the model, including any that add no damage.</summary>
        public int weaponPartCount;

        /// <summary>Weapon parts that do damage.</summary>
        public int gunCount;

        public int engineCount;
        public int thrusterCount;
        public int cockpitCount;
        public int wingCount;
        public int tailCount;

        /// <summary>Why the tree cuts this ship ("no weapon"). Empty when it can be used.</summary>
        public string cutReason;

        /// <summary>Parts whose name in the ship belongs to a different part ("X is really Y").</summary>
        public List<string> misnamedParts = new List<string>();

        /// <summary>How many placed parts have that problem.</summary>
        public int misnamedPartCount;

        /// <summary>Parts on the prefab that the family's Components list does not know.</summary>
        public List<string> unlistedParts = new List<string>();

        /// <summary>
        /// Stats no part supplies ("turn speed"). The game quietly uses the family default instead.
        /// </summary>
        public List<string> defaultedStats = new List<string>();

        // --- Stats at treeLevel ---
        /// <summary>Bullet type name(s) this ship fires.</summary>
        public string bankName;

        /// <summary>Damage per second of every gun, before the bullet type's multipliers.</summary>
        public float hullDps;

        /// <summary>Damage per second with the bullet type's damage and fire-rate multipliers.</summary>
        public float bankDps;

        /// <summary>
        /// Damage of the hardest-hitting gun, which is also the energy one of its shots costs.
        /// Titan rows only.
        /// </summary>
        public float biggestShot;

        public float firePower;
        public float fireRate;
        public float healthCap;
        public float healthRegen;
        public float energyCap;
        public float energyRegen;
        public float moveSpeed;
        public float turnSpeed;
        public float bulletSpeed;

        // --- Links ---
        /// <summary>Family asset that owns this ship. Null on Titan rows.</summary>
        public ShipFamilyDefinition family;

        public GameObject prefab;

        /// <summary>Titan catalog asset. Null on family rows.</summary>
        public MegaShipCatalog megaCatalog;
    }
}

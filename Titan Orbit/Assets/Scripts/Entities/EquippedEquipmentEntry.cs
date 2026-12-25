using TitanOrbit.Data;
using UnityEngine;

namespace TitanOrbit.Entities
{
    /// <summary>
    /// Serialized equipped slot state for store components and drones. Stored on ship loadout
    /// and mirrored to visual placement. [TITAN-ORBIT] Flat floats for JSON/ghost-friendly layout.
    /// </summary>
    public struct EquippedEquipmentEntry
    {
        // --- Identity ---
        public int itemType;
        public string componentId;
        public int remainingCharges;
        /// <summary>
        /// Store purchase level at buy time (<c>min(ship, docked planet)</c>) for drones,
        /// rockets, and extra components. 0 for mines and legacy rows.
        /// </summary>
        public int itemLevel;

        /// <summary>
        /// Purchased weapon's bullet-bank index plus one, copied from the ghost
        /// <c>StampedBulletBankPlusOne</c>. 0 means an older buy with no stamp —
        /// the Orbit Menu then falls back to that family's live planet roll.
        /// </summary>
        public byte stampedBulletBankPlusOne;

        /// <summary>
        /// Planet id copied from the ghost <c>SourcePlanetId</c>. The loadout
        /// card turns this into a world name. 0 means the row was bought before
        /// that stamp existed.
        /// </summary>
        public int sourcePlanetId;

        /// <summary>
        /// Ghost <c>SourceFamilyConfigIndex</c>. The fleet roll for this part.
        /// 0 is home or a buy from before the stamp (no component bonus).
        /// </summary>
        public byte sourceFamilyConfigIndex;

        // --- Local transform (ship hull space) ---
        public float localPosX;
        public float localPosY;
        public float localPosZ;
        public float localRotX;
        public float localRotY;
        public float localRotZ;

        /// <summary>
        /// Index in the ship's equipment buffer. The orbit menu hides destroyed drones,
        /// so this is not the row number on screen. Delete uses it so the server
        /// removes the same item the player clicked.
        /// </summary>
        public int bufferIndex;

        /// <summary>
        /// Gems spent at buy time, copied from the ghost <c>PaidGems</c>.
        /// Sell-back on the × button returns half of this. 0 when free-gear
        /// skipped the debit, or when the row predates the stamp.
        /// </summary>
        public float paidGems;

        /// <summary>
        /// True when <see cref="paidGems"/> was written at purchase.
        /// False on older ghosts — the Orbit Menu then prices sell-back from
        /// the catalog at <see cref="itemLevel"/>.
        /// </summary>
        public bool paidGemsStamped;

        public StoreItemType ItemType => (StoreItemType)itemType;
        public bool IsShipComponent => ItemType == StoreItemType.ShipComponent;
        public string ComponentId => componentId ?? string.Empty;

        public Vector3 LocalPosition
        {
            get => new Vector3(localPosX, localPosY, localPosZ);
            set
            {
                // --- Flatten Vector3 into serialized floats ---
                localPosX = value.x;
                localPosY = value.y;
                localPosZ = value.z;
            }
        }

        public Vector3 LocalEulerAngles
        {
            get => new Vector3(localRotX, localRotY, localRotZ);
            set
            {
                // --- Flatten euler into serialized floats ---
                localRotX = value.x;
                localRotY = value.y;
                localRotZ = value.z;
            }
        }
    }
}

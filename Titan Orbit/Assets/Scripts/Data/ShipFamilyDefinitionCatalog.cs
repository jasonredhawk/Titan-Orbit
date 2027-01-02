using System.Collections.Generic;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Old list of every <see cref="ShipFamilyDefinition"/>. Its buttons moved to the Ship Families
    /// screen on <see cref="ShipFamilyBalanceRankCatalog"/>, which finds the families by itself.
    /// Nothing reads this asset any more, in the editor or in the game.
    /// </summary>
    [CreateAssetMenu(fileName = "ShipFamilyDefinitionCatalog", menuName = "Titan Orbit/Ship Family Definition Catalog")]
    public class ShipFamilyDefinitionCatalog : ScriptableObject
    {
        [Tooltip("Profile set used when a listed family has no Part Calc Profile Set assigned.")]
        public ShipFamilyPartCalcProfileSet partCalcProfileSet;

        [Tooltip("All ship family definition assets to batch-update.")]
        public List<ShipFamilyDefinition> families = new List<ShipFamilyDefinition>();
    }
}

using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only metronome for hold-X troop drops.
    /// Not ghosted — clients see the sphere leave through the people-transport VFX.
    /// Added at runtime by <see cref="ShipEnsureComponentsSystem"/>.
    /// </summary>
    public struct ShipTroopDropTimer : IComponentData
    {
        /// <summary>
        /// Seconds accumulated toward the next drop pulse.
        /// Primed to one full interval on the first eligible tick so the first sphere
        /// leaves immediately. Reset to 0 when X is released or the hold is empty.
        /// </summary>
        public float Accum;
    }
}

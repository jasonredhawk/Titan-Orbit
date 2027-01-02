using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client queue of asteroids the server just damaged.
    /// <para>
    /// <see cref="ClientLocalAsteroidCombatSync.ApplyAuthoritativeHealth"/> enqueues the rock
    /// after writing its new Health. <c>AsteroidHealthBarDriver</c> is the sole consumer and
    /// reads the current <see cref="AsteroidState"/>, so only the entity is carried.
    /// </para>
    /// </summary>
    public static class AsteroidDamageBridge
    {
        /// <summary>Drop oldest if a thin client or missing driver never drains.</summary>
        const int MaxPending = 64;

        static readonly List<Entity> s_pending = new List<Entity>(16);

        /// <summary>[UNITY] Domain reload / enter Play without Domain Reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            s_pending.Clear();
        }

        /// <summary>Marks one client asteroid as damaged. A rock already waiting is not added twice.</summary>
        public static void Enqueue(Entity asteroid)
        {
            if (asteroid == Entity.Null || s_pending.Contains(asteroid))
                return;

            if (s_pending.Count >= MaxPending)
                s_pending.RemoveAt(0);
            s_pending.Add(asteroid);
        }

        /// <summary>Takes one damaged asteroid. Order is not kept.</summary>
        public static bool TryDequeue(out Entity asteroid)
        {
            int last = s_pending.Count - 1;
            if (last < 0)
            {
                asteroid = Entity.Null;
                return false;
            }

            asteroid = s_pending[last];
            s_pending.RemoveAt(last);
            return true;
        }

        /// <summary>Drops everything waiting (session leave).</summary>
        public static void Clear() => s_pending.Clear();
    }
}

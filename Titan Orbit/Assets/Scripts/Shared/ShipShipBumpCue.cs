using UnityEngine;

namespace TitanOrbit.Shared
{
    /// <summary>
    /// The local ship's latest bounce off another ship, so the crash sound plays on the same
    /// tick as the bounce. The client contact solve writes it and
    /// <c>Game.ShipCollisionSfxDriver</c> reads it once per frame. Presentation only: nothing
    /// simulated reads it, and prediction rollback does not clear it.
    /// </summary>
    public static class ShipShipBumpCue
    {
        /// <summary>Increments on each new impact. Zero until the first one.</summary>
        public static int Serial { get; private set; }

        /// <summary>How fast the two hulls were closing, world units/sec.</summary>
        public static float ClosingSpeed { get; private set; }

        /// <summary>Bounces closer together than this are one crash to the ear. 6 ticks is 0.1 s.</summary>
        const int MinTicksBetween = 6;

        /// <summary>Server tick of the last bounce that was kept.</summary>
        static uint s_tick;

        /// <summary>Clears the last bounce when Play Mode starts without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            Serial = 0;
            ClosingSpeed = 0f;
            s_tick = 0;
        }

        /// <summary>Records one real bounce. A leaning contact is not one.</summary>
        /// <param name="tick">Server tick the bounce happened on.</param>
        /// <param name="closingSpeed">Closing speed along the contact normal.</param>
        /// <param name="forwardTick">
        /// False on a rollback tick. Rollback runs old bounces again, so it only counts when
        /// it finds one newer than the last.
        /// </param>
        public static void NoteImpact(uint tick, float closingSpeed, bool forwardTick)
        {
            int since = (int)(tick - s_tick);
            // A forward tick older than the last bounce belongs to a new match.
            bool newMatch = forwardTick && since < 0;
            if (Serial != 0 && !newMatch && since < MinTicksBetween)
                return;

            s_tick = tick;
            ClosingSpeed = closingSpeed;
            Serial++;
            if (Serial == 0)
                Serial = 1;
        }
    }
}

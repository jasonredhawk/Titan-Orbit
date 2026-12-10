using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// One troop sphere inside a minimap position packet. Not sent on its own —
    /// packed into <see cref="TroopHopBlipRpc"/>. Every team uses the same row.
    /// The world mesh is a separate, camera-culled spawn. This row is only a dot.
    /// </summary>
    public struct TroopHopWire
    {
        /// <summary>Server sequence. 0 is unused.</summary>
        public uint Sequence;

        /// <summary>Wrapped world X.</summary>
        public float X;

        /// <summary>Wrapped world Z.</summary>
        public float Z;

        /// <summary>Team as a byte.</summary>
        public byte Team;
    }

    /// <summary>
    /// [NETCODE] Packs and unpacks the flattened troop-hop slots. An RPC cannot carry
    /// an array, so each hop is a numbered field. Slots past <c>Count</c> are ignored.
    /// </summary>
    public static class TroopHopBlipCodec
    {
        /// <summary>Writes one hop into slot <paramref name="index"/> (0–7).</summary>
        public static void Write(ref TroopHopBlipRpc rpc, int index, in TroopHopWire row)
        {
            switch (index)
            {
                case 0: rpc.S0 = row.Sequence; rpc.X0 = row.X; rpc.Z0 = row.Z; rpc.Team0 = row.Team; break;
                case 1: rpc.S1 = row.Sequence; rpc.X1 = row.X; rpc.Z1 = row.Z; rpc.Team1 = row.Team; break;
                case 2: rpc.S2 = row.Sequence; rpc.X2 = row.X; rpc.Z2 = row.Z; rpc.Team2 = row.Team; break;
                case 3: rpc.S3 = row.Sequence; rpc.X3 = row.X; rpc.Z3 = row.Z; rpc.Team3 = row.Team; break;
                case 4: rpc.S4 = row.Sequence; rpc.X4 = row.X; rpc.Z4 = row.Z; rpc.Team4 = row.Team; break;
                case 5: rpc.S5 = row.Sequence; rpc.X5 = row.X; rpc.Z5 = row.Z; rpc.Team5 = row.Team; break;
                case 6: rpc.S6 = row.Sequence; rpc.X6 = row.X; rpc.Z6 = row.Z; rpc.Team6 = row.Team; break;
                default: rpc.S7 = row.Sequence; rpc.X7 = row.X; rpc.Z7 = row.Z; rpc.Team7 = row.Team; break;
            }
        }

        /// <summary>Reads hop slot <paramref name="index"/> (0–7).</summary>
        public static TroopHopWire Read(in TroopHopBlipRpc rpc, int index)
        {
            switch (index)
            {
                case 0: return new TroopHopWire { Sequence = rpc.S0, X = rpc.X0, Z = rpc.Z0, Team = rpc.Team0 };
                case 1: return new TroopHopWire { Sequence = rpc.S1, X = rpc.X1, Z = rpc.Z1, Team = rpc.Team1 };
                case 2: return new TroopHopWire { Sequence = rpc.S2, X = rpc.X2, Z = rpc.Z2, Team = rpc.Team2 };
                case 3: return new TroopHopWire { Sequence = rpc.S3, X = rpc.X3, Z = rpc.Z3, Team = rpc.Team3 };
                case 4: return new TroopHopWire { Sequence = rpc.S4, X = rpc.X4, Z = rpc.Z4, Team = rpc.Team4 };
                case 5: return new TroopHopWire { Sequence = rpc.S5, X = rpc.X5, Z = rpc.Z5, Team = rpc.Team5 };
                case 6: return new TroopHopWire { Sequence = rpc.S6, X = rpc.X6, Z = rpc.Z6, Team = rpc.Team6 };
                default: return new TroopHopWire { Sequence = rpc.S7, X = rpc.X7, Z = rpc.Z7, Team = rpc.Team7 };
            }
        }
    }

    /// <summary>
    /// [NETCODE] Latest troop-hop positions received by this client. The minimap draws
    /// a dot for every team. Local world meshes still supply a smoother position when
    /// the same sequence is already on screen; this cache fills the hops the camera
    /// never spawned a mesh for. The expanded map receives the whole list. The corner
    /// map receives hops near the camera, then the radar circle hides the rest.
    /// Storage is a fixed array so a packet does not allocate.
    /// </summary>
    public static class TroopHopBlipClientCache
    {
        /// <summary>Hard cap. Extra hops in a flush are dropped.</summary>
        public const int Capacity = 512;

        /// <summary>How long a flush may sit before the minimap ignores it.</summary>
        const double FreshSeconds = 1.25;

        /// <summary>Rows from the latest complete flush.</summary>
        public static readonly TroopHopWire[] Hops = new TroopHopWire[Capacity];

        /// <summary>How many <see cref="Hops"/> slots are live. Zero when the flush is stale.</summary>
        public static int Count => IsFresh ? s_Count : 0;

        static readonly TroopHopWire[] s_Build = new TroopHopWire[Capacity];
        static int s_BuildCount;
        static int s_Generation = -1;
        static int s_PacketsLeft;
        static int s_Count;
        static double s_ReadyTime = -999.0;

        /// <summary>[UNITY] Domain reload off: the static table would keep the previous match.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => Clear();

        /// <summary>True when a flush arrived recently enough to draw.</summary>
        public static bool IsFresh =>
            s_Count > 0 && Time.realtimeSinceStartupAsDouble - s_ReadyTime <= FreshSeconds;

        /// <summary>Drops the table (session leave).</summary>
        public static void Clear()
        {
            s_Count = 0;
            s_BuildCount = 0;
            s_Generation = -1;
            s_PacketsLeft = 0;
            s_ReadyTime = -999.0;
        }

        /// <summary>Live row <paramref name="index"/>. Caller checks <see cref="Count"/>.</summary>
        public static TroopHopWire At(int index) => Hops[index];

        /// <summary>
        /// Folds one packet into the in-progress flush. When the last packet of that
        /// generation arrives, it replaces <see cref="Hops"/>. A count of zero clears the dots.
        /// </summary>
        public static void PushPacket(in TroopHopBlipRpc rpc)
        {
            if (rpc.PacketIndex == 0 || rpc.Generation != s_Generation)
            {
                s_Generation = rpc.Generation;
                s_BuildCount = 0;
                s_PacketsLeft = rpc.PacketCount;
            }

            int count = rpc.Count;
            if (count > ViewInterestTuning.TroopHopsPerPacket)
                count = ViewInterestTuning.TroopHopsPerPacket;
            for (int i = 0; i < count && s_BuildCount < Capacity; i++)
                s_Build[s_BuildCount++] = TroopHopBlipCodec.Read(rpc, i);

            s_PacketsLeft--;
            if (s_PacketsLeft > 0)
                return;

            s_Count = s_BuildCount;
            for (int i = 0; i < s_Count; i++)
                Hops[i] = s_Build[i];
            s_ReadyTime = Time.realtimeSinceStartupAsDouble;
        }
    }
}

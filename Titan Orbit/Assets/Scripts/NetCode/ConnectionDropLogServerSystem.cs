using System.Collections.Generic;
using System.Globalization;
using TitanOrbit.Diagnostics;
using TitanOrbit.ECS;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.NetCode
{
    /// <summary>
    /// Dedicated server: one log line each time a player's connection ends, with the reason and
    /// how long that client had been quiet. "Timeout" after 30 quiet seconds is a phone whose
    /// link died. "ClosedByRemote" with no quiet time is a player who left, or a client that
    /// gave up first and is reconnecting. Several players on the same second is the server's
    /// own link. The matching "Player reconnected" line comes from RejoinShipManagementSystem.
    /// World: ServerSimulation. Group: SimulationSystemGroup, last, so it reads this tick's events.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
    public partial class ConnectionDropLogServerSystem : SystemBase
    {
        struct Seen
        {
            public float ConnectedAt;
            public float SilentSeconds;
        }

        /// <summary>Last numbers for each live connection. The entity is gone when its event arrives.</summary>
        readonly Dictionary<int, Seen> _seen = new Dictionary<int, Seen>();

        protected override void OnCreate()
        {
            RequireForUpdate<NetworkStreamDriver>();
        }

        protected override void OnUpdate()
        {
            // Local host and LAN play have no server file worth writing to.
            if (!TitanOrbitRelayState.TryGetServerRelay(out _))
                return;

            // --- Endings first ---
            // An id freed this tick can already belong to the next player further down.
            var events = SystemAPI.GetSingleton<NetworkStreamDriver>().ConnectionEventsForTick;
            for (int i = 0; i < events.Length; i++)
            {
                NetCodeConnectionEvent e = events[i];
                if (e.State != ConnectionState.State.Disconnected || e.Id.Value <= 0)
                    continue;

                string detail = string.Empty;
                if (_seen.TryGetValue(e.Id.Value, out Seen seen))
                {
                    detail =
                        " connectedSeconds=" + Seconds(UnityEngine.Time.realtimeSinceStartup - seen.ConnectedAt) +
                        " silentSeconds=" + Seconds(seen.SilentSeconds);
                    _seen.Remove(e.Id.Value);
                }

                DedicatedServerFileLog.Append(
                    "drop",
                    "Connection ended networkId=" + e.Id.Value +
                    " reason=" + e.DisconnectReason + detail +
                    " stillConnected=" + _seen.Count);
            }

            foreach (var (ack, netId) in SystemAPI
                         .Query<RefRO<NetworkSnapshotAck>, RefRO<NetworkId>>()
                         .WithAll<NetworkStreamConnection>())
            {
                int id = netId.ValueRO.Value;
                if (id <= 0)
                    continue;
                if (!_seen.TryGetValue(id, out Seen seen))
                    seen.ConnectedAt = UnityEngine.Time.realtimeSinceStartup;
                seen.SilentSeconds = ConnectionSilence.Seconds(ack.ValueRO);
                _seen[id] = seen;
            }
        }

        static string Seconds(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    }
}

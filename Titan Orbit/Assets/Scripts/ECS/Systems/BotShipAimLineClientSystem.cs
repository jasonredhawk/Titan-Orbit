using TitanOrbit.Core;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Copies replicated <see cref="BotShipAim"/> into <see cref="BotShipAimLines"/>
    /// once per frame, and notices when a teammate ship's target identity changes.
    /// Spawned bots and player hulls in theatrical autopilot both qualify — the
    /// server writes the aim only while a brain is flying that hull.
    /// The Comms Matrix drawer paints the aim slots. A change becomes a self-comms
    /// notice — keyword chips are built later by the presenter. No per-tick alloc.
    /// Team filtering for lines happens at draw time. Speech is local-team only.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    public partial struct BotShipAimLineClientSystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            int n = 0;
            foreach (var (aim, owner, ship) in SystemAPI.Query<
                         RefRO<BotShipAim>, RefRO<GhostOwner>, RefRO<ShipState>>())
            {
                if (n >= BotShipAimLines.Max)
                    break;

                BotShipAim aimData = aim.ValueRO;
                if (aimData.Task == 0 || aimData.End == 0)
                    continue;
                if (ship.ValueRO.IsDead || ship.ValueRO.Team == TeamId.None)
                    continue;

                int networkId = owner.ValueRO.NetworkId;
                if (networkId <= 0)
                    continue;

                BotShipAimLines.Slots[n++] = new BotShipAimLine
                {
                    NetworkId = networkId,
                    Team = ship.ValueRO.Team,
                    Task = aimData.Task,
                    End = aimData.End,
                    TargetNetworkId = aimData.TargetNetworkId,
                    PlanetId = aimData.PlanetId,
                    PointX = aimData.PointX,
                    PointZ = aimData.PointZ,
                    PointRadius = aimData.PointRadius,
                };
            }

            BotShipAimLines.Count = n;
            BotSelfCommsWatch.Observe(
                ClientTeamFlowState.ResolvePresentationTeam(TeamId.None),
                SystemAPI.Time.ElapsedTime);
        }

        public void OnStopRunning(ref SystemState state)
        {
            BotShipAimLines.Count = 0;
            BotSelfCommsMemory.Clear();
            BotSelfCommsNotices.Clear();
        }
    }

    /// <summary>
    /// Remembers each teammate bot's last spoken aim and pushes at most
    /// <see cref="BotSelfCommsMemory.SpeaksPerFrame"/> notices when the task or
    /// target changes. A new verb, or a new rock or planet, speaks on the next
    /// flush. A new attack target waits <see cref="BotSelfCommsMemory.SameVerbCooldownSeconds"/>.
    /// </summary>
    static class BotSelfCommsWatch
    {
        static int s_Stamp;

        /// <summary>
        /// [UNITY] Domain Reload off: static slots survive Play Mode. Drop them so
        /// the next match does not treat the previous aims as already spoken.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode()
        {
            s_Stamp = 0;
            BotSelfCommsMemory.Clear();
            BotSelfCommsNotices.Clear();
        }

        public static void Observe(TeamId localTeam, double now)
        {
            if (localTeam == TeamId.None)
                return;

            s_Stamp++;
            if (s_Stamp == 0)
                s_Stamp = 1;

            int count = BotShipAimLines.Count;
            if (count > BotShipAimLines.Max)
                count = BotShipAimLines.Max;

            for (int i = 0; i < count; i++)
            {
                BotShipAimLine line = BotShipAimLines.Slots[i];
                if (line.Team != localTeam || line.NetworkId <= 0 || line.Task == 0)
                    continue;
                Note(line);
            }

            Sweep();
            Flush(now);
        }

        static void Note(in BotShipAimLine line)
        {
            int slot = FindOrAdd(line.NetworkId);
            if (slot < 0)
                return;

            BotShipAim aim = ToAim(in line);
            BotSelfCommsMemory.Slots[slot].SeenStamp = s_Stamp;

            if (BotSelfCommsMemory.Slots[slot].HasSpoken != 0
                && BotShipAimLogic.SameTarget(BotSelfCommsMemory.Slots[slot].Spoken, aim))
            {
                BotSelfCommsMemory.Slots[slot].Pending = 0;
                return;
            }

            if (BotSelfCommsMemory.Slots[slot].Pending != 0
                && BotShipAimLogic.SameTarget(BotSelfCommsMemory.Slots[slot].PendingAim, aim))
                return;

            BotSelfCommsMemory.Slots[slot].PendingAim = aim;
            BotSelfCommsMemory.Slots[slot].Pending = 1;
        }

        static void Flush(double now)
        {
            int budget = BotSelfCommsMemory.SpeaksPerFrame;
            var slots = BotSelfCommsMemory.Slots;
            for (int i = 0; i < BotSelfCommsMemory.Max && budget > 0; i++)
            {
                if (slots[i].NetworkId == 0 || slots[i].Pending == 0)
                    continue;

                bool attackRetarget = slots[i].HasSpoken != 0
                    && slots[i].Spoken.Task == (byte)BotTaskKind.Attack
                    && slots[i].PendingAim.Task == (byte)BotTaskKind.Attack;
                if (attackRetarget && now < slots[i].NextSameVerbTime)
                    continue;

                var notice = new BotSelfCommsNotice
                {
                    NetworkId = slots[i].NetworkId,
                    Aim = slots[i].PendingAim,
                };
                if (!BotSelfCommsNotices.TryPush(notice))
                    break;

                slots[i].Spoken = slots[i].PendingAim;
                slots[i].HasSpoken = 1;
                slots[i].Pending = 0;
                slots[i].NextSameVerbTime = now + BotSelfCommsMemory.SameVerbCooldownSeconds;
                budget--;
            }
        }

        static void Sweep()
        {
            var slots = BotSelfCommsMemory.Slots;
            for (int i = 0; i < BotSelfCommsMemory.Max; i++)
            {
                if (slots[i].NetworkId == 0 || slots[i].SeenStamp == s_Stamp)
                    continue;
                slots[i] = default;
            }
        }

        static int FindOrAdd(int networkId)
        {
            int free = -1;
            var slots = BotSelfCommsMemory.Slots;
            for (int i = 0; i < BotSelfCommsMemory.Max; i++)
            {
                if (slots[i].NetworkId == networkId)
                    return i;
                if (free < 0 && slots[i].NetworkId == 0)
                    free = i;
            }

            if (free < 0)
                return -1;

            slots[free] = default;
            slots[free].NetworkId = networkId;
            return free;
        }

        static BotShipAim ToAim(in BotShipAimLine line)
        {
            return new BotShipAim
            {
                Task = line.Task,
                End = line.End,
                TargetNetworkId = line.TargetNetworkId,
                PlanetId = line.PlanetId,
                PointX = line.PointX,
                PointZ = line.PointZ,
                PointRadius = line.PointRadius,
            };
        }
    }
}

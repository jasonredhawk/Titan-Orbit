using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client-only contact replay for other players' ships and AI ships.
    /// <para>
    /// A server sample is always a few ticks old. When a remote hull has touched another ship
    /// since that sample, its poses after the sample are the client's guess at the bounce, so
    /// the difference is not a small error to fly out. Here the hull is put on the sample and
    /// stepped forward to the current tick with the same motor and the same contact solve as
    /// live play. Every touching hull is stepped together, so a pileup pushes on itself the way
    /// it did on the server.
    /// </para>
    /// <para>
    /// The local ship takes part with the poses it was predicted at, and is not written:
    /// NetCode's own rollback corrects it. Nothing here runs on the server.
    /// </para>
    /// <para>
    /// When NetCode rolls the local ship back, every hull that has touched another since its sample
    /// goes back too (<see cref="StepRollbackHulls"/>). They fly forward tick by tick with the
    /// local ship and one solve bounces them all, the way the server does it. Correcting the ships
    /// one after another left each bouncing off a path the others no longer had, and in a pileup
    /// that kicked ships with nothing near them.
    /// </para>
    /// <para>
    /// The samples are still a few ticks apart in age, so working a hit out again can miss it.
    /// While two ships are alone, <see cref="PredictedShipHit"/> keeps the hit, and each hull gets
    /// that exact velocity change once, either from the server or from here. With a third ship
    /// close by nothing is kept: one hit count cannot say which ship a hit came from.
    /// </para>
    /// </summary>
    public partial struct ShipDeterministicTickSystem
    {
        /// <summary>
        /// Fastest two hulls are assumed to close (world units / second) when deciding which
        /// ships could reach a replayed hull inside the replay window.
        /// </summary>
        const float ReplayMaxClosingSpeed = 80f;

        /// <summary>
        /// Ticks the server may land a hit after this client did. The two see the other ship a
        /// little apart, so a few ticks is normal. Past this the server really missed, and its
        /// version wins.
        /// </summary>
        const int HitConfirmTicks = 8;

        /// <summary>
        /// Closing speed (world units / second) a hit needs to be kept. Hulls pushing on each
        /// other make lighter taps all the time, and the contact solve already repeats those.
        /// </summary>
        const float KeepHitClosingSpeed = 1f;

        /// <summary>
        /// Clear space (world units) two ships need around them for their hit to be kept. Any
        /// closer and a third ship could be hit inside <see cref="HitConfirmTicks"/>.
        /// </summary>
        const float KeepHitClearance = 3f;

        /// <summary>Hits older than this many ticks are dropped. No sample or rollback goes back further.</summary>
        const int HitMemoryTicks = 64;

        /// <summary>True while <see cref="_replayHulls"/> is rolling back with the local ship.</summary>
        bool _rollingBack;

        /// <summary>Tick <see cref="_replayHulls"/> was last stepped to in this rollback.</summary>
        uint _rolledTick;

        /// <summary>Hits between the local ship and another ship, as this client worked them out.</summary>
        NativeList<PredictedShipHit> _predictedHits;

        /// <summary>What <see cref="_localPast"/> held for this tick before this pass replaced it.</summary>
        LocalPastBody _localBefore;

        /// <summary>Hulls being replayed this tick.</summary>
        NativeList<ReplayHull> _replayHulls;

        /// <summary>Shapes of every remote hull near the replay. Poses are filled in per tick.</summary>
        NativeList<ShipTickBody> _replayShapes;

        /// <summary>Rocks near the replay. Its own list, so a replay leaves the live rocks cached.</summary>
        RockField _replayRocks;

        /// <summary>The local ship as each recent tick's solve first saw it. Slot is <c>Tick % Length</c>.</summary>
        NativeArray<LocalPastBody> _localPast;

        struct ReplayHull
        {
            public Entity Entity;
            public ShipRemoteMotorState Motor;
            public ShipRemoteMotorHull Hull;
            public ShipInput Input;
            public uint SampleTick;
            /// <summary>Where the hull was drawn before the replay moved it.</summary>
            public float3 DrawnPosition;
            public float DrawnYaw;
            public uint TrustTick;
            public uint ShipContactTick;
            /// <summary>Rock contact as the replay rebuilds it. Starts empty: the old flags belong to the guess being replaced.</summary>
            public ShipAsteroidContactState RockContact;
        }

        struct LocalPastBody
        {
            public byte Valid;
            public uint Tick;
            public ShipTickBody Body;
            /// <summary><see cref="ShipKinematics.ShipHits"/> before this tick's solve.</summary>
            public byte ShipHits;
            public int LastShipHitBy;
        }

        /// <summary>One hit between the local ship and another ship. Client-only.</summary>
        struct PredictedShipHit
        {
            /// <summary>Tick this client bounced the two hulls on.</summary>
            public uint Tick;
            /// <summary>Local ship's hit count once it holds this hit.</summary>
            public byte LocalHits;
            public float3 LocalDeltaV;
            /// <summary>Move the bounce made inside <see cref="Tick"/>, on top of the flight step.</summary>
            public float3 LocalDeltaP;
            /// <summary>The other ship. Null when it must not be moved (landed on a moon).</summary>
            public Entity Remote;
            /// <summary>Other ship's hit count once it holds this hit.</summary>
            public byte RemoteHits;
            public float3 RemoteDeltaV;
            public float3 RemoteDeltaP;
        }

        void CreateReplayScratch()
        {
            _predictedHits = new NativeList<PredictedShipHit>(16, Allocator.Persistent);
            _replayHulls = new NativeList<ReplayHull>(16, Allocator.Persistent);
            _replayShapes = new NativeList<ShipTickBody>(32, Allocator.Persistent);
            _replayRocks = RockField.Create(32);
            _localPast = new NativeArray<LocalPastBody>(
                ShipRemoteMotorHistoryElement.Capacity, Allocator.Persistent);
        }

        void DisposeReplayScratch()
        {
            if (_predictedHits.IsCreated)
                _predictedHits.Dispose();
            if (_replayHulls.IsCreated)
                _replayHulls.Dispose();
            if (_replayShapes.IsCreated)
                _replayShapes.Dispose();
            _replayRocks.Dispose();
            if (_localPast.IsCreated)
                _localPast.Dispose();
        }

        /// <summary>
        /// Keeps the local ship's pose from before this tick's bounce. Rollback ticks call this
        /// too, so a corrected local path replaces the old guess before the replay reads it.
        /// </summary>
        void RememberLocalBody(uint tick, in ShipTickBody body, in ShipKinematics kinematics)
        {
            int slot = (int)(tick % (uint)_localPast.Length);
            _localBefore = _localPast[slot];
            _localPast[slot] = new LocalPastBody
            {
                Valid = 1,
                Tick = tick,
                Body = body,
                ShipHits = kinematics.ShipHits,
                LastShipHitBy = kinematics.LastShipHitBy,
            };
        }

        /// <summary>True when hit count <paramref name="a"/> is past <paramref name="b"/>. Both wrap at 255.</summary>
        internal static bool IsNewerHit(byte a, byte b) => (sbyte)(byte)(a - b) > 0;

        /// <summary>Ticks from <paramref name="from"/> to <paramref name="to"/>. Negative when it is earlier.</summary>
        static int TicksFrom(uint from, uint to) => new NetworkTick(to).TicksSince(new NetworkTick(from));

        /// <summary>
        /// The hit <paramref name="ship"/> still owes at <paramref name="tick"/>: this client has
        /// landed it, the server state being flown from does not hold it, and that state is not
        /// yet so late that the server must have missed.
        /// </summary>
        /// <param name="ship">A remote hull, or Null for the local ship.</param>
        /// <param name="hits">Hits the hull's pose already holds.</param>
        /// <param name="serverTick">Tick of the server state this pose was flown from.</param>
        static bool TryNextOwedHit(
            NativeList<PredictedShipHit> kept, Entity ship, byte hits, uint tick, uint serverTick,
            out PredictedShipHit owed)
        {
            owed = default;
            bool local = ship == Entity.Null;
            bool found = false;
            for (int i = 0; i < kept.Length; i++)
            {
                PredictedShipHit hit = kept[i];
                if (!local && hit.Remote != ship)
                    continue;
                byte after = local ? hit.LocalHits : hit.RemoteHits;
                if (!IsNewerHit(after, hits)
                    || TicksFrom(hit.Tick, tick) < 0
                    || TicksFrom(hit.Tick, serverTick) > HitConfirmTicks)
                    continue;
                // Oldest first, so two quick hits land in the order they happened.
                if (found && !IsNewerHit(local ? owed.LocalHits : owed.RemoteHits, after))
                    continue;
                owed = hit;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Gives a remote motor every hit it owes at <paramref name="tick"/>. The velocity change is
        /// the one the solve worked out when the hulls met. Nothing is added to it.
        /// </summary>
        /// <returns>True when the motor changed and its history slot needs a rewrite.</returns>
        static bool LandOwedRemoteHits(
            NativeList<PredictedShipHit> kept, Entity ship, ref ShipRemoteMotorState motor,
            uint tick, uint serverTick, float mapW, float mapH)
        {
            bool landed = false;
            while (TryNextOwedHit(kept, ship, motor.ShipHits, tick, serverTick, out PredictedShipHit hit))
            {
                if (hit.Tick == tick)
                    motor.Position = ToroidalMapEcs.Wrap(motor.Position + hit.RemoteDeltaP, mapW, mapH);
                motor.Velocity += hit.RemoteDeltaV;
                motor.HitPush = float3.zero;
                motor.ShipHits = hit.RemoteHits;
                motor.Orbit.KnockedLoose = true;
                // Same as a solved hit: the errors on file point at the path from before it.
                motor.PendingPosError = float3.zero;
                motor.PendingYawError = 0f;
                motor.PendingVelError = float3.zero;
                motor.CorrectionTrustTick = motor.IntegratedTick;
                motor.ShipContactTick = motor.IntegratedTick;
                landed = true;
            }

            if (landed)
                ShipRemoteMotorSystem.PublishDisplay(ref motor, mapW, mapH);
            return landed;
        }

        /// <summary>Network id of the ship that hit body <paramref name="index"/> hardest this tick.</summary>
        int HardestHitPartner(int index)
        {
            float hardest = 0f;
            int partner = 0;
            for (int c = 0; c < _shipContacts.Length; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                if (contact.IndexA != index && contact.IndexB != index)
                    continue;
                if (contact.HitSpeed <= hardest)
                    continue;
                hardest = contact.HitSpeed;
                partner = _bodies[contact.IndexA == index ? contact.IndexB : contact.IndexA].NetworkId;
            }

            return partner;
        }

        /// <summary>
        /// Client, after every solve that has the local ship in it. Files this tick's hits, then
        /// lands any hit a hull still owes, so a bounce on screen is never taken back while the
        /// server is a few ticks from agreeing.
        /// </summary>
        void KeepPredictedHits(
            ref SystemState state, Entity localShip, uint tick, bool forwardTick, float mapW, float mapH)
        {
            if (!SystemAPI.HasComponent<PredictedGhost>(localShip) || !SystemAPI.HasComponent<ShipKinematics>(localShip))
                return;

            var predicted = SystemAPI.GetComponent<PredictedGhost>(localShip);
            if (!predicted.AppliedTick.IsValid)
                return;
            uint serverTick = predicted.AppliedTick.TickIndexForValidTick;

            var motors = SystemAPI.GetComponentLookup<ShipRemoteMotorState>(false);
            var transforms = SystemAPI.GetComponentLookup<LocalTransform>(false);
            var kinematics = SystemAPI.GetComponentLookup<ShipKinematics>(false);
            var orbits = SystemAPI.GetComponentLookup<ShipOrbitState>(false);
            var histories = SystemAPI.GetBufferLookup<ShipRemoteMotorHistoryElement>(false);

            int local = -1;
            for (int i = 0; i < _bodies.Length && local < 0; i++)
            {
                if (_bodies[i].Entity == localShip)
                    local = i;
            }

            if (local < 0)
                return;

            for (int i = _predictedHits.Length - 1; i >= 0; i--)
            {
                if (math.abs(TicksFrom(_predictedHits[i].Tick, tick)) > HitMemoryTicks
                    || IsCrowded(local, BodyIndexOf(_predictedHits[i].Remote), mapW, mapH))
                    _predictedHits.RemoveAt(i);
            }

            // First tick flown from a new server state: it may hold a hit this client has not reached.
            if (predicted.PredictionStartTick == predicted.AppliedTick && TicksFrom(serverTick, tick) == 1)
                FileServerHit(local, serverTick, tick, motors, mapW, mapH);

            ShipKinematics kin = kinematics[localShip];
            if (_shipHit[local] != 0
                && (forwardTick || !HasLiveHit(kin.ShipHits, serverTick)))
                FileSolvedHits(local, kin.ShipHits, tick, motors, transforms, mapW, mapH);

            // --- Local ship ---
            bool landed = false;
            LocalTransform pose = transforms[localShip];
            while (TryNextOwedHit(_predictedHits, Entity.Null, kin.ShipHits, tick, serverTick, out PredictedShipHit owed))
            {
                if (owed.Tick == tick)
                    pose.Position = ToroidalMapEcs.Wrap(pose.Position + owed.LocalDeltaP, mapW, mapH);
                kin.Velocity += owed.LocalDeltaV;
                kin.HitPush = float3.zero;
                kin.ShipHits = owed.LocalHits;
                landed = true;
            }

            if (landed)
            {
                transforms[localShip] = pose;
                kinematics[localShip] = kin;
                if (orbits.HasComponent(localShip))
                {
                    ShipOrbitState orbit = orbits[localShip];
                    orbit.KnockedLoose = true;
                    orbits[localShip] = orbit;
                }

                // Later systems this tick hold the hull to what the solve published.
                for (int i = 0; i < _holds.Length; i++)
                {
                    if (_holds[i].Ship == localShip)
                        _holds[i] = new ShipTickHoldElement { Ship = localShip, Linear = kin.Velocity };
                }

                for (int i = 0; i < _asteroidPoses.Length; i++)
                {
                    ShipTickAsteroidPoseElement rockPose = _asteroidPoses[i];
                    if (rockPose.Ship != localShip)
                        continue;
                    rockPose.Position = pose.Position;
                    _asteroidPoses[i] = rockPose;
                }
            }

#if UNITY_EDITOR
            // This tick started from a server state. Does that state hold the watched hit yet?
            if (_hitTrace.Tick != 0 && _hitTrace.ServerTick == 0
                && predicted.PredictionStartTick == predicted.AppliedTick && TicksFrom(serverTick, tick) == 1
                && !IsNewerHit(_hitTrace.LocalHits, _localPast[(int)(tick % (uint)_localPast.Length)].ShipHits))
                _hitTrace.ServerTick = serverTick;
#endif

            // --- Other ships ---
            // Rollback writes only the hulls rolling back with the local ship.
            if (!forwardTick)
            {
                LandOwedRollbackHits(ref state, tick, histories, mapW, mapH);
                return;
            }

            for (int i = 0; i < _predictedHits.Length; i++)
            {
                Entity remote = _predictedHits[i].Remote;
                if (remote == Entity.Null || !motors.HasComponent(remote))
                    continue;
                ShipRemoteMotorState motor = motors[remote];
                if (motor.Valid == 0 || motor.Holding != 0
                    || !LandOwedRemoteHits(
                        _predictedHits, remote, ref motor, tick, motor.SampleTick, mapW, mapH))
                    continue;
                motors[remote] = motor;
                LocalTransform transform = transforms[remote];
                ShipRemoteMotorSystem.ApplyPose(ref transform, ref motor, ref kinematics, remote);
                transforms[remote] = transform;
                if (histories.HasBuffer(remote))
                    PatchRemoteHistory(histories[remote], motor);
            }

#if UNITY_EDITOR
            TraceHit(local, tick, kin, motors, mapW, mapH);
#endif
        }

#if UNITY_EDITOR
        // --- Hit trace (Editor only, temporary) ---

        /// <summary>Ticks a hit is watched before its line is logged. A quarter of a second.</summary>
        const int TraceTicks = 15;

        /// <summary>The hit being watched. <c>Tick</c> 0 means none.</summary>
        HitTrace _hitTrace;

        /// <summary>What really reached the screen after one hit, for tuning the feel in Play Mode.</summary>
        struct HitTrace
        {
            public uint Tick;
            public byte LocalHits;
            public Entity Remote;
            public float LocalMass, RemoteMass;
            public float3 LocalBefore, LocalDeltaV, RemoteBefore, RemoteDeltaV;
            /// <summary>Newest server tick when it first held this hit. 0 until then.</summary>
            public uint ServerTick;
            /// <summary>Smallest share of the bounce either hull showed while watched. 1 is all of it.</summary>
            public float LocalKept, RemoteKept;
            /// <summary>Farthest the other hull was drawn from its simulated place.</summary>
            public float DrawnOff;
        }

        /// <summary>
        /// Logs one line per hit: how much of the bounce stayed on each ship, and when the server
        /// agreed. Console filter: <c>[ShipHit]</c>. A kept share well under 100% is a bounce being
        /// taken back. Thrust and brakes move it a little on their own.
        /// </summary>
        void TraceHit(
            int local, uint tick, in ShipKinematics kin, ComponentLookup<ShipRemoteMotorState> motors,
            float mapW, float mapH)
        {
            if (_hitTrace.Tick != 0 && math.abs(TicksFrom(_hitTrace.Tick, tick)) > HitMemoryTicks)
                _hitTrace = default;

            if (_hitTrace.Tick == 0)
            {
                for (int i = 0; i < _predictedHits.Length; i++)
                {
                    PredictedShipHit hit = _predictedHits[i];
                    if (hit.Tick != tick || hit.Remote == Entity.Null)
                        continue;
                    _hitTrace = new HitTrace
                    {
                        Tick = tick,
                        LocalHits = hit.LocalHits,
                        Remote = hit.Remote,
                        LocalMass = _bodies[local].Mass,
                        LocalBefore = _bodies[local].Velocity,
                        LocalDeltaV = hit.LocalDeltaV,
                        RemoteBefore = motors[hit.Remote].Velocity - hit.RemoteDeltaV,
                        RemoteDeltaV = hit.RemoteDeltaV,
                        LocalKept = 1f,
                        RemoteKept = 1f,
                    };
                    for (int b = 0; b < _bodies.Length; b++)
                    {
                        if (_bodies[b].Entity == hit.Remote)
                            _hitTrace.RemoteMass = _bodies[b].Mass;
                    }

                    return;
                }

                return;
            }

            if (!motors.HasComponent(_hitTrace.Remote))
            {
                _hitTrace = default;
                return;
            }

            ShipRemoteMotorState motor = motors[_hitTrace.Remote];
            _hitTrace.LocalKept = math.min(
                _hitTrace.LocalKept, KeptShare(kin.Velocity, _hitTrace.LocalBefore, _hitTrace.LocalDeltaV));
            _hitTrace.RemoteKept = math.min(
                _hitTrace.RemoteKept, KeptShare(motor.Velocity, _hitTrace.RemoteBefore, _hitTrace.RemoteDeltaV));
            _hitTrace.DrawnOff = math.max(
                _hitTrace.DrawnOff,
                math.length(Planar(ToroidalMapEcs.ShortestOffsetXZ(motor.Position, motor.DisplayPosition, mapW, mapH))));
            if (TicksFrom(_hitTrace.Tick, tick) < TraceTicks)
                return;

            string server = _hitTrace.ServerTick == 0
                ? "never"
                : $"by tick {TicksFrom(_hitTrace.Tick, _hitTrace.ServerTick):+0;-0;0}";
            UnityEngine.Debug.Log(
                $"[ShipHit] mass {_hitTrace.LocalMass:F0} v {_hitTrace.RemoteMass:F0} | "
                + $"you {math.length(_hitTrace.LocalBefore):F1} -> {math.length(_hitTrace.LocalBefore + _hitTrace.LocalDeltaV):F1}, "
                + $"other {math.length(_hitTrace.RemoteBefore):F1} -> {math.length(_hitTrace.RemoteBefore + _hitTrace.RemoteDeltaV):F1} | "
                + $"bounce kept: you {_hitTrace.LocalKept * 100f:F0}%, other {_hitTrace.RemoteKept * 100f:F0}% | "
                + $"server agreed {server} | drawn off by {_hitTrace.DrawnOff:F2}");
            _hitTrace = default;
        }

        static float KeptShare(float3 velocity, float3 before, float3 deltaV) =>
            math.dot(Planar(velocity - before), deltaV) / math.max(1e-4f, math.lengthsq(deltaV));
#endif

        /// <summary>True when a hit with this count is on file and the server could still confirm it.</summary>
        bool HasLiveHit(byte localHits, uint serverTick)
        {
            for (int i = 0; i < _predictedHits.Length; i++)
            {
                if (_predictedHits[i].LocalHits == localHits
                    && TicksFrom(_predictedHits[i].Tick, serverTick) <= HitConfirmTicks)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Files each hit the solve just gave the local ship. A rollback can find one the live tick
        /// never saw. A hull that was only read then is still owed its half on the next live tick.
        /// </summary>
        void FileSolvedHits(
            int local, byte localHits, uint tick,
            ComponentLookup<ShipRemoteMotorState> motors, ComponentLookup<LocalTransform> transforms,
            float mapW, float mapH)
        {
            for (int i = _predictedHits.Length - 1; i >= 0; i--)
            {
                if (_predictedHits[i].LocalHits == localHits)
                    _predictedHits.RemoveAt(i);
            }

            ShipTickBody self = _bodies[local];
            for (int c = 0; c < _shipContacts.Length; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                if (contact.IndexA != local && contact.IndexB != local)
                    continue;
                if (contact.HitSpeed < KeepHitClosingSpeed)
                    continue;

                int other = contact.IndexA == local ? contact.IndexB : contact.IndexA;
                ShipTickBody body = _bodies[other];
                if (!motors.HasComponent(body.Entity) || IsCrowded(local, other, mapW, mapH))
                    continue;
                ShipRemoteMotorState motor = motors[body.Entity];
                bool docked = motor.MoonDock.IsFullyLanded || motor.MoonDock.IsTakingOff;
                bool written = body.Write != 0;
                _predictedHits.Add(new PredictedShipHit
                {
                    Tick = tick,
                    LocalHits = localHits,
                    LocalDeltaV = Planar(_solveV[local] - self.Velocity),
                    LocalDeltaP = Planar(ToroidalMapEcs.ShortestOffsetXZ(
                        self.Position, transforms[self.Entity].Position, mapW, mapH)),
                    Remote = docked ? Entity.Null : body.Entity,
                    RemoteHits = written ? motor.ShipHits : (byte)(motor.ShipHits + 1),
                    RemoteDeltaV = Planar(_solveV[other] - body.Velocity),
                    RemoteDeltaP = written
                        ? Planar(ToroidalMapEcs.ShortestOffsetXZ(body.Position, motor.Position, mapW, mapH))
                        : float3.zero,
                });
            }
        }

        /// <summary>
        /// The server hit the local ship before the hulls met on this client. NetCode has already
        /// put the bounce on the local ship, but the other ship's sample is a few ticks behind.
        /// Files the other half, equal and opposite momentum, so both ships react together.
        /// </summary>
        void FileServerHit(
            int local, uint serverTick, uint tick, ComponentLookup<ShipRemoteMotorState> motors,
            float mapW, float mapH)
        {
            LocalPastBody now = _localPast[(int)(tick % (uint)_localPast.Length)];
            LocalPastBody before = _localBefore;
            if (before.Valid == 0 || before.Tick != tick || now.Tick != tick
                || !IsNewerHit(now.ShipHits, before.ShipHits)
                || HasLiveHit(now.ShipHits, serverTick))
                return;

            float3 deltaV = Planar(now.Body.Velocity - before.Body.Velocity);
            if (math.lengthsq(deltaV) < KeepHitClosingSpeed * KeepHitClosingSpeed)
                return;

            for (int i = 0; i < _bodies.Length; i++)
            {
                ShipTickBody body = _bodies[i];
                if (i == local || body.NetworkId != now.LastShipHitBy || !motors.HasComponent(body.Entity))
                    continue;
                ShipRemoteMotorState motor = motors[body.Entity];
                // Landed hulls do not move, and a newer sample already holds this hit.
                if (motor.Valid == 0 || motor.MoonDock.IsFullyLanded || motor.MoonDock.IsTakingOff
                    || !ShipRemoteMotorSystem.IsBefore(motor.SampleTick, serverTick)
                    || IsCrowded(local, i, mapW, mapH))
                    return;
                _predictedHits.Add(new PredictedShipHit
                {
                    Tick = serverTick,
                    LocalHits = now.ShipHits,
                    Remote = body.Entity,
                    RemoteHits = (byte)(motor.ShipHits + 1),
                    RemoteDeltaV = -deltaV * (now.Body.Mass / math.max(0.01f, body.Mass)),
                });
                return;
            }
        }

        static float3 Planar(float3 value) => new float3(value.x, 0f, value.z);

        /// <summary>Slot of <paramref name="ship"/> in this tick's bodies, or -1.</summary>
        int BodyIndexOf(Entity ship)
        {
            for (int i = 0; i < _bodies.Length; i++)
            {
                if (_bodies[i].Entity == ship)
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// True when a third ship is within <see cref="KeepHitClearance"/> of either hull. A slot
        /// of -1 is a hull that is not in this tick, and is not checked.
        /// </summary>
        bool IsCrowded(int a, int b, float mapW, float mapH)
        {
            for (int i = 0; i < _bodies.Length; i++)
            {
                if (i != a && i != b && (IsWithinClearance(i, a, mapW, mapH) || IsWithinClearance(i, b, mapW, mapH)))
                    return true;
            }

            return false;
        }

        bool IsWithinClearance(int i, int hull, float mapW, float mapH)
        {
            if (hull < 0)
                return false;
            float reach = _bodies[i].Radius + _bodies[hull].Radius + KeepHitClearance;
            float3 offset = Planar(ToroidalMapEcs.ShortestOffsetXZ(
                _bodies[i].Position, _bodies[hull].Position, mapW, mapH));
            return math.lengthsq(offset) < reach * reach;
        }

        // --- Rollback ---

        /// <summary>
        /// Client, on each rollback tick before the gather. On the first one, puts every hull that
        /// has touched another since its sample back on that sample and flies it up to
        /// <paramref name="tick"/>. On the rest, one motor step. The solve that follows bounces
        /// them and the local ship together.
        /// </summary>
        void StepRollbackHulls(
            ref SystemState state, uint tick, float dt, float mapW, float mapH,
            ShipCargoMobilitySettings mobility)
        {
            if (StartsRollback(ref state, tick))
            {
                CollectReplayHulls(ref state, tick, rollback: true);
                _rollingBack = _replayHulls.Length > 0;
                if (_rollingBack)
                    ReplayFromSamples(ref state, tick, dt, mapW, mapH, mobility, solveFollowsLanding: false);
            }
            else if (_rollingBack)
            {
                int ahead = TicksFrom(_rolledTick, tick);
                if (ahead > 0 && ahead < ShipRemoteMotorHistoryElement.Capacity)
                    RunReplay(ref state, tick, ahead, dt, mapW, mapH, solveFollowsLanding: false);
                else
                    _rollingBack = false;
            }

            _rolledTick = tick;
        }

        /// <summary>True on the first tick flown from a new server state of the local ship.</summary>
        bool StartsRollback(ref SystemState state, uint tick)
        {
            foreach (var predicted in SystemAPI
                         .Query<RefRO<PredictedGhost>>()
                         .WithAll<ShipTag, ShipKinematics, PhysicsVelocity>()
                         .WithAll<Simulate>()
                         .WithNone<Prefab>())
            {
                NetworkTick applied = predicted.ValueRO.AppliedTick;
                if (applied.IsValid
                    && predicted.ValueRO.PredictionStartTick == applied
                    && TicksFrom(applied.TickIndexForValidTick, tick) == 1)
                    return true;
            }

            return false;
        }

        /// <summary>1-based slot in <see cref="_replayHulls"/> of a hull rolling back. 0 when it is not.</summary>
        int RollbackSlot(Entity ship)
        {
            if (!_rollingBack)
                return 0;
            for (int h = 0; h < _replayHulls.Length; h++)
            {
                if (_replayHulls[h].Entity == ship)
                    return h + 1;
            }

            return 0;
        }

        /// <summary>
        /// Lands the hits a rolled-back hull still owes after this tick's solve had its chance to
        /// find them.
        /// </summary>
        void LandOwedRollbackHits(
            ref SystemState state, uint tick, BufferLookup<ShipRemoteMotorHistoryElement> histories,
            float mapW, float mapH)
        {
            if (!_rollingBack || _predictedHits.Length == 0)
                return;

            bool landed = false;
            for (int h = 0; h < _replayHulls.Length; h++)
            {
                ReplayHull hull = _replayHulls[h];
                if (!LandOwedRemoteHits(
                        _predictedHits, hull.Entity, ref hull.Motor, tick, hull.SampleTick, mapW, mapH))
                    continue;
                PatchRemoteHistory(histories[hull.Entity], in hull.Motor);
                _replayHulls[h] = hull;
                landed = true;
            }

            if (landed)
                WriteReplayHulls(ref state, mapW, mapH);
        }

        /// <summary>
        /// Contacts between other ships, or with their rocks, were already reported on the live
        /// tick. A rollback keeps only the local ship's.
        /// </summary>
        void DropOldRemoteContacts(Entity localShip)
        {
            for (int i = _overlaps.Length - 1; i >= 0; i--)
            {
                if (_overlaps[i].Ship != localShip && _overlaps[i].Other != localShip)
                    _overlaps.RemoveAt(i);
            }

            for (int i = _asteroidContacts.Length - 1; i >= 0; i--)
            {
                if (_asteroidContacts[i].Ship != localShip)
                    _asteroidContacts.RemoveAt(i);
            }
        }

        // --- Replay ---

        /// <summary>
        /// Replays every hull <see cref="ShipRemoteMotorSystem"/> flagged this tick from its
        /// server sample to <paramref name="tick"/>. The last step is motor only: the live
        /// solve that follows does that tick's bounce. Map size is the caller's resolved torus.
        /// Most hulls were already rolled back with the local ship. This is for a sample that
        /// came in on a frame without a rollback.
        /// </summary>
        void ReplayTouchedRemotes(
            ref SystemState state,
            uint tick,
            float dt,
            float mapW,
            float mapH,
            ShipCargoMobilitySettings mobility)
        {
            CollectReplayHulls(ref state, tick, rollback: false);
            if (_replayHulls.Length == 0)
                return;

            ReplayFromSamples(ref state, tick, dt, mapW, mapH, mobility, solveFollowsLanding: true);
            WriteReplayHulls(ref state, mapW, mapH);
        }

        /// <summary>Flies the collected hulls from their samples to <paramref name="tick"/>.</summary>
        void ReplayFromSamples(
            ref SystemState state, uint tick, float dt, float mapW, float mapH,
            ShipCargoMobilitySettings mobility, bool solveFollowsLanding)
        {
            var now = new NetworkTick(tick);
            int longest = 0;
            for (int h = 0; h < _replayHulls.Length; h++)
                longest = math.max(longest, now.TicksSince(new NetworkTick(_replayHulls[h].SampleTick)));

            CollectReplayShapes(ref state, longest, dt, mapW, mapH, mobility);
            CollectReplayRocks(ref state, longest, dt, mapW, mapH);
            RunReplay(ref state, tick, longest, dt, mapW, mapH, solveFollowsLanding);
        }

        /// <summary>Steps the collected hulls through the last <paramref name="ticks"/> ticks.</summary>
        /// <param name="solveFollowsLanding">
        /// True lands owed hits before the caller's solve of the last tick. False leaves them for
        /// after it, because in a rollback that solve is the one that should find them.
        /// </param>
        void RunReplay(
            ref SystemState state, uint tick, int ticks, float dt, float mapW, float mapH,
            bool solveFollowsLanding)
        {
            if (!SystemAPI.TryGetSingleton(out NetworkTime networkTime) || !networkTime.ServerTick.IsValid)
                return;

            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double elapsed = PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false);
            CollectWallPlanets(ref state);

            var rockSettings = AsteroidSettingsCache.ResolveOrDefault();
            rockSettings.ClampValues();

            var step = ShipRemoteMotorStepContext.Create(ref state, dt, mapW, mapH, elapsed);
            try
            {
                new ReplayContactsJob
                {
                    Solver = MakeSolver(in _replayRocks),
                    Hulls = _replayHulls,
                    Shapes = _replayShapes,
                    LocalPast = _localPast,
                    Kept = _predictedHits,
                    Histories = SystemAPI.GetBufferLookup<ShipRemoteMotorHistoryElement>(false),
                    Step = step,
                    Now = new NetworkTick(tick),
                    Longest = ticks,
                    LandOnLastTick = solveFollowsLanding,
                    Elapsed = elapsed,
                    Tuning = ContactTuning.From(rockSettings),
                }.Run();
            }
            finally
            {
                step.Dispose();
            }
        }

        /// <summary>
        /// Puts one solved body back on its replayed hull and in its history. The replay job and a
        /// rollback tick's solve both land here.
        /// </summary>
        static void StoreReplayBody(
            ContactSolver solver, NativeList<ReplayHull> hulls,
            BufferLookup<ShipRemoteMotorHistoryElement> histories,
            int index, float dt, float mapW, float mapH)
        {
            ShipTickBody body = solver.Bodies[index];
            int h = body.Replay - 1;
            if (h < 0)
                return;
            ReplayHull hull = hulls[h];
            if (solver.ReadSolvedPose(index, dt, mapW, mapH, out float3 pos, out float3 vel, out float yaw))
            {
                solver.ApplyRemoteHit(ref hull.Motor, index, pos, vel, yaw, mapW, mapH);
                PatchRemoteHistory(histories[hull.Entity], in hull.Motor);
            }

            if (body.HasRockContact != 0)
            {
                hull.RockContact.PunchThrough = body.PunchThrough;
                hull.RockContact = solver.RemoteRockContact(index, hull.RockContact);
            }

            hulls[h] = hull;
        }

        /// <summary>
        /// Steps the replayed hulls from their samples to now, contacts included. One thread:
        /// each tick starts from the poses the tick before it left.
        /// </summary>
        [BurstCompile]
        struct ReplayContactsJob : IJob
        {
            public ContactSolver Solver;
            public NativeList<ReplayHull> Hulls;
            [ReadOnly] public NativeList<ShipTickBody> Shapes;
            [ReadOnly] public NativeArray<LocalPastBody> LocalPast;
            /// <summary>Hits with the local ship that a replayed hull may still owe.</summary>
            [ReadOnly] public NativeList<PredictedShipHit> Kept;
            public BufferLookup<ShipRemoteMotorHistoryElement> Histories;
            public ShipRemoteMotorStepContext Step;
            public NetworkTick Now;
            /// <summary>Ticks to step, ending on <see cref="Now"/>.</summary>
            public int Longest;
            /// <summary>Lands owed hits on <see cref="Now"/> too. A rollback does that after its own solve.</summary>
            public bool LandOnLastTick;
            /// <summary>Moon orbit time at <see cref="Now"/>.</summary>
            public double Elapsed;
            public ContactTuning Tuning;

            public void Execute()
            {
                float dt = Step.Dt;
                float mapW = Step.MapW;
                float mapH = Step.MapH;
                for (int h = 0; h < Hulls.Length; h++)
                {
                    ReplayHull hull = Hulls[h];
                    ShipRemoteMotorSystem.RecordHistory(Histories[hull.Entity], in hull.Motor, writeApplied: true);
                }

                for (int back = Longest - 1; back >= 0; back--)
                {
                    NetworkTick replayTick = Now;
                    replayTick.Subtract((uint)back);
                    uint q = replayTick.TickIndexForValidTick;
                    double at = Elapsed - back * (double)dt;

                    for (int h = 0; h < Hulls.Length; h++)
                    {
                        ReplayHull hull = Hulls[h];
                        if (replayTick.TicksSince(new NetworkTick(hull.SampleTick)) <= 0)
                            continue;
                        ShipAsteroidContactState rock = hull.RockContact;
                        if (rock.PunchThrough != 0)
                            rock.InContact = 0;
                        ShipRemoteMotorSystem.AddRecordedPush(ref hull.Motor, Histories[hull.Entity], q);
                        ShipRemoteMotorSystem.Advance(ref hull.Motor, in hull.Input, in hull.Hull, in Step, at, in rock);
                        hull.Motor.IntegratedTick = q;
                        ShipRemoteMotorSystem.RecordHistory(Histories[hull.Entity], in hull.Motor, writeApplied: true);
                        Hulls[h] = hull;
                    }

                    if (back == 0)
                    {
                        if (LandOnLastTick)
                            LandOwedHits(replayTick, mapW, mapH);
                        break;
                    }

                    Solver.SimTick = q;
                    GatherBodies(replayTick, dt, mapW, mapH);
                    Solver.ResetSolveScratch(dt);
                    Solver.SolveNearbyPairs(mapW, mapH, dt, in Tuning);
                    Solver.SolveNearbyAsteroids(mapW, mapH, dt, in Tuning);
                    Solver.SolveRemoteWorldWalls(mapW, mapH, in Tuning, at);

                    for (int i = 0; i < Solver.Bodies.Length; i++)
                        StoreReplayBody(Solver, Hulls, Histories, i, dt, mapW, mapH);

                    LandOwedHits(replayTick, mapW, mapH);

                    // Hits from an earlier tick were already reported when they happened.
                    Solver.Overlaps.Clear();
                    Solver.AsteroidContacts.Clear();
                }
            }

            /// <summary>
            /// Lands the hits this tick's solve did not find. The hull starts from the server's
            /// place, so the local ship may only have brushed past it in this version.
            /// </summary>
            void LandOwedHits(NetworkTick tick, float mapW, float mapH)
            {
                for (int h = 0; h < Hulls.Length; h++)
                {
                    ReplayHull hull = Hulls[h];
                    if (tick.TicksSince(new NetworkTick(hull.SampleTick)) <= 0
                        || !LandOwedRemoteHits(
                            Kept, hull.Entity, ref hull.Motor, tick.TickIndexForValidTick,
                            hull.SampleTick, mapW, mapH))
                        continue;
                    PatchRemoteHistory(Histories[hull.Entity], in hull.Motor);
                    Hulls[h] = hull;
                }
            }

            /// <summary>
            /// Bodies for one replayed tick. Replayed hulls use the pose just stepped. Other remotes
            /// and the local ship use the pose they had, and are not written.
            /// </summary>
            void GatherBodies(NetworkTick tick, float dt, float mapW, float mapH)
            {
                uint q = tick.TickIndexForValidTick;
                Solver.Bodies.Clear();
                for (int i = 0; i < Shapes.Length; i++)
                {
                    ShipTickBody body = Shapes[i];
                    int h = body.Replay - 1;
                    if (h >= 0 && tick.TicksSince(new NetworkTick(Hulls[h].SampleTick)) > 0)
                    {
                        ReplayHull hull = Hulls[h];
                        body.Position = hull.Motor.Position;
                        body.Velocity = hull.Motor.Velocity;
                        body.Rotation = hull.Motor.Rotation;
                        body.TurnStep = hull.Motor.TurnStep;
                        body.InRockContact = hull.RockContact.InContact;
                        body.PunchThrough = hull.RockContact.PunchThrough;
                    }
                    else
                    {
                        if (!TryReplayRemotePose(
                                Histories, body.Entity, q, dt, mapW, mapH,
                                ref body.Position, ref body.Velocity, ref body.Rotation, ref body.TurnStep))
                            continue;
                        body.Write = 0;
                        body.Replay = 0;
                    }

                    body.PrePosition = ToroidalMapEcs.Wrap(body.Position - body.Velocity * dt, mapW, mapH);
                    Solver.Bodies.Add(body);
                }

                LocalPastBody local = LocalPast[(int)(q % (uint)LocalPast.Length)];
                if (local.Valid != 0 && local.Tick == q)
                {
                    local.Body.Write = 0;
                    Solver.Bodies.Add(local.Body);
                    SortByNetworkId(Solver.Bodies);
                }
            }
        }

        /// <summary>
        /// Puts each hull that needs a replay on its server sample. The remote motor flags them on
        /// a live tick. A rollback runs before that, so it asks the same question itself.
        /// </summary>
        void CollectReplayHulls(ref SystemState state, uint tick, bool rollback)
        {
            _replayHulls.Clear();
            var ships = SystemAPI.GetComponentLookup<ShipState>(true);
            var moons = SystemAPI.GetComponentLookup<ShipMoonDockState>(true);
            var orbits = SystemAPI.GetComponentLookup<ShipOrbitState>(true);
            var shocks = SystemAPI.GetComponentLookup<ShipElectricShockState>(true);
            var turrets = SystemAPI.GetComponentLookup<ShipTurretControlState>(true);
            var motorConfigs = SystemAPI.GetComponentLookup<ShipMotorConfig>(true);
            var megas = SystemAPI.GetComponentLookup<MegaShipState>(true);
            var colliders = SystemAPI.GetComponentLookup<PhysicsCollider>(true);
            var histories = SystemAPI.GetBufferLookup<ShipRemoteMotorHistoryElement>(true);

            // A predicted hull has PhysicsVelocity. The local ship can still carry a motor from
            // the idle cinematic, and that one must not be replayed.
            foreach (var (motorState, sample, transform, entity) in SystemAPI
                         .Query<RefRO<ShipRemoteMotorState>, RefRO<ShipRemoteFlightSample>, RefRO<LocalTransform>>()
                         .WithAll<ShipTag, ShipState, ShipRemoteMotorHistoryElement>()
                         .WithNone<PhysicsVelocity, Prefab>()
                         .WithEntityAccess())
            {
                ShipRemoteMotorState motor = motorState.ValueRO;
                if (motor.Valid == 0 || (!rollback && motor.ReplayContact == 0))
                    continue;
                ShipRemoteFlightSample flight = sample.ValueRO;
                if (rollback)
                {
                    ShipState ship = ships[entity];
                    ShipMoonDockState dock = moons.HasComponent(entity) ? moons[entity] : default;
                    if (!flight.HasSample || motor.Holding != 0 || ship.IsDead || ship.AwaitingTeamSelection
                        || dock.IsFullyLanded || dock.IsTakingOff)
                        continue;
                    // Not only a new sample. An older one is still the best start for a hull the
                    // local ship is about to meet again.
                    if (!ShipRemoteMotorSystem.IsBefore(flight.Tick, motor.ShipContactTick)
                        && !ShipRemoteMotorSystem.HitCountDiffers(histories[entity], flight.Tick, flight.ShipHits))
                        continue;
                }

                int gap = new NetworkTick(tick).TicksSince(new NetworkTick(flight.Tick));
                if (gap <= 0 || gap >= ShipRemoteMotorHistoryElement.Capacity)
                    continue;

                var hull = new ReplayHull
                {
                    Entity = entity,
                    SampleTick = flight.Tick,
                    Input = flight.ToFlightInput(),
                    DrawnPosition = motor.DisplayPosition,
                    DrawnYaw = ShipRemoteFlightSample.YawFromRotation(motor.DisplayRotation),
                    // A rollback flies every tick after the sample again, so the old guess is gone
                    // from the history and a contact it no longer finds did not happen.
                    TrustTick = rollback ? 0 : motor.CorrectionTrustTick,
                    ShipContactTick = rollback ? 0 : motor.ShipContactTick,
                    Hull = new ShipRemoteMotorHull
                    {
                        Config = motorConfigs.HasComponent(entity) ? motorConfigs[entity] : default,
                        Shock = shocks.HasComponent(entity) ? shocks[entity] : default,
                        Turret = turrets.HasComponent(entity) ? turrets[entity] : default,
                        Scale = transform.ValueRO.Scale,
                        Radius = colliders.HasComponent(entity)
                            ? ShipPhysicsDriveLogic.MeasurePhysicsHullRadiusXZ(colliders[entity], transform.ValueRO)
                            : -1f,
                        HalfExtents = colliders.HasComponent(entity)
                            ? ShipPhysicsDriveLogic.MeasurePhysicsHullHalfExtentsXZ(colliders[entity], transform.ValueRO)
                            : float2.zero,
                        IsMega = megas.HasComponent(entity) && megas[entity].IsMega,
                    },
                };
                ShipRemoteMotorSystem.AssignSamplePose(
                    ref motor, in flight, ships[entity],
                    moons.HasComponent(entity) ? moons[entity] : default,
                    orbits.HasComponent(entity) ? orbits[entity] : default);
                hull.Motor = motor;
                _replayHulls.Add(hull);
            }
        }

        /// <summary>
        /// Shape and mass of every remote hull that could reach a replayed one, read once.
        /// Stays in network-id order, which is the order the server solves contacts in.
        /// </summary>
        void CollectReplayShapes(
            ref SystemState state,
            int longest,
            float dt,
            float mapW,
            float mapH,
            ShipCargoMobilitySettings mobility)
        {
            var kinematics = SystemAPI.GetComponentLookup<ShipKinematics>(true);
            var motorConfigs = SystemAPI.GetComponentLookup<ShipMotorConfig>(true);
            var ships = SystemAPI.GetComponentLookup<ShipState>(true);
            var owners = SystemAPI.GetComponentLookup<GhostOwner>(true);
            var radii = SystemAPI.GetComponentLookup<ShipPlanarHullRadius>(true);
            var colliders = SystemAPI.GetComponentLookup<PhysicsCollider>(true);
            var hulls = SystemAPI.GetComponentLookup<ShipHullColliderState>(true);
            var megas = SystemAPI.GetComponentLookup<MegaShipState>(true);
            var loadouts = SystemAPI.GetComponentLookup<ShipLoadoutState>(true);
            var territory = SystemAPI.GetComponentLookup<ShipTerritoryBoostLatch>(true);
            var rockContacts = SystemAPI.GetComponentLookup<ShipAsteroidContactState>(false);

            float window = longest * dt * ReplayMaxClosingSpeed;
            _bodies.Clear();
            foreach (var (motorState, transform, shipState, entity) in SystemAPI
                         .Query<RefRO<ShipRemoteMotorState>, RefRO<LocalTransform>, RefRO<ShipState>>()
                         .WithAll<ShipTag, ShipRemoteMotorHistoryElement>()
                         .WithNone<PhysicsVelocity, Prefab>()
                         .WithEntityAccess())
            {
                if (motorState.ValueRO.Valid == 0
                    || shipState.ValueRO.IsDead
                    || shipState.ValueRO.AwaitingTeamSelection)
                    continue;

                int replay = 0;
                for (int h = 0; h < _replayHulls.Length && replay == 0; h++)
                {
                    if (_replayHulls[h].Entity == entity)
                        replay = h + 1;
                }

                AddBody(
                    ref _bodies, entity, transform.ValueRO, kinematics, motorConfigs,
                    ships, radii, colliders, hulls,
                    owners.HasComponent(entity) ? owners[entity].NetworkId : entity.Index,
                    mobility, write: replay != 0, integrate: false, dt, mapW, mapH,
                    remote: true, usePose: true, posePosition: motorState.ValueRO.Position);
                int last = _bodies.Length - 1;
                ShipTickBody shape = _bodies[last];
                shape.Replay = replay;
                if (replay != 0)
                    ReadSolveInputs(ref shape, megas, motorConfigs, ships, loadouts, territory, rockContacts);
                _bodies[last] = shape;
                if (replay == 0 && !NearReplay(shape.Position, shape.Radius + window, mapW, mapH))
                    _bodies.RemoveAt(last);
            }

            SortByNetworkId(_bodies);
            _replayShapes.Clear();
            _replayShapes.AddRange(_bodies.AsArray());
        }

        /// <summary>Rocks a replayed hull could reach. A short list keeps each replayed tick cheap.</summary>
        void CollectReplayRocks(ref SystemState state, int longest, float dt, float mapW, float mapH)
        {
            float window = longest * dt * ReplayMaxClosingSpeed;
            int count = 0;
            foreach (var (rockState, rockTransform, rockEntity) in SystemAPI
                         .Query<RefRO<AsteroidState>, RefRO<LocalTransform>>()
                         .WithAll<AsteroidTag>()
                         .WithNone<Prefab>()
                         .WithEntityAccess())
            {
                if (rockState.ValueRO.IsDestroyed || rockState.ValueRO.Health <= 0.01f)
                    continue;
                float radius = BodyCollisionMath.GetAsteroidBodyRadiusWorld(rockTransform.ValueRO.Scale);
                if (!NearReplay(rockTransform.ValueRO.Position, radius + window, mapW, mapH))
                    continue;
                _replayRocks.Set(count++, new AsteroidTickBody
                {
                    Entity = rockEntity,
                    Position = rockTransform.ValueRO.Position,
                    Radius = radius,
                    Health = rockState.ValueRO.Health,
                    Size = rockState.ValueRO.Size,
                });
            }

            _replayRocks.Trim(count);
        }

        /// <summary>True when <paramref name="position"/> is within reach of any replayed hull's sample.</summary>
        bool NearReplay(float3 position, float reach, float mapW, float mapH)
        {
            for (int h = 0; h < _replayHulls.Length; h++)
            {
                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(
                    _replayHulls[h].Motor.Position, position, mapW, mapH);
                offset.y = 0f;
                float hullReach = reach + math.max(0f, _replayHulls[h].Hull.Radius);
                if (math.lengthsq(offset) < hullReach * hullReach)
                    return true;
            }

            return false;
        }

        /// <summary>Publishes the replayed hulls. The drawn pose stays put and eases over.</summary>
        void WriteReplayHulls(ref SystemState state, float mapW, float mapH)
        {
            var motors = SystemAPI.GetComponentLookup<ShipRemoteMotorState>(false);
            var transforms = SystemAPI.GetComponentLookup<LocalTransform>(false);
            var kinematics = SystemAPI.GetComponentLookup<ShipKinematics>(false);
            var rockContacts = SystemAPI.GetComponentLookup<ShipAsteroidContactState>(false);
            for (int h = 0; h < _replayHulls.Length; h++)
            {
                ReplayHull hull = _replayHulls[h];
                ShipRemoteMotorState motor = hull.Motor;
                motor.ReplayContact = 0;
                // Keep the later contact, live or replayed. Samples up to it still need a replay.
                if (motor.CorrectionTrustTick == 0
                    || ShipRemoteMotorSystem.IsBefore(motor.CorrectionTrustTick, hull.TrustTick))
                    motor.CorrectionTrustTick = hull.TrustTick;
                if (motor.ShipContactTick == 0
                    || ShipRemoteMotorSystem.IsBefore(motor.ShipContactTick, hull.ShipContactTick))
                    motor.ShipContactTick = hull.ShipContactTick;
                ShipRemoteMotorSystem.KeepDrawnPose(ref motor, hull.DrawnPosition, hull.DrawnYaw, mapW, mapH);
                ShipRemoteMotorSystem.PublishDisplay(ref motor, mapW, mapH);

                LocalTransform transform = transforms[hull.Entity];
                ShipRemoteMotorSystem.ApplyPose(ref transform, ref motor, ref kinematics, hull.Entity);
                transforms[hull.Entity] = transform;
                motors[hull.Entity] = motor;
                if (rockContacts.HasComponent(hull.Entity))
                    rockContacts[hull.Entity] = hull.RockContact;
            }
        }
    }
}

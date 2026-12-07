using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client bookkeeping for Fleet Command: which hulls are selected, which task is
    /// armed, and which ship the camera is locked to. The server still decides whether
    /// the order sticks. This does not query every frame — the roster refreshes a few
    /// times a second, and a click refreshes once more so the pick is current.
    /// </summary>
    public static class FleetCommandState
    {
        public const int MaxShips = 13;

        public enum TaskArm : byte
        {
            None = 0,
            Mine = 1,
            Attack = 2,
            Defend = 3,
            Capture = 4,
        }

        public struct ShipSlot
        {
            public int NetworkId;
            public byte Task;
            public byte IsLocal;
            public float X;
            public float Z;
            /// <summary>
            /// <see cref="BotShipAim.Focus"/>, or a click that has not replicated yet.
            /// Bit 7 set means the grid chose this program, including all-off.
            /// </summary>
            public byte Focus;
        }

        public static int FocusNetworkId;
        public static TaskArm Armed;
        public static int RosterCount;
        public static int SelectedCount;
        public static readonly ShipSlot[] Roster = new ShipSlot[MaxShips];
        public static readonly int[] SelectedIds = new int[MaxShips];

        static int _pilotExitFrame = -1;
        static int _armFrame = -1;
        static float _nextRefresh;
        static readonly List<RaycastResult> s_UiHits = new List<RaycastResult>(8);
        static readonly int[] _maskIds = new int[MaxShips];
        static readonly byte[] _maskWires = new byte[MaxShips];
        static readonly int[] _optIds = new int[MaxShips];
        static readonly byte[] _optWires = new byte[MaxShips];
        static int _optCount;

        /// <summary>True on the frame Pilot was pressed. Camera and input both read this.</summary>
        public static bool PilotExitThisFrame => _pilotExitFrame == Time.frameCount;

        /// <summary>
        /// [UNITY] Domain Reload off: static slots survive Play Mode. Drop them so the
        /// next match does not keep the previous selection.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode()
        {
            FocusNetworkId = 0;
            Armed = TaskArm.None;
            RosterCount = 0;
            SelectedCount = 0;
            _pilotExitFrame = -1;
            _armFrame = -1;
            _nextRefresh = 0f;
            _optCount = 0;
        }

        /// <summary>
        /// True when the local hull holds an earned command seat on its team.
        /// Same rule as the Command Deck: living top killer, miner, or troop mover.
        /// A high score rank with no category lead is not a seat. Dead hulls are not.
        /// </summary>
        public static bool LocalHoldsCommandSeat()
        {
            if (!EcsGameBridge.TryGetLocalShipState(out ShipState local) || local.Team == TeamId.None)
                return false;
            if (local.IsDead)
                return false;

            int id = EcsGameBridge.GetLocalNetworkId();
            return id > 0 && ShipTopOfTeamRoles.HoldsCommandSeat(local.Team, id);
        }

        /// <summary>
        /// Jobs the grid should paint. An explicit pin wins, including all-off.
        /// Your hull with no pin shows the saved theatrical mask. A bot with no pin
        /// shows the classic four (defend off), which is what the brain runs.
        /// </summary>
        public static TheatricalAiFocus DisplayMask(in ShipSlot slot)
        {
            if (TheatricalAiFocusRules.TryReadExplicit(slot.Focus, out TheatricalAiFocus pinned))
                return pinned;
            if (slot.IsLocal != 0)
                return TheatricalAiFocusState.Current;
            return TheatricalAiFocusRules.Classic;
        }

        /// <summary>
        /// One column, every ship. If any ship has the job on (mixed or all on),
        /// the column turns off. Only an all-off column turns on.
        /// </summary>
        public static void ToggleColumn(TheatricalAiFocus bit)
        {
            if (!LocalHoldsCommandSeat())
                return;

            byte bitValue = (byte)bit;
            if (bitValue == 0 || (bitValue & (bitValue - 1)) != 0)
                return;

            RefreshRoster(force: true);
            if (RosterCount <= 0)
                return;

            bool anyOn = false;
            for (int i = 0; i < RosterCount; i++)
            {
                if (((byte)DisplayMask(Roster[i]) & bitValue) != 0)
                    anyOn = true;
            }

            bool turnOn = !anyOn;
            int n = RosterCount;
            for (int i = 0; i < n; i++)
            {
                byte mask = (byte)((byte)DisplayMask(Roster[i]) & (byte)TheatricalAiFocus.All);
                if (turnOn)
                    mask |= bitValue;
                else
                    mask = (byte)(mask & ~bitValue);
                Stage(i, Roster[i].NetworkId, (TheatricalAiFocus)mask);
            }

            FleetFocusRpcClient.TrySend(_maskIds, _maskWires, n);
        }

        /// <summary>
        /// Every job on this hull. Mixed or all-off becomes every job on.
        /// Every job already on becomes all off.
        /// </summary>
        public static void ToggleRow(int networkId)
        {
            if (!LocalHoldsCommandSeat() || networkId <= 0)
                return;

            RefreshRoster(force: true);
            int index = FindSlot(networkId);
            if (index < 0)
                return;

            byte bits = (byte)((byte)DisplayMask(Roster[index]) & (byte)TheatricalAiFocus.All);
            TheatricalAiFocus next = bits == (byte)TheatricalAiFocus.All
                ? TheatricalAiFocus.None
                : TheatricalAiFocus.All;
            Stage(0, networkId, next);
            FleetFocusRpcClient.TrySend(_maskIds, _maskWires, 1);
        }

        /// <summary>Flips one job on one hull. The last job may turn off.</summary>
        public static void ToggleCell(int networkId, TheatricalAiFocus bit)
        {
            if (!LocalHoldsCommandSeat() || networkId <= 0)
                return;

            byte bitValue = (byte)bit;
            if (bitValue == 0 || (bitValue & (bitValue - 1)) != 0)
                return;

            RefreshRoster(force: true);
            int index = FindSlot(networkId);
            if (index < 0)
                return;

            byte bits = (byte)((byte)DisplayMask(Roster[index]) & (byte)TheatricalAiFocus.All);
            bits = (byte)(bits ^ bitValue);
            Stage(0, networkId, (TheatricalAiFocus)bits);
            FleetFocusRpcClient.TrySend(_maskIds, _maskWires, 1);
        }

        /// <summary>Leaves AI mode the same way a thrust press does.</summary>
        public static void RequestPilot()
        {
            _pilotExitFrame = Time.frameCount;
        }

        /// <summary>Hides an armed task and the camera lock when the panel closes.</summary>
        public static void ExitView()
        {
            Armed = TaskArm.None;
            FocusNetworkId = 0;
            SelectedCount = 0;
        }

        public static bool IsSelected(int networkId)
        {
            for (int i = 0; i < SelectedCount; i++)
            {
                if (SelectedIds[i] == networkId)
                    return true;
            }

            return false;
        }

        /// <summary>Click a row again to remove it. Several ships can stay selected.</summary>
        public static void ToggleSelected(int networkId)
        {
            if (networkId <= 0)
                return;

            for (int i = 0; i < SelectedCount; i++)
            {
                if (SelectedIds[i] != networkId)
                    continue;
                SelectedIds[i] = SelectedIds[SelectedCount - 1];
                SelectedCount--;
                return;
            }

            if (SelectedCount >= MaxShips)
                return;
            SelectedIds[SelectedCount++] = networkId;
        }

        /// <summary>Selects every hull currently on the roster, including you.</summary>
        public static void SelectAll()
        {
            SelectedCount = RosterCount;
            if (SelectedCount > MaxShips)
                SelectedCount = MaxShips;
            for (int i = 0; i < SelectedCount; i++)
                SelectedIds[i] = Roster[i].NetworkId;
        }

        /// <summary>Locks the camera to this hull, or returns to free pan if it was already locked.</summary>
        public static void ToggleFocus(int networkId)
        {
            FocusNetworkId = FocusNetworkId == networkId ? 0 : networkId;
        }

        public static void Arm(TaskArm arm)
        {
            if (SelectedCount <= 0)
                return;
            Armed = Armed == arm ? TaskArm.None : arm;
            _armFrame = Time.frameCount;
        }

        public static void IssueHold()
        {
            Issue(BotTaskKind.Hold, 0, 0f, 0f, 0, 0);
        }

        public static void IssueClear()
        {
            Issue(BotTaskKind.None, 0, 0f, 0f, 0, 0);
        }

        /// <summary>
        /// Click on the world or the minimap while a task is armed. The arming click
        /// itself does not count — that press is the button.
        /// </summary>
        public static void SubmitTarget(Vector3 world, int planetId, int subjectNetworkId)
        {
            if (Armed == TaskArm.None || _armFrame == Time.frameCount)
                return;
            if (SelectedCount <= 0)
                return;

            world.y = 0f;
            world = ToroidalMap.WrapPosition(world);
            BotTaskKind task = ArmedTask();
            if (Issue(task, 1, world.x, world.z, planetId, subjectNetworkId))
                Armed = TaskArm.None;
        }

        /// <summary>
        /// Left click in the world while a task is armed. UI and the minimap are ignored
        /// here — the minimap has its own conversion. A nearby ship becomes an Attack or
        /// Defend subject. A planet disc becomes the place.
        /// </summary>
        public static void PollWorldClick()
        {
            if (Armed == TaskArm.None || _armFrame == Time.frameCount)
                return;
            if (Mouse.current == null || !Mouse.current.leftButton.wasPressedThisFrame)
                return;
            // Buttons and the minimap own their clicks. A row click must not also
            // drop a world order on the same press.
            if (PointerOverUi())
                return;
            if (!TryGroundPoint(out Vector3 world))
                return;

            RefreshRoster(force: true);
            ResolveClick(world, out int planetId, out int subjectId, out Vector3 point);
            SubmitTarget(point, planetId, subjectId);
        }

        /// <summary>
        /// Fills <see cref="Roster"/> from the client ship world. Skips the join-settle
        /// window, when ship gathers are unsafe. Ships are few — one scan a few times a second.
        /// </summary>
        public static void RefreshRoster(bool force)
        {
            if (!force && Time.unscaledTime < _nextRefresh)
                return;
            _nextRefresh = Time.unscaledTime + 0.25f;

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;

            World world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return;

            if (!EcsGameBridge.TryGetLocalShipState(out ShipState local) || local.Team == TeamId.None)
                return;

            int localId = EcsGameBridge.GetLocalNetworkId();
            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Allocator.Temp);

            int count = 0;
            for (int i = 0; i < entities.Length && count < MaxShips; i++)
            {
                Entity ship = entities[i];
                if (!em.HasComponent<GhostOwner>(ship) || !em.HasComponent<ShipState>(ship))
                    continue;

                ShipState state = em.GetComponentData<ShipState>(ship);
                if (state.IsDead || state.Team != local.Team)
                    continue;

                int id = em.GetComponentData<GhostOwner>(ship).NetworkId;
                bool isLocal = id == localId && localId > 0;
                if (!isLocal && !BotShipIds.IsBot(id))
                    continue;

                float x = 0f;
                float z = 0f;
                if (em.HasComponent<LocalTransform>(ship))
                {
                    float3 pos = em.GetComponentData<LocalTransform>(ship).Position;
                    x = pos.x;
                    z = pos.z;
                }

                byte task = 0;
                byte focus = 0;
                if (em.HasComponent<BotShipAim>(ship))
                {
                    BotShipAim aim = em.GetComponentData<BotShipAim>(ship);
                    task = aim.Task;
                    focus = aim.Focus;
                }

                focus = ResolveOptimistic(id, focus);
                Roster[count++] = new ShipSlot
                {
                    NetworkId = id,
                    Task = task,
                    IsLocal = isLocal ? (byte)1 : (byte)0,
                    X = x,
                    Z = z,
                    Focus = focus,
                };
            }

            SortRoster(count);
            RosterCount = count;
            PruneSelection();
        }

        static bool Issue(
            BotTaskKind task,
            byte hasWaypoint,
            float waypointX,
            float waypointZ,
            int planetId,
            int subjectNetworkId)
        {
            if (SelectedCount <= 0)
                return false;

            bool all = IsAllSelected();
            return FleetOrderRpcClient.TrySend(
                task,
                all,
                SelectedIds,
                SelectedCount,
                hasWaypoint,
                waypointX,
                waypointZ,
                planetId,
                subjectNetworkId);
        }

        static bool IsAllSelected()
        {
            if (RosterCount <= 0 || SelectedCount != RosterCount)
                return false;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (!IsSelected(localId))
                return false;

            for (int i = 0; i < RosterCount; i++)
            {
                if (!IsSelected(Roster[i].NetworkId))
                    return false;
            }

            return true;
        }

        static BotTaskKind ArmedTask()
        {
            switch (Armed)
            {
                case TaskArm.Mine: return BotTaskKind.Mine;
                case TaskArm.Attack: return BotTaskKind.Attack;
                case TaskArm.Defend: return BotTaskKind.Defend;
                case TaskArm.Capture: return BotTaskKind.Transport;
                default: return BotTaskKind.None;
            }
        }

        static void PruneSelection()
        {
            int kept = 0;
            for (int i = 0; i < SelectedCount; i++)
            {
                if (!RosterContains(SelectedIds[i]))
                    continue;
                SelectedIds[kept++] = SelectedIds[i];
            }

            SelectedCount = kept;
            if (FocusNetworkId != 0 && !RosterContains(FocusNetworkId))
                FocusNetworkId = 0;
        }

        static bool RosterContains(int networkId)
        {
            for (int i = 0; i < RosterCount; i++)
            {
                if (Roster[i].NetworkId == networkId)
                    return true;
            }

            return false;
        }

        /// <summary>You first, then AI ships by network id. Thirteen items, no alloc.</summary>
        static void SortRoster(int count)
        {
            for (int i = 1; i < count; i++)
            {
                ShipSlot key = Roster[i];
                int j = i - 1;
                while (j >= 0 && CompareSlot(Roster[j], key) > 0)
                {
                    Roster[j + 1] = Roster[j];
                    j--;
                }

                Roster[j + 1] = key;
            }
        }

        static int CompareSlot(in ShipSlot a, in ShipSlot b)
        {
            if (a.IsLocal != b.IsLocal)
                return b.IsLocal - a.IsLocal;
            return a.NetworkId - b.NetworkId;
        }

        static bool PointerOverUi()
        {
            if (EventSystem.current == null || Mouse.current == null)
                return false;

            // Screen HUD and the minimap block the ground pick. World-space nameplates
            // do not — a click on a ship in the view is still a target.
            var data = new PointerEventData(EventSystem.current)
            {
                position = Mouse.current.position.ReadValue(),
            };
            s_UiHits.Clear();
            EventSystem.current.RaycastAll(data, s_UiHits);
            for (int i = 0; i < s_UiHits.Count; i++)
            {
                var canvas = s_UiHits[i].gameObject.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.renderMode != RenderMode.WorldSpace)
                    return true;
            }

            return false;
        }

        static bool TryGroundPoint(out Vector3 world)
        {
            world = default;
            UnityEngine.Camera cam = UnityEngine.Camera.main;
            if (cam == null || Mouse.current == null)
                return false;

            Ray ray = cam.ScreenPointToRay(Mouse.current.position.ReadValue());
            if (Mathf.Abs(ray.direction.y) < 0.0001f)
                return false;

            float t = -ray.origin.y / ray.direction.y;
            if (t < 0f)
                return false;

            world = ray.GetPoint(t);
            world.y = 0f;
            world = ToroidalMap.WrapPosition(world);
            return true;
        }

        /// <summary>
        /// Picks a ship or a planet near the ground point. Attack and Defend keep a ship.
        /// Mine and Capture keep a planet when the click landed on one.
        /// Distances use the latched map size. An unset map falls back to raw XZ.
        /// </summary>
        static void ResolveClick(Vector3 world, out int planetId, out int subjectId, out Vector3 point)
        {
            planetId = 0;
            subjectId = 0;
            point = world;

            float height = 40f;
            if (CameraFollowEcs.Instance != null)
                height = Mathf.Max(20f, CameraFollowEcs.Instance.CommandViewHeight);
            float pickRadius = Mathf.Max(8f, height * 0.06f);

            float shipDist = float.MaxValue;
            int shipId = 0;
            Vector3 shipPos = world;
            for (int i = 0; i < RosterCount; i++)
            {
                var slot = Roster[i];
                float d = ToroidalMap.ToroidalDistance(world, new Vector3(slot.X, 0f, slot.Z));
                if (d > pickRadius || d >= shipDist)
                    continue;
                shipDist = d;
                shipId = slot.NetworkId;
                shipPos = new Vector3(slot.X, 0f, slot.Z);
            }

            float planetDist = float.MaxValue;
            Vector3 planetPos = world;
            var viz = EcsWorldVisualizer.Active;
            if (viz != null &&
                viz.TryFindClosestPlanet(world, TeamId.None, false, out int foundPlanet, out Vector3 foundPos))
            {
                float accept = pickRadius;
                if (viz.TryGetPlanetColliderRadius(foundPlanet, out float radius))
                    accept = Mathf.Max(radius * 1.2f, 8f);
                float d = ToroidalMap.ToroidalDistance(world, foundPos);
                if (d <= accept)
                {
                    planetId = foundPlanet;
                    planetDist = d;
                    planetPos = foundPos;
                    planetPos.y = 0f;
                }
            }

            bool shipHit = shipId > 0;
            bool planetHit = planetId != 0;
            bool preferShip = shipHit && (!planetHit || shipDist <= planetDist);
            if (preferShip && (Armed == TaskArm.Attack || Armed == TaskArm.Defend))
            {
                subjectId = shipId;
                planetId = 0;
                point = shipPos;
                return;
            }

            if (planetHit)
            {
                subjectId = 0;
                point = planetPos;
            }
        }

        static int FindSlot(int networkId)
        {
            for (int i = 0; i < RosterCount; i++)
            {
                if (Roster[i].NetworkId == networkId)
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Remembers the click and paints it on the roster immediately. The ghost
        /// copy replaces it once the server pin replicates. A matching ghost drops
        /// the memory so a later commander click is not stuck on the old byte.
        /// </summary>
        static void Stage(int bufferIndex, int networkId, TheatricalAiFocus mask)
        {
            byte wire = TheatricalAiFocusRules.ToWire(mask);
            if (bufferIndex >= 0 && bufferIndex < MaxShips)
            {
                _maskIds[bufferIndex] = networkId;
                _maskWires[bufferIndex] = wire;
            }

            RememberOpt(networkId, wire);
            int slot = FindSlot(networkId);
            if (slot < 0)
                return;

            ShipSlot row = Roster[slot];
            row.Focus = wire;
            Roster[slot] = row;
        }

        static void RememberOpt(int networkId, byte wire)
        {
            for (int i = 0; i < _optCount; i++)
            {
                if (_optIds[i] != networkId)
                    continue;
                _optWires[i] = wire;
                return;
            }

            if (_optCount >= MaxShips)
                return;
            _optIds[_optCount] = networkId;
            _optWires[_optCount] = wire;
            _optCount++;
        }

        static byte ResolveOptimistic(int networkId, byte ghostFocus)
        {
            for (int i = 0; i < _optCount; i++)
            {
                if (_optIds[i] != networkId)
                    continue;
                if (ghostFocus == _optWires[i])
                {
                    _optIds[i] = _optIds[_optCount - 1];
                    _optWires[i] = _optWires[_optCount - 1];
                    _optCount--;
                    return ghostFocus;
                }

                return _optWires[i];
            }

            return ghostFocus;
        }
    }
}

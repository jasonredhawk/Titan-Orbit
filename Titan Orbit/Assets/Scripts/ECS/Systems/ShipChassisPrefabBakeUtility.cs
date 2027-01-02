using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS.Authoring;
using TitanOrbit.Simulation;
using Unity.Mathematics;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Editor and runtime utility that scans a USC chassis prefab and produces catalog data
    /// for Entities Graphics render parts, weapon mounts, and wing tractor beams.
    /// </summary>
    public static class ShipChassisPrefabBakeUtility
    {
        static readonly Dictionary<int, List<ShipWeaponMountBakeData>> WeaponMountBakeCache =
            new Dictionary<int, List<ShipWeaponMountBakeData>>(16);
        static readonly Dictionary<int, List<ShipWingTractorBeamBakeData>> WingBakeCache =
            new Dictionary<int, List<ShipWingTractorBeamBakeData>>(16);
        static readonly Dictionary<int, int> WeaponCountCache = new Dictionary<int, int>(16);
        static readonly Dictionary<int, int> WingCountCache = new Dictionary<int, int>(16);
        /// <summary>
        /// Bakes render parts and attachment points from a chassis prefab hierarchy.
        /// </summary>
        public static ShipChassisVisualEntry BakeVisualEntry(
            GameObject chassisPrefab,
            string chassisId,
            ShipFamilyDefinition family,
            TeamId teamForMaterials)
        {
            var entry = new ShipChassisVisualEntry { ChassisId = chassisId };
            if (chassisPrefab == null)
                return entry;

            float presentationScale = BodyCollisionMath.ShipPresentationScale;
            GameObject instance = null;

            try
            {
                instance = Object.Instantiate(chassisPrefab);
                instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                instance.transform.localScale = Vector3.one;
                var root = instance.transform;

                BakeRenderParts(root, family, teamForMaterials, presentationScale, entry);
                BakeWeaponMounts(root, entry.WeaponMounts);
                BakeWingTractorBeams(root, entry);
            }
            finally
            {
                DestroyTemporaryInstance(instance);
            }

            return entry;
        }

        /// <summary>
        /// Runtime/editor helper: bake weapon mounts from a chassis prefab into
        /// <paramref name="dst"/> (clears the list first). Used by catalog apply so server and
        /// client share the same hull-root locals without depending on a stale ScriptableObject bake.
        /// Mirrors <see cref="TryBakeWingTractorBeams"/> — upgrade-tree hulls often lack a fresh
        /// catalog WeaponMounts list while the prefab still has 2–4 Weapon children.
        /// </summary>
        /// <returns>True when at least one weapon mount was found.</returns>
        public static bool TryBakeWeaponMounts(GameObject chassisPrefab, List<ShipWeaponMountBakeData> dst)
        {
            // --- Validate ---
            if (dst == null)
                return false;
            dst.Clear();
            if (chassisPrefab == null)
                return false;

            // Prefab-asset walk + cache. Do not Instantiate — catalog apply used to clone
            // the whole MEGA hull every tick when a dirty flag stuck on.
            if (TryCopyCachedWeaponMounts(chassisPrefab, dst))
                return dst.Count > 0;

            BakeWeaponMounts(chassisPrefab.transform, dst);
            StoreCachedWeaponMounts(chassisPrefab, dst);
            return dst.Count > 0;
        }

        /// <summary>
        /// Hull-root-local muzzle positions after the ship's parts have grown, in the order of a
        /// weapon buffer sorted by <c>CannonIndex</c>. False when the prefab has no weapons.
        /// </summary>
        public static bool TryGetGrownWeaponPositions(
            GameObject chassisPrefab,
            string familyPrefix,
            in ShipAttributeUpgradeState growthSteps,
            ShipComponentStoreVisualScaleLogic.StoreVisualScaleFactors storeFactors,
            List<float3> dst)
        {
            dst.Clear();
            var mounts = new List<ShipWeaponMountBakeData>(8);
            if (!TryBakeWeaponMounts(chassisPrefab, mounts))
                return false;

            // Same walk and pose source as BakeWeaponMounts, so index i is the same barrel.
            Transform root = chassisPrefab.transform;
            var points = new List<Transform>(8);
            CollectDistinctWeaponBodies(root, points);
            if (points.Count != mounts.Count)
                return false;

            var authorings = root.GetComponentsInChildren<ShipWeaponMountAuthoring>(true);
            for (int i = 0; i < points.Count; i++)
            {
                ShipWeaponMountAuthoring auth = FindAuthoringForWeaponBody(root, points[i], authorings);
                if (auth != null)
                    points[i] = auth.transform;
            }

            ShipComponentAttributeScaleLogic.MeasureGrownPositions(
                root, familyPrefix, growthSteps, storeFactors, points, dst);

            // Stable, like SortWeaponMountBufferByCannonIndex.
            for (int i = 1; i < mounts.Count; i++)
            {
                for (int j = i; j > 0 && mounts[j - 1].CannonIndex > mounts[j].CannonIndex; j--)
                {
                    (mounts[j - 1], mounts[j]) = (mounts[j], mounts[j - 1]);
                    (dst[j - 1], dst[j]) = (dst[j], dst[j - 1]);
                }
            }

            return true;
        }

        /// <summary>
        /// Hull-root-local tractor beam positions after the ship's parts have grown, in wing buffer
        /// order. False when the prefab has no wings (its one beam stays at the hull center).
        /// </summary>
        public static bool TryGetGrownWingPositions(
            GameObject chassisPrefab,
            string familyPrefix,
            in ShipAttributeUpgradeState growthSteps,
            ShipComponentStoreVisualScaleLogic.StoreVisualScaleFactors storeFactors,
            List<float3> dst)
        {
            dst.Clear();
            Transform root = chassisPrefab.transform;
            var points = new List<Transform>(8);
            CollectDistinctWingBodies(root, points);
            if (points.Count == 0)
                return false;

            var authorings = root.GetComponentsInChildren<ShipWingTractorBeamAuthoring>(true);
            for (int i = 0; i < points.Count; i++)
            {
                ShipWingTractorBeamAuthoring auth = FindAuthoringForWingBody(root, points[i], authorings);
                if (auth != null)
                    points[i] = auth.transform;
            }

            ShipComponentAttributeScaleLogic.MeasureGrownPositions(
                root, familyPrefix, growthSteps, storeFactors, points, dst);
            return true;
        }

        static bool TryCopyCachedWeaponMounts(GameObject chassisPrefab, List<ShipWeaponMountBakeData> dst)
        {
            if (!WeaponMountBakeCache.TryGetValue(chassisPrefab.GetInstanceID(), out var cached))
                return false;
            dst.AddRange(cached);
            return true;
        }

        static void StoreCachedWeaponMounts(GameObject chassisPrefab, List<ShipWeaponMountBakeData> src)
        {
            var copy = new List<ShipWeaponMountBakeData>(src.Count);
            copy.AddRange(src);
            WeaponMountBakeCache[chassisPrefab.GetInstanceID()] = copy;
        }

        static bool TryCopyCachedWings(GameObject chassisPrefab, List<ShipWingTractorBeamBakeData> dst)
        {
            if (!WingBakeCache.TryGetValue(chassisPrefab.GetInstanceID(), out var cached))
                return false;
            dst.AddRange(cached);
            return true;
        }

        static void StoreCachedWings(GameObject chassisPrefab, List<ShipWingTractorBeamBakeData> src)
        {
            var copy = new List<ShipWingTractorBeamBakeData>(src.Count);
            copy.AddRange(src);
            WingBakeCache[chassisPrefab.GetInstanceID()] = copy;
        }

        /// <summary>
        /// Counts distinct weapon bodies on a chassis prefab (cached, no Instantiates).
        /// </summary>
        public static int CountDistinctWeaponBodies(GameObject chassisPrefab)
        {
            if (chassisPrefab == null)
                return 0;

            int id = chassisPrefab.GetInstanceID();
            if (WeaponCountCache.TryGetValue(id, out int cached))
                return cached;

            var bodies = new List<Transform>(8);
            CollectDistinctWeaponBodies(chassisPrefab.transform, bodies);
            WeaponCountCache[id] = bodies.Count;
            return bodies.Count;
        }

        /// <summary>
        /// Destroys a temporary prefab instance created during catalog bake.
        /// [EDITOR] Menu bake runs in edit mode — <c>Destroy</c> is invalid; use <c>DestroyImmediate</c>.
        /// </summary>
        static void DestroyTemporaryInstance(GameObject instance)
        {
            if (instance == null)
                return;

#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                Object.DestroyImmediate(instance);
                return;
            }
#endif
            Object.Destroy(instance);
        }

        static void BakeRenderParts(
            Transform root,
            ShipFamilyDefinition family,
            TeamId team,
            float presentationScale,
            ShipChassisVisualEntry entry)
        {
            var renderers = root.GetComponentsInChildren<MeshRenderer>(true);
            List<Material> teamMaterials = family != null ? family.GetMaterialsForTeam(team) : null;

            for (int i = 0; i < renderers.Length; i++)
            {
                var renderer = renderers[i];
                if (renderer == null)
                    continue;

                var meshFilter = renderer.GetComponent<MeshFilter>();
                if (meshFilter == null || meshFilter.sharedMesh == null)
                    continue;

                Matrix4x4 relative = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                DecomposeMatrix(relative, presentationScale, out float3 position, out quaternion rotation, out float3 scale);

                Material material = ResolveMaterial(renderer, teamMaterials);
                entry.RenderParts.Add(new ShipChassisRenderPart
                {
                    Mesh = meshFilter.sharedMesh,
                    Material = material,
                    LocalPosition = position,
                    LocalRotation = rotation,
                    LocalScale = scale,
                });
            }
        }

        static Material ResolveMaterial(MeshRenderer renderer, List<Material> teamMaterials)
        {
            if (teamMaterials == null || teamMaterials.Count == 0)
                return renderer.sharedMaterial;

            Material[] current = renderer.sharedMaterials;
            if (current == null || current.Length == 0)
                return renderer.sharedMaterial;

            int slot = 0;
            Material chosen = teamMaterials[slot % teamMaterials.Count];
            return chosen != null ? chosen : current[0];
        }

        /// <summary>
        /// Collects weapon mount children into a catalog entry list.
        /// Positions/rotations are <b>hull-root-local</b> so nested Weapon children line up with
        /// ship <c>LocalTransform</c> at fire time. Empty list = intentional unarmed chassis.
        /// </summary>
        static void BakeWeaponMounts(Transform root, ShipChassisVisualEntry entry) =>
            BakeWeaponMounts(root, entry.WeaponMounts, entry.ChassisId);

        /// <summary>
        /// One mount per distinct weapon <b>body</b> (not every Weapon-named tip/mesh child).
        /// <para>
        /// [TITAN-ORBIT] Old Path A returned after any <see cref="ShipWeaponMountAuthoring"/>, so a
        /// hull with one marker + three unnamed Weapon children got a single fire slot while the
        /// hybrid GO showed four barrels. Name-scan of every Weapon* child over-counted tips.
        /// This bake walks distinct weapon bodies (same climb idea as wing bodies) and pulls
        /// CannonIndex / angle from an authoring under that body when present.
        /// </para>
        /// </summary>
        static void BakeWeaponMounts(Transform root, List<ShipWeaponMountBakeData> dst, string chassisIdForLog = null)
        {
            if (dst == null || root == null)
                return;

            // --- Distinct weapon bodies (one muzzle slot each) ---
            var bodies = new List<Transform>(8);
            CollectDistinctWeaponBodies(root, bodies);
            if (bodies.Count == 0)
            {
                // [TITAN-ORBIT] Zero mounts is valid (unarmed). Do not invent a centerline muzzle.
                if (!string.IsNullOrEmpty(chassisIdForLog))
                    Debug.Log($"[ChassisBake] Chassis '{chassisIdForLog}' has no Weapon mounts — unarmed.");
                return;
            }

            var authorings = root.GetComponentsInChildren<ShipWeaponMountAuthoring>(true);

            for (int bi = 0; bi < bodies.Count; bi++)
            {
                Transform body = bodies[bi];
                ShipWeaponMountAuthoring bestAuth = FindAuthoringForWeaponBody(root, body, authorings);

                Transform poseSource = bestAuth != null ? bestAuth.transform : body;
                GetHullRootLocalPose(root, poseSource, out float3 localPos, out quaternion localRot);
                quaternion planarRot = ToPlanarYawLocalRotation(localRot);

                dst.Add(new ShipWeaponMountBakeData
                {
                    LocalPosition = localPos,
                    MuzzleTipLocal = MeasureMuzzleTipLocal(root, body, poseSource, planarRot),
                    // Planar yaw only — pitched meshes must not collapse ShipWeaponPose aim to +Z.
                    LocalRotation = planarRot,
                    DirectionAngleDeg = bestAuth != null ? bestAuth.DirectionAngleDeg : 0f,
                    // Prefer authored index; EnsureUniqueCannonIndices fixes all-zero prefabs.
                    CannonIndex = bestAuth != null ? bestAuth.CannonIndex : bi,
                });
            }

            // [TITAN-ORBIT] Many prefabs leave every CannonIndex at 0 — assign discovery order
            // so round-robin buffer slots stay paired with the same live GO barrel.
            EnsureUniqueCannonIndices(dst);
        }

        /// <summary>
        /// Fills <paramref name="dst"/> with one transform per distinct weapon body under
        /// <paramref name="root"/>. Dedupes nested Weapon tip/mesh children into their body root.
        /// </summary>
        static void CollectDistinctWeaponBodies(Transform root, List<Transform> dst)
        {
            // First weapon-named child in each branch is the whole gun. Nested Cannon /
            // Turret / barrel meshes are not extra mounts (MEGA StarSparrow assemblies).
            MegaShipPartClassifier.CollectWeaponAssemblies(root, dst);
        }

        /// <summary>
        /// Climb from a Weapon-named tip/marker to its single-weapon body. Stops before multi-weapon
        /// group parents (e.g. a "Weapons" folder).
        /// </summary>
        static Transform ResolveWeaponBodyRoot(Transform weaponMarker, Transform hullRoot)
        {
            Transform body = weaponMarker;
            Transform candidate = weaponMarker.parent;
            int markersInBody = CountWeaponNamedUnder(body);

            while (candidate != null && candidate != hullRoot && LooksLikeWeaponChildForBake(candidate))
            {
                int markersInCandidate = CountWeaponNamedUnder(candidate);
                // Parent owns more weapon-named descendants than this branch → weapon group; stop.
                if (markersInCandidate > markersInBody)
                    break;

                body = candidate;
                markersInBody = markersInCandidate;
                candidate = candidate.parent;
            }

            return body;
        }

        /// <summary>Counts weapon-like transforms under <paramref name="root"/> inclusive.</summary>
        static int CountWeaponNamedUnder(Transform root)
        {
            if (root == null)
                return 0;

            int count = 0;
            var all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && LooksLikeWeaponChildForBake(all[i]))
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Picks a <see cref="ShipWeaponMountAuthoring"/> whose resolved weapon body matches
        /// <paramref name="body"/>, preferring markers closest to the body transform.
        /// </summary>
        static ShipWeaponMountAuthoring FindAuthoringForWeaponBody(
            Transform hullRoot,
            Transform body,
            ShipWeaponMountAuthoring[] authorings)
        {
            if (body == null || authorings == null || authorings.Length == 0)
                return null;

            ShipWeaponMountAuthoring best = null;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < authorings.Length; i++)
            {
                var auth = authorings[i];
                if (auth == null || auth.transform == null || auth.transform == hullRoot)
                    continue;

                Transform marker = auth.transform;
                if (marker != body && !marker.IsChildOf(body))
                    continue;

                float d = (auth.transform.position - body.position).sqrMagnitude;
                if (d < bestDistSq)
                {
                    bestDistSq = d;
                    best = auth;
                }
            }

            return best;
        }

        /// <summary>
        /// When every authored <see cref="ShipWeaponMountBakeData.CannonIndex"/> is the same
        /// (usually all 0), rewrite to 0..N-1 in list order so ECS buffer slots and live GO
        /// barrels stay paired during round-robin fire.
        /// </summary>
        static void EnsureUniqueCannonIndices(List<ShipWeaponMountBakeData> mounts)
        {
            if (mounts == null || mounts.Count <= 1)
                return;

            bool allSame = true;
            int first = mounts[0].CannonIndex;
            for (int i = 1; i < mounts.Count; i++)
            {
                if (mounts[i].CannonIndex != first)
                {
                    allSame = false;
                    break;
                }
            }

            if (!allSame)
                return;

            for (int i = 0; i < mounts.Count; i++)
            {
                var m = mounts[i];
                m.CannonIndex = i;
                mounts[i] = m;
            }
        }

        /// <summary>
        /// Mount-local offset from <paramref name="poseSource"/> to the leading tip of a cannon
        /// mesh under it. Zero unless this body is a turret or cannon — regular weapon markers
        /// stay on their authored muzzle. The tip is the mesh corner furthest along the barrel,
        /// so a turning turret fires from that end instead of the yaw pivot.
        /// </summary>
        public static float3 MeasureMuzzleTipLocal(
            Transform hullRoot,
            Transform poseSource,
            quaternion planarLocalRot)
        {
            return MeasureMuzzleTipLocal(hullRoot, poseSource, poseSource, planarLocalRot);
        }

        /// <summary>
        /// Same as <see cref="MeasureMuzzleTipLocal(Transform, Transform, quaternion)"/> but the
        /// mesh search starts at <paramref name="searchRoot"/> while the offset is still from
        /// <paramref name="poseSource"/> (the baked pivot).
        /// </summary>
        public static float3 MeasureMuzzleTipLocal(
            Transform hullRoot,
            Transform searchRoot,
            Transform poseSource,
            quaternion planarLocalRot)
        {
            if (hullRoot == null || searchRoot == null || poseSource == null
                || !HierarchyHasTurretOrCannon(searchRoot))
                return float3.zero;

            Vector3 forward = poseSource.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 1e-6f)
                forward = Vector3.forward;
            else
                forward.Normalize();

            if (!TryFurthestMeshTip(searchRoot, forward, out Vector3 tipWorld))
                return float3.zero;

            Vector3 tipHull = hullRoot.InverseTransformPoint(tipWorld);
            Vector3 pivotHull = hullRoot.InverseTransformPoint(poseSource.position);
            float3 delta = (Vector3)(tipHull - pivotHull);
            if (math.lengthsq(delta) < 0.0004f)
                return float3.zero;

            return math.mul(math.inverse(planarLocalRot), delta);
        }

        static bool HierarchyHasTurretOrCannon(Transform root)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || IsUnderOriginalStash(t, root))
                    continue;
                string name = t.name;
                if (NameHas(name, "turret") || NameHas(name, "cannon"))
                    return true;
            }

            return false;
        }

        static bool TryFurthestMeshTip(Transform root, Vector3 forward, out Vector3 tip)
        {
            tip = default;
            bool found = false;
            float best = float.NegativeInfinity;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || IsUnderOriginalStash(t, root))
                    continue;
                if (!TryMeshTip(t, forward, out Vector3 point, out float ahead))
                    continue;
                if (!found || ahead > best)
                {
                    found = true;
                    best = ahead;
                    tip = point;
                }
            }

            return found;
        }

        static bool TryMeshTip(Transform node, Vector3 forward, out Vector3 tip, out float ahead)
        {
            tip = default;
            ahead = 0f;
            Mesh mesh = null;
            MeshFilter filter = node.GetComponent<MeshFilter>();
            if (filter != null)
                mesh = filter.sharedMesh;
            if (mesh == null)
            {
                SkinnedMeshRenderer skinned = node.GetComponent<SkinnedMeshRenderer>();
                if (skinned != null)
                    mesh = skinned.sharedMesh;
            }

            if (mesh == null)
                return false;

            Bounds local = mesh.bounds;
            Vector3 center = local.center;
            Vector3 extents = local.extents;
            float best = float.NegativeInfinity;
            Vector3 bestPoint = node.position;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = center + new Vector3(
                    (i & 1) == 0 ? -extents.x : extents.x,
                    (i & 2) == 0 ? -extents.y : extents.y,
                    (i & 4) == 0 ? -extents.z : extents.z);
                Vector3 world = node.TransformPoint(corner);
                float d = Vector3.Dot(world, forward);
                if (d > best)
                {
                    best = d;
                    bestPoint = world;
                }
            }

            tip = bestPoint;
            ahead = best;
            return true;
        }

        static bool IsUnderOriginalStash(Transform node, Transform stop)
        {
            Transform walk = node;
            while (walk != null && walk != stop)
            {
                if (walk.name == ShipFamilyPartMatch.OriginalStashName)
                    return true;
                walk = walk.parent;
            }

            return false;
        }

        static bool NameHas(string name, string keyword)
        {
            return !string.IsNullOrEmpty(name)
                && name.IndexOf(keyword, System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Converts a child world pose into hull-root local space (handles nested Weapon children).
        /// </summary>
        public static void GetHullRootLocalPose(
            Transform hullRoot,
            Transform mount,
            out float3 localPosition,
            out quaternion localRotation)
        {
            // --- Hull-root local ---
            // [UNITY] InverseTransformPoint / relative rotation — not immediate-parent localPosition.
            Vector3 lp = hullRoot.InverseTransformPoint(mount.position);
            Quaternion lr = Quaternion.Inverse(hullRoot.rotation) * mount.rotation;
            localPosition = lp;
            localRotation = lr;
        }

        /// <summary>
        /// Flattens a mount local rotation to yaw-only so <see cref="ShipWeaponPose"/> aims along
        /// the weapon’s horizontal facing (pitched barrels no longer fall back to hull +Z).
        /// </summary>
        public static quaternion ToPlanarYawLocalRotation(quaternion localRotation)
        {
            float3 fwd = math.mul(localRotation, new float3(0f, 0f, 1f));
            fwd.y = 0f;
            if (math.lengthsq(fwd) < 0.0001f)
                return quaternion.identity;
            fwd = math.normalize(fwd);
            return quaternion.LookRotationSafe(fwd, new float3(0f, 1f, 0f));
        }

        /// <summary>
        /// True when a child should become a sim mount (family weapon id or "Weapon" in name).
        /// Shared rule with live client discovery — keep offensive barrels in the buffer.
        /// </summary>
        public static bool LooksLikeWeaponChildForBake(Transform t)
        {
            if (t == null)
                return false;
            string name = t.name;
            if (string.IsNullOrEmpty(name))
                return false;
            if (name.IndexOf("Weapon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // [TITAN-ORBIT] MEGA StarSparrow hulls use TurretBarrel / MissileLauncher, not Weapon_*.
            if (MegaShipPartClassifier.IsWeaponMountTransform(t))
                return true;

            string id = name;
            int underscore = name.IndexOf('_');
            if (underscore > 0 && underscore < name.Length - 1)
                id = name.Substring(underscore + 1);

            return ShipComponentAbilityStatsMath.IsWeaponComponent(id)
                   || ShipComponentAbilityStatsMath.IsWeaponComponent(name);
        }

        /// <summary>
        /// Runtime/editor helper: bake wing tractor slots from a chassis prefab into
        /// <paramref name="dst"/> (clears the list first). Used by catalog apply so server and
        /// client share the same hull-root locals without depending on a stale ScriptableObject bake.
        /// </summary>
        /// <returns>True when at least one wing was found.</returns>
        public static bool TryBakeWingTractorBeams(GameObject chassisPrefab, List<ShipWingTractorBeamBakeData> dst)
        {
            // --- Validate ---
            if (dst == null)
                return false;
            dst.Clear();
            if (chassisPrefab == null)
                return false;

            // An empty cache is a miss. Older bakes stored "no wings" and then never
            // retried, so hulls without a Wing child stayed beamless for the session.
            if (TryCopyCachedWings(chassisPrefab, dst) && dst.Count > 0)
                return true;

            dst.Clear();
            BakeWingTractorBeams(chassisPrefab.transform, dst);
            StoreCachedWings(chassisPrefab, dst);
            return dst.Count > 0;
        }

        /// <summary>
        /// Counts distinct wing <b>bodies</b> on a chassis prefab (no Instantiates).
        /// Used to detect undercounted <see cref="ShipWingTractorBeamElement"/> buffers after the
        /// old bake stopped at the first <see cref="ShipWingTractorBeamAuthoring"/>.
        /// </summary>
        public static int CountDistinctWingBodies(GameObject chassisPrefab)
        {
            if (chassisPrefab == null)
                return 0;

            int id = chassisPrefab.GetInstanceID();
            if (WingCountCache.TryGetValue(id, out int cached))
                return cached;

            var bodies = new List<Transform>(8);
            CollectDistinctWingBodies(chassisPrefab.transform, bodies);
            WingCountCache[id] = bodies.Count;
            return bodies.Count;
        }

        /// <summary>
        /// Collects wing tractor-beam children into the catalog entry.
        /// Positions are <b>hull-root-local unscaled prefab space</b> (same rule as weapon mounts) —
        /// nested Wing children must not use immediate-parent <c>localPosition</c>.
        /// Runtime <see cref="ShipWingTractorBeamPose.GetWorldPosition"/> applies presentation scale.
        /// </summary>
        static void BakeWingTractorBeams(Transform root, ShipChassisVisualEntry entry) =>
            BakeWingTractorBeams(root, entry.WingTractorBeams);

        /// <summary>
        /// One tractor slot per distinct wing <b>body</b> (not every Wing-named tip/mesh child).
        /// <para>
        /// [TITAN-ORBIT] Old Path A returned after the first <see cref="ShipWingTractorBeamAuthoring"/>,
        /// so multi-wing upgrade hulls got a single ECS beam while the hybrid GO still showed every
        /// wing (EnsureWingTractorBeamsOnHierarchy). Path B name-scan of every Wing* child over-counted.
        /// This bake walks distinct wing bodies (same climb rule as beam VFX mid-centers) and pulls
        /// stats from an authoring under that body when present.
        /// </para>
        /// </summary>
        static void BakeWingTractorBeams(Transform root, List<ShipWingTractorBeamBakeData> dst)
        {
            if (root == null || dst == null)
                return;

            // --- Distinct wing bodies (left/right/… not tip children or "Wings" folders) ---
            var bodies = new List<Transform>(8);
            CollectDistinctWingBodies(root, bodies);
            // Regular ships and titans (MEGA hulls) with no Wing child still pull gems.
            // One beam at the hull origin — same default stats as an unauthored wing.
            if (bodies.Count == 0)
            {
                dst.Add(CreateDefaultHullBakeData());
                return;
            }

            var authorings = root.GetComponentsInChildren<ShipWingTractorBeamAuthoring>(true);

            for (int bi = 0; bi < bodies.Count; bi++)
            {
                Transform body = bodies[bi];
                ShipWingTractorBeamAuthoring bestAuth = FindAuthoringForWingBody(root, body, authorings);

                // Prefer authoring marker pose (often the tip) when present; else wing body root.
                Transform poseSource = bestAuth != null ? bestAuth.transform : body;
                GetHullRootLocalPose(root, poseSource, out float3 localPos, out _);

                if (bestAuth != null)
                {
                    dst.Add(new ShipWingTractorBeamBakeData
                    {
                        LocalPosition = localPos,
                        TractorBeamDistance = bestAuth.tractorBeamDistance,
                        TractorBeamDistancePerLevel = bestAuth.tractorBeamDistancePerExtraLevel,
                        TractorBeamPower = bestAuth.tractorBeamPower,
                        TractorBeamPowerPerLevel = bestAuth.tractorBeamPowerPerExtraLevel,
                        MaxGems = bestAuth.maxGems,
                        MaxGemsPerLevel = bestAuth.maxGemsPerExtraLevel,
                    });
                }
                else
                {
                    dst.Add(new ShipWingTractorBeamBakeData
                    {
                        LocalPosition = localPos,
                        TractorBeamDistance = 3f,
                        TractorBeamDistancePerLevel = 0.75f,
                        TractorBeamPower = 4f,
                        TractorBeamPowerPerLevel = 1f,
                        MaxGems = 8f,
                        MaxGemsPerLevel = 2f,
                    });
                }
            }
        }

        /// <summary>
        /// Hull-center tractor slot. Stats match <see cref="ShipWingTractorBeamParams.DefaultWing"/>.
        /// </summary>
        static ShipWingTractorBeamBakeData CreateDefaultHullBakeData()
        {
            ShipWingTractorBeamParams d = ShipWingTractorBeamParams.DefaultWing;
            return new ShipWingTractorBeamBakeData
            {
                LocalPosition = float3.zero,
                TractorBeamDistance = d.TractorBeamDistance,
                TractorBeamDistancePerLevel = d.TractorBeamDistancePerLevel,
                TractorBeamPower = d.TractorBeamPower,
                TractorBeamPowerPerLevel = d.TractorBeamPowerPerLevel,
                MaxGems = d.MaxGems,
                MaxGemsPerLevel = d.MaxGemsPerLevel,
            };
        }

        /// <summary>
        /// Fills <paramref name="dst"/> with one transform per distinct wing body under
        /// <paramref name="root"/>. Dedupes nested Wing tip/mesh children into their body root.
        /// </summary>
        static void CollectDistinctWingBodies(Transform root, List<Transform> dst)
        {
            dst.Clear();
            if (root == null)
                return;

            var seen = new HashSet<int>();
            var all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root || !LooksLikeWingTransformName(t.name))
                    continue;

                Transform body = ResolveWingBodyRootByName(t, root);
                if (body == null || !seen.Add(body.GetInstanceID()))
                    continue;

                dst.Add(body);
            }
        }

        /// <summary>
        /// Climb from a Wing-named tip/marker to its single-wing body. Stops before multi-wing
        /// group parents (e.g. a "Wings" folder) — same rule as <c>GemTractorBeamVisual</c>.
        /// </summary>
        static Transform ResolveWingBodyRootByName(Transform wingMarker, Transform hullRoot)
        {
            Transform body = wingMarker;
            Transform candidate = wingMarker.parent;
            int markersInBody = CountWingNamedUnder(body);

            while (candidate != null && candidate != hullRoot && LooksLikeWingTransformName(candidate.name))
            {
                int markersInCandidate = CountWingNamedUnder(candidate);
                // Parent owns more wing-named descendants than this branch → wing group; stop.
                if (markersInCandidate > markersInBody)
                    break;

                body = candidate;
                markersInBody = markersInCandidate;
                candidate = candidate.parent;
            }

            return body;
        }

        /// <summary>Counts Wing-named (non-Weapon) transforms under <paramref name="root"/> inclusive.</summary>
        static int CountWingNamedUnder(Transform root)
        {
            if (root == null)
                return 0;

            int count = 0;
            var all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && LooksLikeWingTransformName(all[i].name))
                    count++;
            }

            return count;
        }

        /// <summary>True when the transform name is a wing slot (Wing*, not Weapon*).</summary>
        static bool LooksLikeWingTransformName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            if (name.IndexOf("Weapon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return name.IndexOf("Wing", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Picks a <see cref="ShipWingTractorBeamAuthoring"/> whose resolved wing body matches
        /// <paramref name="body"/>, preferring markers closest to the body transform.
        /// </summary>
        static ShipWingTractorBeamAuthoring FindAuthoringForWingBody(
            Transform hullRoot,
            Transform body,
            ShipWingTractorBeamAuthoring[] authorings)
        {
            if (body == null || authorings == null || authorings.Length == 0)
                return null;

            ShipWingTractorBeamAuthoring best = null;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < authorings.Length; i++)
            {
                var auth = authorings[i];
                if (auth == null || auth.transform == null || auth.transform == hullRoot)
                    continue;

                Transform authBody = ResolveWingBodyRootByName(auth.transform, hullRoot);
                if (authBody != body)
                    continue;

                float d = (auth.transform.position - body.position).sqrMagnitude;
                if (d < bestDistSq)
                {
                    bestDistSq = d;
                    best = auth;
                }
            }

            return best;
        }

        static void DecomposeMatrix(
            Matrix4x4 matrix,
            float presentationScale,
            out float3 position,
            out quaternion rotation,
            out float3 lossyScale)
        {
            float3x3 rotScale = new float3x3((float4x4)matrix);
            lossyScale = new float3(
                math.length(rotScale.c0),
                math.length(rotScale.c1),
                math.length(rotScale.c2));
            lossyScale = math.max(lossyScale, new float3(1e-6f));

            rotScale.c0 /= lossyScale.x;
            rotScale.c1 /= lossyScale.y;
            rotScale.c2 /= lossyScale.z;

            rotation = new quaternion(rotScale);
            position = (float3)matrix.GetPosition() * presentationScale;
            lossyScale *= presentationScale;
        }
    }
}

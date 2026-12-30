using TitanOrbit.Simulation;
using Unity.Burst;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] One weapon mount on a ship hull — local offset, rotation, and <b>per-barrel</b>
    /// combat stats. Stored in a DynamicBuffer so multi-cannon ships fire from multiple muzzles.
    /// Pose is baked from child <see cref="Authoring.ShipWeaponMountAuthoring"/> / chassis prefab
    /// Weapon children via <see cref="ShipChassisPrefabBakeUtility"/>. Combat numbers come from
    /// <see cref="ShipWeaponMountCombatLogic"/> (family Weapon catalog stats × ship level).
    /// <para>
    /// <see cref="LocalPosition"/> is <b>unscaled prefab-local</b> (same contract as
    /// <see cref="ShipWingTractorBeamElement"/>). <see cref="ShipWeaponPose"/> multiplies by
    /// <see cref="BodyCollisionMath.ShipPresentationScale"/> at fire time so server muzzles match
    /// the hybrid hull (which is drawn at ~0.155× prefab size).
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Each barrel keeps its own <see cref="FirePower"/> and <see cref="FireRate"/> —
    /// not a hull average. Regular-ship weapon stats ignore prefab child scale so a fat mesh
    /// and a slim mesh with the same catalog Weapon row deal the same damage and cadence.
    /// </para>
    /// </summary>
    public struct ShipWeaponMountElement : IBufferElementData
    {
        /// <summary>
        /// Hull-root local offset in prefab units, on the grown part
        /// (<see cref="ShipHullColliderLogic.PlaceAttachments"/>).
        /// Presentation scale is applied in <see cref="ShipWeaponPose.TryResolve"/> — do not
        /// pre-multiply when writing the buffer.
        /// </summary>
        public float3 LocalPosition;

        /// <summary>
        /// Prefab-unit offset from <see cref="LocalPosition"/> to the cannon mesh tip,
        /// in the mount's local frame (barrel forward is +Z). Zero on regular ships.
        /// <see cref="ShipWeaponPose"/> rotates it with <see cref="LocalRotation"/> so a
        /// turning turret fires from the tip, not the yaw pivot.
        /// </summary>
        public float3 MuzzleTipLocal;

        /// <summary>[UNITY] Local rotation of the mount relative to hull.</summary>
        public quaternion LocalRotation;

        /// <summary>[TITAN-ORBIT] Extra yaw offset in degrees for angled cannons.</summary>
        public float DirectionAngleDeg;

        /// <summary>[TITAN-ORBIT] Index into weapon config arrays for multi-cannon loadouts.</summary>
        public int CannonIndex;

        /// <summary>
        /// [TITAN-ORBIT] Damage and energy cost for bullets from this barrel only
        /// (catalog family firePower + ship level + Fire Power attributes, plus this
        /// barrel's share of every purchased weapon's fire power).
        /// </summary>
        public float FirePower;

        /// <summary>
        /// How much purchased weapons raised <see cref="FirePower"/> (1.25 = 25% more).
        /// Already inside <see cref="FirePower"/>, so only code that swaps in a different
        /// base damage reads it: a Titan gun firing a ship-family bullet type.
        /// Every barrel on a hull has the same value because the split is proportional.
        /// 0 means unset. Read <see cref="ResolveGearFirePowerMul"/>, not this.
        /// Not a GhostField — server and client each work it out from the ghosted gear.
        /// </summary>
        public float GearFirePowerMul;

        /// <summary>
        /// [TITAN-ORBIT] Shots per second for this barrel only (catalog family fireRate +
        /// ship level). Independent of other mounts — see <see cref="FireCooldown"/>.
        /// </summary>
        public float FireRate;

        /// <summary>
        /// Seconds until this barrel's arsenal square is ready. Counts down from
        /// <c>1 / FireRate</c> after a paid shot. Zero means the square is full
        /// and the next shot only needs the hull pool to cover that shot's cost.
        /// Not a GhostField — this pose buffer must stay local or prediction
        /// rollback wipes <see cref="LocalPosition"/>. The replicated copy is
        /// <see cref="ShipWeaponReadyElement.FireCooldown"/>.
        /// </summary>
        public float FireCooldown;

        /// <summary>
        /// Unused. Bars no longer store energy moved out of the hull pool.
        /// Kept so existing mount initializers stay source-compatible.
        /// </summary>
        public float EnergyCharge;

        /// <summary>
        /// [TITAN-ORBIT] Unleveled catalog firePower for this barrel (mesh scale and planet
        /// family bonus included, purchased weapons not).
        /// Ship bullet size uses the hull’s peak DPS, not this barrel alone — this is the
        /// level baseline in that sum.
        /// </summary>
        public float ReferenceFirePower;

        /// <summary>
        /// [TITAN-ORBIT] Unleveled catalog fire rate for this barrel. Paired with
        /// <see cref="ReferenceFirePower"/> so tracer size follows peak DPS
        /// (fire power × fire rate), including ship level. 0 = use <see cref="FireRate"/>.
        /// </summary>
        public float ReferenceFireRate;

        /// <summary>
        /// [TITAN-ORBIT] Catalog <c>firePowerPerExtraLevel</c> for this barrel, with the same
        /// mesh scale and family bonus as <see cref="ReferenceFirePower"/>.
        /// Weapon-fire SFX piano: base = <see cref="ReferenceFirePower"/> (top C);
        /// max = base + this × 12 (L6 + L6 Fire Power). MEGA unique weapons stay 0.
        /// </summary>
        public float FirePowerPerExtraLevel;

        /// <summary>
        /// [TITAN-ORBIT] Acquire + travel range for this barrel (MEGA catalog component
        /// <c>bulletRange</c>). Regular ships leave this 0 and use hull <c>ShipWeaponConfig</c>.
        /// </summary>
        public float BulletRange;

        /// <summary>
        /// [TITAN-ORBIT] Muzzle speed for this barrel (MEGA unique-component
        /// <c>bulletSpeed</c>). Missiles keep Weapon Missile Stats as authored
        /// (not the hull runtime minimum). Regular ships leave this 0 and use hull
        /// <c>ShipWeaponConfig.BulletSpeed</c>. Not a hull sum — guns/cannons/missiles/snipers
        /// each keep their own catalog number.
        /// </summary>
        public float BulletSpeed;

        /// <summary>
        /// [TITAN-ORBIT] MEGA turret traverse in degrees/sec. Regular ships leave this 0
        /// (barrels stay at bake pose). Written by <c>MegaShipStatApplyLogic</c> from
        /// <c>MegaShipPartStats.weaponRotationSpeed</c> after runtime defaults/minimums.
        /// </summary>
        public float WeaponRotationSpeed;

        /// <summary>
        /// [TITAN-ORBIT] MEGA per-mount <c>BulletVfxBank</c> category from the catalog unique
        /// weapon row (or type-table default). Cannon / missile / sniper always fire this
        /// bank. Titan Bullet (Gun) mounts adopt the hull
        /// <c>ShipLoadoutState.RuntimeBulletIndex</c> when the player cycles. Regular
        /// ships leave this 0 and fire the hull index.
        /// </summary>
        public int BulletBankIndex;

        /// <summary>
        /// [TITAN-ORBIT] MEGA type-table tracer scale (Gun / Cannon / Missile / Sniper).
        /// Regular ships leave this 0 and use hull <c>ShipWeaponConfig.BulletScale</c>.
        /// </summary>
        public float BulletScale;

        /// <summary>
        /// [TITAN-ORBIT] MEGA unique-weapon class (<see cref="ShipWeaponKind"/>).
        /// Cannons are hitscan lasers; other values still spawn bullets.
        /// Regular family barrels leave this 0 (gun).
        /// </summary>
        public byte WeaponKind;

        /// <summary>Gear multiplier with an unset (zero) field read as 1×.</summary>
        public static float ResolveGearFirePowerMul(in ShipWeaponMountElement mount)
        {
            return mount.GearFirePowerMul > 0.0001f ? mount.GearFirePowerMul : 1f;
        }

        /// <summary>
        /// Authored tracer scale for this barrel. MEGA mounts use
        /// <see cref="BulletScale"/> when set; otherwise the hull fallback.
        /// </summary>
        public static float ResolveAuthoredScale(in ShipWeaponMountElement mount, float hullBulletScale)
        {
            return mount.BulletScale > 0.01f ? mount.BulletScale : math.max(0.1f, hullBulletScale);
        }
    }

    /// <summary>
    /// One arsenal ready-timer per weapon mount, same index as
    /// <see cref="ShipWeaponMountElement"/>. Ghosted so the owner's squares
    /// show the server's delay. A sibling buffer, not a field on the pose
    /// buffer: ghosting that buffer would roll local muzzle poses back to zero.
    /// Quantized to centiseconds — one timer per barrel, not a second energy pool.
    /// </summary>
    public struct ShipWeaponReadyElement : IBufferElementData
    {
        /// <summary>Seconds left until this barrel may fire. 0 = square is full.</summary>
        [GhostField(Quantization = 100, Smoothing = SmoothingAction.Clamp)]
        public float FireCooldown;
    }

    /// <summary>
    /// [ECS/DOTS] Shared muzzle origin and fire direction from ship hull transform + weapon mount
    /// buffer element. Single source of truth for where bullets spawn — used by
    /// <see cref="BulletSimulationSystem"/> (server hits) and client tracer VFX bridges
    /// (ECS fallback when live GO weapons are missing).
    /// [BurstCompile] target per ship-simulation architecture rule.
    /// </summary>
    public static class ShipWeaponPose
    {
        /// <summary>
        /// [ECS/DOTS] Server / authority muzzle from unbanked catalog-bake locals + yaw-only ship.
        /// Client cosmetics prefer live weapon <c>Transform.position</c>
        /// (<c>BulletMuzzlePresentation</c>) so BankPivot banking matches the drawn barrel.
        /// Do not feed banked GO locals into this path — yaw-only × banked local lifts the muzzle.
        /// </summary>
        /// <param name="shipTransform">Ship hull LocalTransform at fire time (yaw-only sim).</param>
        /// <param name="mount">Unbanked bake/catalog mount (hull-root local, prefab units).</param>
        /// <param name="fireOrigin">Output muzzle world position (keeps mount local Y).</param>
        /// <param name="fireForward">Output normalized fire direction on XZ plane.</param>
        /// <returns>False if the computed forward vector degenerates to zero length.</returns>
        [BurstCompile]
        public static bool TryResolve(
            in LocalTransform shipTransform,
            in ShipWeaponMountElement mount,
            out float3 fireOrigin,
            out float3 fireForward)
        {
            fireOrigin = float3.zero;
            fireForward = new float3(0f, 0f, 1f);

            // --- Local mount forward, flattened to XZ plane ---
            // [TITAN-ORBIT] Top-down shooter — ignore vertical aim component.
            float3 localFwd = math.mul(mount.LocalRotation, new float3(0f, 0f, 1f));
            localFwd.y = 0f;
            if (math.lengthsq(localFwd) < 0.0001f)
                localFwd = new float3(0f, 0f, 1f);
            else
                localFwd = math.normalize(localFwd);

            // --- Prefab-local → presentation world (match hybrid hull + wing beams) ---
            // [TITAN-ORBIT] Chassis Weapon children bake at full prefab size (e.g. localX ±4.28).
            // Hybrid ship proxies draw at ShipPresentationScale (~0.155). Without this multiply,
            // server bullets spawned ~4u beside the visible hull while client tracers used live
            // GO muzzles on the scaled mesh — player had to aim ~20° off to land hits.
            float ecsScale = math.max(0.25f, shipTransform.Scale);
            // Pivot plus the cannon tip, swung by the live turret yaw. Regular mounts
            // leave MuzzleTipLocal at zero and stay on the baked muzzle.
            float3 localMuzzle = mount.LocalPosition;
            if (math.lengthsq(mount.MuzzleTipLocal) > 1e-8f)
                localMuzzle += math.mul(mount.LocalRotation, mount.MuzzleTipLocal);
            float3 presentationLocal =
                localMuzzle * (BodyCollisionMath.ShipPresentationScale * ecsScale);
            fireOrigin = shipTransform.Position + math.rotate(shipTransform.Rotation, presentationLocal);

            // --- Hull-relative cannon forward ---
            // [TITAN-ORBIT] Legacy Starship convention: hullRot * flatten(Inverse(hullRot) * weaponWorldForward)
            float3 cannonFwd = math.rotate(shipTransform.Rotation, localFwd);
            cannonFwd.y = 0f;
            if (math.lengthsq(cannonFwd) < 0.0001f)
                cannonFwd = math.rotate(shipTransform.Rotation, new float3(0f, 0f, 1f));
            cannonFwd = math.normalize(cannonFwd);

            // --- Apply authored yaw offset for angled cannons ---
            float angleRad = math.radians(mount.DirectionAngleDeg);
            float3 cannonRight = math.normalize(math.cross(new float3(0f, 1f, 0f), cannonFwd));
            fireForward = math.normalize(cannonFwd * math.cos(angleRad) + cannonRight * math.sin(angleRad));
            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                return false;
            fireForward = math.normalize(fireForward);
            return true;
        }
    }
}

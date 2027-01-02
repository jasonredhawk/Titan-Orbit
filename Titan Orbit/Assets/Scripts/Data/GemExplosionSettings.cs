using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// [UNITY] Designer-tunable asteroid gem burst and gem lifetime.
    /// Asteroid respawn delay lives on <see cref="AsteroidSettings.RespawnDelaySeconds"/>.
    /// Sole asset: <c>Assets/Resources/GemExplosionSettings.asset</c> (Create via Assets → Create →
    /// Titan Orbit → Gem Explosion Settings, or TitanOrbit → Create Gem Explosion Settings Asset).
    /// Loaded at play by <see cref="Game.GemExplosionSettingsLoader"/> via <c>Resources.Load</c>
    /// so Editor and player builds share one file — no Data/ duplicate.
    /// Defaults match the mature NGO-era feel (speed ~2.2, drag 0.5, tumble ±1.5,
    /// gem lifetime 20s with 3s shrink). Asteroid respawn wait is on AsteroidSettings.
    /// </summary>
    [CreateAssetMenu(
        fileName = "GemExplosionSettings",
        menuName = "Titan Orbit/Gem Explosion Settings",
        order = 52)]
    public class GemExplosionSettings : ScriptableObject
    {
        [Header("Gem count (asteroid destroy)")]
        [Tooltip("Minimum gems spawned when an asteroid is destroyed (clamped by remaining value).")]
        [Range(1, 10)]
        public int MinGemCount = 1;

        [Tooltip("Maximum gems spawned when an asteroid is destroyed (clamped by remaining value). Client visuals rent from GemVisualPool (prewarm 32) — keep near 1–3 for gameplay density; pool grows if dumps exceed idle stock.")]
        [Range(1, 10)]
        public int MaxGemCount = 3;

        [Tooltip("Max value per spawned gem entity. Default 88 = full chromatic piano (value 1..88, white + black keys). Larger leftover dumps spawn more gems so each piece stays on the audible ladder.")]
        [Min(1f)]
        public float MaxGemUnitValue = 88f;

        [Header("Burst launch (original NGO GemSpawner)")]
        [Tooltip("Base outward speed in world units/sec. Scene-tuned original was often 1.5; code default 2.2.")]
        [Min(0.1f)]
        public float AsteroidExplosionSpeed = 2.2f;

        [Tooltip("Legacy. Burst gems spawn at the asteroid or ship center and fly out on AsteroidExplosionSpeed. This radius is no longer a spawn offset.")]
        [Min(0f)]
        public float AsteroidExplosionRadius = 1.4f;

        [Tooltip("Random multiplier min on explosion speed (original Random.Range 0.45–1).")]
        [Range(0.05f, 1f)]
        public float SpeedRandomMin = 0.45f;

        [Tooltip("Random multiplier max on explosion speed.")]
        [Range(0.05f, 2f)]
        public float SpeedRandomMax = 1f;

        [Header("Slowdown (original Gem.slowdownDrag → Rigidbody.linearDamping)")]
        [Tooltip("Linear damping per second — original Gem used 0.5 on Rigidbody.linearDamping.")]
        [Min(0f)]
        public float LinearDamping = 0.5f;

        [Tooltip("When speed falls below this, gem stops (original stopSpeedThreshold 0.05).")]
        [Min(0f)]
        public float StopSpeedThreshold = 0.05f;

        [Header("Tumble (original GemSpawner angularVelocity)")]
        [Tooltip("Random angular speed range per axis in rad/s (original ±1.5).")]
        [Min(0f)]
        public float AngularSpeedMax = 1.5f;

        [Tooltip("Angular damping per second (prefab angular damping was ~0.05 — keep light).")]
        [Min(0f)]
        public float AngularDamping = 0.05f;

        [Header("Mining nugget (non-burst)")]
        [Tooltip("Small outward kick when mining spawns a gem chunk (not asteroid destroy).")]
        [Min(0f)]
        public float MiningNudgeSpeedMin = 0.4f;

        [Min(0f)]
        public float MiningNudgeSpeedMax = 0.9f;

        [Header("Asteroid respawn grow-in")]
        [Tooltip(
            "Seconds the respawned rock grows from a pebble to full size. The server also sends " +
            "the respawn RPC this far before Instantiates so the mesh is on screen before the " +
            "hull can shove a ship. 0.55–0.85 is quick but visible. Values below 0.05 (unset " +
            "legacy assets) fall back to 0.7.")]
        [Min(0f)]
        public float AsteroidRespawnGrowInSeconds = 0.7f;

        [Header("Gem lifetime (original Gem.lifetimeSeconds / shrinkDuration)")]
        [Tooltip("Seconds before an uncollected gem despawns on the server (original 20).")]
        [Min(1f)]
        public float GemLifetimeSeconds = 20f;

        [Tooltip("Last seconds of life: visual scale shrinks to zero (original 3). Presentation only.")]
        [Min(0f)]
        public float GemShrinkDurationSeconds = 3f;

        [Header("Damage expulsion power")]
        [Tooltip(
            "Launch speed in world units per second when cargo spills from the lightest hit " +
            "(intensity 0: a grind chip) on a hull of Damage Expel Reference Hull Radius. " +
            "Bigger hulls throw proportionally farther. Heavier hits blend toward Damage " +
            "Expulsion Power Max. Asteroid bursts and the V key do not use this.")]
        [Min(0f)]
        public float DamageExpelPowerMin = 0.4f;

        [Tooltip(
            "Launch speed in world units per second when cargo spills from the heaviest hit " +
            "(intensity 1: a heavy ram) on a hull of Damage Expel Reference Hull Radius. " +
            "A bullet in the middle of the range lands halfway between Min and Max.")]
        [Min(0f)]
        public float DamageExpelPowerMax = 1.9f;

        [Tooltip(
            "Hull collider radius (world units) that launches at exactly Damage Expulsion Power " +
            "Min / Max. Spill distance scales with hull radius / this, so a hull twice as wide " +
            "throws its cargo twice as far. 1 is a typical level-1 hull, level 6 is about 1.8. " +
            "Lower = every ship spills farther. 0 falls back to 1.")]
        [Min(0f)]
        public float DamageExpelReferenceHullRadius = 1f;

        [Tooltip(
            "Hull radius (world units) every Titan uses for spill distance in place of its real " +
            "collider, which runs up to 5 and threw cargo across the screen. 2 is one step above " +
            "a typical level-6 hull, so a Titan spills like a level 7. Lower = Titans spill " +
            "closer. Under about 1.9 the longest Titans can scoop their own gems again. " +
            "0 falls back to 2.")]
        [Min(0f)]
        public float DamageExpelTitanHullRadius = 2f;

        [Header("Cargo dump power (V)")]
        [Tooltip(
            "Speed added along the nose, in world units per second, when the player dumps cargo. " +
            "This kick is the same while the ship is stopped and while it is moving. " +
            "The gem also keeps the ship's velocity at the moment of release. 0 falls back to 8.")]
        [Min(0f)]
        public float VoluntaryExpelPower = 8f;

        [Header("Damage expulsion (ship cargo spill)")]
        [Tooltip(
            "Seconds after a ship spills gems before THAT ship may tractor or absorb them. " +
            "That ship sees the crystal white until this elapses. Other ships can take them " +
            "immediately and see the normal tint. Covers grind-to-zero cargo dumps that " +
            "spawn inside the hull. 0 = no penalty.")]
        [Min(0f)]
        public float SelfPickupBlockSeconds = 3f;

        [Header("Asteroid destroy first dibs")]
        [Tooltip(
            "Seconds after an asteroid bursts its gems during which only the ship that " +
            "dealt the most health damage to that rock may tractor or absorb them. " +
            "Other ships see a white crystal and cannot pull. After this, any ship may pull " +
            "and the crystal returns to its tint. Mining chips and cargo spills are not reserved. " +
            "Values at or below 0 fall back to 4.")]
        [Min(0f)]
        public float DestroyClaimExclusiveSeconds = 4f;

        /// <summary>Clamps min/max so Max ≥ Min and both stay in 1–10; keeps unit value ≥ 1.</summary>
        public void ClampCounts()
        {
            MinGemCount = Mathf.Clamp(MinGemCount, 1, 10);
            MaxGemCount = Mathf.Clamp(MaxGemCount, 1, 10);
            if (MaxGemCount < MinGemCount)
                MaxGemCount = MinGemCount;
            // [TITAN-ORBIT] Piano-width default is 88 (chromatic); never allow a zero/negative unit cap.
            MaxGemUnitValue = Mathf.Max(1f, MaxGemUnitValue);
            if (SpeedRandomMax < SpeedRandomMin)
                SpeedRandomMax = SpeedRandomMin;
            // Old GemExplosionSettings.asset files lack this field → Unity deserializes 0
            // and would skip the grow / telegraph (invisible shove, then pop).
            if (AsteroidRespawnGrowInSeconds < 0.05f)
                AsteroidRespawnGrowInSeconds = 0.7f;
            GemLifetimeSeconds = Mathf.Max(1f, GemLifetimeSeconds);
            GemShrinkDurationSeconds = Mathf.Max(0f, GemShrinkDurationSeconds);
            if (GemShrinkDurationSeconds > GemLifetimeSeconds)
                GemShrinkDurationSeconds = GemLifetimeSeconds;
            SelfPickupBlockSeconds = Mathf.Max(0f, SelfPickupBlockSeconds);
            // Old assets omit these and deserialize 0. 0 max means the current spill feel.
            if (DamageExpelPowerMax <= 0f)
            {
                DamageExpelPowerMin = 0.4f;
                DamageExpelPowerMax = 1.9f;
            }

            DamageExpelPowerMin = Mathf.Max(0f, DamageExpelPowerMin);
            DamageExpelPowerMax = Mathf.Max(DamageExpelPowerMin, DamageExpelPowerMax);
            if (DamageExpelReferenceHullRadius <= 0f)
                DamageExpelReferenceHullRadius = 1f;
            if (DamageExpelTitanHullRadius <= 0f)
                DamageExpelTitanHullRadius = 2f;
            if (VoluntaryExpelPower <= 0f)
                VoluntaryExpelPower = 8f;
            // Old assets omit this field and deserialize 0. 0 means the four-second window.
            if (DestroyClaimExclusiveSeconds <= 0f)
                DestroyClaimExclusiveSeconds = 4f;
        }

        void OnValidate() => ClampCounts();
    }
}

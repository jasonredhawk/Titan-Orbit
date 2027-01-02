using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// [UNITY] Designer-tunable bullet recoil and impact. Each spawned shot shoves the
    /// firing hull opposite that bullet's muzzle direction, and the ship it hits along the
    /// bullet's travel. Both grow with the shot's damage and shrink with the pushed ship's
    /// mass (hull mass from stats + cargo).
    /// Sole asset: <c>Assets/Resources/ShipBulletRecoilSettings.asset</c>
    /// (Create via Assets → Create → Titan Orbit → Ship Bullet Recoil Settings).
    /// Loaded at play by <see cref="Game.ShipBulletRecoilSettingsLoader"/> via
    /// <c>Resources.Load</c> so Editor, player, and headless server share one file.
    /// </summary>
    [CreateAssetMenu(
        fileName = "ShipBulletRecoilSettings",
        menuName = "Titan Orbit/Ship Bullet Recoil Settings",
        order = 55)]
    public class ShipBulletRecoilSettings : ScriptableObject
    {
        /// <summary>
        /// Master switch. Off leaves flight unchanged so designers can A/B the kick.
        /// </summary>
        [Header("Strength")]
        [Tooltip("When off, bullets deal damage as usual and do not shove the firing ship or the ship they hit.")]
        public bool Enabled = true;

        /// <summary>
        /// Velocity change (world units/sec) per point of bullet damage, before mass divide.
        /// Stock 8-damage shot at mass 1 with 0.25 kicks 2 u/s opposite the muzzle.
        /// </summary>
        [Tooltip(
            "Recoil speed per damage point, before dividing by ship mass. " +
            "0.25 means an 8-damage bullet on a mass-1 hull kicks 2 units/sec opposite the shot. " +
            "Heavier hulls and cargo shrink the same shot. 0 disables the shove.")]
        [Min(0f)]
        public float ImpulsePerDamage = 0.25f;

        /// <summary>
        /// Impact push on the ship a bullet hits, as a multiple of <see cref="ImpulsePerDamage"/>.
        /// ImpulsePerDamage 3 with 2 here pushes the hit ship with 6 per damage point.
        /// </summary>
        [Tooltip(
            "How hard a bullet pushes the ship it hits, as a multiple of Impulse Per Damage. " +
            "2 means the hit ship takes twice the shove the shooter felt (3 recoil = 6 impact), " +
            "before dividing by the hit ship's own mass. 0 turns off the impact push only.")]
        [Min(0f)]
        public float ImpactImpulseMultiplier = 2f;

        /// <summary>
        /// Optional cap on one shot's speed change after the mass divide.
        /// 0 = no cap (mass alone limits a huge sniper bolt). The impact cap is this
        /// value times <see cref="ImpactImpulseMultiplier"/>.
        /// </summary>
        [Tooltip(
            "Max speed change from one bullet after mass divide, in world units/sec. " +
            "0 = no cap. Raise ImpulsePerDamage first; use this only if a high-damage barrel " +
            "launches a light hull. The ship that gets hit is capped at this times " +
            "Impact Impulse Multiplier.")]
        [Min(0f)]
        public float MaxDeltaVPerShot = 0f;

        /// <summary>
        /// How long a hit keeps pushing the ship, in seconds. The push fades smoothly and moves
        /// the hull its starting speed times this in total, whatever the engines are doing.
        /// </summary>
        [Tooltip(
            "How long a bullet's push lasts on the ship it hits. Each hit moves the ship " +
            "(push speed x this) in total. 1 means a 2 units/sec push slides it 2 units. " +
            "Engines, brakes and top speed do not cancel it.")]
        [Min(0.05f)]
        public float PushFadeSeconds = 1f;

        /// <summary>
        /// Keeps Inspector numbers legal after an edit. Impulse, impact multiplier, and cap
        /// stay free-range above zero so 0 can mute a push without a code change.
        /// </summary>
        public void ClampValues()
        {
            // --- Sanitize designer fields ---
            // [TITAN-ORBIT] 0 is a legal mute. Negative values would pull the ship forward.
            ImpulsePerDamage = Mathf.Max(0f, ImpulsePerDamage);
            ImpactImpulseMultiplier = Mathf.Max(0f, ImpactImpulseMultiplier);
            MaxDeltaVPerShot = Mathf.Max(0f, MaxDeltaVPerShot);
            PushFadeSeconds = Mathf.Max(0.05f, PushFadeSeconds);
        }

        /// <summary>[UNITY] Inspector edit — keep authored values legal.</summary>
        void OnValidate() => ClampValues();
    }
}

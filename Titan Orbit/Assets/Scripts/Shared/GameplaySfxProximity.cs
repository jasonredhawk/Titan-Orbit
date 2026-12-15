using TitanOrbit.Generation;
using TitanOrbit.Shared;
using Unity.Mathematics;
using UnityEngine;

namespace TitanOrbit.Audio
{
    /// <summary>
    /// Loudness for world SFX around the local ship. The map is a torus, and the
    /// shared <see cref="AudioManager"/> sources are not placed in the world, so
    /// Unity spatial blend cannot hear "nearby" correctly.
    /// Full volume inside <see cref="FullVolumeRange"/>, then a linear falloff to
    /// silence at <see cref="HearRange"/> (same distances as remote hull-collision
    /// one-shots). Your own guns sit on the ship, so they
    /// stay full volume. A fight on the other side of the map stays silent.
    /// </summary>
    public static class GameplaySfxProximity
    {
        /// <summary>Toroidal XZ distance that still plays at full volume.</summary>
        public const float FullVolumeRange = 18f;

        /// <summary>Beyond this toroidal XZ distance the event is silent.</summary>
        public const float HearRange = 48f;

        /// <summary>
        /// 1 next to the local ship, 0 at and beyond <see cref="HearRange"/>.
        /// Returns 1 when the ship pose or map size is not ready yet so boot
        /// frames are not muted before a listener exists.
        /// Vector3 only — a public <c>float3</c> overload forces every caller,
        /// including assemblies that do not reference Mathematics, to take that dependency.
        /// </summary>
        public static float VolumeAt(Vector3 worldPosition) =>
            VolumeAt(new float3(worldPosition.x, worldPosition.y, worldPosition.z));

        static float VolumeAt(float3 worldPosition)
        {
            if (!TryGetListener(out float3 listener))
                return 1f;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return 1f;

            float dist = ToroidalMapEcs.ToroidalDistance(listener, worldPosition, mapW, mapH);
            if (dist >= HearRange)
                return 0f;
            if (dist <= FullVolumeRange)
                return 1f;
            return 1f - (dist - FullVolumeRange) / (HearRange - FullVolumeRange);
        }

        /// <summary>
        /// Bullet muzzle, tracer, and impact loudness. Your own guns are passed in as 1
        /// by the shooter. Remote shots are full only beside the local ship, then drop
        /// off across the inner half of the view and are silent at the outer view and
        /// anywhere off screen. The shared <see cref="HearRange"/> (48) was still loud
        /// for AI that the camera cannot see.
        /// </summary>
        public static float BulletVolumeAt(Vector3 worldPosition)
        {
            Camera cam = Camera.main;
            if (cam == null || !TryGetListener(out float3 listener))
                return CloseWorldFallback(worldPosition);

            Vector3 shotVp = cam.WorldToViewportPoint(worldPosition);
            if (shotVp.z <= 0.01f || shotVp.x < 0f || shotVp.x > 1f || shotVp.y < 0f || shotVp.y > 1f)
                return 0f;

            Vector3 shipVp = cam.WorldToViewportPoint(new Vector3(listener.x, worldPosition.y, listener.z));
            float dx = shotVp.x - shipVp.x;
            float dy = shotVp.y - shipVp.y;
            // 0 on the local ship, 1 at half a screen away (the view edge when the ship is centered).
            float fromShip = Mathf.Sqrt(dx * dx + dy * dy) / 0.5f;

            const float fullUntil = 0.22f;
            const float silentAt = 0.58f;
            if (fromShip <= fullUntil)
                return 1f;
            if (fromShip >= silentAt)
                return 0f;

            float t = (fromShip - fullUntil) / (silentAt - fullUntil);
            float remain = 1f - t;
            return remain * remain;
        }

        /// <summary>
        /// Used before the gameplay camera exists. A short bubble, not the 48u map hear range.
        /// </summary>
        static float CloseWorldFallback(Vector3 worldPosition)
        {
            if (!TryGetListener(out float3 listener))
                return 1f;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return 1f;

            float dist = ToroidalMapEcs.ToroidalDistance(
                listener,
                new float3(worldPosition.x, 0f, worldPosition.z),
                mapW,
                mapH);
            const float full = 5f;
            const float silent = 12f;
            if (dist <= full)
                return 1f;
            if (dist >= silent)
                return 0f;
            float t = (dist - full) / (silent - full);
            float remain = 1f - t;
            return remain * remain;
        }

        /// <summary>
        /// Scales every <see cref="AudioSource"/> on a pooled muzzle, tracer, or
        /// impact. Authored volume is captured once so a far mute does not stick
        /// when the shell is reused next to the player.
        /// </summary>
        public static void Apply(GameObject root, Vector3 worldPosition)
        {
            if (root == null)
                return;

            float hear = VolumeAt(worldPosition);
            AudioSource[] sources = root.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < sources.Length; i++)
                Apply(sources[i], hear);
        }

        /// <summary>
        /// Retunes a muzzle, tracer, or impact source for this shot.
        /// Stock pitch stays the prefab's authored value (laser bolts are 1.35).
        /// <paramref name="pitchRatio"/> is fire-power piano ÷ the weapon root, so a
        /// fully upgraded gun drops a fifth instead of replacing that mix.
        /// Forces 2D: these Sci-Fi sources use log rolloff with a 2u minimum, and the
        /// camera sits ~21u up, which was cutting your own guns to about a tenth.
        /// Hear range still fades a fight across the map.
        /// <paramref name="shootMix"/> is the inspector Shoot Volume. This type lives in
        /// Shared, so the caller (which can see <c>AudioManager</c>) passes it in.
        /// </summary>
        public static void Retune(AudioSource source, float pitchRatio, float hear, bool applyHear, float shootMix = 1f)
        {
            if (source == null)
                return;

            SfxAuthoredVolume authored = EnsureAuthored(source);
            float ratio = pitchRatio > 0f ? pitchRatio : 1f;
            source.pitch = Mathf.Clamp(authored.BasePitch * ratio, 0.01f, 3f);
            source.spatialBlend = 0f;
            source.dopplerLevel = 0f;
            // Authored prefab volume is 1. That sat several times above gems and
            // collisions once these sources played in 2D.
            float mix = Mathf.Max(0f, shootMix);
            if (applyHear)
                Apply(source, hear * mix);
            else if (mix < 0.999f)
                source.volume = authored.BaseVolume * mix;
        }

        /// <summary>
        /// Sets <paramref name="source"/> to its authored volume times <paramref name="hear"/>.
        /// A hear of 0 mutes and stops so PlayOnAwake on a distant rent does not leak.
        /// </summary>
        public static void Apply(AudioSource source, float hear)
        {
            if (source == null)
                return;

            SfxAuthoredVolume authored = EnsureAuthored(source);

            if (hear <= 0.001f)
            {
                source.volume = 0f;
                source.mute = true;
                if (source.isPlaying)
                    source.Stop();
                return;
            }

            source.mute = false;
            source.volume = authored.BaseVolume * hear;
        }

        /// <summary>
        /// Local ship presentation pose, then the gameplay camera XZ when the ship
        /// is gone (death cinematic). Y is ignored — hear range is on the torus.
        /// </summary>
        static bool TryGetListener(out float3 listener)
        {
            if (ShipDisplayPose.HasLocalPose)
            {
                Vector3 p = ShipDisplayPose.LocalPosition;
                listener = new float3(p.x, 0f, p.z);
                return true;
            }

            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector3 p = cam.transform.position;
                listener = new float3(p.x, 0f, p.z);
                return true;
            }

            listener = default;
            return false;
        }

        /// <summary>
        /// Remembers prefab volume and pitch the first time a pooled source is heard.
        /// Later shots must not recapture — pitch and volume have already been scaled.
        /// </summary>
        static SfxAuthoredVolume EnsureAuthored(AudioSource source)
        {
            SfxAuthoredVolume authored = source.GetComponent<SfxAuthoredVolume>();
            if (authored == null)
            {
                authored = source.gameObject.AddComponent<SfxAuthoredVolume>();
                authored.BaseVolume = source.volume;
                authored.BasePitch = source.pitch > 0.01f ? source.pitch : 1f;
                return authored;
            }

            if (authored.BasePitch <= 0.01f)
                authored.BasePitch = source.pitch > 0.01f ? source.pitch : 1f;
            return authored;
        }
    }

    /// <summary>Remembers a pooled source's prefab volume across hear-range mutes.</summary>
    [DisallowMultipleComponent]
    sealed class SfxAuthoredVolume : MonoBehaviour
    {
        public float BaseVolume = 1f;

        /// <summary>Prefab <see cref="AudioSource.pitch"/> before fire-power scaling.</summary>
        public float BasePitch;
    }
}

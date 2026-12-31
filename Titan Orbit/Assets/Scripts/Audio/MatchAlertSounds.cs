using UnityEngine;

namespace TitanOrbit.Audio
{
    /// <summary>
    /// The clips behind match news: the capital siren, a broken link, and a capital falling.
    /// <para>
    /// [UNITY] A ScriptableObject in <c>Assets/Resources</c>, so a sound can be swapped by dragging a new
    /// clip onto the asset, with no scene or code change. Every clip is one the project already had.
    /// An empty slot is simply silent. Played by <see cref="AudioManager"/>.
    /// </para>
    /// </summary>
    [CreateAssetMenu(menuName = "Titan Orbit/Match Alert Sounds", fileName = "MatchAlertSounds")]
    public sealed class MatchAlertSounds : ScriptableObject
    {
        /// <summary>File name in a Resources folder, without the extension.</summary>
        public const string ResourceName = "MatchAlertSounds";

        [Tooltip("One steady tone. The siren plays it high and low in turn, so pick something short and clean.")]
        public AudioClip sirenTone;

        [Range(0f, 1f)] public float sirenVolume = 0.55f;

        [Tooltip("Falling tone when a planet loses troops because a link broke.")]
        public AudioClip linkLost;

        [Range(0f, 1f)] public float linkLostVolume = 0.6f;

        [Tooltip("Your own capital was captured.")]
        public AudioClip ownCapitalFell;

        [Range(0f, 1f)] public float ownCapitalFellVolume = 0.9f;

        [Tooltip("Another team's capital was captured.")]
        public AudioClip otherCapitalFell;

        [Range(0f, 1f)] public float otherCapitalFellVolume = 0.7f;

        [Tooltip("Volume of the notes that play when planets link. The notes use the gem piano clip.")]
        [Range(0f, 1f)] public float planetNoteVolume = 0.4f;

        static MatchAlertSounds s_Loaded;

        /// <summary>Loads the asset once and keeps it. Null when the asset was deleted.</summary>
        public static MatchAlertSounds Load()
        {
            if (s_Loaded == null)
                s_Loaded = Resources.Load<MatchAlertSounds>(ResourceName);
            return s_Loaded;
        }
    }
}

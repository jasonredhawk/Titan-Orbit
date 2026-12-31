using System.Collections;
using UnityEngine;
using UnityEngine.Audio;

namespace TitanOrbit.Audio
{
    /// <summary>
    /// Central client audio hub for music and gameplay SFX.
    /// Owns pooled <see cref="AudioSource"/>s for weapons (32), gems (16), and impacts (24)
    /// so overlapping one-shots can use different pitches without fighting a single source.
    /// Unity real voices are 64 in Project Settings so a MEGA volley is not virtualized away.
    /// Gem deposit/collect, bullet muzzle/projectile/impact, and hull ram/grind share
    /// <see cref="GemMusicalPitch"/> (chromatic 88-key piano). Gems key off cargo value;
    /// bullets key off Extra Level fire power after <see cref="GemMusicalPitch.FirePowerToPianoAmount"/>
    /// (each gun / cannon / rocket / sniper uses its authored base as top C) and volume via
    /// <see cref="GemMusicalPitch.FirePowerToShootVolumeScale"/> (one clip, louder
    /// heavy shots — not a per-weapon-type mixer); collisions key off ram-grind damage via
    /// <see cref="ResolveFirePowerPitch"/>.
    /// Multi-gem collect batches play a C-major chord via <see cref="GemChordValues"/>.
    /// Singleton with DontDestroyOnLoad — UI and hybrid presenters call into <see cref="Instance"/>.
    /// </summary>
    public class AudioManager : MonoBehaviour
    {
        /// <summary>Scene-wide singleton set in Awake; null after teardown / duplicate destroy.</summary>
        public static AudioManager Instance { get; private set; }

        [Header("Audio Mixer")]
        [SerializeField] private AudioMixer audioMixer;
        [SerializeField] private AudioMixerGroup musicGroup;
        [SerializeField] private AudioMixerGroup sfxGroup;

        [Header("Audio Sources")]
        [SerializeField] private AudioSource musicSource;
        [SerializeField] private AudioSource sfxSource;
        [Tooltip("Optional pool for weapon fire (one sound per cannon with different pitch). If empty, created at runtime.")]
        [SerializeField] private AudioSource[] weaponSoundSources;
        private int nextWeaponSoundIndex;
        [Tooltip("Optional pool for value-based gem sounds (pickup/deposit) with varying pitch.")]
        [SerializeField] private AudioSource[] gemSoundSources;
        private int nextGemSoundIndex;
        [Tooltip("Optional pool for value-based impact sounds with varying pitch.")]
        [SerializeField] private AudioSource[] impactSoundSources;
        private int nextImpactSoundIndex;

        /// <summary>
        /// Concurrent weapon-fire voices. MEGA hulls can volley 8–32 mounts in one
        /// tick — the old 6-source pool reused a source that was still playing,
        /// which snapped pitch and ate the cannon one-shot.
        /// </summary>
        private const int WEAPON_SOUND_POOL_SIZE = 32;
        /// <summary>Collect chords plus overlapping sequential pickups.</summary>
        private const int GEM_SOUND_POOL_SIZE = 16;
        /// <summary>Clustered Titan / multi-gun impacts in the same frame.</summary>
        private const int IMPACT_SOUND_POOL_SIZE = 24;
        private const float IMPACT_PITCH_MIN = 0.3f;
        private const float IMPACT_PITCH_MAX = 2.4f;
        /// <summary>Unity AudioClip pitch usable range (safety clamp after piano resolve).</summary>
        private const float UnityPitchMin = 0.01f;
        private const float UnityPitchMax = 3f;

        [Header("Audio Clips")]
        [SerializeField] private AudioClip backgroundMusic;
        [Tooltip("Weapon fire (one shot per cannon, pitch follows fire-power piano). Assign e.g. laser_01 from ShootingSound folder.")]
        [SerializeField] private AudioClip shootSound;
        [Tooltip("Collision and impact (ship-asteroid, bullet hit). Assign cannon_01 from ShootingSound folder.")]
        [SerializeField] private AudioClip impactSound;
        [Tooltip("Asteroid collision impact. Falls back to Impact Sound when unassigned.")]
        [SerializeField] private AudioClip asteroidCollisionSound;
        [Tooltip("Ship-to-ship collision impact. Falls back to Impact Sound when unassigned.")]
        [SerializeField] private AudioClip shipCollisionSound;
        [Tooltip("Regular gem pickup (red crystals). Team and commander clips fall back to this when unassigned.")]
        [SerializeField] private AudioClip gemCollectSound;
        [Tooltip("Team gem pickup (yellow territory bonus).")]
        [SerializeField] private AudioClip gemTeamCollectSound;
        [Tooltip("Commander top-miner gem pickup (blue crystals).")]
        [SerializeField] private AudioClip gemCommanderCollectSound;
        [Tooltip("Troop transfer SFX used for both loading and unloading.")]
        [SerializeField] private AudioClip peopleTransferSound;
        [SerializeField] private AudioClip miningSound;
        [SerializeField] private AudioClip captureSound;
        [Tooltip("Large boom when the ship (or other) explosion VFX spawns.")]
        [SerializeField] private AudioClip explosionSound;
        [Tooltip("Hull break / death sting when a ship is destroyed (plays with breakup VFX).")]
        [SerializeField] private AudioClip shipDeathSound;
        [SerializeField] private AudioClip upgradeSound;

        [Header("Settings")]
        [SerializeField] private float musicVolume = 0.7f;
        [SerializeField] private float sfxVolume = 1f;
        [Header("SFX Mix")]
        [Tooltip("Gun and cannon zap, and the prefab whoosh that shares this level. Kept near gem and collision mix so a volley does not bury them.")]
        [SerializeField] private float shootVolume = 0.32f;
        [Tooltip("Extra PlayOneShot multiplier at high fire power (~50, Titan cannons). Everyday guns stay at Shoot Volume.")]
        [SerializeField] private float heavyShootVolumeMul = 1.6f;
        [SerializeField] private float impactVolume = 1f;
        [SerializeField] private float asteroidCollisionVolume = 1f;
        [SerializeField] private float shipCollisionVolume = 1f;
        [SerializeField] private float gemVolume = 1f;
        [SerializeField] private float peopleVolume = 1f;
        [SerializeField] private float miningVolume = 1f;
        [SerializeField] private float captureVolume = 1f;
        [SerializeField] private float explosionVolume = 1f;
        [SerializeField] private float shipDeathVolume = 1f;
        [SerializeField] private float upgradeVolume = 1f;
        [SerializeField] private bool playMusicOnStart = true;

        [Header("Pitch ranges (SFX)")]
        [Tooltip("Pitch floor for very low fire-power piano keys. Shift this by the SAME factor as Weapon Pitch Max so chromatic intervals stay true.")]
        [SerializeField] private float weaponPitchMin = 0.01f;
        [Tooltip("Pitch at fire power 1 (highest C / ET root). Fire power 13 = this÷2 (one octave). Same piano as gems.")]
        [SerializeField] private float weaponPitchMax = 1f;
        [Tooltip("Pitch floor for very low piano keys. Shift this by the SAME factor as Gem Pitch Max (e.g. both ×1.5) so chromatic intervals stay true.")]
        [SerializeField] private float gemPitchMin = 0.15f;
        [Tooltip("Pitch at gem value 1 (highest C / ET root). Value 13 = this÷2 (one octave). Unity AudioClip clamps at 3 — default is that ceiling.")]
        [SerializeField] private float gemPitchMax = 3f;
        [Tooltip("Troop load/unload pitch clamp after base pitch and amount offset.")]
        [SerializeField] private float peoplePitchMin = 0.01f;
        [SerializeField] private float peoplePitchMax = 1f;

        private void Awake()
        {
            // --- Unity lifecycle ---
            if (Instance == null)
            {
                Instance = this;
                DontDestroyOnLoad(gameObject);
            }
            else
            {
                Destroy(gameObject);
            }
        }

        private void Start()
        {
            // --- Unity lifecycle ---
            if (musicSource == null)
            {
                musicSource = gameObject.AddComponent<AudioSource>();
                musicSource.loop = true;
                musicSource.outputAudioMixerGroup = musicGroup;
            }

            if (sfxSource == null)
            {
                sfxSource = gameObject.AddComponent<AudioSource>();
                sfxSource.outputAudioMixerGroup = sfxGroup;
            }

            EnsureWeaponSoundPool();
            EnsureGemSoundPool();
            EnsureImpactSoundPool();

            if (playMusicOnStart && backgroundMusic != null)
            {
                PlayBackgroundMusic();
            }
        }

        public void PlayBackgroundMusic()
        {
            // --- PlayBackgroundMusic ---
            if (musicSource != null && backgroundMusic != null)
            {
                musicSource.clip = backgroundMusic;
                musicSource.volume = musicVolume;
                musicSource.Play();
            }
        }

        public void PlayShootSound()
        {
            PlaySFX(shootSound, shootVolume);
        }

        /// <summary>
        /// Maps a piano amount onto the same chromatic ladder as gems
        /// (<see cref="GemMusicalPitch"/>). Amount 1 = <see cref="weaponPitchMax"/>;
        /// each +1 step is one semitone down. <see cref="weaponPitchMin"/> is a floor only.
        /// Weapon / bullet callers pass
        /// <see cref="GemMusicalPitch.FirePowerToPianoAmount"/> first (per-weapon
        /// Extra Level piano). Ram/grind already compresses via
        /// <c>CollisionSfxPianoAmount</c> before this.
        /// </summary>
        /// <param name="firePower">Piano amount from <see cref="GemMusicalPitch.FirePowerToPianoAmount"/>.</param>
        public float ResolveFirePowerPitch(float firePower)
        {
            return GemMusicalPitch.ResolvePitch(firePower, weaponPitchMax, weaponPitchMin);
        }

        /// <summary>
        /// Pitch at piano amount 1. Prefab clips scale around their authored pitch
        /// by <c>resolved / this</c> so a stock laser stays at the pitch it was mixed for.
        /// </summary>
        public float WeaponPitchRoot => Mathf.Max(0.01f, weaponPitchMax);

        /// <summary>
        /// Inspector shoot level. Prefab muzzle, tracer, and impact clips use this
        /// too, so the whoosh stays at the same mix as the zap.
        /// </summary>
        public float WeaponShootMix => Mathf.Max(0f, shootVolume);

        /// <summary>
        /// Extra PlayOneShot scale for this fire power. Guns stay at 1;
        /// Titan / high-FP cannons rise toward <see cref="heavyShootVolumeMul"/>.
        /// There is no separate cannon clip or weapon-type mixer.
        /// </summary>
        /// <param name="firePower">Per-shot damage (same value used for pitch).</param>
        public float ResolveFirePowerShootVolumeScale(float firePower)
        {
            return GemMusicalPitch.FirePowerToShootVolumeScale(firePower, heavyShootVolumeMul);
        }

        /// <summary>
        /// Play weapon fire sound at a resolved pitch (typically
        /// <see cref="ResolveFirePowerPitch"/>). Call once per cannon that fired.
        /// <paramref name="volumeScale"/> is the fire-power loudness boost
        /// (1 = everyday gun, ~3 = Titan cannon) on top of <see cref="shootVolume"/>.
        /// </summary>
        /// <param name="pitch">Pitch multiplier. Safety-clamped to Unity's 0.01–3 range.</param>
        /// <param name="volumeScale">Fire-power volume multiplier. 1 leaves the mix unchanged.</param>
        public void PlayWeaponShootSound(float pitch, float volumeScale = 1f)
        {
            // --- PlayWeaponShootSound ---
            if (shootSound == null) return;
            EnsureWeaponSoundPool();
            float volume = GetSFXVolume(shootVolume * Mathf.Max(0f, volumeScale));
            // Far shots pass a hear-range scale of 0 — do not burn a pool voice.
            if (volume <= 0.001f)
                return;
            if (weaponSoundSources == null || weaponSoundSources.Length == 0)
            {
                PlaySFX(shootSound, shootVolume * Mathf.Max(0f, volumeScale));
                return;
            }
            float p = Mathf.Clamp(pitch, UnityPitchMin, UnityPitchMax);
            AudioSource src = weaponSoundSources[nextWeaponSoundIndex % weaponSoundSources.Length];
            nextWeaponSoundIndex = (nextWeaponSoundIndex + 1) % weaponSoundSources.Length;
            if (src != null)
            {
                src.pitch = p;
                src.PlayOneShot(shootSound, volume);
            }
        }

        /// <summary>
        /// Grows <see cref="weaponSoundSources"/> to <see cref="WEAPON_SOUND_POOL_SIZE"/>.
        /// A too-small Inspector array used to win and leave Titan volleys on 6 voices.
        /// </summary>
        private void EnsureWeaponSoundPool()
        {
            EnsurePooledSources(ref weaponSoundSources, WEAPON_SOUND_POOL_SIZE);
        }

        public void PlayImpactSound()
        {
            PlayImpactSound(1f);
        }

        public void PlayImpactSound(float pitch)
        {
            PlayPooledImpactSound(impactSound, impactVolume, pitch);
        }

        /// <summary>
        /// Bullet-hit impact using fire-power piano pitch. Skips the collision
        /// <see cref="IMPACT_PITCH_MIN"/> / <see cref="IMPACT_PITCH_MAX"/> squash so high
        /// fire power can sit at the same floor as muzzle.
        /// </summary>
        /// <param name="volumeScale">
        /// Extra 0–1 attenuation. Callers pass <see cref="GameplaySfxProximity.VolumeAt"/>
        /// so impacts across the map stay silent.
        /// </param>
        public void PlayBulletImpactSound(float pitch, float volumeScale = 1f)
        {
            PlayPooledImpactSound(
                impactSound, impactVolume, pitch, clampToImpactRange: false, volumeScale: volumeScale);
        }

        public void PlayAsteroidCollisionSound()
        {
            PlayAsteroidCollisionSound(1f);
        }

        public void PlayAsteroidCollisionSound(float pitch)
        {
            PlayAsteroidCollisionSound(pitch, 1f);
        }

        /// <summary>
        /// Ship↔asteroid (or other hard-body) collision. Pitch is the fire-power piano
        /// (<see cref="ResolveFirePowerPitch"/>); do not squash into
        /// <see cref="IMPACT_PITCH_MIN"/> / <see cref="IMPACT_PITCH_MAX"/>.
        /// <paramref name="volumeScale"/> is extra attenuation on top of
        /// <see cref="asteroidCollisionVolume"/>.
        /// </summary>
        public void PlayAsteroidCollisionSound(float pitch, float volumeScale)
        {
            AudioClip clip = asteroidCollisionSound != null ? asteroidCollisionSound : impactSound;
            PlayPooledImpactSound(
                clip, asteroidCollisionVolume, pitch, clampToImpactRange: false, volumeScale: volumeScale);
        }

        public void PlayShipCollisionSound()
        {
            PlayShipCollisionSound(1f);
        }

        public void PlayShipCollisionSound(float pitch)
        {
            PlayShipCollisionSound(pitch, 1f);
        }

        /// <summary>
        /// Ship↔ship collision. Pitch is the fire-power piano
        /// (<see cref="ResolveFirePowerPitch"/>). <paramref name="volumeScale"/> is extra
        /// attenuation on top of <see cref="shipCollisionVolume"/>.
        /// </summary>
        public void PlayShipCollisionSound(float pitch, float volumeScale)
        {
            AudioClip clip = shipCollisionSound != null ? shipCollisionSound : impactSound;
            PlayPooledImpactSound(
                clip, shipCollisionVolume, pitch, clampToImpactRange: false, volumeScale: volumeScale);
        }

        /// <summary>
        /// Planet / moon / shield wall hit. Uses <see cref="impactSound"/> (same clip as bullets
        /// unless a dedicated wall clip is added later). Pitch is the fire-power piano.
        /// </summary>
        public void PlayWorldCollisionSound(float pitch, float volumeScale = 1f)
        {
            PlayPooledImpactSound(
                impactSound, impactVolume, pitch, clampToImpactRange: false, volumeScale: volumeScale);
        }

        private void PlayPooledImpactSound(
            AudioClip clip,
            float clipVolumeMultiplier,
            float pitch,
            bool clampToImpactRange = true,
            float volumeScale = 1f)
        {
            // --- PlayPooledImpactSound ---
            if (clip == null) return;
            EnsureImpactSoundPool();
            float volume = GetSFXVolume(clipVolumeMultiplier * Mathf.Clamp01(volumeScale));
            if (volume <= 0.001f)
                return;
            if (impactSoundSources == null || impactSoundSources.Length == 0)
            {
                PlaySFX(clip, clipVolumeMultiplier * Mathf.Clamp01(volumeScale));
                return;
            }

            float p = clampToImpactRange
                ? Mathf.Clamp(pitch, IMPACT_PITCH_MIN, IMPACT_PITCH_MAX)
                : Mathf.Clamp(pitch, UnityPitchMin, UnityPitchMax);
            AudioSource src = impactSoundSources[nextImpactSoundIndex % impactSoundSources.Length];
            nextImpactSoundIndex = (nextImpactSoundIndex + 1) % impactSoundSources.Length;
            if (src != null)
            {
                src.pitch = p;
                src.PlayOneShot(clip, volume);
            }
        }

        /// <summary>
        /// Gem collect with no amount — plays at value-1 pitch (highest C).
        /// Prefer <see cref="PlayGemCollectSound(float)"/> when cargo delta is known.
        /// </summary>
        public void PlayGemCollectSound()
        {
            PlayGemMusicalSFX(gemCollectSound, 1f, gemVolume, 1f);
        }

        /// <summary>
        /// Gem collect / consume SFX when cargo rises (asteroid gems, mine pickups).
        /// Pitch uses the same chromatic piano ladder as deposit (<see cref="GemMusicalPitch"/>).
        /// When the cargo jump is larger than one piano-width unit (batched multi-gem pickup),
        /// plays a C-major chord via <see cref="GemChordValues"/> so it matches explode splits.
        /// </summary>
        /// <param name="amount">Cargo gems gained this frame (drives which piano key / chord).</param>
        /// <param name="volumeScale">
        /// Extra 0–1 attenuation from <see cref="GameplaySfxProximity"/> for another ship's pickup.
        /// </param>
        public void PlayGemCollectSound(float amount, float volumeScale = 1f)
        {
            PlayGemCollectClip(gemCollectSound, amount, volumeScale);
        }

        /// <summary>
        /// Collect sting for one gem colour. Same piano / chord rules as
        /// <see cref="PlayGemCollectSound(float, float)"/>.
        /// Tint bytes match <c>GemVisualTint</c>: 0 regular, 1 team, 2 commander.
        /// Unassigned team or commander clips fall back to the regular pickup.
        /// </summary>
        public void PlayGemCollectSound(float amount, byte tint, float volumeScale = 1f)
        {
            PlayGemCollectClip(ResolveGemCollectClip(tint), amount, volumeScale);
        }

        /// <summary>Regular, team, or commander clip. Missing bonus clips use the regular pickup.</summary>
        AudioClip ResolveGemCollectClip(byte tint)
        {
            switch (tint)
            {
                case 1:
                    return gemTeamCollectSound != null ? gemTeamCollectSound : gemCollectSound;
                case 2:
                    return gemCommanderCollectSound != null ? gemCommanderCollectSound : gemCollectSound;
                default:
                    return gemCollectSound;
            }
        }

        void PlayGemCollectClip(AudioClip clip, float amount, float volumeScale)
        {
            if (volumeScale <= 0.001f)
                return;

            // --- Single note vs chord ---
            // [TITAN-ORBIT] Individual gem pickups (amount ≤ 88) keep one pitch — burst gems are
            // already chord-toned, so scooping them in sequence layers a chord in the pool.
            // A single ghost frame that batches several large gems (amount > 88) reconstructs the chord.
            int voices = GemChordValues.VoiceCountForCollect(amount, GemChordValues.DefaultMaxUnitValue);
            if (voices <= 1)
            {
                PlayGemMusicalSFX(clip, amount, gemVolume, volumeScale);
                return;
            }

            var chordValues = new float[voices];
            GemChordValues.Fill(amount, voices, GemChordValues.DefaultMaxUnitValue, chordValues);

            // Slightly ease volume per voice so a triad does not triple the loudness.
            float voiceVolumeScale = volumeScale / Mathf.Sqrt(voices);
            for (int i = 0; i < voices; i++)
            {
                if (chordValues[i] < 0.001f)
                    continue;
                PlayGemMusicalSFX(clip, chordValues[i], gemVolume, voiceVolumeScale);
            }
        }

        public void PlayMiningSound()
        {
            PlaySFX(miningSound, miningVolume);
        }

        /// <summary>
        /// People-load transfer sting (planet → ship delivery). Pitch uses a slightly higher
        /// base than unload, then shifts down as <paramref name="amount"/> (N) grows.
        /// Called from <c>PeopleTransportVfxDriver</c> on Consumed — not from server sim.
        /// </summary>
        /// <param name="amount">People transferred (N). Mapped 1…10 → pitch offset.</param>
        public void PlayPeopleLoadSound(float amount, float volumeScale = 1f)
        {
            PlayPeopleTransferSound(amount, true, volumeScale);
        }

        /// <summary>
        /// People-unload transfer sting (ship → planet delivery). Lower base pitch than load;
        /// larger N still pushes pitch down within <see cref="peoplePitchMin"/>…<see cref="peoplePitchMax"/>.
        /// </summary>
        /// <param name="amount">People transferred (N). Mapped 1…10 → pitch offset.</param>
        public void PlayPeopleUnloadSound(float amount, float volumeScale = 1f)
        {
            PlayPeopleTransferSound(amount, false, volumeScale);
        }

        public void PlayCaptureSound()
        {
            PlaySFX(captureSound, captureVolume);
        }

        // --- Match alerts ---

        /// <summary>Tones in one siren: high, low, high, low, high, low. About two seconds.</summary>
        const int SirenTones = 6;

        /// <summary>Seconds between two siren tones.</summary>
        const float SirenToneSeconds = 0.3f;

        /// <summary>High siren pitch. The clip is a C, so this is the C one octave up.</summary>
        const float SirenHighPitch = 2f;

        /// <summary>Low siren pitch: a fourth below the high one, the classic two-tone alarm.</summary>
        const float SirenLowPitch = 1.5f;

        /// <summary>Seconds between the notes of a planet chord before they ring together.</summary>
        const float ChordStrumSeconds = 0.14f;

        /// <summary>
        /// Piano keys a planet can own, counted down from the top C like gem values. They are the five
        /// notes of the C major pentatonic scale (C, D, E, G, A) over two octaves. Any three of those
        /// notes sound good together, so every triangle on the map is a pleasant chord.
        /// </summary>
        static readonly int[] PlanetKeys = { 25, 21, 18, 23, 16, 13, 9, 6, 11, 4 };

        /// <summary>Plays siren tones and stingers, so an alarm never steals a gem or gun voice.</summary>
        AudioSource _alertSource;

        Coroutine _sirenRoutine;

        /// <summary>
        /// Two-tone alarm for "your capital is under attack". Ignored while one is already playing.
        /// The caller decides how often it may sound.
        /// </summary>
        public void PlayCapitalSiren()
        {
            var sounds = MatchAlertSounds.Load();
            if (sounds == null || sounds.sirenTone == null || _sirenRoutine != null || !isActiveAndEnabled)
                return;
            _sirenRoutine = StartCoroutine(SirenRoutine(sounds));
        }

        /// <summary>Plays the high and low tones in turn. Uses real time, so a paused game still warns.</summary>
        IEnumerator SirenRoutine(MatchAlertSounds sounds)
        {
            EnsureAlertSource();
            var wait = new WaitForSecondsRealtime(SirenToneSeconds);
            for (int i = 0; i < SirenTones; i++)
            {
                _alertSource.pitch = (i & 1) == 0 ? SirenHighPitch : SirenLowPitch;
                _alertSource.PlayOneShot(sounds.sirenTone, GetSFXVolume(sounds.sirenVolume));
                yield return wait;
            }

            _alertSource.pitch = 1f;
            _sirenRoutine = null;
        }

        /// <summary>Falling tone when a planet loses troops because a link broke.</summary>
        public void PlayLinkLostSound()
        {
            var sounds = MatchAlertSounds.Load();
            if (sounds != null)
                PlayAlertClip(sounds.linkLost, sounds.linkLostVolume);
        }

        /// <summary>Stinger when a capital falls. A losing sting for your own, a rising one for a rival's.</summary>
        public void PlayCapitalFellSound(bool ownCapital)
        {
            var sounds = MatchAlertSounds.Load();
            if (sounds == null)
                return;

            // The siren shares this source and changes its pitch, so it has to stop first.
            StopSiren();
            if (ownCapital)
                PlayAlertClip(sounds.ownCapitalFell, sounds.ownCapitalFellVolume);
            else
                PlayAlertClip(sounds.otherCapitalFell, sounds.otherCapitalFellVolume);
        }

        /// <summary>
        /// Plays the notes of newly linked planets. Two planets give two notes; a triangle rolls through
        /// its three notes and then rings them together as a chord.
        /// </summary>
        /// <param name="planetA">First planet id.</param>
        /// <param name="planetB">Second planet id.</param>
        /// <param name="planetC">Third corner, or 0 for a plain link.</param>
        public void PlayPlanetNotes(int planetA, int planetB, int planetC)
        {
            if (gemCollectSound == null || !isActiveAndEnabled)
                return;
            StartCoroutine(PlanetNotesRoutine(planetA, planetB, planetC));
        }

        /// <summary>Rolls the notes one by one, then plays a triangle's three notes at once.</summary>
        IEnumerator PlanetNotesRoutine(int planetA, int planetB, int planetC)
        {
            int a = PlanetKey(planetA);
            int b = Separate(PlanetKey(planetB), a, 0);
            int c = planetC != 0 ? Separate(PlanetKey(planetC), a, b) : 0;
            var sounds = MatchAlertSounds.Load();
            float volume = sounds != null ? sounds.planetNoteVolume : 0.4f;
            var wait = new WaitForSecondsRealtime(ChordStrumSeconds);

            PlayGemMusicalSFX(gemCollectSound, a, 1f, volume);
            yield return wait;
            PlayGemMusicalSFX(gemCollectSound, b, 1f, volume);
            if (c == 0)
                yield break;
            yield return wait;
            PlayGemMusicalSFX(gemCollectSound, c, 1f, volume);
            yield return wait;
            yield return wait;

            // Three voices at once are louder than one, so each is turned down a little.
            PlayGemMusicalSFX(gemCollectSound, a, 1f, volume * 0.8f);
            PlayGemMusicalSFX(gemCollectSound, b, 1f, volume * 0.8f);
            PlayGemMusicalSFX(gemCollectSound, c, 1f, volume * 0.8f);
        }

        /// <summary>The note a planet keeps for the whole match, picked from its id.</summary>
        static int PlanetKey(int planetId) => PlanetKeys[Mathf.Abs(planetId) % PlanetKeys.Length];

        /// <summary>
        /// Two planets can share a note. Move the second one down an octave (12 keys) so the chord still
        /// has three different notes.
        /// </summary>
        static int Separate(int key, int usedA, int usedB)
        {
            while (key == usedA || key == usedB)
                key += GemMusicalPitch.NotesPerOctave;
            return key;
        }

        /// <summary>Ends a running siren early. Safe to call when none is playing.</summary>
        void StopSiren()
        {
            if (_sirenRoutine != null)
                StopCoroutine(_sirenRoutine);
            _sirenRoutine = null;
        }

        /// <summary>One stinger at normal pitch on the alert source.</summary>
        void PlayAlertClip(AudioClip clip, float volume)
        {
            if (clip == null)
                return;
            EnsureAlertSource();
            _alertSource.pitch = 1f;
            _alertSource.PlayOneShot(clip, GetSFXVolume(volume));
        }

        /// <summary>Creates the alert source the first time it is needed.</summary>
        void EnsureAlertSource()
        {
            if (_alertSource != null)
                return;
            _alertSource = gameObject.AddComponent<AudioSource>();
            _alertSource.playOnAwake = false;
            _alertSource.outputAudioMixerGroup = sfxGroup;
        }

        /// <summary>
        /// Resolves the live singleton even if Awake order left <see cref="Instance"/> null
        /// (player builds can destroy/recreate boot scenes differently than the Editor).
        /// </summary>
        public static AudioManager GetOrFind()
        {
            if (Instance != null)
                return Instance;
            Instance = FindFirstObjectByType<AudioManager>();
            return Instance;
        }

        /// <summary>
        /// Gem-deposit metronome beat. Pitch follows <paramref name="gemValue"/> on the shared
        /// chromatic piano ladder (same math as collect). Leftover cargo uses the smaller chunk
        /// so the last ticks are not a fake full-load pitch. Optional <paramref name="volumeScale"/>
        /// scales the beat (1 = full, 0 = silent). Same-moon remote deposits pass 1.
        /// </summary>
        /// <param name="gemValue">Actual gem chunk for pitch this beat.</param>
        /// <param name="volumeScale">Extra multiplier after mix settings (1 = full).</param>
        public void PlayGemDepositSound(float gemValue, float volumeScale = 1f)
        {
            // --- Deposit metronome one-shot ---
            // [TITAN-ORBIT] Same musical pitch as PlayGemCollectSound — gemPitchMax = value-1 C root
            // (true ET; value 13 = half pitch). gemPitchMin is a floor only. Leftover loads pitch
            // as the smaller chunk (e.g. 3 gems on a level-5 ship → pitch as 3).
            PlayGemMusicalSFX(gemCollectSound, gemValue, gemVolume, volumeScale);
        }

        public void PlayExplosionSound()
        {
            PlaySFX(explosionSound, explosionVolume);
        }

        /// <param name="volumeScale">0–1 hear-range attenuation. 0 skips the sting.</param>
        public void PlayShipDeathSound(float volumeScale = 1f)
        {
            if (volumeScale <= 0.001f)
                return;
            PlaySFX(shipDeathSound, shipDeathVolume * Mathf.Clamp01(volumeScale));
        }

        public void PlayUpgradeSound()
        {
            PlaySFX(upgradeSound, upgradeVolume);
        }

        private void PlaySFX(AudioClip clip)
        {
            PlaySFX(clip, 1f);
        }

        private void PlaySFX(AudioClip clip, float clipVolumeMultiplier)
        {
            // --- PlaySFX ---
            if (sfxSource != null && clip != null)
            {
                sfxSource.PlayOneShot(clip, GetSFXVolume(clipVolumeMultiplier));
            }
        }

        /// <summary>
        /// Plays a gem one-shot on the shared chromatic piano ladder.
        /// Used by both deposit metronome and collect / consume SFX.
        /// </summary>
        /// <param name="clip">Usually <see cref="gemCollectSound"/>.</param>
        /// <param name="gemAmount">Gem value → piano key (1 = highest C, 88 = lowest A).</param>
        /// <param name="clipVolumeMultiplier">Mix slider for gems before global SFX volume.</param>
        /// <param name="volumeScale">Extra 0–1 scale after the gem mix slider.</param>
        private void PlayGemMusicalSFX(
            AudioClip clip,
            float gemAmount,
            float clipVolumeMultiplier,
            float volumeScale)
        {
            // --- Musical gem one-shot ---
            if (clip == null || volumeScale <= 0.001f)
                return;

            // Ensure sources exist even if Start() has not run yet (first deposit beat mid-frame).
            if (sfxSource == null)
            {
                sfxSource = gameObject.AddComponent<AudioSource>();
                sfxSource.playOnAwake = false;
                sfxSource.outputAudioMixerGroup = sfxGroup;
            }

            EnsureGemSoundPool();
            float volume = GetSFXVolume(clipVolumeMultiplier * Mathf.Clamp01(volumeScale));
            if (volume <= 0.001f)
                return;

            // [TITAN-ORBIT] ET from gemPitchMax (root C); gemPitchMin = floor — see GemMusicalPitch.
            float pitch = GemMusicalPitch.ResolvePitch(gemAmount, gemPitchMax, gemPitchMin);

            if (gemSoundSources == null || gemSoundSources.Length == 0)
            {
                sfxSource.pitch = pitch;
                sfxSource.PlayOneShot(clip, volume);
                sfxSource.pitch = 1f;
                return;
            }

            // Round-robin pool so overlapping gem SFX keep their own pitch on separate sources.
            AudioSource src = gemSoundSources[nextGemSoundIndex % gemSoundSources.Length];
            nextGemSoundIndex = (nextGemSoundIndex + 1) % gemSoundSources.Length;
            if (src == null)
            {
                sfxSource.pitch = pitch;
                sfxSource.PlayOneShot(clip, volume);
                sfxSource.pitch = 1f;
                return;
            }

            src.pitch = pitch;
            src.PlayOneShot(clip, volume);
        }

        /// <summary>
        /// Shared people load/unload one-shot. Uses the gem pool so overlapping transfers keep
        /// their own pitch. Original NGO formula: load base 1.12 / unload 0.92, then
        /// InverseLerp(1,10,N) → offset +0.16…−0.12 (bigger N = lower pitch).
        /// </summary>
        /// <param name="amount">People count N for pitch scaling.</param>
        /// <param name="isLoad">True = load (planet→ship), false = unload (ship→planet).</param>
        private void PlayPeopleTransferSound(float amount, bool isLoad, float volumeScale)
        {
            // --- People transfer one-shot (N-scaled pitch) ---
            if (peopleTransferSound == null || volumeScale <= 0.001f)
                return;

            float volume = GetSFXVolume(peopleVolume * Mathf.Clamp01(volumeScale));
            if (volume <= 0.001f)
                return;

            EnsureGemSoundPool();
            if (gemSoundSources == null || gemSoundSources.Length == 0)
            {
                // Pool not ready — still play the clip without custom pitch.
                PlaySFX(peopleTransferSound, peopleVolume * Mathf.Clamp01(volumeScale));
                return;
            }

            // [TITAN-ORBIT] N 1 → highest offset, N ≥ 10 → lowest. Load sits above unload.
            float normalized = Mathf.InverseLerp(1f, 10f, Mathf.Max(0f, amount));
            float basePitch = isLoad ? 1.12f : 0.92f;
            float amountPitchOffset = Mathf.Lerp(0.16f, -0.12f, normalized);
            float pitch = Mathf.Clamp(basePitch + amountPitchOffset, peoplePitchMin, peoplePitchMax);

            // Round-robin so two arrivals in one frame do not overwrite each other's pitch.
            AudioSource src = gemSoundSources[nextGemSoundIndex % gemSoundSources.Length];
            nextGemSoundIndex = (nextGemSoundIndex + 1) % gemSoundSources.Length;
            if (src != null)
            {
                src.pitch = pitch;
                src.PlayOneShot(peopleTransferSound, volume);
            }
        }

        private float GetSFXVolume(float clipVolumeMultiplier)
        {
            return Mathf.Max(0f, sfxVolume * clipVolumeMultiplier);
        }

        /// <summary>
        /// Grows a round-robin <see cref="AudioSource"/> pool to <paramref name="size"/>.
        /// Existing Inspector entries are kept; new sources are added on this
        /// GameObject (one-time, not per shot).
        /// </summary>
        /// <param name="pool">Serialized or runtime array. Replaced when grown.</param>
        /// <param name="size">Target voice count.</param>
        void EnsurePooledSources(ref AudioSource[] pool, int size)
        {
            // --- Grow, do not shrink ---
            // [TITAN-ORBIT] Pitch lives on the AudioSource. PlayOneShot on a source
            // that is still ringing steals that pitch — MEGA volleys need one
            // source per overlapping shot. Init-only AddComponent, not per frame.
            if (size < 1)
                size = 1;
            if (pool != null && pool.Length >= size)
                return;

            int have = pool != null ? pool.Length : 0;
            var grown = new AudioSource[size];
            for (int i = 0; i < have; i++)
                grown[i] = pool[i];
            for (int i = have; i < size; i++)
            {
                var src = gameObject.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.outputAudioMixerGroup = sfxGroup;
                grown[i] = src;
            }

            pool = grown;
        }

        private void EnsureGemSoundPool()
        {
            EnsurePooledSources(ref gemSoundSources, GEM_SOUND_POOL_SIZE);
        }

        private void EnsureImpactSoundPool()
        {
            EnsurePooledSources(ref impactSoundSources, IMPACT_SOUND_POOL_SIZE);
        }

        public void SetMusicVolume(float volume)
        {
            // --- SetMusicVolume ---
            musicVolume = Mathf.Clamp01(volume);
            if (musicSource != null)
            {
                musicSource.volume = musicVolume;
            }
        }

        public void SetSFXVolume(float volume)
        {
            sfxVolume = Mathf.Clamp01(volume);
        }

        /// <summary>
        /// [UNITY] Disabling a component kills its coroutines, so forget the siren too. Otherwise the
        /// "already playing" check would keep it silent for the rest of the session.
        /// </summary>
        private void OnDisable() => _sirenRoutine = null;

        // Mobile optimization: reduce audio quality on mobile
        private void OnEnable()
        {
            // --- Unity lifecycle ---
            if (Application.isMobilePlatform)
            {
                // Reduce audio quality for mobile
                AudioSettings.SetDSPBufferSize(256, 4);
            }
        }
    }
}

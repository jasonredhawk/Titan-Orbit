using TitanOrbit.Data;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [TITAN-ORBIT] Single source of truth for client seed-hydrate join progress.
    /// <para>
    /// Loading UI, GoInGame, and <see cref="ClientMapHydrateSystem"/> all read this cache.
    /// It is <b>not</b> a fake progress animator — the World bar only moves when asteroids
    /// are actually Instantiated (or when InGame catch-up frames tick after hydrate).
    /// </para>
    /// <para>
    /// <see cref="SessionGeneration"/> increments on Clear and on a fresh recipe so the
    /// hydrate ISystem can drop stale blueprint lists after disconnect / Play without Domain Reload.
    /// </para>
    /// Reset on session leave / Play Mode enter.
    /// </summary>
    public static class ClientMapHydrateCache
    {
        /// <summary>True after a recipe with a valid match seed was latched.</summary>
        public static bool HasRecipe { get; private set; }

        /// <summary>True when the RPC carried a full generation recipe (seed + config).</summary>
        public static bool HasFullRecipe { get; private set; }

        /// <summary>Match seed from <see cref="NetCode.MapSessionMetaRpc"/>.</summary>
        public static uint MatchSeed { get; private set; }

        /// <summary>Generation config copied from the recipe RPC.</summary>
        public static MapGenerationConfig RecipeConfig { get; private set; }

        /// <summary>Asteroid body tuning copied from the recipe RPC (matches server AsteroidSettings).</summary>
        public static MapGenerationLogic.AsteroidBodyTuning AsteroidBody { get; private set; }

        /// <summary>Expected asteroid bodies from the recipe (World bar denominator).</summary>
        public static int ExpectedBodies { get; private set; }

        /// <summary>Asteroids Instantiated locally so far (World bar numerator).</summary>
        public static int BuiltBodies { get; private set; }

        /// <summary>True when local hydrate finished (all asteroids spawned).</summary>
        public static bool IsComplete { get; private set; }

        /// <summary>True when hydrate began Instantiates this generation.</summary>
        public static bool HydrateStarted { get; private set; }

        /// <summary>
        /// True while a full recipe is latched but ClientWorld has no
        /// <c>GamePrefabs.Asteroid</c> yet (SubScene still streaming).
        /// </summary>
        public static bool WaitingForPrefabs { get; set; }

        /// <summary>
        /// Monotonic join generation. <see cref="ClientMapHydrateSystem"/> rebuilds its blueprint
        /// whenever this value changes — leftover ISystem fields cannot stall a new join.
        /// </summary>
        public static int SessionGeneration { get; private set; }

        /// <summary>
        /// Bumped only by <see cref="NotifySessionLeave"/>. Presentation watches this so a dropped
        /// WebGL session clears the "map already loaded" latch before the next Join.
        /// </summary>
        public static int LeaveGeneration { get; private set; }

        /// <summary>0–1 local asteroid build progress. 0 until hydrate actually starts.</summary>
        public static float Progress01
        {
            get
            {
                if (IsComplete)
                    return 1f;
                if (!HasFullRecipe || ExpectedBodies <= 0 || !HydrateStarted)
                    return 0f;
                return Mathf.Clamp01((float)BuiltBodies / ExpectedBodies);
            }
        }

        /// <summary>
        /// Short World-bar overlay (counts, or a wait phrase when there is no denominator yet).
        /// Honest — never “looks busy” while waiting.
        /// </summary>
        public static string GetWorldBarStatusLabel()
        {
            if (IsComplete && ExpectedBodies > 0)
                return BuiltBodies + " / " + ExpectedBodies;
            if (HydrateStarted && ExpectedBodies > 0)
                return BuiltBodies + " / " + ExpectedBodies;
            if (HasFullRecipe && WaitingForPrefabs)
                return "Loading map prefabs";
            if (HasFullRecipe)
                return "Preparing map";
            return "Waiting for map recipe";
        }

        /// <summary>
        /// Latches the match recipe. Resends of the same seed are idempotent so the server
        /// can retry the RPC without spawning a second asteroid field.
        /// A different seed, or <see cref="Clear"/>, starts a new generation.
        /// </summary>
        public static void ApplyRecipe(
            uint matchSeed,
            int expectedBodies,
            in MapGenerationConfig config,
            in MapGenerationLogic.AsteroidBodyTuning asteroidBody,
            bool hasFullRecipe)
        {
            bool full = hasFullRecipe && matchSeed != 0;
            // Same seed, hydrate already started: this is a resend of the match we are
            // building or already finished. Spawning again stacked a second asteroid field
            // on the first, and the next map then drew both.
            bool sameMatch = HasFullRecipe &&
                             full &&
                             MatchSeed == matchSeed &&
                             HydrateStarted;

            MatchSeed = matchSeed;
            // Same roll the server published in map generation. Home stays 1×.
            if (matchSeed != 0)
                ShipFamilyMatchBonuses.PublishMatchSeed(matchSeed);
            RecipeConfig = config;
            AsteroidBody = asteroidBody;
            HasFullRecipe = full;
            HasRecipe = HasFullRecipe || expectedBodies > 0;

            if (sameMatch)
            {
                if (!IsComplete)
                    ExpectedBodies = Mathf.Max(ExpectedBodies, Mathf.Max(0, expectedBodies));
                return;
            }

            // --- Fresh hydrate generation ---
            // [TITAN-ORBIT] Previous Play (no Domain Reload) or a completed join can leave
            // IsComplete/HydrateStarted true. Forcing a new generation makes the ISystem
            // dispose stale lists and spawn again. ExpectedBodies is this recipe only —
            // Max() used to keep the previous map's larger count and the bar never finished.
            ExpectedBodies = Mathf.Max(0, expectedBodies);
            BuiltBodies = 0;
            IsComplete = false;
            HydrateStarted = false;
            WaitingForPrefabs = false;
            SessionGeneration++;
        }

        /// <summary>Marks that the hydrate system began Instantiates for this generation.</summary>
        public static void MarkHydrateStarted(int expectedBodies)
        {
            HydrateStarted = true;
            WaitingForPrefabs = false;
            ExpectedBodies = Mathf.Max(ExpectedBodies, Mathf.Max(0, expectedBodies));
        }

        /// <summary>Updates built count after each hydrate batch.</summary>
        public static void SetBuiltBodies(int built)
        {
            BuiltBodies = Mathf.Max(0, built);
        }

        /// <summary>Marks hydrate finished — GoInGame may proceed.</summary>
        public static void MarkComplete()
        {
            IsComplete = true;
            WaitingForPrefabs = false;
            if (ExpectedBodies > 0)
                BuiltBodies = ExpectedBodies;
        }

        /// <summary>
        /// Dropped connection or a new Join. Bumps <see cref="LeaveGeneration"/> so the game
        /// layer tears down the previous map latch even if the menu never polled loading.
        /// </summary>
        public static void NotifySessionLeave()
        {
            LeaveGeneration++;
            Clear();
        }

        /// <summary>Clears session state (disconnect / Play Mode) and bumps generation.</summary>
        public static void Clear()
        {
            HasRecipe = false;
            HasFullRecipe = false;
            MatchSeed = 0;
            ShipFamilyMatchBonuses.ClearMatch();
            RecipeConfig = default;
            AsteroidBody = default;
            ExpectedBodies = 0;
            BuiltBodies = 0;
            IsComplete = false;
            HydrateStarted = false;
            WaitingForPrefabs = false;
            SessionGeneration++;
        }

#if UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            LeaveGeneration = 0;
            Clear();
        }
#endif
    }
}

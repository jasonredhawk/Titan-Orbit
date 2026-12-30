namespace TitanOrbit.Game
{
    /// <summary>
    /// Decides when a loading-screen warmup may give up, so a missing prefab cannot trap the
    /// player on the loading screen. Client only. Used by the graphics, Orbit Menu, and minimap
    /// warmups (<see cref="PresentationJoinWarmup"/>, <c>OrbitStationUI</c>, <c>MinimapJoinWarmup</c>).
    /// <para>
    /// [TITAN-ORBIT] Each warmup used to stop 15 seconds after its <b>first tick</b>, and that tick
    /// happens while we are still connecting. A slow connect spent the whole allowance, so Join
    /// Team opened the moment the map arrived with shaders and planet meshes still unbuilt
    /// (Editor.log: "Timed out after 15s"). This clock waits for the map first, then only counts
    /// time in which the warmup made <b>no progress</b>.
    /// </para>
    /// <para>
    /// Waiting for the map cannot add a soft-lock: Join Team already needs the map.
    /// </para>
    /// </summary>
    public struct JoinWarmupStallClock
    {
        /// <summary>Seconds with no progress before we call the warmup stuck.</summary>
        public const float StallSeconds = 15f;

        /// <summary>Longest a warmup may hold Join Team after the map is in, even if it still moves.</summary>
        public const float MaxSeconds = 60f;

        /// <summary>True once the map was ready and the clock began.</summary>
        bool _running;

        /// <summary>Realtime when the clock began.</summary>
        float _startedRealtime;

        /// <summary>Realtime when progress last changed.</summary>
        float _movedRealtime;

        /// <summary>Progress value from the last call, 0–1.</summary>
        float _lastProgress;

        /// <summary>
        /// Call once per warmup tick.
        /// </summary>
        /// <param name="mapReady">True when the map itself has finished loading.</param>
        /// <param name="progress">The warmup's own 0–1 progress.</param>
        /// <param name="realtime"><c>Time.realtimeSinceStartup</c>, passed in so this stays plain C#.</param>
        /// <returns>True when the warmup is stuck and Join Team should open without it.</returns>
        public bool HasGivenUp(bool mapReady, float progress, float realtime)
        {
            // --- Map still loading: that wait is not the warmup's fault ---
            if (!mapReady)
            {
                _running = false;
                return false;
            }

            // --- First tick after the map arrived ---
            if (!_running)
            {
                _running = true;
                _startedRealtime = realtime;
                _movedRealtime = realtime;
                _lastProgress = progress;
                return false;
            }

            // --- Any change counts as movement ---
            // A target can grow (one more rock arrives), so progress may dip. That is still work.
            if (progress != _lastProgress)
            {
                _lastProgress = progress;
                _movedRealtime = realtime;
            }

            return realtime - _movedRealtime >= StallSeconds ||
                   realtime - _startedRealtime >= MaxSeconds;
        }

        /// <summary>Session leave: the next join starts with a full allowance.</summary>
        public void Reset() => this = default;
    }
}

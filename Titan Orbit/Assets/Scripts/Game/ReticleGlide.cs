using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Screen-space move of one reticle onto a goal that may itself be moving.
    /// It lands exactly <see cref="Seconds"/> after <see cref="Begin"/> and then sits
    /// on the goal with no lag. Starting again mid-move continues from where it is.
    /// </summary>
    public struct ReticleGlide
    {
        /// <summary>Time to reach a new target.</summary>
        public const float Seconds = 0.5f;

        Vector2 _from;
        float _startedAt;

        /// <summary>Where the reticle is drawn, in screen pixels.</summary>
        public Vector2 Position { get; private set; }

        /// <summary>Puts the reticle at a point without moving there.</summary>
        public void Place(Vector2 at)
        {
            Position = at;
            _from = at;
        }

        /// <summary>Starts a move from the current position.</summary>
        public void Begin(float now)
        {
            _from = Position;
            _startedAt = now;
        }

        /// <summary>
        /// Advances toward <paramref name="goal"/>, quick at first and easing in.
        /// </summary>
        /// <returns>True once the reticle is on the goal.</returns>
        public bool Step(Vector2 goal, float now)
        {
            float t = (now - _startedAt) / Seconds;
            if (t >= 1f)
            {
                Position = goal;
                return true;
            }

            float left = 1f - Mathf.Max(0f, t);
            Position = Vector2.LerpUnclamped(_from, goal, 1f - left * left * left);
            return false;
        }
    }
}

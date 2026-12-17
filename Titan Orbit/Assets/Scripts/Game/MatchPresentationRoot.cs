using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.NetCode;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// One scene parent for match meshes (ships, rocks, transports, tracers, debris).
    /// Destroying its children on leave catches a visual a driver lost track of.
    /// Simulation entities are not parented here — those use <see cref="MatchBody"/>.
    /// </summary>
    public sealed class MatchPresentationRoot : MonoBehaviour
    {
        static MatchPresentationRoot s_instance;
        static int s_seenLeaveGeneration;

        /// <summary>Clears the static root when entering Play without Domain Reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            s_instance = null;
            s_seenLeaveGeneration = 0;
        }

        /// <summary>
        /// Parents <paramref name="go"/> under the match root, keeping its world pose.
        /// No-op on a dedicated server build, where presentation is not created.
        /// </summary>
        /// <returns>True when the object is now a child of the match root.</returns>
        public static bool Adopt(GameObject go)
        {
            if (go == null)
                return false;

            Transform parent = Ensure();
            if (parent == null)
                return false;

            if (go.transform.parent != parent)
                go.transform.SetParent(parent, true);
            return true;
        }

        /// <summary>
        /// Destroys every child. Pooled shells that were in flight are dropped from their
        /// pools first so the next match does not rent a destroyed object.
        /// </summary>
        public static void Clear()
        {
            s_seenLeaveGeneration = ClientMapHydrateCache.LeaveGeneration;
            if (s_instance == null)
                return;

            Transform root = s_instance.transform;
            WorldFloatingCountManager.ClearForSessionLeave();
            GemVisualPool.ForgetChildrenOf(root);
            BulletTracerPool.ForgetChildrenOf(root);
            AsteroidVisualPool.DestroyParked();

            for (int i = root.childCount - 1; i >= 0; i--)
            {
                Transform child = root.GetChild(i);
                if (child != null)
                    Destroy(child.gameObject);
            }
        }

        /// <summary>
        /// Leave bumps <see cref="ClientMapHydrateCache.LeaveGeneration"/> before the menu
        /// polls <c>EcsGameBridge.ConsumeSessionLeave</c>. This still clears the meshes.
        /// </summary>
        void LateUpdate()
        {
            int generation = ClientMapHydrateCache.LeaveGeneration;
            if (generation == s_seenLeaveGeneration)
                return;

            Clear();
        }

        void OnDestroy()
        {
            if (s_instance == this)
                s_instance = null;
        }

        static Transform Ensure()
        {
            if (!AllowPresentation())
                return null;

            if (s_instance != null)
                return s_instance.transform;

            var go = new GameObject("MatchPresentationRoot");
            DontDestroyOnLoad(go);
            s_instance = go.AddComponent<MatchPresentationRoot>();
            // Children do not exist yet. A leave that already happened had nothing to draw.
            s_seenLeaveGeneration = ClientMapHydrateCache.LeaveGeneration;
            return go.transform;
        }

        static bool AllowPresentation()
        {
#if UNITY_SERVER && !UNITY_EDITOR
            return false;
#else
            return TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation();
#endif
        }
    }
}

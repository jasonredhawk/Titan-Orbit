using Unity.Entities;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Turns off Burst <see cref="LocalToWorldSystem"/> on WebGL clients.
    /// <para>
    /// Chrome aborts with "memory access out of bounds" in
    /// <c>ComputeWorldSpaceLocalToWorldJob</c> the moment the first ship ghost
    /// Instantiates, which is the loading bar at about 70% (asteroid hydrate is
    /// the first 70%; ghosts are the rest). Hybrid proxies read
    /// <see cref="LocalTransform"/>, and Entities Graphics is not in the WebGL
    /// player, so the Burst matrix job is not needed there.
    /// </para>
    /// Desktop leaves Burst LocalToWorld enabled and this system disabled.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.ThinClientSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderFirst = true)]
    public partial struct TitanOrbitClientSafeLocalToWorldSystem : ISystem
    {
        /// <summary>Disables Burst LocalToWorld on WebGL. Disables this system everywhere else.</summary>
        public void OnCreate(ref SystemState state)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            SystemHandle ltwHandle = state.WorldUnmanaged.GetExistingUnmanagedSystem<LocalToWorldSystem>();
            if (ltwHandle != SystemHandle.Null)
            {
                ref SystemState ltwState = ref state.WorldUnmanaged.ResolveSystemStateRef(ltwHandle);
                ltwState.Enabled = false;
            }

            state.Enabled = false;
#else
            state.Enabled = false;
#endif
        }

        /// <summary>No per-frame work. Burst LocalToWorld is already off on WebGL.</summary>
        public void OnUpdate(ref SystemState state) { }
    }
}

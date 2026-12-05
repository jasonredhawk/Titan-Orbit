using TitanOrbit.Generation;
using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Pure placement math for planetary defense slots.
    /// Angles match minimap defense dots (<c>MinimapController.LayoutLevelDots</c>): even spacing
    /// around the planet with index 0 at “north” (+Z on the XZ plane / UI +Y).
    /// <para>
    /// [TITAN-ORBIT] Slot radius is halfway between the planet surface and the ship/moon
    /// orbit-ring centerline. Combat engage range is an absolute world distance from the
    /// turret pad (authored on <c>PlanetaryDefenseConfig</c> — default 20 at Lv1, +4 per level above 1),
    /// independent of planet size. Level 7 (crown) is gated the same way Titans are:
    /// planet at <see cref="PlanetEconomyMath.MaxPlanetLevel"/> and that world's
    /// surface gem bank (<c>PlanetState.CurrentGems</c>) sitting on the size-scaled cap.
    /// </para>
    /// </summary>
    public static class PlanetaryDefenseMath
    {
        /// <summary>
        /// Authoritative combat / deposit height — Titan Orbit is XZ gameplay.
        /// [TITAN-ORBIT] Same floor as drone combat (<c>DroneSwarmLogic.FixedY</c>).
        /// </summary>
        public const float FixedY = 0f;

        /// <summary>
        /// Crown turret level (Solfeggio 963). Not tied to planet level — requires
        /// the same full planet-gem bank as a Titan purchase (<see cref="IsCrownTurretUnlocked"/>).
        /// </summary>
        public const int CrownTurretLevel = 7;

        /// <summary>
        /// Epsilon when comparing a gem fill to its capacity (planet bank or moon pool).
        /// </summary>
        public const float MoonGemFullEpsilon = 0.001f;

        /// <summary>
        /// Even ring angle for slot <paramref name="slotIndex"/> of <paramref name="slotCount"/>.
        /// Matches minimap: <c>π/2 + 2π × i / count</c> so index 0 is straight “up” / +Z.
        /// </summary>
        /// <param name="slotIndex">0-based slot index.</param>
        /// <param name="slotCount">Number of slots (= planet level when owned).</param>
        /// <returns>Radians on the XZ plane for <c>cos/sin</c>.</returns>
        public static float GetEvenRingSlotAngle(int slotIndex, int slotCount)
        {
            int count = math.max(1, slotCount);
            int i = math.clamp(slotIndex, 0, count - 1);
            return (math.PI * 0.5f) + (math.PI * 2f * i) / count;
        }

        /// <summary>
        /// World-space radius of the slot ring: midpoint between planet surface and
        /// ship-orbit ring centerline (same idea as minimap level dots between fill and orbit).
        /// </summary>
        /// <param name="planetSize">Planet <c>LocalTransform.Scale</c>.</param>
        /// <param name="planetLevel">Planet level (orbit ring currently ignores level; kept for API).</param>
        public static float GetSlotRingRadiusWorld(float planetSize, int planetLevel)
        {
            // --- Surface ---
            // [PHYSICS] Hull radius from baked mesh base × scale (same as planet collision).
            float surfaceWorld = BodyCollisionMath.GetPlanetBodyRadiusWorld(planetSize);

            // --- Orbit ring centerline ---
            PlanetOrbitMath.GetRingRadiiWorld(
                planetSize, planetLevel, out _, out _, out float orbitCenterWorld);

            // Halfway between surface and orbit path.
            float mid = math.lerp(surfaceWorld, orbitCenterWorld, 0.5f);

            // Safety: stay strictly outside the surface and inside the orbit center.
            float minR = surfaceWorld + 0.05f;
            float maxR = math.max(minR, orbitCenterWorld - 0.05f);
            return math.clamp(mid, minR, maxR);
        }

        /// <summary>
        /// World position of a defense slot relative to a planet center (no toroidal unwrap).
        /// Angle matches minimap level dots; radius is surface↔orbit midpoint.
        /// </summary>
        public static float3 GetSlotWorldPosition(
            float3 planetPosition,
            float planetSize,
            int planetLevel,
            int slotIndex,
            int slotCount)
        {
            float angle = GetEvenRingSlotAngle(slotIndex, slotCount);
            float radius = GetSlotRingRadiusWorld(planetSize, planetLevel);
            return new float3(
                planetPosition.x + math.cos(angle) * radius,
                FixedY,
                planetPosition.z + math.sin(angle) * radius);
        }

        /// <summary>
        /// Slot world position on the map tile nearest <paramref name="nearPosition"/> (toroidal).
        /// </summary>
        public static float3 GetSlotWorldPositionNear(
            float3 nearPosition,
            float3 planetPosition,
            float planetSize,
            int planetLevel,
            int slotIndex,
            int slotCount,
            float mapW,
            float mapH)
        {
            float3 planetNear = nearPosition +
                ToroidalMapEcs.ShortestOffsetXZ(nearPosition, planetPosition, mapW, mapH);
            planetNear.y = FixedY;
            float3 slot = GetSlotWorldPosition(
                planetNear, planetSize, planetLevel, slotIndex, slotCount);
            slot.y = FixedY;
            return slot;
        }

        /// <summary>
        /// How many defense slots an owned planet should expose (= clamped planet level).
        /// Neutral / unowned planets expose zero slots.
        /// </summary>
        public static int GetSlotCountForOwnedPlanet(int planetLevel)
        {
            return math.clamp(planetLevel, 1, PlanetEconomyMath.MaxPlanetLevel);
        }

        /// <summary>
        /// Max turret level from planet level alone (1..6). Does <b>not</b> include crown Lv7 —
        /// use the overload with the planet gem bank for that.
        /// </summary>
        public static int GetMaxTurretLevelForPlanet(int planetLevel)
        {
            return math.clamp(planetLevel, 1, PlanetEconomyMath.MaxPlanetLevel);
        }

        /// <summary>
        /// True when crown Lv7 may be built. Same rule as a Titan purchase: the world
        /// is already level 6, and <paramref name="currentPlanetGems"/> sits on that
        /// level's size-scaled cap. Reaching level 6 empties the bank, so a fresh
        /// level-6 world cannot build crown turrets until players fill the bar again.
        /// Moon-body hits expel stored gems. Any drop under the cap locks the rung
        /// until deposits put the bank back to max.
        /// </summary>
        /// <param name="planetLevel">Owned planet level.</param>
        /// <param name="currentPlanetGems">
        /// Gems stored on the planet (<c>PlanetState.CurrentGems</c>), not the moon reservoir.
        /// </param>
        /// <param name="planetScale">This world's body scale.</param>
        /// <param name="referenceHomeScale">
        /// Home-planet body scale for this match. The level-6 bank is the same
        /// size-scaled cap deposits use, so a small moon fills sooner.
        /// </param>
        public static bool IsCrownTurretUnlocked(
            int planetLevel,
            float currentPlanetGems,
            float planetScale,
            float referenceHomeScale)
        {
            // --- Level 6 only ---
            // A full bar below 6 levels the planet up and zeroes the bank in the same
            // deposit, so crown turrets cannot open on a world that is still climbing.
            if (planetLevel < PlanetEconomyMath.MaxPlanetLevel)
                return false;

            // --- Bank must sit on this world's level-6 cap ---
            // Home size is 6400 at level 6. A smaller world uses planetScale / home size.
            float maxGems = PlanetEconomyMath.GetMaxGemsForLevel(
                planetLevel, planetScale, referenceHomeScale);
            if (maxGems <= MoonGemFullEpsilon)
                return false;

            return currentPlanetGems >= maxGems - MoonGemFullEpsilon;
        }

        /// <summary>
        /// Max turret level including crown Lv7 when the planet gem bank is full.
        /// </summary>
        public static int GetMaxTurretLevelForPlanet(
            int planetLevel,
            float currentPlanetGems,
            float planetScale,
            float referenceHomeScale)
        {
            int baseMax = GetMaxTurretLevelForPlanet(planetLevel);
            if (IsCrownTurretUnlocked(
                    planetLevel, currentPlanetGems, planetScale, referenceHomeScale))
                return CrownTurretLevel;
            return baseMax;
        }
    }
}

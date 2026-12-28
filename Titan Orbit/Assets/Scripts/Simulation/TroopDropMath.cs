using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>One living defense turret, measured around its own planet.</summary>
    public struct TroopDropPad
    {
        /// <summary>Radians around the planet, same convention as <see cref="PlanetaryDefenseMath.GetEvenRingSlotAngle"/>.</summary>
        public float Angle;
        /// <summary>World distance this turret can shoot from its pad.</summary>
        public float Reach;
        /// <summary>Health left, 0 to 1.</summary>
        public float Health01;
        public int Slot;
    }

    /// <summary>
    /// How much of a troop drop a planet's turrets can shoot at. Troops leave the orbit
    /// ring and fly straight down to the surface, so a drop is one angle around the planet.
    /// A turret has a shot at a point on that flight when the point is inside its range and
    /// the planet body is not in between. Turrets only matter by how far around the planet
    /// they are from the drop, so everything here is measured from the planet center and
    /// needs no map size.
    /// </summary>
    public static class TroopDropMath
    {
        /// <summary>Points checked along one flight, evenly spaced in time.</summary>
        const int FlightSamples = 12;
        /// <summary>Extra reach for the size of a troop sphere.</summary>
        const float SphereReach = 0.75f;

        /// <summary>Signed turn from <paramref name="from"/> to <paramref name="to"/>, -PI to PI.</summary>
        public static float AngleDelta(float from, float to)
        {
            float delta = to - from;
            return delta - 2f * math.PI * math.round(delta / (2f * math.PI));
        }

        /// <summary>
        /// True when a shot between two points this far apart around the planet misses the body.
        /// Radii are from the planet center and both are outside the body.
        /// </summary>
        public static bool ClearOfPlanet(float radiusA, float radiusB, float separation, float bodyRadius)
        {
            float cos = math.cos(separation);
            // The body can only be in the way when the closest approach is between the two points.
            if (radiusA <= radiusB * cos || radiusB <= radiusA * cos)
                return true;
            float span = math.sqrt(math.max(1e-6f,
                radiusA * radiusA + radiusB * radiusB - 2f * radiusA * radiusB * cos));
            return radiusA * radiusB * math.abs(math.sin(separation)) >= bodyRadius * span;
        }

        /// <summary>
        /// Part of one troop flight, 0 to 1 by time, that a turret has a shot at.
        /// <paramref name="separation"/> is radians around the planet between turret and drop.
        /// </summary>
        public static float FlightCover(float separation, float planetSize, int planetLevel, float reach)
        {
            float body = BodyCollisionMath.GetPlanetBodyRadiusWorld(planetSize);
            float pad = PlanetaryDefenseMath.GetSlotRingRadiusWorld(planetSize, planetLevel);
            PlanetOrbitMath.GetRingRadiiWorld(planetSize, planetLevel, out _, out _, out float ring);
            float cos = math.cos(separation);
            float range = reach + SphereReach;
            int hit = 0;
            for (int i = 0; i < FlightSamples; i++)
            {
                // Same ease as PeopleTransportMath.EvaluateDeterministicHop.
                float t = (i + 0.5f) / FlightSamples;
                float r = math.lerp(ring, body, t * t * (3f - 2f * t));
                float distSq = pad * pad + r * r - 2f * pad * r * cos;
                if (distSq <= range * range && ClearOfPlanet(pad, r, separation, body))
                    hit++;
            }

            return hit / (float)FlightSamples;
        }

        /// <summary>
        /// Average <see cref="FlightCover"/> over a whole unload. The ring carries the ship
        /// clockwise while it launches, so a drop that starts at <paramref name="dropAngle"/>
        /// ends further round. <paramref name="firstLaunch"/> and <paramref name="lastLaunch"/>
        /// are seconds after the ship settles there.
        /// </summary>
        public static float DropCover(
            in TroopDropPad pad,
            float dropAngle,
            float planetSize,
            int planetLevel,
            float firstLaunch,
            float lastLaunch)
        {
            PlanetOrbitMath.GetRingRadiiWorld(planetSize, planetLevel, out _, out _, out float ring);
            float turn = PlanetOrbitMath.GetOrbitRingSpeed(planetSize) / math.max(0.01f, ring);
            float sum = 0f;
            for (int i = 0; i < 3; i++)
            {
                float angle = dropAngle - turn * math.lerp(firstLaunch, lastLaunch, i * 0.5f);
                sum += FlightCover(AngleDelta(pad.Angle, angle), planetSize, planetLevel, pad.Reach);
            }

            return sum / 3f;
        }
    }
}

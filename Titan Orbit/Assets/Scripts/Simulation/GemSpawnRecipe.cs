using TitanOrbit.Data;
using Unity.Mathematics;
using Random = Unity.Mathematics.Random;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Compact deterministic gem spawn recipe. Server Instantiates a local entity and broadcasts
    /// this payload; clients hydrate the same crystal from the same RNG (no gem ghosts).
    /// </summary>
    public struct GemSpawnRecipe
    {
        /// <summary>Burst launch (asteroid destroy, combat/ram spill). Soft mining nudge when false.</summary>
        public const byte FlagBurst = 1;

        /// <summary>Yellow territory-bonus tint. Mutually exclusive with <see cref="FlagMinerBonus"/>.</summary>
        public const byte FlagBonus = 2;

        /// <summary>Blue top-miner command-bonus tint. Mutually exclusive with <see cref="FlagBonus"/>.</summary>
        public const byte FlagMinerBonus = 4;

        public float3 Position;
        public float Value;
        public uint Salt;
        public float SpawnServerTime;
        public byte BurstIndex;
        public byte Flags;
        public float BurstIntensity;
        public int ExcludePickupNetworkId;
        public float ExcludePickupUntilServerTime;

        /// <summary>
        /// Ship that may pull this asteroid-destroy gem during the first-dibs window.
        /// 0 = anyone. Not part of <see cref="GemSpawnMath.ComputeSpawnId"/>.
        /// </summary>
        public int ExclusiveClaimNetworkId;

        public float3 LaunchDir;
        public float3 AddVelocity;
        public float LaunchSpeedMul;

        /// <summary>
        /// 1 when this crystal is cargo spilled by damage. Launch speed then lerps
        /// <see cref="GemExplosionSettings.DamageExpelPowerMin"/> to
        /// <see cref="GemExplosionSettings.DamageExpelPowerMax"/> by
        /// <see cref="BurstIntensity"/>. 0 keeps the asteroid / V-key formula.
        /// </summary>
        public byte UseDamageExpelPower;

        /// <summary>
        /// Server spawn id copied from the spawn RPC. Non-zero on client hydrate so
        /// tractor and consume events find this crystal even if a local rehash would differ.
        /// Server recipes leave this 0 and use <see cref="GemSpawnMath.ComputeSpawnId"/>.
        /// </summary>
        public int SpawnIdOverride;

        public bool Burst => (Flags & FlagBurst) != 0;

        /// <summary>True when this crystal is the yellow triangle extra (not the blue miner extra).</summary>
        public bool IsBonusGem => Tint == GemVisualTint.TerritoryBonus;

        /// <summary>Packed tint — red, yellow triangle, or blue top-miner.</summary>
        public GemVisualTint Tint
        {
            get
            {
                if ((Flags & FlagMinerBonus) != 0)
                    return GemVisualTint.MinerCommander;
                if ((Flags & FlagBonus) != 0)
                    return GemVisualTint.TerritoryBonus;
                return GemVisualTint.Standard;
            }
        }

        /// <summary>
        /// Packs burst + tint. Yellow and blue never share a bit — a mixed flag would
        /// make client hydrate pick the first one and the two extras would look the same.
        /// </summary>
        public static byte PackFlags(bool burst, GemVisualTint tint)
        {
            byte flags = 0;
            if (burst)
                flags |= FlagBurst;
            if (tint == GemVisualTint.MinerCommander)
                flags |= FlagMinerBonus;
            else if (tint == GemVisualTint.TerritoryBonus)
                flags |= FlagBonus;
            return flags;
        }

        /// <summary>Legacy bool pack — true means yellow triangle, never blue miner.</summary>
        public static byte PackFlags(bool burst, bool isBonusGem) =>
            PackFlags(burst, isBonusGem ? GemVisualTint.TerritoryBonus : GemVisualTint.Standard);
    }

    /// <summary>
    /// Pose / kinematics resolved from a <see cref="GemSpawnRecipe"/> + explosion settings.
    /// Identical on server and client for the same recipe.
    /// </summary>
    public struct GemSpawnResolved
    {
        public int SpawnId;
        public float3 Position;
        public float Scale;
        public float3 Velocity;
        public float3 AngularVelocity;
        public float Value;
        public GemVisualTint Tint;
        public bool IsBonusGem => Tint == GemVisualTint.TerritoryBonus;
        public byte BurstIndex;
        public float SpawnServerTime;
        public int ExcludePickupNetworkId;
        public float ExcludePickupUntilServerTime;
        public int ExclusiveClaimNetworkId;
    }

    /// <summary>
    /// Shared gem spawn RNG. Must stay identical on server Instantiates and client hydrate.
    /// </summary>
    public static class GemSpawnMath
    {
        /// <summary>
        /// Play-plane origin. Client hydrate forces Y to 0 before it rebuilds the crystal.
        /// Hashing or launching from a hull Y left by PhysX (grind contact, often below the
        /// planar clamp) gave the client a different SpawnId and flight path — the mesh
        /// appeared, never received tractor / consume, and timed out.
        /// </summary>
        public static float3 PlanarOrigin(float3 position)
        {
            position.y = 0f;
            return position;
        }

        /// <summary>
        /// Stable session id from recipe fields (not a monotonic counter). 0 is reserved.
        /// Position is flattened to Y = 0 so server and client hash the same point.
        /// </summary>
        public static int ComputeSpawnId(in GemSpawnRecipe recipe)
        {
            uint h = math.hash(new uint4(
                math.hash(PlanarOrigin(recipe.Position)),
                recipe.Salt,
                math.asuint(recipe.SpawnServerTime),
                (uint)recipe.BurstIndex
                ^ ((uint)recipe.Flags << 8)
                ^ math.asuint(recipe.Value)
                ^ (uint)recipe.ExcludePickupNetworkId * 73856093u));
            int id = (int)h;
            return id == 0 ? 1 : id;
        }

        /// <summary>
        /// Builds a recipe from the historical <c>GemSpawning.Spawn</c> argument list.
        /// </summary>
        public static GemSpawnRecipe Create(
            float3 position,
            float value,
            uint salt,
            bool burst,
            float spawnServerTime,
            byte burstIndex = 0,
            GemVisualTint tint = GemVisualTint.Standard,
            float burstIntensity = 1f,
            int excludePickupNetworkId = 0,
            float excludePickupUntilServerTime = 0f,
            float3 launchDir = default,
            float3 addVelocity = default,
            float launchSpeedMul = 1f,
            bool damageExpelPower = false)
        {
            return new GemSpawnRecipe
            {
                Position = PlanarOrigin(position),
                Value = value,
                Salt = salt,
                SpawnServerTime = spawnServerTime,
                BurstIndex = burstIndex,
                Flags = GemSpawnRecipe.PackFlags(burst, tint),
                BurstIntensity = burstIntensity,
                ExcludePickupNetworkId = excludePickupNetworkId,
                ExcludePickupUntilServerTime = excludePickupUntilServerTime,
                LaunchDir = launchDir,
                AddVelocity = addVelocity,
                LaunchSpeedMul = launchSpeedMul,
                UseDamageExpelPower = (byte)(damageExpelPower ? 1 : 0),
            };
        }

        /// <summary>
        /// Rolls offset, scale, and launch from the recipe. False when value is not worth a gem.
        /// </summary>
        public static bool TryResolve(
            in GemSpawnRecipe recipe,
            GemExplosionSettings settings,
            out GemSpawnResolved resolved)
        {
            resolved = default;
            if (recipe.Value <= 0f)
                return false;

            settings ??= GemExplosionSettingsCache.ResolveOrDefault();
            // Same planar point the client hashes — see PlanarOrigin.
            float3 origin = PlanarOrigin(recipe.Position);
            var rng = Random.CreateFromIndex(math.hash(origin) + recipe.Salt + 17u);

            float3 planarLaunch = new float3(recipe.LaunchDir.x, 0f, recipe.LaunchDir.z);
            bool useForward = math.lengthsq(planarLaunch) > 0.01f;
            float3 spawnDir = useForward
                ? math.normalize(planarLaunch)
                : GemExplosionMath.RandomUnitXZ(ref rng);
            if (math.lengthsq(spawnDir) < 0.01f)
                spawnDir = new float3(0f, 0f, 1f);

            // Burst gems (asteroid destroy, cargo spill) start on the recipe origin.
            // Outward speed is the explosion. A radius offset made them appear
            // already clear of the rock or hull.
            float along = 0f;
            if (!recipe.Burst && !useForward)
                along = 0.8f * rng.NextFloat(0.3f, 1f);
            float3 offset = spawnDir * along;
            float scale = math.clamp(math.sqrt(recipe.Value) * 0.2f, 0.2f, 0.5f);
            float speedMul = math.max(0.01f, recipe.LaunchSpeedMul <= 0f ? 1f : recipe.LaunchSpeedMul);

            float3 vel;
            float3 ang;
            if (recipe.Burst)
            {
                vel = recipe.UseDamageExpelPower != 0
                    ? GemExplosionMath.DamageExpelVelocity(
                        spawnDir,
                        settings.DamageExpelPowerMin,
                        settings.DamageExpelPowerMax,
                        recipe.BurstIntensity)
                    : GemExplosionMath.BurstVelocity(
                        spawnDir,
                        settings.AsteroidExplosionSpeed,
                        settings.SpeedRandomMin,
                        settings.SpeedRandomMax,
                        recipe.BurstIntensity,
                        ref rng);
                vel *= speedMul;
                vel += recipe.AddVelocity;
                vel.y = 0f;
                ang = GemExplosionMath.BurstAngularVelocity(settings.AngularSpeedMax, ref rng);
            }
            else
            {
                float speed = rng.NextFloat(settings.MiningNudgeSpeedMin, settings.MiningNudgeSpeedMax);
                ang = GemExplosionMath.BurstAngularVelocity(settings.AngularSpeedMax * 0.35f, ref rng);
                vel = spawnDir * (speed * speedMul) + recipe.AddVelocity;
                vel.y = 0f;
            }

            int spawnId = recipe.SpawnIdOverride != 0
                ? recipe.SpawnIdOverride
                : ComputeSpawnId(recipe);
            resolved = new GemSpawnResolved
            {
                SpawnId = spawnId,
                Position = origin + offset,
                Scale = scale,
                Velocity = vel,
                AngularVelocity = ang,
                Value = recipe.Value,
                Tint = recipe.Tint,
                BurstIndex = recipe.BurstIndex,
                SpawnServerTime = recipe.SpawnServerTime,
                ExcludePickupNetworkId = recipe.ExcludePickupNetworkId,
                ExcludePickupUntilServerTime = recipe.ExcludePickupUntilServerTime,
                ExclusiveClaimNetworkId = recipe.ExclusiveClaimNetworkId,
            };
            return true;
        }
    }

    /// <summary>
    /// Expands an asteroid-destroy leftover into per-gem recipes (chord split + per-index salt).
    /// </summary>
    public static class GemBurstExpansion
    {
        static readonly float[] ChordScratch = new float[GemExplosionMath.AbsoluteMaxGemCount];

        /// <summary>
        /// Writes up to <see cref="GemExplosionMath.AbsoluteMaxGemCount"/> recipes into
        /// <paramref name="dst"/>. Returns how many were written.
        /// </summary>
        public static int FillRecipes(
            float3 origin,
            float remaining,
            uint seed,
            float spawnServerTime,
            GemVisualTint tint,
            GemExplosionSettings settings,
            GemSpawnRecipe[] dst)
        {
            // --- Any positive leftover / bonus is a gem ---
            // [TITAN-ORBIT] Triangle yellow is a small share of the red leftover. The old 0.25 floor
            // dropped that extra on typical rocks (SizeSmallBias keeps most leftovers < 5).
            if (dst == null || remaining <= 0f)
                return 0;

            settings ??= GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            var rng = Random.CreateFromIndex(seed);
            int count = GemExplosionMath.ResolveGemCountForUnitCap(
                remaining,
                settings.MinGemCount,
                settings.MaxGemCount,
                settings.MaxGemUnitValue,
                ref rng);

            GemChordValues.Fill(remaining, count, settings.MaxGemUnitValue, ChordScratch);

            int written = 0;
            for (int i = 0; i < count && written < dst.Length; i++)
            {
                float value = ChordScratch[i];
                if (value <= 0f)
                    continue;

                dst[written++] = GemSpawnMath.Create(
                    origin,
                    value,
                    seed + (uint)(i + 1) * 97u,
                    burst: true,
                    spawnServerTime,
                    burstIndex: (byte)i,
                    tint: tint);
            }

            return written;
        }
    }
}

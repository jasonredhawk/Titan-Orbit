using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server brain for AI ships and for a player hull in idle theatrical mode
    /// (<see cref="TheatricalAutopilotTag"/> plus <see cref="BotShipBrain"/>, never
    /// <see cref="BotShipTag"/>). That player toggles Attack, Mine, Capture,
    /// and Upgrade on the leaderboard. The mask arrives as
    /// <see cref="ShipInput.TheatricalFocus"/>. The brain picks among the jobs that
    /// are on. All four jobs on keeps this program and
    /// still obeys a team order. Spawned bots read <see cref="BotAiFocus"/> instead:
    /// Attack seeks a nearby ship, and a live comms order still wins while that
    /// job's bit is on. A comms Defend order can still post; the focus mask cannot.
    /// Decides a task about
    /// twice a second, then writes
    /// <see cref="ShipInput"/> every tick so the existing motor, guns, moon dock,
    /// deposit, and troop systems do the work. Every spawned ship, and the player's
    /// autopilot, upgrade first. Home and this hull both have to reach
    /// <see cref="ExpandLevel"/> before a capture is considered. From then on the team
    /// takes one world at a time with only as many ships as it needs, and everyone
    /// else keeps upgrading. A ship that just took a world upgrades for
    /// <see cref="CaptureRestSeconds"/> before it starts another. See
    /// <see cref="TryExpandCapture"/>.
    /// Upgrading means the home world until it is level 6, its gem
    /// bar is full, and every defense turret is at the cap that bar allows — crown
    /// level 7 once the bar is full. That full bar is also what unlocks a titan.
    /// Funding any other world waits. Each time the planet reaches a level, this hull is bought
    /// up to that same level before any pad is raised — a level-4 home sells a
    /// level-4 ship, then level-4 turrets, then the next gem bar. Cargo goes to the
    /// moon for that hull, and only then to the pads. A level-6 hull buys the titan its ladder
    /// unlocks once the bar is full, then crown turrets are raised to level 7.
    /// A world just taken is funded only after
    /// home is finished: raised at least two levels (and at least to level 4) and
    /// garrisoned. On a home landing the ship buys the next hull
    /// the home moon can sell, then one rank each of gem capacity, firepower, move
    /// speed, and energy regen, leaving one deposit chunk for the planet. Each bot rolls
    /// one level-6 branch and the titan that branch unlocks, and buys them at home.
    /// Ready teammates add their troop
    /// holds together, so a planet one ship
    /// cannot zero is still taken when the fleet can carry the garrison in one wave.
    /// A load already in a friendly ring stays there until the hold is full or that
    /// planet can no longer pack a full sphere (surplus under ship level × planet level),
    /// unless an enemy is already inside bullet range. That fight leaves the ring.
    /// People still in flight seat before the hull thrusts out for another world.
    /// Spheres still inbound when a fight starts return to the planet. A short sphere sends
    /// it to the nearest friendly world in capture range that can still fill one.
    /// The 50% reserve is only the floor when no such world is in range.
    /// An unload on a hostile world picks one gap in the turrets and drops there. Only
    /// the turrets with a real shot at the troops' flight down that gap are
    /// destroyed first (<see cref="PlanTroopDrop"/>). The planet body blocks shots, so
    /// pads round the far side are left alone. Guns are locked
    /// in the ring, so a pad that does have that shot is killed from outside the
    /// ring before the first sphere launches. With nothing covering the drop,
    /// an unload already in the capture ring stays there until the hold is empty
    /// or the planet is captured, then until that world reaches its 49% garrison.
    /// An enemy inside this hull's attack detect range retasks immediately, ahead of mining,
    /// a troop load, and commander orders. An unload dwell that no turret can reach
    /// still finishes the drop.
    /// With nobody in range the previous job resumes.
    /// A landed gem deposit still finishes, because one thrust tick resets that metronome.
    /// While the attack holds, one enemy stays the target until they die, land, or
    /// leave a pad past attack detect range. The hull keeps thrusting and weaves on a
    /// held side and timer, then turns back onto the lead so the guns can
    /// fire. Point-mode guns stay on that lead while the nose slides; Forward-mode
    /// guns keep the nose nearer the lead so the burst still leaves along the
    /// hull. A titan fires as soon as the enemy is in range: point aim turns the
    /// turrets through a full circle, and the hull keeps its own flight heading.
    /// A bullet on a collision course adds one short, capped drift and keeps the same target.
    /// Asteroids, planets, and moons on the way are avoided by sampling headings
    /// toward the goal and taking the one that stays clear the longest. A rock
    /// on that line that is quicker to destroy than to go around is shot, which
    /// opens the lane. Planets and moons are solid: the hull goes around them.
    /// An enemy moon with its shield up is avoided at the shield shell. A
    /// friendly moon is avoided at its dock zone, because touching that zone
    /// starts a landing. The moon this hull is docking on
    /// stays off that list so the landing can reach the dock zone. When every
    /// heading is blocked and the hull has been sitting still for
    /// <see cref="AsteroidPushIdleSeconds"/>, it aims at the rock on the goal
    /// line, fires, and thrusts through the hole. The next rock is the closest
    /// one. A mine target inside gun range is fired at even when another body
    /// sits on that line, and the nose stays on that rock.
    /// A rock that only clips the body pad does not pull the nose off a shot.
    /// Point-mode guns fire at the aim point, so that bend misses the target.
    /// When the heading does leave the target, the burst is held. A titan that
    /// is already shooting an enemy keeps the burst: the dodge only turns the hull.
    /// A run of about 20 units or more holds afterburn — the same Shift overdrive a
    /// player uses — while the energy bar can pay for it, and lets go inside that
    /// so the last stretch is cruise speed.
    /// Loot from a rock that
    /// just broke is followed every tick so the hull does not sit out the scan
    /// while the gems coast away. After a ship kill, leftover cargo gems around
    /// that wreck are scooped the same way before the next rock. An attack intercept
    /// cycles <see cref="BotEngagePhase"/> (acquire, approach, commit, re-evaluate).
    /// Each tick is a distance and deadline compare. A missed window thrusts off the
    /// orbit ring, then resumes the same side and the same target. The brain holds fire while
    /// <see cref="ShipOrbitState.InOrbitRing"/> is set: a shot there restarts the troop wait.
    /// A fight that already reached gun range drops that hull once it leaves the band,
    /// and the next choose can take another job. A hunt that has not reached gun range
    /// yet may still close.
    /// <para>
    /// Runs inside the predicted fixed step, after NetCode copies the command buffer
    /// into <see cref="ShipInput"/> and before <see cref="ShipPhysicsDriveSystem"/>.
    /// That copy is OrderFirst and writes the latest buffer sample (default / no thrust
    /// when nobody owns the ghost). A system that is not itself OrderFirst cannot
    /// reliably sit between that copy and the drive, so the jets would show thrust
    /// that the motor never applied.
    /// </para>
    /// Map width and height come from <see cref="MapStateSingleton"/> via
    /// <see cref="ToroidalMapEcs.TryGetMapSize"/>. Missing size skips the tick.
    /// A mine target already in shot range is kept. Otherwise a closer rock
    /// replaces it. Once that rock is gone, gems from the wreck are followed
    /// every tick. A ship kill does the same with cargo spilled around the
    /// wreck, then mining resumes. Ship and planet lists stay small and refresh every tick.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(ShipPhysicsMassSyncSystem))]
    [UpdateBefore(typeof(ShipPhysicsDriveSystem))]
    public partial struct BotShipBrainSystem : ISystem
    {
        const float DecisionInterval = 0.5f;
        /// <summary>
        /// Defend sticks to an enemy inside this distance. Attack uses
        /// <see cref="AttackDetectScale"/> of the hull's bullet range, so a ship
        /// engages a nearby enemy and does not cross the map.
        /// </summary>
        const float EngageRange = 9.8f;
        /// <summary>
        /// Attack and secondary ship detect range as a fraction of the previous
        /// reach. Guns still shoot to the full bullet range once a fight starts.
        /// </summary>
        const float AttackDetectScale = 0.7f;
        /// <summary>
        /// Seconds an approach or an in-ring commit may spend without a shot.
        /// One float compare per ship against <see cref="SystemAPI.Time.ElapsedTime"/>.
        /// </summary>
        const float EngageWindow = 4f;
        /// <summary>How long re-evaluate thrusts out of a ring before the same target resumes.</summary>
        const float OrbitBreakWindow = 1.5f;
        /// <summary>
        /// A living attack target is not replaced before this, even if another hull is closer.
        /// Death, landing, and leaving the leash do not wait it out. Long enough that
        /// two ships crossing or dodging do not swap the nose.
        /// </summary>
        const float CombatStickSeconds = 9f;
        /// <summary>
        /// After the stick expires, a new hull must be this much closer or the current one stays.
        /// Crossing in a dogfight is not a new priority.
        /// </summary>
        const float CombatSwitchMargin = 24f;
        /// <summary>
        /// Distance past gun range a fight may keep its target. Covers a dodge and a
        /// one-tick range flicker. Farther than this, the hull breaks off and the next
        /// choose can mine, capture, or pick someone else. Map width and height for the
        /// distance come from <see cref="MapStateSingleton"/>.
        /// </summary>
        const float CombatDisengagePad = 4f;
        /// <summary>
        /// Radians per second the fight aim may swing. The motor still yaws toward
        /// the command; this stops the command itself snapping between a slide, a
        /// dodge, and the lead. About 80 degrees per second, slow enough that a
        /// weave change reads as a turn instead of a left-right shake.
        /// </summary>
        const float CombatAimTurnRate = 1.4f;
        /// <summary>
        /// The same limit while coming about after a pass, with the nose far off the heading.
        /// Fast hulls would otherwise fly well out of range before they face the enemy again.
        /// </summary>
        const float CombatComeAboutRate = 2.8f;
        /// <summary>
        /// Heading error (radians, about 40 degrees) where <see cref="CombatComeAboutRate"/>
        /// starts to blend in. Outside the shot cone, so a weave change never uses it.
        /// </summary>
        const float CombatComeAboutAngle = 0.7f;
        /// <summary>Radians per second the weave offset may grow or shrink.</summary>
        const float CombatWeaveBiasRate = 0.55f;
        /// <summary>
        /// Closing bias off the lead, in radians. About 4 degrees, inside the
        /// shot cone, and the same sign for the whole engagement.
        /// </summary>
        const float EngageOrbitBias = 0.07f;
        /// <summary>
        /// Forward-mode fight bias off the lead, in radians. About 15 degrees,
        /// still inside <see cref="ShotFacingDot"/>, so a thrusting hull slides
        /// instead of flying straight down the shot.
        /// </summary>
        const float CombatForwardStrafeBias = 0.26f;
        /// <summary>Smallest weave off the lead while the hull is lining up a shot. About 8 degrees.</summary>
        const float CombatWeaveTrackMin = 0.14f;
        /// <summary>Largest weave off the lead while the hull is lining up a shot. About 16 degrees.</summary>
        const float CombatWeaveTrackMax = 0.28f;
        /// <summary>Smallest jink off the lead. About 24 degrees.</summary>
        const float CombatWeaveJinkMin = 0.42f;
        /// <summary>Largest jink off the lead. About 36 degrees, still inside the Point-mode shot.</summary>
        const float CombatWeaveJinkMax = 0.62f;
        /// <summary>Share of the hold distance where an attack pass veers off.</summary>
        const float CombatBreakScale = 0.5f;
        /// <summary>
        /// Share of the detect range where a hull that broke away turns back in. Under 1, so
        /// flying clear never reaches the range that drops the fight.
        /// </summary>
        const float CombatReturnScale = 0.55f;
        /// <summary>Most the nose leans off the enemy on the way in, in radians. About 63 degrees.</summary>
        const float CombatFarLean = 1.1f;
        /// <summary>The same once regular guns are in range. Inside <see cref="CombatPointFireDot"/>.</summary>
        const float CombatNearLean = 0.6f;
        /// <summary>
        /// The same while strafing a titan (about 14 degrees). Sliding fast sideways moves the lead
        /// up to 17 degrees the other way, and both have to fit inside <see cref="CombatPointFireDot"/>.
        /// </summary>
        const float TitanStrafeLean = 0.25f;
        /// <summary>Gap kept between the hulls when flying past a titan.</summary>
        const float TitanPassGap = 1.5f;
        /// <summary>Shortest look ahead for obstacles while breaking away.</summary>
        const float CombatBreakLook = 14f;
        /// <summary>
        /// Nose must keep the lead this far forward (dot) before a Point-mode
        /// fight shot. About 39 degrees, so the hull has to turn back in after a jink.
        /// </summary>
        const float CombatPointFireDot = 0.78f;
        /// <summary>
        /// Dodge bias off the lead, in radians. About 26 degrees. The nose stays
        /// on the fight; it does not spin perpendicular to the bullet.
        /// </summary>
        const float EvadeBias = 0.45f;
        /// <summary>How long one dodge side is held so the next bullet cannot flip it.</summary>
        const float EvadeLatchSeconds = 1.15f;
        /// <summary>Nose must be this close to the lead (dot) before a ship shot is fired. About 20 degrees.</summary>
        const float ShotFacingDot = 0.94f;
        /// <summary>
        /// Wider cone while a dodge drift is on, about 28 degrees, so the guns keep
        /// firing through the sway.
        /// </summary>
        const float EvadeFacingDot = 0.88f;
        /// <summary>A bullet that will pass inside this radius of the hull is dodged.</summary>
        const float EvadeRadius = 2.75f;
        /// <summary>Shots that arrive later than this are left to the orbit bias.</summary>
        const float EvadeHorizon = 0.4f;
        /// <summary>
        /// Ignore bullets farther than this on the toroidal XZ plane. Map width and
        /// height come from <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        const float EvadeScan = 36f;
        /// <summary>After a hull leaves the leash, ignore it this long so the next scan can pick someone else.</summary>
        const float EngageAvoidSeconds = 6f;
        /// <summary>
        /// While the goal is still a rock or a loose gem, guns answer an enemy
        /// inside this reach and the hull does not follow them. About 30% under
        /// the old 22. Past this, the asteroid stays the only target.
        /// </summary>
        const float SecondaryShotRange = 15.4f;
        /// <summary>
        /// Crystals counted as this kill's drop. Destroy bursts coast about 8u and a
        /// jam can shove one farther; past this the gem belongs to some other wreck.
        /// Measured from the rock, so a hull that fired from <see cref="MineShotReach"/>
        /// still acquires the drop and flies in.
        /// </summary>
        const float WreckGemRadius = 24f;
        /// <summary>
        /// Keep the same crystal while it drifts. Two gems in one burst must not swap
        /// the nose every tick.
        /// </summary>
        const float GemStickRadius = 6f;
        /// <summary>
        /// Hold fraction that sends the ship to a moon. Short of a full hold so the
        /// last scoop still fits. High enough that a trip is mostly gems.
        /// </summary>
        const float DepositFill = 0.9f;

        /// <summary>
        /// How full the hold must be before an ordered ship brings its gems in. Lower than
        /// <see cref="DepositFill"/>, because an order lasts three minutes and the commander wants to see
        /// it happen.
        /// </summary>
        const float OrderDeliverFill = 0.5f;
        /// <summary>
        /// How full the hold must be before an ordered ship may leave with its troops. While the planet
        /// can fill the rest of the hold, the ship stays and fills up. When it cannot, the ship goes with
        /// what it has. Less than half a crew is not worth the trip.
        /// </summary>
        const float OrderTroopFill = 0.5f;
        /// <summary>
        /// Room left in the hold when a mine order is finished. Matches the scoop cutoff:
        /// closer than this, the tractor will not take another gem, so the ship should
        /// deposit instead of shooting another rock.
        /// </summary>
        const float MineOrderFullGap = 0.5f;
        /// <summary>
        /// Auto-capture only considers planets inside this toroidal distance.
        /// Homes sit about 90 apart and neutrals clear them by about 40, so this
        /// reaches the next worlds over on a 300–1000 map without a map-wide raid.
        /// A capture already in progress ignores the range so the haul home for
        /// troops does not cancel the target. Map size comes from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        const float CaptureNearbyRange = 180f;
        /// <summary>
        /// Level home and the hull must both reach before an upgrading ship also
        /// captures. Below it the ship only upgrades. Homes start at level 3
        /// (MapGenerationSettings.homePlanetLevel), so a team raises its home once and
        /// matches its hulls before it expands. Finishing every home upgrade
        /// first costs over 30,000 gems, so waiting for that meant never capturing.
        /// Raise this to make AI teams build up for longer, lower it to expand sooner.
        /// </summary>
        const int ExpandLevel = 4;
        /// <summary>
        /// Seconds a ship upgrades after a capture before it starts another one.
        /// Half a full refill, which is how long a planet needs to grow its spare
        /// troops back from the 50% reserve. Joining a teammate skips this wait.
        /// </summary>
        internal const float CaptureRestSeconds = PlanetPopulationMath.FullRefillSeconds * 0.5f;
        /// <summary>
        /// Longest one capture may hold an upgrading ship. Past this, a ship with an
        /// empty hold goes back to upgrading instead of reloading for a world that
        /// regrows faster than this team can empty it.
        /// </summary>
        const float CaptureGiveUpSeconds = 180f;
        /// <summary>
        /// Attack seek for a spawned bot. Same toroidal reach as
        /// <see cref="CaptureNearbyRange"/>: the next ships over, not a march
        /// across the torus. Theatrical Attack still hunts the whole map.
        /// Map size comes from <see cref="MapStateSingleton"/>.
        /// </summary>
        const float AttackNearbyRange = 126f;
        const float FollowDistance = 8f;
        const float HoldDistance = 6f;
        /// <summary>
        /// Highest regular hull a planet can sell. Planet level caps the next purchase
        /// at the home world's current level, and planets themselves stop at 6, so a
        /// ship at this level has nothing left to buy from the planet it spawned at.
        /// </summary>
        const int MaxShipLevel = 6;
        /// <summary>Server-only roll for the level-6 goal and a fork that still reaches it. Not ghosted.</summary>
        static uint _upgradeRoll = 0xC001D00Du;
        const float DockShipRadius = 0.8f;
        const float DockZoneMultiplier = 1.05f;
        /// <summary>
        /// A ring or hold point stays this far past a moon's dock zone. Wider than
        /// <see cref="WorldAvoidWidePad"/>, so the point is never inside the keep-out.
        /// </summary>
        const float MoonGoalGap = 2f;
        /// <summary>
        /// Radians. A point dead ahead of or barely in front of the moon steps back behind it.
        /// The moon is moving away from that side.
        /// </summary>
        const float MoonTrailBias = 0.05f;
        /// <summary>
        /// How much fire the troops may fly through: the part of their flight each turret has
        /// a shot at (<see cref="TroopDropMath.DropCover"/>), added up over every turret.
        /// Turrets are destroyed before the drop until the rest fit under this. Lower lands
        /// more troops and clears more turrets.
        /// </summary>
        const float DropOpenCover = 0.3f;
        /// <summary>
        /// Same test once the hull is in the ring. A little looser, so landing a few degrees
        /// off the planned spot still counts.
        /// </summary>
        const float DropEnterCover = 0.4f;
        /// <summary>Looser again while troops are launching, so the drift round the ring does not stop a drop.</summary>
        const float DropHoldCover = 0.6f;
        /// <summary>Drop spots compared around the ring.</summary>
        const int DropCandidates = 24;
        /// <summary>Flight, in world units, worth making to avoid shooting one full-health turret.</summary>
        const float DropKillUnits = 90f;
        /// <summary>Cost of the fire left over a spot. Settles the drop in the middle of a gap.</summary>
        const float DropCoverUnits = 60f;
        /// <summary>How much better a new spot has to be before the hull changes its mind.</summary>
        const float DropStickUnits = 15f;
        /// <summary>Cost of a spot the gem moon is sitting on.</summary>
        const float DropMoonUnits = 120f;
        /// <summary>A hull this close to a dock zone leaves, even off a shot or a pad.</summary>
        const float MoonGrabGap = 0.35f;
        /// <summary>A parked hull gets out of the way when a moon will reach it within this many seconds.</summary>
        const float MoonSweepSeconds = 3.5f;
        /// <summary>Once clearing a moon's path, look this much further ahead before stopping again.</summary>
        const float MoonClearSeconds = 6f;
        /// <summary>Extra room off the moon's path before a clearing hull stops again.</summary>
        const float MoonClearGap = 1f;
        /// <summary>Fastest a moon travels along its ring (world units/s). Pads the braking distance.</summary>
        const float MoonDriftSpeed = 1.2f;
        /// <summary>Gap past the drawn rock so the hull sits close without touching it.</summary>
        const float MineSurfaceGap = 1.75f;
        /// <summary>Open fire once the rock surface is within this distance. Bullet range is ~30.</summary>
        const float MineShotReach = 20f;
        /// <summary>
        /// Stop inside the hull scoop. The live tractor settings use a hull range of 1,
        /// and a burst has more crystals than beams, so parking at 1.6 never absorbed
        /// the ones the tractor was not already pulling.
        /// </summary>
        const float CollectArrive = 0.45f;
        /// <summary>
        /// Collect has to finish the last units. <see cref="CruiseResumeGap"/> (7) parks
        /// the hull outside pickup and leaves thrust latched off while the gem sits there.
        /// </summary>
        const float CollectResumeGap = 0.45f;

        /// <summary>
        /// After thrust latches off, the hull must drift this far past the hold before
        /// thrust comes back. Stops the arrive-and-reverse twitch at a mine or escort hold.
        /// Scooping uses <see cref="CollectResumeGap"/> instead.
        /// </summary>
        const float CruiseResumeGap = 7f;
        /// <summary>Usual gap between the orbit ring and a ship that shoots a turret from outside it.</summary>
        const float SiegeRingGap = 3.5f;
        /// <summary>Share of the gun range a turret is shot from. The rest is room to be pushed around in.</summary>
        const float SiegeReachShare = 0.8f;
        /// <summary>A ship may sit this far inside its firing spot before it has to fly back out.</summary>
        const float SiegeInnerSlack = 2.25f;
        /// <summary>Farthest from the firing spot that still counts as being on it.</summary>
        const float SiegeMaxSlack = 3.2f;
        /// <summary>Braking distances that must fit before a coasting hull thrusts again.</summary>
        const float CruiseResumeBrakes = 2.5f;
        /// <summary>
        /// Afterburn (Shift) only while the toroidal run to the goal is at least this long.
        /// Shorter hops stay at cruise so the arrive brake is unchanged.
        /// </summary>
        const float OverdriveMinDistance = 20f;
        /// <summary>
        /// Let go of afterburn below this fraction of <see cref="ShipState.MaxEnergy"/>
        /// when regen cannot cover the burn, so a shot is still paid for.
        /// </summary>
        const float OverdriveEnergyFloor = 0.32f;
        /// <summary>Grab afterburn again only after regen climbs back to this fraction.</summary>
        const float OverdriveEnergyResume = 0.5f;
        /// <summary>
        /// Extra gap past the bullet-sweep radius while the goal is still far.
        /// The sweep sits near the physics sphere; the drawn rock puffs past it.
        /// </summary>
        const float AsteroidAvoidWidePad = 0.85f;
        /// <summary>Pad once the hull is close to its goal, so a gem beside a rock can still be reached.</summary>
        const float AsteroidAvoidTightPad = 0.45f;
        /// <summary>
        /// Extra gap past a planet or moon solid while the goal is close.
        /// Planet keep-out stays inside the orbit-ring inner edge so a haul can still enter the ring.
        /// </summary>
        const float WorldAvoidTightPad = 0.4f;
        /// <summary>Same gap while the goal is still far, so the turn starts before the hull meets the surface.</summary>
        const float WorldAvoidWidePad = 1.25f;
        /// <summary>Radians between path samples around the goal. Five steps each side, about 75 degrees.</summary>
        const float AsteroidFanStep = 0.26f;
        const int AsteroidFanSteps = 5;
        /// <summary>
        /// A rock that dies within this many seconds is worth shooting when the
        /// way around it takes longer. A corridor that is blocked on every heading
        /// may spend <see cref="AsteroidShootBlockedSeconds"/> to open a hole.
        /// </summary>
        const float AsteroidShootMaxSeconds = 2.4f;
        const float AsteroidShootBlockedSeconds = 4.2f;
        /// <summary>
        /// Point-mode guns fire at the aim point, not along a "close enough" nose.
        /// About 3.6 degrees. Past this, a skirted heading misses the target.
        /// </summary>
        const float AvoidFireDot = 0.998f;
        /// <summary>
        /// No sampled heading stays clear. After the hull sits under
        /// <see cref="AsteroidIdleSpeed"/> for this long, it shoots the rock
        /// on the goal line and thrusts through. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        const float AsteroidPushIdleSeconds = 3f;
        /// <summary>Planar speed below this counts as idling in a blocked asteroid field.</summary>
        const float AsteroidIdleSpeed = 2f;

        struct PlanetSnap
        {
            public Entity Entity;
            public int PlanetId;
            public TeamId Ownership;
            public float3 Position;
            public float Scale;
            public int Level;
            public int Population;
            public int HalfPopulation;
            public int MaxPopulation;
            public byte IsHome;
            /// <summary>Surface gem bank (<see cref="PlanetState.CurrentGems"/>), not the moon reservoir.</summary>
            public float CurrentGems;
            /// <summary>
            /// Home-planet body scale for this match. Gem caps and crown turrets divide by this.
            /// A home snap uses its own scale, so the bar stays on the 200 / 400 / 800 curve.
            /// </summary>
            public float ReferenceHomeScale;
            /// <summary>Gem-moon shield points. 0 when the moon component is missing or the shell is down.</summary>
            public float CurrentShield;
        }

        /// <summary>
        /// One planet or moon the steering pass treats as a solid circle.
        /// <see cref="KeepOut"/> is the ship-center distance. <see cref="Solid"/> is the
        /// body (or hostile shield) a bullet actually hits. Moons are recomputed
        /// every tick — they orbit, so they stay off the asteroid hash.
        /// </summary>
        struct NavBody
        {
            public float3 Position;
            public float KeepOut;
            public float Solid;
            /// <summary>Ship-center distance that touches this body, or that starts a landing on it.</summary>
            public float Grab;
            /// <summary>A friendly moon this hull is not flying to. Entering its zone lands the ship.</summary>
            public bool Docks;
            /// <summary>Moon velocity along its ring. Zero for a planet.</summary>
            public float2 Velocity;
        }

        /// <summary>Nearest circle on a heading, either a hashed asteroid or a <see cref="NavBody"/>.</summary>
        struct SteerBlock
        {
            public bool Valid;
            public bool Rock;
            public Entity Entity;
            public float3 Position;
            public float Clearance;
            public float Solid;
            /// <summary>Ship-center distance that touches this body, or that starts a landing on it.</summary>
            public float Grab;
            public float2 To;
            public float Dist;
            public float Enter;
        }

        struct ShipSnap
        {
            public int NetworkId;
            public TeamId Team;
            public float3 Position;
            /// <summary>Planar velocity from <see cref="ShipKinematics"/>. Zero when that component is missing.</summary>
            public float3 Velocity;
            /// <summary>Farthest the hull sticks out from <see cref="Position"/>, from <see cref="MeasureHullReach"/>.</summary>
            public float HullReach;
            /// <summary>1 for a titan. Its hull is several times the size of a regular ship's.</summary>
            public byte IsTitan;
            public byte Dead;
            public byte Landed;
            public int PeopleCapacity;
            public int ShipLevel;
            public int CurrentPeople;
            /// <summary>Planet whose orbit ring has this hull locked. 0 in open space.</summary>
            public int OrbitPlanetId;
            /// <summary>1 when <see cref="ShipOrbitState.OrbitLocked"/> is set on that planet.</summary>
            public byte OrbitLocked;
            /// <summary>1 when this dwell is latched to unload troops.</summary>
            public byte UnloadLatched;
            /// <summary>Planet a bot is already hauling troops toward. 0 when it is not.</summary>
            public int CapturePlanetId;
            /// <summary>
            /// 1 for a spawned bot or a player hull in idle theatrical mode.
            /// Capture math counts that hold. Other <see cref="BotShipIds.IsBot"/> checks stay put.
            /// </summary>
            public byte Commandable;
            /// <summary>
            /// 1 while this hull's task is <see cref="BotTaskKind.FundTurret"/>.
            /// Written back in the same scan so the next ship skips this pad.
            /// </summary>
            public byte FundingTurret;
            /// <summary>Planet <see cref="FundingTurret"/> is sitting on. 0 when that flag is clear.</summary>
            public int FundPlanetId;
            /// <summary>Pad index <see cref="FundingTurret"/> reserved.</summary>
            public byte FundSlot;
        }

        struct RockSnap
        {
            public float3 Position;
            public float Radius;
        }

        EntityQuery _bots;
        EntityQuery _planets;
        EntityQuery _ships;
        EntityQuery _rocks;
        EntityQuery _gems;
        /// <summary>Gem-bearing rocks for mine-target choice. Not used for steering.</summary>
        NativeList<RockSnap> _mineRocks;
        /// <summary>Nearby-cell indices filled by <see cref="BulletObstacleSpatialHash.GatherNearby"/>.</summary>
        NativeList<int> _nearbyRocks;
        NativeHashSet<int> _nearbySeen;
        /// <summary>Planet and moon circles for the ship currently being steered. Cleared each hull.</summary>
        NativeList<NavBody> _navBodies;
        BulletObstacleSpatialHash _asteroidHash;

        public void OnCreate(ref SystemState state)
        {
            // Spawned bots and theatrical player hulls both carry BotShipBrain.
            // BotShipTag stays on spawned bots only — a player hull must not take it,
            // or disconnect cleanup and the roster would treat that player as a bot.
            _bots = state.GetEntityQuery(
                ComponentType.ReadOnly<BotShipBrain>(),
                ComponentType.ReadOnly<ShipTag>());
            _planets = state.GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _ships = state.GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GhostOwner>());
            _rocks = state.GetEntityQuery(
                ComponentType.ReadOnly<AsteroidTag>(),
                ComponentType.ReadOnly<AsteroidState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _gems = state.GetEntityQuery(
                ComponentType.ReadOnly<GemTag>(),
                ComponentType.ReadOnly<GemState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GemMotionState>());
            // No RequireForUpdate on the brain query. A theatrical hull can be the
            // first brain this match, added earlier this tick by
            // TheatricalAutopilotServerSystem. An empty list returns below.
            _mineRocks = new NativeList<RockSnap>(64, Allocator.Persistent);
            _nearbyRocks = new NativeList<int>(32, Allocator.Persistent);
            _nearbySeen = new NativeHashSet<int>(32, Allocator.Persistent);
            _navBodies = new NativeList<NavBody>(32, Allocator.Persistent);
            BotShipOrderLogic.EnsureSingleton(state.EntityManager);
        }

        public void OnDestroy(ref SystemState state)
        {
            if (_asteroidHash.IsCreated)
                _asteroidHash.Dispose();
            if (_mineRocks.IsCreated)
                _mineRocks.Dispose();
            if (_nearbyRocks.IsCreated)
                _nearbyRocks.Dispose();
            if (_nearbySeen.IsCreated)
                _nearbySeen.Dispose();
            if (_navBodies.IsCreated)
                _navBodies.Dispose();
        }

        public void OnUpdate(ref SystemState state)
        {
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return;

            float now = (float)SystemAPI.Time.ElapsedTime;
            float dt = SystemAPI.Time.DeltaTime;
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            var em = state.EntityManager;
            using var bots = _bots.ToEntityArray(Allocator.Temp);
            if (bots.Length == 0)
                return;

            // A copy, because buying a hull below can move entities and break a direct view.
            // Which order each ship follows was already decided by BotOrderSplit.
            using NativeArray<BotTeamOrder> orders = BotShipOrderLogic.CopyOrders(em);
            bool haveOrders = orders.Length > 0;

            // No human hull in the match: keep the bots spawned, but do not mine, haul, or fight.
            if (!MatchHasHuman())
            {
                ParkIdle(em, bots);
                return;
            }

            // Ownership is what ends a capture order. Gather before the early scan so a
            // planet that just flipped retasks this tick, not half a second later.
            using var planets = GatherPlanets(em);
            bool anyDecide = false;
            bool anyLoot = false;
            for (int i = 0; i < bots.Length; i++)
            {
                if (!em.HasComponent<BotShipBrain>(bots[i]) || !em.HasComponent<ShipState>(bots[i]))
                    continue;
                if (em.GetComponentData<ShipState>(bots[i]).IsDead)
                    continue;
                var earlyBrain = em.GetComponentData<BotShipBrain>(bots[i]);
                if (earlyBrain.Task == BotTaskKind.Mine || earlyBrain.Task == BotTaskKind.Collect)
                    anyLoot = true;
                if (earlyBrain.NextDecisionTime <= now)
                {
                    anyDecide = true;
                    continue;
                }

                if (!haveOrders || !em.HasComponent<GhostOwner>(bots[i]))
                    continue;
                var earlyShip = em.GetComponentData<ShipState>(bots[i]);
                int earlyId = em.GetComponentData<GhostOwner>(bots[i]).NetworkId;
                BotTeamOrder earlyOrder = BotOrderSplit.OrderFor(orders, earlyShip.Team, earlyId, earlyBrain, now);
                if (earlyOrder.IsActive(now) && earlyOrder.Includes(earlyId) &&
                    !OrderAlreadyFinished(earlyOrder, earlyBrain) &&
                    (OrderNeedsRetask(earlyOrder, earlyBrain) ||
                     CommanderTaskDone(earlyOrder, earlyBrain, earlyShip, planets.AsArray(), em, mapW, mapH)))
                    anyDecide = true;
            }
            using var ships = GatherShips(em);
            // Rocks every loot tick so a kill is noticed on the next tick, not half a
            // second later. The bullet hash stays on the decision scan. Gems are built
            // only once a wreck actually needs a scoop (one shared hash, not per ship).
            if (anyDecide)
                RefreshAsteroidHash(mapW, mapH);
            else if (anyLoot)
                RefreshMineRocks();
            NativeArray<RockSnap> rocks = _mineRocks.AsArray();
            GemSpatialHash lootGems = default;
            if (anyDecide)
                lootGems = BuildGemHash(mapW, mapH);
            // Combat retasks every tick. Rocks and gems are rebuilt once on the tick a
            // fight ends, so a hull can go back to mining without a half-second hole.
            bool simResourcesReady = anyDecide;
            float claimNow = (float)orbitElapsed;
            using var commanderShips = _ships.ToEntityArray(Allocator.Temp);
            using var commanderOwners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);

            for (int i = 0; i < bots.Length; i++)
            {
                Entity shipEntity = bots[i];
                if (!em.Exists(shipEntity) ||
                    !em.HasComponent<ShipState>(shipEntity) ||
                    !em.HasComponent<LocalTransform>(shipEntity) ||
                    !em.HasComponent<GhostOwner>(shipEntity) ||
                    !em.HasComponent<ShipInput>(shipEntity) ||
                    !em.HasComponent<BotShipBrain>(shipEntity))
                    continue;

                var ship = em.GetComponentData<ShipState>(shipEntity);
                var brain = em.GetComponentData<BotShipBrain>(shipEntity);
                if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                {
                    if (ship.IsDead && brain.WantsHealthRank == 0)
                    {
                        brain.WantsHealthRank = 1;
                        em.SetComponentData(shipEntity, brain);
                    }
                    em.SetComponentData(shipEntity, new ShipInput());
                    ClearDeposit(em, shipEntity);
                    int idleId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;
                    BotTeamOrder idleOrder = BotOrderSplit.OrderFor(orders, ship.Team, idleId, brain, now);
                    // A player's paint stays theirs. Commander skin is a bot-only copy.
                    if (BotShipIds.IsBot(idleId))
                    {
                        BotShipAimLogic.Clear(em, shipEntity);
                        BotShipPresentation.ApplyCommanderSkin(
                            em, shipEntity, idleId, idleOrder, now, commanderShips, commanderOwners);
                    }
                    continue;
                }

                // Drive job is WithAll<Simulate>. Unowned ghosts can sit with it disabled,
                // which leaves ShipInput.Thrust true for the jets and zero velocity on the hull.
                if (em.HasComponent<Simulate>(shipEntity) && !em.IsComponentEnabled<Simulate>(shipEntity))
                    em.SetComponentEnabled<Simulate>(shipEntity, true);

                // Spawn writes the ladder. A bot that missed that write still gets one
                // fixed path on its first tick, chosen from a level-6 hull and walked
                // backward. It is not the player's menu path.
                if (em.HasComponent<BotShipTag>(shipEntity))
                    EnsureRemoteRoute(em, shipEntity);

                // Player hulls with no menu ladder still remember one level-6 goal.
                // Bots with a route ignore this roll when they buy.
                EnsureLevel6Goal(ref brain, ship.ShipLevel, ship.BranchIndex);

                float3 pos = em.GetComponentData<LocalTransform>(shipEntity).Position;
                int networkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;
                bool landed = false;
                bool docking = false;
                bool takingOff = false;
                byte moonThrustCut = 0;
                int dockedPlanetId = 0;
                if (em.HasComponent<ShipMoonDockState>(shipEntity))
                {
                    var dock = em.GetComponentData<ShipMoonDockState>(shipEntity);
                    landed = dock.IsFullyLanded;
                    takingOff = dock.IsTakingOff;
                    docking = dock.MoonPlanetId != 0 && !dock.IsTakingOff;
                    moonThrustCut = dock.ThrustCut;
                    if (landed)
                        dockedPlanetId = dock.MoonPlanetId;
                }
                if (landed)
                    brain.AttributeBoughtWhileLanded = 0;
                if (ship.MaxEnergy > 1f)
                {
                    float energyFrac = ship.CurrentEnergy / math.max(1f, ship.MaxEnergy);
                    bool guns = brain.Task == BotTaskKind.Mine ||
                                brain.Task == BotTaskKind.Collect ||
                                brain.Task == BotTaskKind.Attack;
                    if (guns && energyFrac < 0.2f)
                        brain.WantsEnergyRegen = 1;
                    else if (guns && energyFrac > 0.65f)
                        brain.WantsOffenseRank = 1;
                }

                bool inOrbit = false;
                int orbitPlanetId = 0;
                if (em.HasComponent<ShipOrbitState>(shipEntity))
                {
                    var orbit = em.GetComponentData<ShipOrbitState>(shipEntity);
                    inOrbit = orbit.InOrbitRing;
                    if (inOrbit)
                        orbitPlanetId = orbit.OrbitPlanetId;
                }

                int inbound = 0;
                if (em.HasComponent<ShipPeopleTransferState>(shipEntity))
                    inbound = math.max(0, (int)math.round(
                        em.GetComponentData<ShipPeopleTransferState>(shipEntity).PeopleInTransit));

                // Read the toggles before this tick's brain write replaces ShipInput.
                // TheatricalAutopilotServerSystem already ran, so the tag matches
                // the command NetCode just copied. Spawned bots read BotAiFocus.
                TheatricalAiFocus focus = ReadTheatricalFocus(em, shipEntity, out bool spawnedBot);
                bool focusChanged = (byte)focus != brain.AppliedTheatricalFocus;
                bool taskBlocked = !TheatricalAiFocusRules.AllowsTask(focus, brain.Task);
                bool quarryGone = false;
                int attackQuarryId = brain.Task == BotTaskKind.Attack ? brain.GoalNetworkId : 0;
                if ((brain.Task == BotTaskKind.Follow || brain.Task == BotTaskKind.Attack) &&
                    brain.GoalNetworkId != 0)
                {
                    if (TryShipPosition(ships.AsArray(), brain.GoalNetworkId, out float3 tracked))
                        brain.Goal = tracked;
                    else if (brain.TheatricalHunt != 0 && brain.Task == BotTaskKind.Attack)
                    {
                        // The hunted hull died or left the match. Drop the id so the
                        // next choose picks someone else instead of flying at a wreck.
                        quarryGone = true;
                        brain.GoalNetworkId = 0;
                        brain.TheatricalHunt = 0;
                    }
                }

                BotTeamOrder liveOrder = BotOrderSplit.OrderFor(orders, ship.Team, networkId, brain, now);
                bool orderOpen = liveOrder.IsActive(now) && liveOrder.Includes(networkId)
                                 && !OrderAlreadyFinished(liveOrder, brain);
                // A finished mine, deposit, or capture must not wait out the half-second
                // scan. The hold is full, already empty, the troops are all dropped, or the
                // planet is already friendly.
                bool orderNow = orderOpen &&
                                (OrderNeedsRetask(liveOrder, brain) ||
                                 CommanderTaskDone(liveOrder, brain, ship, planets.AsArray(), em, mapW, mapH));
                // A level-6 hull still owes its titan while home has a free slot.
                // A load that is no longer this ship's job is dropped on this tick. An
                // unload already in the ring still finishes. Transport orders are the exception.
                bool oweTitan = ShipOwesTitan(em, shipEntity, ship, planets.AsArray());
                bool transportOrder = orderOpen && liveOrder.Task == BotTaskKind.Transport;
                // The same gate as in Choose. A ship that may not take the order keeps its own program.
                bool regroupOrder = orderOpen && liveOrder.Task == BotTaskKind.Regroup &&
                                    (spawnedBot
                                        ? TheatricalAiFocusRules.AllowsSpawnedOrder(focus, liveOrder.Task)
                                        : TheatricalAiFocusRules.IsClassicProgram(focus));
                bool pullLoad = !transportOrder && !regroupOrder &&
                                brain.Task == BotTaskKind.LoadTroops &&
                                brain.FundBeforeCapture != 0;
                // A funding landing empties the hold. An attack or a capture keeps the
                // health reserve, and that reserve is not a reason to stay docked.
                NoteGemBuffer(ref brain, em, planets.AsArray(), ship.Team, focus);
                // A moon that is already taking gems must finish. Thrust here undocks and
                // resets the deposit metronome.
                bool finishingDeposit = landed && CargoBanks(ship, brain) && dockedPlanetId != 0 &&
                                        TryPlanet(planets.AsArray(), dockedPlanetId, out PlanetSnap dockedMoon) &&
                                        dockedMoon.Ownership == ship.Team;
                ReadGuns(
                    em, shipEntity, out float gunRange, out float bulletSpeed,
                    out float rockDps, out float shotCost);
                // The quarry flew past gun range. Drop it before this tick's choose,
                // so the same hull is not turned back into a chase. A hunt that has
                // not reached the band yet is left alone and may still close.
                bool brokeOff = TryBreakOffOutOfRange(
                    ref brain, ships.AsArray(), pos, AttackDetectRange(gunRange), mapW, mapH, now);
                // Assigned before the call. The && can skip TryCombatTarget, and the
                // compiler then treats the out variable as unassigned inside if (combat).
                ShipSnap combatTarget = default;
                // Attack toggled off: do not peel off a mine, capture, or defend
                // just because someone drifted into gun range.
                bool combat = TheatricalAiFocusRules.AllowsAttack(focus) &&
                              !finishingDeposit &&
                              TryCombatTarget(
                                  ref brain, ships.AsArray(), pos, ship.Team, networkId, AttackDetectRange(gunRange),
                                  mapW, mapH, now, out combatTarget);
                // A load leaves the ring when an enemy is already in gun range.
                // An unload keeps the jets off until the hold is empty or the planet
                // is captured, because thrust would stop the drop mid-sphere.
                // Under a pad that covers the drop is not that dwell: BuildInput thrusts on
                // to an open gap, or clear of the ring to shoot the pad first.
                // A pad on the far side of the planet does not cover it, so the unload stays.
                bool holdUnloadOrbit = HoldOrbitForTroopUnload(
                    brain, ship, inOrbit, orbitPlanetId, planets.AsArray());
                if (holdUnloadOrbit)
                    combat = false;
                // The target left gun range. Pick the next job this tick instead of
                // coasting at the last intercept until the half-second scan.
                // A map hunt keeps a far living quarry. A gun-range fight does not,
                // so the hull can go back to another toggled job when that ship leaves.
                bool huntFar = brain.TheatricalHunt != 0 &&
                               brain.Task == BotTaskKind.Attack &&
                               brain.GoalNetworkId != 0;
                bool lostAttack = !combat &&
                                  brain.Task == BotTaskKind.Attack &&
                                  brain.GoalNetworkId != 0 &&
                                  !huntFar;
                // A living hull that left the band is a break-off, not a wreck.
                // Death and a hunt that vanished leave cargo gems at the last pose.
                bool killWreck = false;
                float3 killOrigin = brain.Goal;
                if (!combat && brain.Task == BotTaskKind.Attack)
                {
                    if (quarryGone)
                        killWreck = true;
                    else if (attackQuarryId != 0)
                    {
                        if (!TryShip(ships.AsArray(), attackQuarryId, out ShipSnap fallen))
                            killWreck = true;
                        else if (fallen.Dead != 0)
                        {
                            killWreck = true;
                            killOrigin = fallen.Position;
                        }
                    }
                }
                // A hull parked by a cleared mask must leave that stop on the tick a
                // job is turned back on. Waiting for the half-second scan looks stuck.
                bool parkedWithWork = brain.Task == BotTaskKind.None &&
                                      !TheatricalAiFocusRules.IsIdle(focus);
                bool decide = combat || lostAttack || brokeOff || quarryGone || focusChanged || taskBlocked ||
                              parkedWithWork ||
                              brain.NextDecisionTime <= now || orderNow ||
                              pullLoad;
                // Combat sets decide every frame. Ability ranks and nothing else here
                // should wait for the half-second scan.
                bool halfSecondScan = false;
                if (combat)
                {
                    int taskBefore = (int)brain.Task;
                    float3 goalBefore = brain.Goal;
                    // Inside the gun band. Clearing the hunt flag means leaving that
                    // band breaks the fight off, and the next choose can mine or capture.
                    brain.TheatricalHunt = 0;
                    SetAttack(ref brain, combatTarget, now);
                    if ((int)brain.Task != taskBefore ||
                        math.distancesq(goalBefore, brain.Goal) > 16f)
                        brain.ThrustHeld = 1;
                }
                else if (decide)
                {
                    if (!simResourcesReady)
                    {
                        RefreshAsteroidHash(mapW, mapH);
                        if (lootGems.IsCreated)
                            lootGems.Dispose();
                        lootGems = BuildGemHash(mapW, mapH);
                        rocks = _mineRocks.AsArray();
                        simResourcesReady = true;
                    }

                    halfSecondScan = true;
                    BotTeamOrder order = liveOrder.IsActive(now) && liveOrder.Includes(networkId)
                        ? liveOrder
                        : default;
                    int taskBefore = (int)brain.Task;
                    float3 goalBefore = brain.Goal;
                    // Spill from the fight is already in the world. Scoop that pile
                    // before Choose sends the hull back to a rock.
                    bool scoopedKill = false;
                    bool holdReadyToBank = ship.GemCapacity > 1f &&
                                           ship.CurrentGems >= ship.GemCapacity * DepositFill;
                    if (killWreck &&
                        !landed &&
                        !holdReadyToBank &&
                        TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine))
                    {
                        scoopedKill = TryCollectKillWreck(
                            ref brain, ship, networkId, pos, killOrigin,
                            in lootGems, _nearbyRocks, _nearbySeen,
                            mapW, mapH, em, claimNow);
                    }

                    if (!scoopedKill)
                        Choose(
                        ref brain, shipEntity, ship, networkId, pos, inbound, landed, dockedPlanetId, order,
                        planets.AsArray(), ships.AsArray(),
                        rocks,
                        in lootGems, _nearbyRocks, _nearbySeen,
                        mapW, mapH, gunRange, em, now, claimNow, holdUnloadOrbit, focus, spawnedBot, oweTitan);
                    if (landed && (brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade))
                    {
                        // The next hull is the job. Any friendly moon already above this
                        // hull can sell that card, including the world being filled.
                        // The assigned moon still counts when the ship was sent there.
                        bool moonCanSell = dockedPlanetId != 0 &&
                                           ship.ShipLevel < MaxShipLevel &&
                                           TryPlanet(planets.AsArray(), dockedPlanetId, out PlanetSnap dockedStore) &&
                                           dockedStore.Ownership == ship.Team &&
                                           dockedStore.Level > ship.ShipLevel;
                        bool assignedHere = dockedPlanetId != 0 &&
                                            TryPurchaseMoon(
                                                em, shipEntity, planets.AsArray(), ship.Team, networkId,
                                                ship.ShipLevel, spawnedBot, out PlanetSnap buyMoon) &&
                                            buyMoon.PlanetId == dockedPlanetId;
                        // A titan is bought at home, and only after that world's gem bar is full.
                        bool titanReady = dockedPlanetId != 0 &&
                                          ship.ShipLevel >= MaxShipLevel &&
                                          !IsAlreadyTitan(em, shipEntity) &&
                                          TryPlanet(planets.AsArray(), dockedPlanetId, out PlanetSnap titanStore) &&
                                          titanStore.Ownership == ship.Team &&
                                          titanStore.IsHome != 0 &&
                                          GemBankFull(titanStore);
                        TryBuy(em, shipEntity, ref ship, ref brain, moonCanSell || assignedHere || titanReady);
                    }
                    if (!orderNow)
                        brain.NextDecisionTime = now + DecisionInterval;
                    // A new goal starts from thrust-on. The latch then coasts once
                    // brakes can finish the stop, instead of carrying the old coast.
                    if ((int)brain.Task != taskBefore ||
                        math.distancesq(goalBefore, brain.Goal) > 16f)
                        brain.ThrustHeld = 1;
                }
                else if (regroupOrder && brain.Task == BotTaskKind.LoadTroops)
                {
                    // Leave the ring on the tick the hold is full. Without this the code below would
                    // take over and send the ship off to a capture of its own.
                    ApplyRegroupOrder(
                        ref brain, ship, pos, inbound, liveOrder, planets.AsArray(),
                        TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Capture));
                    if (brain.Task != BotTaskKind.LoadTroops)
                        brain.ThrustHeld = 1;
                }
                else if (brain.Task == BotTaskKind.LoadTroops || brain.Task == BotTaskKind.UnloadTroops)
                {
                    // Keep the load decision current between scans: seat inbound troops,
                    // fill the hold, or leave a planet that can no longer pack a full sphere.
                    int taskBefore = (int)brain.Task;
                    float3 goalBefore = brain.Goal;
                    // A hull that already finished this sentence must not keep the
                    // ordered planet. The team order can still be timing out for
                    // teammates who have not delivered yet.
                    bool transport = liveOrder.IsActive(now) && liveOrder.Includes(networkId) &&
                                     liveOrder.Task == BotTaskKind.Transport &&
                                     !OrderAlreadyFinished(liveOrder, brain);
                    int orderedPlanetId = transport
                        ? CaptureOrderPlanetId(liveOrder, planets.AsArray(), mapW, mapH)
                        : 0;
                    // A world that is already ours ends this capture. The program below
                    // decides what is next, so one capture does not chain into another
                    // without the upgrades in between.
                    bool settled = !transport && CaptureSettled(brain, ship, planets.AsArray());
                    if (settled ||
                        !AdvanceTroops(
                            ref brain, ship, networkId, pos, planets.AsArray(), ships.AsArray(),
                            mapW, mapH, inbound,
                            transport, orderedPlanetId))
                    {
                        // The drop finished or the haul was blocked. Fund the planet, or
                        // buy the next hull, before sitting at home.
                        bool handed = TryPlanetInvestment(
                            ref brain, shipEntity, ship, networkId, pos, inbound, planets.AsArray(), ships.AsArray(),
                            rocks, in lootGems, _nearbyRocks, _nearbySeen,
                            mapW, mapH, em, claimNow, now, spawnedBot, oweTitan,
                            TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Upgrade),
                            TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Capture),
                            TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine));
                        if (!handed)
                        {
                            ClearCapture(ref brain);
                            if (TryHome(planets.AsArray(), ship.Team, out PlanetSnap home))
                                SetPlanet(ref brain, BotTaskKind.Hold, home);
                            else
                            {
                                brain.Task = BotTaskKind.None;
                                brain.GoalPlanetId = 0;
                                brain.GoalNetworkId = 0;
                            }
                        }
                    }

                    if ((int)brain.Task != taskBefore ||
                        math.distancesq(goalBefore, brain.Goal) > 16f)
                        brain.ThrustHeld = 1;
                }
                else if (!landed &&
                         TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine) &&
                         (brain.Task == BotTaskKind.Mine || brain.Task == BotTaskKind.Collect))
                {
                    // The half-second scan is what left miners parked on a dead rock.
                    // Follow the burst as soon as the rock is gone, then the next rock.
                    bool rockHeld = brain.Task == BotTaskKind.Mine &&
                                    TryKeepMineRock(ref brain, rocks, pos, mapW, mapH);
                    if (!rockHeld)
                    {
                        if (!lootGems.IsCreated)
                            lootGems = BuildGemHash(mapW, mapH);
                        TickLoot(
                            ref brain, ship, networkId, pos, rocks,
                            in lootGems, _nearbyRocks, _nearbySeen,
                            mapW, mapH, em, claimNow);
                    }
                }

                float3 velocity = float3.zero;
                if (em.HasComponent<ShipKinematics>(shipEntity))
                {
                    velocity = em.GetComponentData<ShipKinematics>(shipEntity).Velocity;
                    velocity.y = 0f;
                }

                LocalTransform shipTransform = em.GetComponentData<LocalTransform>(shipEntity);
                quaternion rotation = shipTransform.Rotation;
                DynamicBuffer<BulletElement> liveBullets = default;
                bool hasBullets = false;
                if (SystemAPI.TryGetSingletonEntity<ActiveBulletsTag>(out Entity bulletEntity) &&
                    em.HasBuffer<BulletElement>(bulletEntity))
                {
                    liveBullets = em.GetBuffer<BulletElement>(bulletEntity, true);
                    hasBullets = true;
                }

                // The task may have changed this tick. Refresh before the deposit intent
                // is written, so a new capture or attack keeps its reserve.
                NoteGemBuffer(ref brain, em, planets.AsArray(), ship.Team, focus);
                // Abilities are bought out at the rocks, never on the landing. The gems
                // flown home stay in the planet bank that pays for the next hull.
                // Before level 6 that is one helpful rank per outing. At level 6 the
                // outing fills every ability that is still short.
                bool outMining = !landed && !docking &&
                                 (brain.Task == BotTaskKind.Mine ||
                                  brain.Task == BotTaskKind.Collect ||
                                  brain.Task == BotTaskKind.Attack);
                int abilityCap = ship.ShipLevel >= MaxShipLevel ? 10 : 1;
                int bankLevel = math.max(1, ship.ShipLevel);
                if (TryHome(planets.AsArray(), ship.Team, out PlanetSnap abilityHome))
                    bankLevel = math.max(bankLevel, abilityHome.Level);
                if (halfSecondScan &&
                    TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Upgrade) &&
                    outMining &&
                    brain.AttributeBoughtWhileLanded < abilityCap)
                    TrySpendHelpfulAbility(em, shipEntity, ref ship, ref brain, bankLevel);

                bool allowOverdrive = true;
                bool isTitan = false;
                if (em.HasComponent<MegaShipState>(shipEntity) &&
                    em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                {
                    // Titans have no speed burst. That bit on a titan is turret aim.
                    allowOverdrive = false;
                    isTitan = true;
                }
                // Any part of the hull inside the moon shell starts its landing.
                float hullReach = MeasureHullReach(em, shipEntity, shipTransform);
                // Lasers reach much less far than bullets, so a turret is attacked from closer in.
                float siegeRange = isTitan
                    ? TitanSiegeRange(em, shipEntity, shipTransform.Scale, gunRange)
                    : gunRange;
                float energyRegen = 5f;
                float energyDrain = ShipOverdriveTuning.DefaultEnergyDrainPerSecond;
                if (em.HasComponent<ShipVitalsConfig>(shipEntity))
                    energyRegen = em.GetComponentData<ShipVitalsConfig>(shipEntity).EnergyRegenPerSecond;
                if (em.HasComponent<ShipMotorConfig>(shipEntity))
                {
                    float drain = em.GetComponentData<ShipMotorConfig>(shipEntity).ThrustEnergyDrainPerSecond;
                    if (drain > 0.01f)
                        energyDrain = drain;
                }

                // A hunt flag only matters while the task is still Attack. Any other
                // job this tick drops it, so the next scan is not stuck chasing.
                if (brain.Task != BotTaskKind.Attack)
                    brain.TheatricalHunt = 0;
                // A hunt that has not committed yet still closes past gun range.
                // TickEngage picks that leash. A fight that already had the band
                // ended in TryBreakOffOutOfRange.
                bool chaseAcrossMap = brain.TheatricalHunt != 0;
                ShipMotorConfig motor = em.HasComponent<ShipMotorConfig>(shipEntity)
                    ? em.GetComponentData<ShipMotorConfig>(shipEntity)
                    : default;
                // What this ship's brakes do at its mass right now. Every stop below is planned
                // with it, so a heavy hull lets go of thrust sooner instead of overshooting.
                float brake = ShipMassLogic.ResolveBrakeDeceleration(
                    ShipMassLogic.ComputeShipMass(
                        ShipMassLogic.ResolveHullMass(motor.HullMassReference, motor.Mass),
                        ship.CurrentGems,
                        ship.CurrentPeople));
                var input = BuildInput(
                    ref brain, ship, networkId, pos, rotation, velocity, brake,
                    landed, docking, moonThrustCut, inOrbit,
                    orbitPlanetId, inbound,
                    planets.AsArray(), ships.AsArray(),
                    mapW, mapH, gunRange, siegeRange, bulletSpeed, orbitElapsed, now, dt, hasBullets, liveBullets, em,
                    allowOverdrive, energyRegen, energyDrain, chaseAcrossMap,
                    TheatricalAiFocusRules.AllowsAttack(focus),
                    !spawnedBot, (byte)focus, isTitan, hullReach,
                    out bool titanGunAim, out float3 titanGunPoint, out bool fighting);
                brain.AppliedTheatricalFocus = (byte)focus;
                float2 openAim = input.AimPlanarDir;
                bool openThrust = input.Thrust;
                // Map size is the same MapStateSingleton read at the top of OnUpdate.
                SteerAroundAsteroids(
                    ref input, ref brain, pos, rotation, velocity, brake, shipTransform.Scale, hullReach,
                    landed, docking, inOrbit, mapW, mapH, gunRange, siegeRange, rockDps,
                    ship.CurrentEnergy, shotCost, now, ship.Team, orbitElapsed,
                    planets.AsArray(), em, ref titanGunAim, ref titanGunPoint, out bool slidingIntoMoon);
                // Steering picked the path. This turns it into a nose heading and a
                // throttle that close on the goal instead of orbiting it.
                HoldFlightLine(
                    ref input, ref brain, motor, ship, brake, openAim, openThrust, slidingIntoMoon,
                    fighting, titanGunAim, isTitan, hullReach,
                    landed, docking, inOrbit, pos, rotation, velocity, planets.AsArray(), ships.AsArray(),
                    gunRange, siegeRange, orbitElapsed, now, mapW, mapH);
                // Fight headings are eased after asteroid steering, so a rock tangent
                // cannot snap the nose off the ship being shot. A push through a
                // blocked field keeps the nose on that rock until the lane opens.
                if (brain.AsteroidPushThrough == 0 &&
                    brain.GoalNetworkId != 0 &&
                    brain.AvoidSide == 0 &&
                    (brain.Task == BotTaskKind.Attack ||
                     brain.Task == BotTaskKind.Defend ||
                     brain.Task == BotTaskKind.Mine ||
                     brain.Task == BotTaskKind.Collect))
                    EaseShipAim(ref input, rotation, dt);
                // Flight heading is whatever steering left in AimPlanarDir. Turrets
                // then take the enemy lead, including behind the nose. Map width and
                // height are the MapStateSingleton values from the top of this tick.
                if (titanGunAim)
                    ApplyTitanTurretAim(ref input, pos, titanGunPoint, mapW, mapH);
                else if (TitanOrbitDebugFlags.RegularShipGunsPoint &&
                         brain.GoalNetworkId != 0 &&
                         !inOrbit &&
                         !landed &&
                         TryShip(ships.AsArray(), brain.GoalNetworkId, out ShipSnap gunTarget))
                {
                    // Point-mode barrels converge on AimPlanarDir. The nose keeps
                    // the orbit heading in MovePlanarDir so the hull can thrust
                    // around the lead without dragging the shot off the ship.
                    float3 gunLead = LeadAim(
                        pos, velocity, gunTarget.Position, gunTarget.Velocity,
                        bulletSpeed, gunRange, mapW, mapH);
                    ApplyRegularCombatGunAim(ref input, pos, gunLead, mapW, mapH);
                }
                // Commander material replaces bot paint while this hull is still on
                // the order. A finished objective drops it the same tick the ship
                // goes back to its own program. The same write on a player hull
                // would wipe their accents when the order ends.
                if (BotShipIds.IsBot(networkId))
                {
                    BotTeamOrder skinOrder = OrderAlreadyFinished(liveOrder, brain) ? default : liveOrder;
                    BotShipPresentation.ApplyCommanderSkin(
                        em, shipEntity, networkId, skinOrder, now, commanderShips, commanderOwners);
                }
                em.SetComponentData(shipEntity, input);
                em.SetComponentData(shipEntity, brain);
                // Teammate aim line, including a player hull this brain is flying in
                // theatrical mode. Identity only — a chased hull is a network id,
                // not a position rewritten every tick.
                // The next job is chosen while gems are still leaving the hold.
                // Publish that aim after the hull has left the moon, so the comms
                // line appears with the departure. Dock state is the
                // ShipMoonDockState read at the top of this ship.
                if (landed || takingOff)
                    BotShipAimLogic.Clear(em, shipEntity);
                else
                    BotShipAimLogic.Write(em, shipEntity, brain);

                bool wantDeposit = input.WantDepositGems;
                if (em.HasComponent<ShipDepositIntent>(shipEntity))
                    em.SetComponentData(shipEntity, new ShipDepositIntent { WantDepositGems = wantDeposit });
                else if (wantDeposit)
                    em.AddComponentData(shipEntity, new ShipDepositIntent { WantDepositGems = true });
            }

            if (lootGems.IsCreated)
                lootGems.Dispose();
        }

        static void ClearDeposit(EntityManager em, Entity ship)
        {
            if (em.HasComponent<ShipDepositIntent>(ship))
                em.SetComponentData(ship, new ShipDepositIntent());
        }

        /// <summary>
        /// True when a real player already has a team ship. Dead humans still count —
        /// they are in the match. Bots and hulls waiting on Join Team do not.
        /// </summary>
        bool MatchHasHuman()
        {
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            int count = math.min(owners.Length, states.Length);
            for (int i = 0; i < count; i++)
            {
                if (BotShipIds.IsBot(owners[i].NetworkId))
                    continue;
                if (states[i].Team == TeamId.None || states[i].AwaitingTeamSelection)
                    continue;
                return true;
            }

            return false;
        }

        /// <summary>Zeros thrust and drops a copied commander material. The entity stays in the world.</summary>
        static void ParkIdle(EntityManager em, NativeArray<Entity> bots)
        {
            for (int i = 0; i < bots.Length; i++)
            {
                Entity ship = bots[i];
                if (!em.Exists(ship))
                    continue;

                if (em.HasComponent<ShipInput>(ship))
                    em.SetComponentData(ship, new ShipInput());

                if (em.HasComponent<BotShipBrain>(ship))
                {
                    BotShipBrain brain = em.GetComponentData<BotShipBrain>(ship);
                    if (brain.Task != BotTaskKind.None || brain.GoalNetworkId != 0 || brain.GoalPlanetId != 0)
                        em.SetComponentData(ship, brain.ClearedKeepingGoal());
                }

                ClearDeposit(em, ship);
                BotShipAimLogic.Clear(em, ship);
                BotShipPresentation.ClearCommanderSkin(em, ship);
            }
        }

        /// <summary>
        /// Picks the next job for one AI ship. A deposit already in progress wins.
        /// An enemy already in gun range wins when Attack is toggled on.
        /// <paramref name="focus"/> is the theatrical mask, or <see cref="BotAiFocus"/>
        /// when <paramref name="spawnedBot"/> is true. The original four jobs
        /// (defend off) leave the team order and the home-moon grind in charge
        /// for an idle player hull. A spawned bot always picks among the bits
        /// that are on, after a comms order whose task is still allowed.
        /// Any other mix on a player hull beats a team order.
        /// </summary>
        static void Choose(
            ref BotShipBrain brain,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            bool landed,
            int dockedPlanetId,
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            float gunRange,
            EntityManager em,
            float now,
            float claimNow,
            bool holdUnloadOrbit,
            TheatricalAiFocus focus,
            bool spawnedBot,
            bool oweTitan)
        {
            // Every job off. Stop this tick, for the local hull and for a spawned bot.
            // Do not finish the rock, the deposit, or a comms sentence.
            if (TheatricalAiFocusRules.IsIdle(focus))
            {
                SetIdle(ref brain, pos);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // A mine order ends when the hold cannot take another gem. A deposit order
            // ends when the hold is empty. A capture order ends once that planet is
            // friendly, after any garrison drop still aboard. Until then the ship keeps
            // fetching troops and dropping them. It then uses its own program. The
            // team order stays up so a hull that is not done yet keeps following it.
            // Giving the order again moves its ExpireTime and retasks this ship.
            if (order.Task != BotTaskKind.None && order.Includes(networkId) &&
                !OrderAlreadyFinished(order, brain) &&
                CommanderTaskDone(order, brain, ship, planets, em, mapW, mapH))
            {
                BotOrderSplit.MarkFinished(order, ref brain);
                if (order.Task == BotTaskKind.Transport)
                    EndOrderedDrop(
                        ref brain, ship, planets, CaptureOrderPlanetId(order, planets, mapW, mapH), now);
            }

            // Cargo leaves only through GemDepositSystem: one shipLevel × planetLevel
            // chunk per beat, same as a player holding deposit. A funding landing
            // stays until the hold is empty. An attack or a capture leaves once only
            // the health reserve remains.
            // Attack, capture, and defend do not bank. Turning Mine and Upgrade off
            // lets the hull leave instead of sitting on the moon.
            bool bankJob = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine) ||
                           TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Upgrade);
            // An Upgrade order says where the gems go. On another moon the ship keeps its cargo and
            // leaves, instead of spending it all there first.
            bool upgradeOrder = order.Task == BotTaskKind.Upgrade && order.Includes(networkId) &&
                                !OrderAlreadyFinished(order, brain) &&
                                (!spawnedBot || TheatricalAiFocusRules.AllowsSpawnedOrder(focus, order.Task)) &&
                                (spawnedBot || TheatricalAiFocusRules.IsClassicProgram(focus));
            if (bankJob &&
                landed && CargoBanks(ship, brain) &&
                dockedPlanetId != 0 &&
                TryPlanet(planets, dockedPlanetId, out PlanetSnap docked) &&
                docked.Ownership == ship.Team &&
                (upgradeOrder
                    // Gems for turrets are not for the planet's bank, even on the right moon.
                    ? order.UpgradeTarget != BotUpgradeNoun.Turret &&
                      TryUpgradeOrderPlanet(
                          order, shipEntity, ship, networkId, pos, planets, mapW, mapH, em, spawnedBot,
                          out PlanetSnap wanted) && wanted.PlanetId == dockedPlanetId
                    : ShouldKeepBanking(
                        ref brain, shipEntity, ship, networkId, dockedPlanetId, planets, em, spawnedBot)))
            {
                // On a Capture order the ship only stops here for a moment. It must remember that it was
                // still filling its hold, or it would leave with the few troops it has.
                bool captureOrder = order.Task == BotTaskKind.Transport && order.Includes(networkId) &&
                                    !OrderAlreadyFinished(order, brain);
                if (!captureOrder)
                    ClearCapture(ref brain);
                SetDeposit(ref brain, docked);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // Gun range is the top priority when Attack is on. Mining, a troop load,
            // and a commander order resume on the tick that ship leaves range.
            // CapturePlanetId is left set so the haul continues after the fight.
            // An unload dwell is the exception: thrust stops the drop before the
            // hold is empty. Attack toggled off skips this, so a narrowed panel
            // is not dragged into a fight.
            if (TheatricalAiFocusRules.AllowsAttack(focus) &&
                !holdUnloadOrbit &&
                TryCombatTarget(
                    ref brain, ships, pos, ship.Team, networkId, AttackDetectRange(gunRange), mapW, mapH, now,
                    out ShipSnap combat))
            {
                brain.TheatricalHunt = 0;
                SetAttack(ref brain, combat, now);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // Spawned bots fly the leaderboard mask even when it is still the
            // original four jobs. A comms order wins first, but only for a job
            // that bit still allows. Then Defend (orbit unload), Upgrade, Capture,
            // Mine, and a nearby Attack. The old grind below would mine with Mine off.
            if (spawnedBot)
            {
                if (order.Task != BotTaskKind.None && order.Includes(networkId) &&
                    !OrderAlreadyFinished(order, brain) &&
                    TheatricalAiFocusRules.AllowsSpawnedOrder(focus, order.Task))
                {
                    ApplyOrder(
                        ref brain, shipEntity, ship, networkId, pos, inbound, order, planets, ships, rocks,
                        gems, nearby, seen, mapW, mapH, gunRange, em, claimNow, now,
                        spawnedBot, TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine),
                        TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Capture));
                    NoteTask(ref brain, ship.CurrentPeople, now);
                    return;
                }

                    TryApplyTheatricalFocus(
                    ref brain, shipEntity, ship, networkId, pos, inbound, focus, planets, ships, rocks,
                    gems, nearby, seen, mapW, mapH, em, claimNow, now, spawnedBot: true, oweTitan);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // Narrowed toggles. The brain picks among the jobs that are on.
            // All four on falls through to team orders and the hull grind.
            if (!TheatricalAiFocusRules.IsClassicProgram(focus) &&
                TryApplyTheatricalFocus(
                    ref brain, shipEntity, ship, networkId, pos, inbound, focus, planets, ships, rocks,
                    gems, nearby, seen, mapW, mapH, em, claimNow, now, spawnedBot: false, oweTitan))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            if (order.Task != BotTaskKind.None && order.Includes(networkId) &&
                !OrderAlreadyFinished(order, brain))
            {
                ApplyOrder(
                    ref brain, shipEntity, ship, networkId, pos, inbound, order, planets, ships, rocks,
                    gems, nearby, seen, mapW, mapH, gunRange, em, claimNow, now,
                    spawnedBot, mayMine: true, mayLoad: true);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // Upgrade first, then mix captures in once home and this hull reach
            // ExpandLevel. Home is raised to level 6, filled, and its turrets are
            // finished before any other world is funded. A level-6 hull buys its
            // titan from that home moon.
            if (TryPlanetInvestment(
                    ref brain, shipEntity, ship, networkId, pos, inbound, planets, ships,
                    rocks, in gems, nearby, seen, mapW, mapH, em, claimNow, now,
                    spawnedBot, oweTitan,
                    TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Upgrade),
                    TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Capture),
                    TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine)))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            bool nearFull = ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill;
            if (nearFull && TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap depositMoon))
            {
                SetDeposit(ref brain, depositMoon);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // A rock already in shot range stays. A closer one replaces it, so the
            // hull does not park on the far side of the nearer rock.
            if (TryKeepMineRock(ref brain, rocks, pos, mapW, mapH))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
            {
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            if (TryNearestRock(rocks, pos, mapW, mapH, out RockSnap rock))
            {
                SetMine(ref brain, rock);
                NoteTask(ref brain, ship.CurrentPeople, now);
                return;
            }

            // An enemy in gun range already took the task above. With none left, wait at home.
            if (TryHome(planets, ship.Team, out PlanetSnap home))
                SetPlanet(ref brain, BotTaskKind.Hold, home);
            NoteTask(ref brain, ship.CurrentPeople, now);
        }

        /// <summary>
        /// Theatrical toggles for a player hull, or <see cref="BotAiFocus"/> for a spawned bot.
        /// Called before this tick's brain overwrites <see cref="ShipInput"/>, so the
        /// idle-hull byte is still the one NetCode copied from the owner. Zero is idle
        /// for both. A bot with no component yet still uses the classic four jobs.
        /// </summary>
        static TheatricalAiFocus ReadTheatricalFocus(EntityManager em, Entity ship, out bool spawnedBot)
        {
            spawnedBot = em.HasComponent<BotShipTag>(ship);
            if (spawnedBot)
            {
                if (!em.HasComponent<BotAiFocus>(ship))
                    return TheatricalAiFocusRules.Classic;
                return TheatricalAiFocusRules.ResolveSpawned(
                    em.GetComponentData<BotAiFocus>(ship).Mask);
            }

            if (!em.HasComponent<TheatricalAutopilotTag>(ship) ||
                !em.HasComponent<ShipInput>(ship))
                return TheatricalAiFocusRules.Classic;

            byte raw = (byte)(em.GetComponentData<ShipInput>(ship).TheatricalFocus &
                              (byte)TheatricalAiFocus.All);
            return (TheatricalAiFocus)raw;
        }

        /// <summary>
        /// Drops the current job and cuts thrust. Used when every toggle is off,
        /// on the player's hull and on a spawned bot.
        /// </summary>
        static void SetIdle(ref BotShipBrain brain, float3 pos)
        {
            ClearCapture(ref brain);
            brain.Task = BotTaskKind.None;
            brain.Goal = pos;
            brain.GoalRadius = 0f;
            brain.GoalPlanetId = 0;
            brain.GoalNetworkId = 0;
            brain.TheatricalHunt = 0;
            brain.ThrustHeld = 0;
        }

        /// <summary>
        /// Picks one job that is still toggled on. A friendly world under attack first
        /// when Defend is on, then a hull the home moon can still sell, then a capture,
        /// then mining, then upgrading at cap, then a hunt. Always returns true so a
        /// turned-off job cannot sneak back in.
        /// <paramref name="spawnedBot"/> seeks enemies inside <see cref="AttackNearbyRange"/>.
        /// Defend, for a bot or a player hull, only posts on a friendly world where an
        /// enemy is orbit-locked and unloading. Distances use <paramref name="mapW"/>
        /// and <paramref name="mapH"/> from <see cref="MapStateSingleton"/>.
        /// </summary>
        static bool TryApplyTheatricalFocus(
            ref BotShipBrain brain,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            TheatricalAiFocus focus,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            float now,
            bool spawnedBot,
            bool oweTitan)
        {
            // A previous hunt ends unless this scan chooses Attack again below.
            brain.TheatricalHunt = 0;
            bool attack = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Attack);
            bool mine = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Mine);
            bool capture = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Capture);
            bool defend = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Defend);
            bool upgrade = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Upgrade);

            // An enemy locked in a friendly ring and unloading outranks a quiet haul.
            // A nearby ship that is not taking the world is not a defend post.
            bool threatened = defend &&
                              TryOrbitUnloadFriendly(planets, ships, ship.Team, out _);
            if (threatened &&
                ApplyDefendFocus(ref brain, ship, pos, planets, ships, mapW, mapH))
                return true;

            // Upgrade home and the hull, with captures mixed in once both reach ExpandLevel.
            // Upgrade alone does not go find a rock. Mine does.
            if (TryPlanetInvestment(
                    ref brain, shipEntity, ship, networkId, pos, inbound, planets, ships,
                    rocks, in gems, nearby, seen, mapW, mapH, em, claimNow, now,
                    spawnedBot, oweTitan, upgrade, capture, mine))
                return true;

            if (mine)
            {
                ApplyMineFocus(
                    ref brain, ship, networkId, pos, planets, rocks, in gems, nearby, seen,
                    mapW, mapH, em, claimNow);
                return true;
            }

            if (attack && ApplyAttackFocus(
                    ref brain, ship, networkId, pos, planets, ships, mapW, mapH, now, spawnedBot))
            {
                // 2 stays inside AttackNearbyRange. 1 may cross the torus.
                brain.TheatricalHunt = spawnedBot ? (byte)2 : (byte)1;
                return true;
            }

            if (defend && ApplyDefendFocus(ref brain, ship, pos, planets, ships, mapW, mapH))
                return true;

            // Every toggled job came up empty. Sit at home instead of running a
            // job the panel turned off.
            ClearCapture(ref brain);
            if (TryHome(planets, ship.Team, out PlanetSnap home))
                SetPlanet(ref brain, BotTaskKind.Hold, home);
            else
            {
                brain.Task = BotTaskKind.None;
                brain.GoalPlanetId = 0;
                brain.GoalNetworkId = 0;
            }

            return true;
        }

        /// <summary>
        /// Nearest living enemy. A spawned bot stops at <see cref="AttackNearbyRange"/>
        /// and does not camp an enemy world. An idle player hull may cross the torus,
        /// then sit outside the nearest enemy world when no ship is left.
        /// The gun-range leash is widened for this task in <see cref="TickEngage"/>.
        /// </summary>
        static bool ApplyAttackFocus(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            float now,
            bool spawnedBot)
        {
            ClearCapture(ref brain);
            int skip = brain.AvoidUntil > now ? brain.AvoidNetworkId : 0;
            // Half a torus is the farthest two points can be. max(map) covers that.
            // Spawned bots only seek someone already nearby.
            float hunt = spawnedBot ? AttackNearbyRange : math.max(mapW, mapH);
            if (TryNearestEnemy(ships, pos, ship.Team, networkId, hunt, mapW, mapH, out ShipSnap enemy, skip))
            {
                SetAttack(ref brain, enemy, now);
                return true;
            }

            if (spawnedBot)
                return false;

            if (!TryNearestEnemyPlanet(planets, pos, ship.Team, mapW, mapH, out PlanetSnap world))
                return false;

            // No ship to shoot. Sit outside that world until one launches.
            // Keeping the same planet does not reset the engage clock.
            if (brain.Task != BotTaskKind.Attack ||
                brain.GoalPlanetId != world.PlanetId ||
                brain.GoalNetworkId != 0)
            {
                brain.Task = BotTaskKind.Attack;
                brain.Goal = world.Position;
                brain.GoalRadius = 0f;
                brain.GoalPlanetId = world.PlanetId;
                brain.GoalNetworkId = 0;
                brain.EngagePhase = BotEngagePhase.Acquire;
                brain.EngageTries = 0;
                brain.ApproachSide = 0;
                brain.EngageDeadline = 0f;
            }
            else
                brain.Goal = world.Position;

            return true;
        }

        /// <summary>
        /// Same haul as the default program's tail: bank a full hold, stay on the
        /// current rock, scoop the burst, then the nearest rock. No capture.
        /// </summary>
        static void ApplyMineFocus(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            ClearCapture(ref brain);
            bool nearFull = ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill;
            if (nearFull && TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap bank))
            {
                SetDeposit(ref brain, bank);
                return;
            }

            if (TryKeepMineRock(ref brain, rocks, pos, mapW, mapH))
                return;

            if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
                return;

            if (TryNearestRock(rocks, pos, mapW, mapH, out RockSnap rock))
            {
                SetMine(ref brain, rock);
                return;
            }

            // Nothing left to shoot. Gems the bank will still take belong in a
            // friendly moon. A capture or attack haul does not dock just to drop
            // its health reserve.
            if (CargoBanks(ship, brain) &&
                TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap partial))
            {
                SetDeposit(ref brain, partial);
                return;
            }

            if (TryHome(planets, ship.Team, out PlanetSnap home))
                SetPlanet(ref brain, BotTaskKind.Hold, home);
        }

        /// <summary>
        /// Holds outside a friendly world that an enemy is taking. Orbit-locked and
        /// unloading is the only attack that counts. No such world means Defend
        /// does not pick a post.
        /// </summary>
        static bool ApplyDefendFocus(
            ref BotShipBrain brain,
            in ShipState ship,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH)
        {
            ClearCapture(ref brain);
            if (!TryPickOrbitUnloadDefend(ref brain, ship.Team, pos, planets, ships, mapW, mapH, out PlanetSnap post))
                return false;

            if (brain.Task == BotTaskKind.Defend && brain.GoalPlanetId == post.PlanetId)
            {
                brain.Goal = post.Position;
                return true;
            }

            SetPlanet(ref brain, BotTaskKind.Defend, post);
            return true;
        }

        /// <summary>
        /// Friendly world where an enemy is <see cref="ShipOrbitState.OrbitLocked"/>
        /// and unloading troops. Unload is the latched transfer direction, or a
        /// hold that still has people while locked on a world that team does not own.
        /// The closest such world to <paramref name="pos"/> wins. Distances are toroidal.
        /// </summary>
        static bool TryOrbitUnloadFriendly(
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            TeamId team,
            out PlanetSnap best)
        {
            best = default;
            bool found = false;
            // Gap is filled by the caller that also has the bot position. This
            // overload only answers "is anyone unloading" for the priority check.
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].Ownership != team)
                    continue;
                if (!EnemyUnloadingAt(ships, planets[i].PlanetId, team))
                    continue;
                best = planets[i];
                found = true;
                break;
            }

            return found;
        }

        /// <summary>
        /// Closest friendly world where an enemy is orbit-locked and unloading.
        /// Stay on the current post while that attack is still happening.
        /// A quiet friendly world, including home, is not a defend post.
        /// </summary>
        static bool TryPickOrbitUnloadDefend(
            ref BotShipBrain brain,
            TeamId team,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            out PlanetSnap planet)
        {
            PlanetSnap current = default;
            bool haveCurrent = brain.Task == BotTaskKind.Defend &&
                               brain.GoalPlanetId != 0 &&
                               TryPlanet(planets, brain.GoalPlanetId, out current) &&
                               current.Ownership == team;
            if (haveCurrent && EnemyUnloadingAt(ships, current.PlanetId, team))
            {
                planet = current;
                return true;
            }

            float bestGap = float.MaxValue;
            bool found = false;
            planet = default;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap candidate = planets[i];
                if (candidate.Ownership != team)
                    continue;
                if (!EnemyUnloadingAt(ships, candidate.PlanetId, team))
                    continue;
                float gap = ToroidalMapEcs.ToroidalDistance(pos, candidate.Position, mapW, mapH);
                if (found && gap >= bestGap)
                    continue;
                bestGap = gap;
                planet = candidate;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// True when a living enemy is orbit-locked on <paramref name="planetId"/>
        /// and unloading. A latched unload counts even after the last person has
        /// left the hold. People still aboard count too, because the latch can
        /// flip a moment after the ring lock.
        /// </summary>
        static bool EnemyUnloadingAt(NativeArray<ShipSnap> ships, int planetId, TeamId team)
        {
            if (planetId == 0)
                return false;

            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (other.Dead != 0 || other.Team == TeamId.None || other.Team == team)
                    continue;
                if (other.OrbitLocked == 0 || other.OrbitPlanetId != planetId)
                    continue;
                if (other.UnloadLatched != 0 || other.CurrentPeople > 0)
                    return true;
            }

            return false;
        }

        /// <summary>Nearest world owned by some other team. Neutrals are not attack posts.</summary>
        static bool TryNearestEnemyPlanet(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            best = default;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership == team || planet.Ownership == TeamId.None)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Writes a remote ship's ladder the first time we see it without one.
        /// Spawn normally does this. A hull created another way still gets a fixed
        /// path before it buys, rolled from a level-6 card backward.
        /// </summary>
        static void EnsureRemoteRoute(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship) || em.HasComponent<AiUpgradeRoute>(ship))
                return;
            em.AddComponentData(ship, AiUpgradeRoutePaths.RollRemoteShip(ref _upgradeRoll));
        }

        /// <summary>
        /// True when this hull is a finished level-6 ship, is not a titan yet, and
        /// home still has a free titan slot. Spawned bots and the player's autopilot
        /// both buy one. A full home gem bar is what the store checks at purchase time.
        /// </summary>
        static bool ShipOwesTitan(
            EntityManager em,
            Entity shipEntity,
            in ShipState ship,
            NativeArray<PlanetSnap> planets)
        {
            if (ship.ShipLevel != MaxShipLevel || IsAlreadyTitan(em, shipEntity))
                return false;
            if (!TryHome(planets, ship.Team, out PlanetSnap home))
                return false;
            return HomeHasOpenTitanSlot(em, home);
        }

        /// <summary>
        /// True when home still has a titan bay with no owner. A missing buffer means
        /// the slots are not rolled yet, so the ship keeps docking until the store can answer.
        /// </summary>
        static bool HomeHasOpenTitanSlot(EntityManager em, in PlanetSnap home)
        {
            if (!em.Exists(home.Entity) || !em.HasBuffer<PlanetMegaShipSlotElement>(home.Entity))
                return true;
            DynamicBuffer<PlanetMegaShipSlotElement> slots =
                em.GetBuffer<PlanetMegaShipSlotElement>(home.Entity);
            if (slots.Length == 0)
                return true;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].OccupiedByNetworkId == 0)
                    return true;
            }

            return false;
        }

        /// <summary>True when this hull is already flying a titan.</summary>
        static bool IsAlreadyTitan(EntityManager em, Entity shipEntity)
        {
            return em.HasComponent<MegaShipState>(shipEntity) &&
                   em.GetComponentData<MegaShipState>(shipEntity).IsMega;
        }

        /// <summary>
        /// True when this ship should keep a gem reserve aboard. That is an attack
        /// already underway, or a capture that is not paused to fund a planet.
        /// Funding a world, including home until level 6, deposits the whole hold.
        /// </summary>
        static void NoteGemBuffer(
            ref BotShipBrain brain,
            EntityManager em,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            TheatricalAiFocus focus)
        {
            // A capture that is running is not a funding trip, even though home still
            // has upgrades left to pay for.
            bool capturing = brain.SeekTroops != 0 && brain.FundBeforeCapture == 0;
            bool funding = !capturing &&
                           (brain.FundBeforeCapture != 0 ||
                            brain.InvestPlanetId != 0 ||
                            (TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Upgrade) &&
                             HomeStillNeedsWork(em, planets, team)));
            bool captureOuting = TheatricalAiFocusRules.Has(focus, TheatricalAiFocus.Capture) && !funding;
            bool attackOuting = TheatricalAiFocusRules.AllowsAttack(focus) &&
                                brain.Task == BotTaskKind.Attack;
            brain.KeepGemBuffer = (byte)(captureOuting || attackOuting ? 1 : 0);
        }

        /// <summary>
        /// True when the moon should still take cargo. A funding landing is true
        /// until the hold is empty. Attack and capture are true only above the
        /// health reserve, so that buffer is not what pins the ship to the moon.
        /// </summary>
        static bool CargoBanks(in ShipState ship, in BotShipBrain brain)
        {
            if (brain.KeepGemBuffer != 0)
                return BotGemReserve.HasSpendable(ship);
            return ship.CurrentGems > 0.05f;
        }

        /// <summary>
        /// True when the moon this ship is already on is the one that should get the
        /// rest of this hold. A different funding world, or the moon that sells the
        /// next hull, sends the ship there instead of finishing the wrong treasury.
        /// </summary>
        static bool ShouldKeepBanking(
            ref BotShipBrain brain,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            int dockedPlanetId,
            NativeArray<PlanetSnap> planets,
            EntityManager em,
            bool spawnedBot)
        {
            bool homeWork = HomeStillNeedsWork(em, planets, ship.Team);
            if (homeWork && TryHome(planets, ship.Team, out PlanetSnap homeDock))
            {
                // A captured moon must not keep this hold. A hull still under this
                // world's level deposits here so the store can sell that card.
                // Pads take the cargo only after the ship matches the planet.
                if (homeDock.PlanetId != dockedPlanetId)
                    return false;
                if (ShipBehindPlanet(ship, homeDock))
                    return true;
                if (!TurretsAtPlanetLevel(em, homeDock))
                    return false;
                bool stillBuying = ship.ShipLevel < MaxShipLevel ||
                                   ShipOwesTitan(em, shipEntity, ship, planets) ||
                                   !GemBankFull(homeDock);
                return stillBuying;
            }

            if (!homeWork)
                NoteSecureAfterCapture(ref brain, ship, planets);
            if (TryFundingPlanet(ref brain, ship, planets, em, feedHome: false, spawnedBot, out PlanetSnap fund))
                return fund.PlanetId == dockedPlanetId;
            if (ShouldVisitSeller(
                    em, shipEntity, ship, networkId, planets, spawnedBot, out PlanetSnap seller))
                return seller.PlanetId == dockedPlanetId;
            return true;
        }

        static void NoteTask(ref BotShipBrain brain, int people, float now)
        {
            if (brain.TaskClock <= 0f || people != brain.PeopleSnapshot)
            {
                brain.TaskClock = now;
                brain.PeopleSnapshot = people;
            }
        }

        /// <summary>
        /// True while home is short of level 6, its gem bar is not full, or a defense
        /// turret is under the cap that bar allows. Every bot and the player's autopilot
        /// stay on that world before they upgrade anywhere else. A full level-6 bar is
        /// what unlocks a titan and crown turrets. Reaching level 6 empties the bar,
        /// so the haul continues until it is full again.
        /// </summary>
        static bool HomeStillNeedsWork(
            EntityManager em,
            NativeArray<PlanetSnap> planets,
            TeamId team)
        {
            if (!TryHome(planets, team, out PlanetSnap home))
                return false;
            if (home.Level < PlanetEconomyMath.MaxPlanetLevel)
                return true;
            if (!GemBankFull(home))
                return true;
            return !TurretsMaxed(em, home);
        }

        /// <summary>
        /// True when <paramref name="planet"/> is already level 6 and its surface gem
        /// bank is on the size-scaled cap. That is the titan and crown-turret gate.
        /// </summary>
        static bool GemBankFull(in PlanetSnap planet)
        {
            if (planet.Level < PlanetEconomyMath.MaxPlanetLevel)
                return false;
            float reference = planet.ReferenceHomeScale > 0.01f
                ? planet.ReferenceHomeScale
                : planet.Scale;
            float cap = PlanetEconomyMath.GetMaxGemsForLevel(planet.Level, planet.Scale, reference);
            return planet.CurrentGems >= cap - PlanetaryDefenseMath.MoonGemFullEpsilon;
        }

        /// <summary>
        /// True when every live pad is at the turret cap for this bank, including
        /// crown level 7 once the gem bar is full.
        /// </summary>
        static bool TurretsMaxed(EntityManager em, in PlanetSnap planet) =>
            PlanetTurrets.AllAtCap(
                em, planet.Entity, planet.Level, planet.CurrentGems, planet.Scale, planet.ReferenceHomeScale);

        /// <summary>
        /// True when this hull is still under the world's level, so the store can
        /// sell the matching card. Level 6 is the top regular hull. Turret funding
        /// waits until this is false.
        /// </summary>
        static bool ShipBehindPlanet(in ShipState ship, in PlanetSnap planet)
        {
            return ship.ShipLevel < MaxShipLevel && ship.ShipLevel < planet.Level;
        }

        /// <summary>
        /// True when every pad is at least this planet's level (1 through 6).
        /// Crown level 7 is not required — that rung stays locked until the gem bar is full.
        /// A missing buffer is not caught up.
        /// </summary>
        static bool TurretsAtPlanetLevel(EntityManager em, in PlanetSnap planet)
        {
            if (!em.Exists(planet.Entity) || !em.HasBuffer<PlanetaryDefenseSlotElement>(planet.Entity))
                return false;
            DynamicBuffer<PlanetaryDefenseSlotElement> buffer =
                em.GetBuffer<PlanetaryDefenseSlotElement>(planet.Entity);
            int cap = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(planet.Level);
            int count = math.min(buffer.Length, PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level));
            if (count <= 0)
                return false;
            for (int i = 0; i < count; i++)
            {
                if (buffer[i].TurretLevel < cap)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Finish a drop already underway. Once home and this hull reach
        /// <see cref="ExpandLevel"/>, a capture this ship is needed for comes next.
        /// Then home: the hull is bought up
        /// to the planet's level, pads are raised to that level, then the gem bar,
        /// the titan this hull can buy, then crown turrets. Other worlds are funded
        /// only after that. <paramref name="allowInvest"/> is the Upgrade bit.
        /// <paramref name="allowMine"/> is the Mine bit. Upgrade alone banks gems already
        /// aboard and does not go find a rock.
        /// </summary>
        static bool TryPlanetInvestment(
            ref BotShipBrain brain,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            float now,
            bool spawnedBot,
            bool oweTitan,
            bool allowInvest,
            bool allowCapture,
            bool allowMine)
        {
            // An unload already in the ring finishes. The block stops the same call
            // from picking the next world the moment the garrison line is crossed.
            brain.FundBeforeCapture = 1;
            if ((brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                AdvanceTroops(
                    ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound, false, 0))
            {
                // The rest between captures counts from the moment the world falls.
                if (TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap falling) &&
                    falling.Ownership != ship.Team)
                    brain.CaptureRestUntil = now + CaptureRestSeconds;
                return true;
            }

            bool homeProject = allowInvest &&
                               HomeStillNeedsWork(em, planets, ship.Team);
            // Bots remember a world they just flipped even while home is still climbing,
            // so that world is funded after home is finished. The player still skips that
            // note during the home haul.
            if (allowInvest && (spawnedBot || !homeProject))
                NoteSecureAfterCapture(ref brain, ship, planets);

            // Built up enough to expand. The upgrades below never really run out, so a
            // capture this ship is needed for goes ahead of them. With Upgrade off this
            // is skipped, and the capture at the end of this method runs instead.
            if (allowInvest && allowCapture &&
                TryExpandCapture(
                    ref brain, ship, networkId, pos, inbound, planets, ships, mapW, mapH, now))
                return true;

            // Home before funding any other world: the hull matches the planet, then
            // defense turrets, then level 6, a full gem bar, and this hull's titan.
            // Captured moons and their stores wait.
            if (allowInvest && TryHome(planets, ship.Team, out PlanetSnap home))
            {
                bool owesTitan = oweTitan;
                if (homeProject || owesTitan)
                {
                    brain.FundBeforeCapture = 1;
                    ClearCapture(ref brain);
                    // The store sells a hull up to this world's level. Buy that card
                    // before any pad takes the hold. A level-4 home gets a level-4
                    // ship, then level-4 turrets, then deposits resume so it can
                    // reach 5. Crown level 7 waits until the bar is full.
                    if (ShipBehindPlanet(ship, home))
                    {
                        if (brain.Task == BotTaskKind.FundTurret)
                            WriteTurretClaim(ships, networkId, 0, 0, 0);
                        return ContinueOriginGrind(
                            ref brain, ship, networkId, pos, in home, rocks, in gems, nearby, seen,
                            mapW, mapH, em, claimNow);
                    }

                    // Match every pad to the planet's current level before the next
                    // gem bar. A sit already underway stays put: one chunk used to
                    // drop the hold under the mine line and the next scan flew off to a rock.
                    if (!TurretsAtPlanetLevel(em, home))
                    {
                        bool stayOnPad = brain.Task == BotTaskKind.FundTurret &&
                                         brain.GoalPlanetId == home.PlanetId &&
                                         ship.CurrentGems > 0.05f;
                        bool nearFull = ship.GemCapacity > 1f &&
                                        ship.CurrentGems >= ship.GemCapacity * DepositFill;
                        if (!stayOnPad && !nearFull)
                        {
                            if (TryKeepMineRock(ref brain, rocks, pos, mapW, mapH))
                                return true;
                            if (TryCollectBurst(
                                    ref brain, ship, networkId, pos, gems, nearby, seen,
                                    mapW, mapH, em, claimNow))
                                return true;
                            if (TryNearestRock(rocks, pos, mapW, mapH, out RockSnap padRock))
                            {
                                SetMine(ref brain, padRock);
                                return true;
                            }
                        }

                        return TryServicePlanet(
                            ref brain, ship, networkId, pos, in home, ships, rocks, in gems, nearby, seen,
                            mapW, mapH, em, claimNow, now, allowMine);
                    }

                    bool stillBuying = !GemBankFull(home) ||
                                       ship.ShipLevel < MaxShipLevel ||
                                       owesTitan;
                    if (stillBuying)
                    {
                        return ContinueOriginGrind(
                            ref brain, ship, networkId, pos, in home, rocks, in gems, nearby, seen,
                            mapW, mapH, em, claimNow);
                    }

                    return TryServicePlanet(
                        ref brain, ship, networkId, pos, in home, ships, rocks, in gems, nearby, seen,
                        mapW, mapH, em, claimNow, now, allowMine);
                }
            }

            // Home is already finished by the time this runs. A moon that can sell
            // the next hull comes before another capture.
            if (spawnedBot &&
                allowInvest &&
                ShouldVisitSeller(
                    em, shipEntity, ship, networkId, planets, spawnedBot, out PlanetSnap sellerFirst))
            {
                brain.FundBeforeCapture = 1;
                ClearCapture(ref brain);
                if (!allowMine && !CargoBanks(ship, brain))
                {
                    SetPlanet(ref brain, BotTaskKind.Hold, sellerFirst);
                    return true;
                }

                return ContinueOriginGrind(
                    ref brain, ship, networkId, pos, in sellerFirst, rocks, in gems, nearby, seen,
                    mapW, mapH, em, claimNow);
            }

            if (allowInvest &&
                TryFundingPlanet(
                    ref brain, ship, planets, em, feedHome: false, spawnedBot, out PlanetSnap fund))
            {
                brain.FundBeforeCapture = 1;
                return TryServicePlanet(
                    ref brain, ship, networkId, pos, in fund, ships, rocks, in gems, nearby, seen,
                    mapW, mapH, em, claimNow, now, allowMine);
            }

            if (!spawnedBot &&
                allowInvest &&
                ShouldVisitSeller(
                    em, shipEntity, ship, networkId, planets, spawnedBot, out PlanetSnap seller))
            {
                brain.FundBeforeCapture = 1;
                ClearCapture(ref brain);
                if (!allowMine && !CargoBanks(ship, brain))
                {
                    SetPlanet(ref brain, BotTaskKind.Hold, seller);
                    return true;
                }

                return ContinueOriginGrind(
                    ref brain, ship, networkId, pos, in seller, rocks, in gems, nearby, seen,
                    mapW, mapH, em, claimNow);
            }

            brain.FundBeforeCapture = 0;
            if (allowCapture &&
                AdvanceTroops(
                    ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound, false, 0))
                return true;

            return false;
        }

        /// <summary>
        /// Capture step for a ship that is also upgrading. Returns false while the ship
        /// should upgrade instead, and true once <paramref name="brain"/> has a load or
        /// an unload to fly.
        /// <para>
        /// The team works on one world at a time. The first ready ship with nothing to
        /// bank starts it, and teammates join only while the holds already committed
        /// cannot empty that world. Everyone else keeps upgrading. A capture with no
        /// spare troops to load, or one that ran past <see cref="CaptureGiveUpSeconds"/>,
        /// hands the ship back to upgrading.
        /// </para>
        /// Map width and height come from <see cref="MapStateSingleton"/>.
        /// </summary>
        static bool TryExpandCapture(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            float now)
        {
            if (ship.PeopleCapacity <= 0 || ship.ShipLevel < ExpandLevel)
                return false;
            // A team that lost its home has nothing left to raise there.
            int homeLevel = ExpandLevel;
            if (TryHome(planets, ship.Team, out PlanetSnap home))
                homeLevel = home.Level;
            if (homeLevel < ExpandLevel)
                return false;

            bool emptyHold = ship.CurrentPeople <= 0 && inbound <= 0;
            int surplus = FriendlySurplus(planets, ship.Team);
            bool underway = brain.SeekTroops != 0 &&
                            brain.CapturePlanetId != 0 &&
                            TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap current) &&
                            current.Ownership != ship.Team;
            if (underway)
            {
                // Nobody left to board, or this world is not falling. Upgrade instead
                // of sitting in a friendly ring.
                if (emptyHold &&
                    (surplus <= 0 || now - brain.CaptureStartedAt > CaptureGiveUpSeconds))
                    return false;
            }
            else
            {
                // Gems on the way to a moon or a pad land first.
                bool nearFull = ship.GemCapacity > 1f &&
                                ship.CurrentGems >= ship.GemCapacity * DepositFill;
                bool banking = (brain.Task == BotTaskKind.Deposit ||
                                brain.Task == BotTaskKind.FundTurret) &&
                               CargoBanks(ship, brain);
                if (nearFull || banking)
                    return false;

                // One full sphere to pick up, so the trip to a friendly ring is worth it.
                int firstLoad = math.min(
                    ship.PeopleCapacity,
                    PeopleTransportMath.GetTransferChunk(ship.ShipLevel, homeLevel));
                if (emptyHold && surplus < firstLoad)
                    return false;

                if (TryTeamCapturePlanet(
                        planets, ships, ship.Team, networkId, inbound, surplus, out PlanetSnap shared))
                {
                    if (CommittedHolds(ships, ship.Team, shared.PlanetId, networkId) >= shared.Population + 2)
                        return false;
                }
                else if (now < brain.CaptureRestUntil)
                    return false;

                ClearCapture(ref brain);
                brain.CaptureStartedAt = now;
            }

            brain.FundBeforeCapture = 0;
            if (!AdvanceTroops(
                    ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound, false, 0))
            {
                brain.FundBeforeCapture = 1;
                return false;
            }

            brain.CaptureRestUntil = now + CaptureRestSeconds;
            WriteCaptureClaim(ships, networkId, brain.CapturePlanetId);
            return true;
        }

        /// <summary>
        /// Troop room on teammates already capturing <paramref name="planetId"/>. At or
        /// above that world's population, another ship is not needed.
        /// </summary>
        static int CommittedHolds(NativeArray<ShipSnap> ships, TeamId team, int planetId, int selfId)
        {
            int sum = 0;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap mate = ships[i];
                if (mate.NetworkId == selfId || mate.Dead != 0 || mate.Team != team)
                    continue;
                if (mate.Commandable == 0 || mate.CapturePlanetId != planetId)
                    continue;
                sum += math.max(0, mate.PeopleCapacity);
            }

            return sum;
        }

        /// <summary>
        /// Stamp this hull's capture into the ship list gathered at the start of the
        /// tick, so the next brain in the same scan joins it or stays home instead of
        /// starting a second one.
        /// </summary>
        static void WriteCaptureClaim(NativeArray<ShipSnap> ships, int selfId, int planetId)
        {
            for (int i = 0; i < ships.Length; i++)
            {
                if (ships[i].NetworkId != selfId)
                    continue;
                ShipSnap snap = ships[i];
                snap.CapturePlanetId = planetId;
                ships[i] = snap;
                return;
            }
        }

        /// <summary>
        /// True when the world this ship was capturing now belongs to its team and the
        /// garrison drop is over. False while people aboard still top it up to 49%.
        /// </summary>
        static bool CaptureSettled(
            in BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets)
        {
            if (brain.CapturePlanetId == 0 ||
                !TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap target) ||
                target.Ownership != ship.Team)
                return false;
            bool garrisoning = brain.Task == BotTaskKind.UnloadTroops &&
                               ship.CurrentPeople > 0 &&
                               PlanetPopulationMath.NeedsFriendlyGarrison(
                                   target.Population, target.MaxPopulation);
            return !garrisoning;
        }

        /// <summary>
        /// Remember a world this ship just flipped, so it is raised once home is
        /// finished. Home feeders skip this and keep filling home instead.
        /// </summary>
        static void NoteSecureAfterCapture(
            ref BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets)
        {
            if (brain.CapturePlanetId == 0)
                return;
            if (brain.DeliverTroops == 0 && brain.Task != BotTaskKind.UnloadTroops)
                return;
            if (!TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap planet))
                return;
            if (planet.Ownership != ship.Team)
                return;
            if (brain.InvestPlanetId == planet.PlanetId)
                return;

            brain.InvestPlanetId = planet.PlanetId;
            brain.InvestBaselineLevel = (byte)math.clamp(planet.Level, 1, PlanetEconomyMath.MaxPlanetLevel);
            brain.TurretBeatPaid = 0;
            brain.TurretGemsAtSit = 0f;
            brain.TurretSitSince = 0f;
        }

        /// <summary>
        /// Planet this ship should fill before it captures. A spawned bot fills home
        /// until level 6 before it deepens a world it just took. That capture is funded
        /// until it is two levels above the flip (and at least level 4), garrisoned,
        /// and has had one pad beat if its turrets were wiped. The player's autopilot
        /// still secures the capture first, and only asks for one level.
        /// </summary>
        static bool TryFundingPlanet(
            ref BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets,
            EntityManager em,
            bool feedHome,
            bool homeFirst,
            out PlanetSnap fund)
        {
            // Home wins for bots while it is still short of 6. A capture recorded
            // during that haul waits, instead of pulling the ship off the level-up.
            if (homeFirst && feedHome && TryHome(planets, ship.Team, out fund))
                return true;

            if (brain.InvestPlanetId != 0)
            {
                if (!TryPlanet(planets, brain.InvestPlanetId, out PlanetSnap secure) ||
                    secure.Ownership != ship.Team)
                {
                    brain.InvestPlanetId = 0;
                    brain.InvestBaselineLevel = 0;
                }
                else
                {
                    bool raised;
                    if (homeFirst)
                    {
                        int goal = math.min(
                            PlanetEconomyMath.MaxPlanetLevel,
                            math.max((int)brain.InvestBaselineLevel + 2, 4));
                        raised = secure.Level >= goal;
                    }
                    else
                    {
                        raised = secure.Level > brain.InvestBaselineLevel ||
                                 secure.Level >= PlanetEconomyMath.MaxPlanetLevel;
                    }

                    bool garrisoned = !PlanetPopulationMath.NeedsFriendlyGarrison(
                        secure.Population, secure.MaxPopulation);
                    bool owePad = raised &&
                                  garrisoned &&
                                  brain.TurretBeatPaid == 0 &&
                                  PadsAreEmpty(em, secure);
                    if (!raised || !garrisoned || owePad)
                    {
                        fund = secure;
                        return true;
                    }

                    brain.InvestPlanetId = 0;
                    brain.InvestBaselineLevel = 0;
                    brain.TurretBeatPaid = 0;
                }
            }

            if (feedHome && TryHome(planets, ship.Team, out fund))
                return true;

            fund = default;
            return false;
        }

        /// <summary>
        /// Garrison a short world, then buy the hull up to this planet's level, then
        /// fund a pad. Home stays on that pad until the turret reaches the planet cap
        /// or the hold is empty. A captured world still gives the treasury the rest
        /// of the hold after one chunk.
        /// </summary>
        static bool TryServicePlanet(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            in PlanetSnap planet,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            float now,
            bool allowMine)
        {
            if (!CargoBanks(ship, brain))
                brain.TurretBeatPaid = 0;

            if (ship.CurrentPeople > 0 &&
                PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, planet.MaxPopulation))
            {
                brain.SeekTroops = 1;
                brain.CapturePlanetId = planet.PlanetId;
                brain.DeliverTroops = 1;
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, planet);
                return true;
            }

            // Same rule as home: the hull matches this world before a pad is paid.
            if (ShipBehindPlanet(ship, planet))
            {
                if (brain.Task == BotTaskKind.FundTurret)
                    WriteTurretClaim(ships, networkId, 0, 0, 0);
                ClearCapture(ref brain);
                if (!allowMine && !CargoBanks(ship, brain))
                {
                    SetPlanet(ref brain, BotTaskKind.Hold, planet);
                    return true;
                }

                return ContinueOriginGrind(
                    ref brain, ship, networkId, pos, in planet, rocks, in gems, nearby, seen,
                    mapW, mapH, em, claimNow);
            }

            if (CargoBanks(ship, brain) &&
                brain.TurretBeatPaid == 0 &&
                TryBeginTurretBeat(
                    ref brain, ship, networkId, pos, in planet, ships, em, mapW, mapH, now))
                return true;

            ClearCapture(ref brain);
            if (!allowMine && !CargoBanks(ship, brain))
            {
                SetPlanet(ref brain, BotTaskKind.Hold, planet);
                return true;
            }

            return ContinueOriginGrind(
                ref brain, ship, networkId, pos, in planet, rocks, in gems, nearby, seen,
                mapW, mapH, em, claimNow);
        }

        /// <summary>
        /// True when every live pad on this owned world is still empty. A missing buffer
        /// is not empty — there is nothing to fund.
        /// </summary>
        static bool PadsAreEmpty(EntityManager em, in PlanetSnap planet)
        {
            if (!em.HasBuffer<PlanetaryDefenseSlotElement>(planet.Entity))
                return false;
            DynamicBuffer<PlanetaryDefenseSlotElement> buffer =
                em.GetBuffer<PlanetaryDefenseSlotElement>(planet.Entity);
            int count = math.min(buffer.Length, PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level));
            if (count <= 0)
                return false;
            for (int i = 0; i < count; i++)
            {
                if (buffer[i].TurretLevel > 0)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Point the hull at the weakest pad that is still under the planet cap and
        /// is not already reserved by a teammate. One bot per pad: a second hull
        /// takes the next open turret instead of landing on the same one. Two hulls
        /// on one pad bump each other, the still-timer resets, and the turret never
        /// gets the gem. Home keeps the whole hold on the pad it still owns until
        /// that turret matches the planet's level. Anywhere else, one cargo chunk
        /// or a few seconds with no progress ends the sit so the rest can moon-dock.
        /// Returns false when the treasury should take this haul, or when every
        /// short pad is already taken.
        /// </summary>
        /// <param name="ordered">
        /// True for an "Upgrade Turret" order. Every planet is then treated like home: the ship stays on
        /// its pad until that turret is done or the hold is empty, and the gem bar does not go first.
        /// </param>
        static bool TryBeginTurretBeat(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            in PlanetSnap planet,
            NativeArray<ShipSnap> ships,
            EntityManager em,
            float mapW,
            float mapH,
            float now,
            bool ordered = false)
        {
            bool homePads = planet.IsHome != 0 || ordered;
            // Stay on the pad this haul already owns until that turret hits the
            // planet cap or the hold is empty. A later scan must not walk off
            // after the first chunk. A teammate who already has this pad wins it,
            // and this hull takes the next open one instead of bouncing here.
            bool incumbent = brain.Task == BotTaskKind.FundTurret &&
                             brain.GoalPlanetId == planet.PlanetId;
            bool stick = homePads &&
                         incumbent &&
                         ship.CurrentGems > 0.05f &&
                         HomePadStillShort(em, planet, brain.TurretSlot);
            int claimedSlot = incumbent ? brain.TurretSlot : -1;
            bool foundPad = TryWeakestOpenPad(
                    em, planet, pos, networkId, ship.Team, ships, claimedSlot, mapW, mapH,
                    out int slot, out int weakest, out bool anyBuilt, out int slotCount);
            bool keepSlot = false;
            if (stick)
            {
                int ownCount = slotCount > 0
                    ? slotCount
                    : PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level);
                float3 ownPad = PlanetaryDefenseMath.GetSlotWorldPositionNear(
                    pos, planet.Position, planet.Scale, planet.Level, brain.TurretSlot, ownCount, mapW, mapH);
                keepSlot = !PadTakenByOther(
                    ships, ownPad, pos, networkId, ship.Team, planet.PlanetId,
                    brain.TurretSlot, selfClaimsThis: true, mapW, mapH);
            }
            if (keepSlot)
                slot = brain.TurretSlot;
            else if (!foundPad)
            {
                // Every short pad already has a ship, or none are short. Leave the
                // pad and moon-dock this haul instead of circling back onto it.
                if (anyBuilt || slotCount > 0)
                    brain.TurretBeatPaid = 1;
                WriteTurretClaim(ships, networkId, 0, 0, 0);
                return false;
            }

            // Home raises every pad to the planet's current level before the next
            // gem bar. A captured world that already has a turret keeps climbing
            // its treasury instead, except one beat on a wiped pad.
            if (!homePads)
            {
                bool treasuryFirst = anyBuilt && planet.Level < PlanetEconomyMath.MaxPlanetLevel;
                if (treasuryFirst)
                {
                    WriteTurretClaim(ships, networkId, 0, 0, 0);
                    return false;
                }

                if (anyBuilt && weakest > 0 && planet.Level < PlanetEconomyMath.MaxPlanetLevel)
                {
                    WriteTurretClaim(ships, networkId, 0, 0, 0);
                    return false;
                }
            }

            if (slotCount <= 0)
                slotCount = PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level);
            bool drainPads = homePads;

            float3 pad = PlanetaryDefenseMath.GetSlotWorldPositionNear(
                pos, planet.Position, planet.Scale, planet.Level, slot, slotCount, mapW, mapH);
            float dist = ToroidalMapEcs.ToroidalDistance(pos, pad, mapW, mapH);
            bool already = brain.Task == BotTaskKind.FundTurret && brain.GoalPlanetId == planet.PlanetId;
            if (already && dist <= 1.6f)
            {
                if (brain.TurretSitSince <= 0f)
                {
                    brain.TurretSitSince = now;
                    brain.TurretGemsAtSit = ship.CurrentGems;
                }
                else if (drainPads)
                {
                    // Stay through every chunk. Leave only when this pad is at the
                    // planet cap (handled by the stick check above) or the hold is empty.
                    bool spent = ship.CurrentGems < brain.TurretGemsAtSit - 0.05f;
                    bool holdEmpty = ship.CurrentGems <= 0.05f;
                    bool stalled = !spent && now - brain.TurretSitSince > 8f;
                    if (holdEmpty || stalled)
                    {
                        brain.TurretBeatPaid = 1;
                        brain.TurretGemsAtSit = 0f;
                        brain.TurretSitSince = 0f;
                        WriteTurretClaim(ships, networkId, 0, 0, 0);
                        return false;
                    }

                    if (spent)
                    {
                        brain.TurretGemsAtSit = ship.CurrentGems;
                        brain.TurretSitSince = now;
                    }
                }
                else if (ship.CurrentGems < brain.TurretGemsAtSit - 0.05f ||
                         now - brain.TurretSitSince > 8f)
                {
                    brain.TurretBeatPaid = 1;
                    brain.TurretGemsAtSit = 0f;
                    brain.TurretSitSince = 0f;
                    WriteTurretClaim(ships, networkId, 0, 0, 0);
                    return false;
                }
            }
            else
            {
                brain.TurretGemsAtSit = 0f;
                brain.TurretSitSince = 0f;
            }

            brain.Task = BotTaskKind.FundTurret;
            brain.Goal = pad;
            brain.GoalRadius = 0.5f;
            brain.GoalPlanetId = planet.PlanetId;
            brain.GoalNetworkId = 0;
            brain.TurretSlot = (byte)math.clamp(slot, 0, 255);
            // Same scan, next ship: this pad is taken before GatherShips runs again.
            WriteTurretClaim(ships, networkId, 1, planet.PlanetId, brain.TurretSlot);
            return true;
        }

        /// <summary>
        /// True when this pad is still under the turret cap the planet can build right now.
        /// That cap is the planet's level, or crown level 7 once the gem bar is full.
        /// </summary>
        static bool HomePadStillShort(EntityManager em, in PlanetSnap planet, int slot)
        {
            if (slot < 0 || !em.Exists(planet.Entity) ||
                !em.HasBuffer<PlanetaryDefenseSlotElement>(planet.Entity))
                return false;
            DynamicBuffer<PlanetaryDefenseSlotElement> buffer =
                em.GetBuffer<PlanetaryDefenseSlotElement>(planet.Entity);
            int count = math.min(buffer.Length, PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level));
            if (slot >= count)
                return false;
            float reference = planet.ReferenceHomeScale > 0.01f
                ? planet.ReferenceHomeScale
                : planet.Scale;
            int cap = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(
                planet.Level, planet.CurrentGems, planet.Scale, reference);
            return buffer[slot].TurretLevel < cap;
        }

        /// <summary>
        /// Lowest turret still under this world's cap. <paramref name="anyBuilt"/> is
        /// true when some pad already has a rung, which sends a climbing world to the
        /// treasury first.
        /// </summary>
        static bool TryWeakestOpenPad(
            EntityManager em,
            in PlanetSnap planet,
            float3 pos,
            int selfId,
            TeamId team,
            NativeArray<ShipSnap> ships,
            int claimedSlot,
            float mapW,
            float mapH,
            out int slotIndex,
            out int weakestLevel,
            out bool anyBuilt,
            out int slotCount)
        {
            slotIndex = -1;
            weakestLevel = int.MaxValue;
            anyBuilt = false;
            slotCount = 0;
            if (!em.HasBuffer<PlanetaryDefenseSlotElement>(planet.Entity))
                return false;

            DynamicBuffer<PlanetaryDefenseSlotElement> buffer =
                em.GetBuffer<PlanetaryDefenseSlotElement>(planet.Entity);
            float reference = planet.ReferenceHomeScale > 0.01f
                ? planet.ReferenceHomeScale
                : planet.Scale;
            int cap = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(
                planet.Level, planet.CurrentGems, planet.Scale, reference);
            slotCount = math.min(buffer.Length, PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level));
            if (slotCount <= 0)
                return false;

            bool anyShort = false;
            for (int i = 0; i < slotCount; i++)
            {
                int level = buffer[i].TurretLevel;
                if (level > 0)
                    anyBuilt = true;
                if (level >= cap)
                    continue;
                float3 pad = PlanetaryDefenseMath.GetSlotWorldPositionNear(
                    pos, planet.Position, planet.Scale, planet.Level, i, slotCount, mapW, mapH);
                if (PadTakenByOther(
                        ships, pad, pos, selfId, team, planet.PlanetId, i, claimedSlot == i, mapW, mapH))
                    continue;
                if (level < weakestLevel)
                {
                    weakestLevel = level;
                    slotIndex = i;
                    anyShort = true;
                }
            }

            return anyShort && slotIndex >= 0;
        }

        /// <summary>
        /// True when this hull should leave the pad to someone else. A teammate whose
        /// task is <see cref="BotTaskKind.FundTurret"/> on this slot already owns it.
        /// If two brains grabbed it, the one inside the deposit zone stays; otherwise
        /// the lower network id stays. A teammate already sitting in the zone also
        /// keeps a newcomer out. The ship that is sitting on its own claim is not
        /// pushed off by a hull that is only passing through.
        /// </summary>
        static bool PadTakenByOther(
            NativeArray<ShipSnap> ships,
            float3 pad,
            float3 selfPos,
            int selfId,
            TeamId team,
            int planetId,
            int slot,
            bool selfClaimsThis,
            float mapW,
            float mapH)
        {
            const float zone = 2.5f;
            float selfDist = ToroidalMapEcs.ToroidalDistance(selfPos, pad, mapW, mapH);
            bool selfInZone = selfDist <= zone;
            int winnerId = -1;
            bool winnerInZone = false;
            if (selfClaimsThis)
                ConsiderPadOwner(selfId, selfInZone, ref winnerId, ref winnerInZone);

            bool otherInZone = false;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (other.NetworkId == selfId || other.Dead != 0 || other.Team != team)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(other.Position, pad, mapW, mapH);
                bool inZone = dist <= zone;
                if (inZone)
                    otherInZone = true;
                bool claims = other.FundingTurret != 0 &&
                              other.FundPlanetId == planetId &&
                              other.FundSlot == slot;
                if (claims)
                    ConsiderPadOwner(other.NetworkId, inZone, ref winnerId, ref winnerInZone);
            }

            if (winnerId >= 0 && winnerId != selfId)
                return true;
            return otherInZone && !(selfClaimsThis && selfInZone);
        }

        /// <summary>
        /// One owner per pad. A claim already inside the deposit zone outranks one
        /// that is still on the way. Equal standing keeps the lower network id.
        /// </summary>
        static void ConsiderPadOwner(int networkId, bool inZone, ref int winnerId, ref bool winnerInZone)
        {
            if (winnerId < 0 || (inZone && !winnerInZone) ||
                (inZone == winnerInZone && networkId < winnerId))
            {
                winnerId = networkId;
                winnerInZone = inZone;
            }
        }

        /// <summary>
        /// Stamp this hull's pad reservation into the ship list gathered at the start
        /// of the tick. Later brains in the same scan see the pad as taken.
        /// </summary>
        static void WriteTurretClaim(
            NativeArray<ShipSnap> ships, int selfId, byte funding, int planetId, byte slot)
        {
            for (int i = 0; i < ships.Length; i++)
            {
                if (ships[i].NetworkId != selfId)
                    continue;
                ShipSnap snap = ships[i];
                snap.FundingTurret = funding;
                snap.FundPlanetId = funding != 0 ? planetId : 0;
                snap.FundSlot = funding != 0 ? slot : (byte)0;
                ships[i] = snap;
                return;
            }
        }

        /// <summary>
        /// Moon this ship should buy the next hull from. The player's pins name one
        /// world, and a short moon is still the destination so deposits raise it.
        /// A spawned ship is assigned across owned worlds. If that world cannot sell
        /// the next level and another owned world can, the ship goes there.
        /// </summary>
        static bool ShouldVisitSeller(
            EntityManager em,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            NativeArray<PlanetSnap> planets,
            bool spawnedBot,
            out PlanetSnap seller)
        {
            seller = default;
            if (ship.ShipLevel >= MaxShipLevel)
                return false;
            if (!TryPurchaseMoon(
                    em, shipEntity, planets, ship.Team, networkId, ship.ShipLevel, spawnedBot, out seller))
                return false;

            if (seller.Level > ship.ShipLevel)
                return true;

            // Pinned world is too small to sell the next hull. Fill it so that
            // family's card becomes buyable. A spawned ship already moved to a moon
            // that can sell, inside <see cref="TryPurchaseMoon"/>, so it does not
            // camp a world that is still short.
            if (spawnedBot || seller.Level >= PlanetEconomyMath.MaxPlanetLevel)
                return false;
            if (!em.Exists(shipEntity) || !em.HasComponent<AiUpgradeRoute>(shipEntity))
                return false;
            int pinned = em.GetComponentData<AiUpgradeRoute>(shipEntity).StorePlanetId;
            return pinned != 0 && pinned == seller.PlanetId;
        }

        /// <summary>
        /// Owned moon whose store should sell this ship's next hull.
        /// </summary>
        static bool TryPurchaseMoon(
            EntityManager em,
            Entity shipEntity,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int networkId,
            int shipLevel,
            bool spawnedBot,
            out PlanetSnap moon)
        {
            if (!spawnedBot)
            {
                if (TryPlayerRouteMoon(em, shipEntity, planets, team, out moon))
                    return true;
                return TryHome(planets, team, out moon);
            }

            if (!TryNthOwned(planets, team, networkId, out moon))
                return false;
            if (shipLevel < MaxShipLevel &&
                moon.Level <= shipLevel &&
                TryOwnedMoonAbove(planets, team, shipLevel, out PlanetSnap higher))
                moon = higher;
            return true;
        }

        /// <summary>
        /// The moon whose tree the player pinned. No pin, or a pin on a world this
        /// team no longer owns, falls back to home.
        /// </summary>
        static bool TryPlayerRouteMoon(
            EntityManager em,
            Entity shipEntity,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            out PlanetSnap moon)
        {
            if (em.Exists(shipEntity) && em.HasComponent<AiUpgradeRoute>(shipEntity))
            {
                int pinned = em.GetComponentData<AiUpgradeRoute>(shipEntity).StorePlanetId;
                if (pinned != 0 &&
                    TryPlanet(planets, pinned, out moon) &&
                    moon.Ownership == team)
                    return true;
            }

            return TryHome(planets, team, out moon);
        }

        /// <summary>
        /// Stable assignment: owned worlds in planet-id order, one slot per ship.
        /// </summary>
        static bool TryNthOwned(
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int networkId,
            out PlanetSnap moon)
        {
            int owned = 0;
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].Ownership == team)
                    owned++;
            }

            if (owned <= 0)
            {
                moon = default;
                return false;
            }

            int pick = (networkId & 0x7fffffff) % owned;
            // Nth owned world by planet id, without allocating a list.
            int guardId = int.MinValue;
            PlanetSnap chosen = default;
            bool chose = false;
            for (int n = 0; n <= pick; n++)
            {
                int bestId = int.MaxValue;
                bool found = false;
                PlanetSnap best = default;
                for (int i = 0; i < planets.Length; i++)
                {
                    if (planets[i].Ownership != team)
                        continue;
                    if (planets[i].PlanetId <= guardId || planets[i].PlanetId >= bestId)
                        continue;
                    bestId = planets[i].PlanetId;
                    best = planets[i];
                    found = true;
                }

                if (!found)
                    break;
                chosen = best;
                chose = true;
                guardId = bestId;
            }

            moon = chosen;
            return chose;
        }

        /// <summary>Owned world whose level is already high enough to sell the next hull.</summary>
        static bool TryOwnedMoonAbove(
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int shipLevel,
            out PlanetSnap moon)
        {
            moon = default;
            bool found = false;
            int bestId = int.MaxValue;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership != team || planet.Level <= shipLevel)
                    continue;
                if (planet.PlanetId >= bestId)
                    continue;
                bestId = planet.PlanetId;
                moon = planet;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Mine asteroids and bring the gems to <paramref name="origin"/> until that
        /// world can sell the next hull, or until its level bar is full. A deposit
        /// fills the bank that purchase spends, and that buy runs on the landing.
        /// An empty hold does not fly in just to try the store. The moon is a full
        /// hold, or gems with no rock left.
        /// </summary>
        static bool ContinueOriginGrind(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            in PlanetSnap origin,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            bool nearFull = ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill;
            if (nearFull)
            {
                SetDeposit(ref brain, origin);
                return true;
            }

            if (TryKeepMineRock(ref brain, rocks, pos, mapW, mapH))
                return true;

            if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
                return true;

            if (TryNearestRock(rocks, pos, mapW, mapH, out RockSnap rock))
            {
                SetMine(ref brain, rock);
                return true;
            }

            // No rock left. Gems the bank will still take belong on the home moon,
            // where they pay for the next hull. The health reserve stays aboard
            // only when this ship is attacking or going to capture.
            if (CargoBanks(ship, brain))
            {
                SetDeposit(ref brain, origin);
                return true;
            }

            // Nothing left to shoot. Sit on the home moon so a planet that levels up
            // under this ship can be bought without wandering into a capture.
            SetPlanet(ref brain, BotTaskKind.Hold, origin);
            return true;
        }

        /// <summary>
        /// The planet an Upgrade order is about.
        /// <list type="bullet">
        /// <item>A planet in the sentence is that planet, as long as it is still ours.</item>
        /// <item>"You Upgrade" is the moon that sells this ship's next hull.</item>
        /// <item>An order without a planet is home first, then the closest one of ours.</item>
        /// </list>
        /// </summary>
        /// <returns>False when the planet was lost, or the team has none.</returns>
        static bool TryUpgradeOrderPlanet(
            in BotTeamOrder order,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            float mapW,
            float mapH,
            EntityManager em,
            bool spawnedBot,
            out PlanetSnap planet)
        {
            if (order.PlanetId != 0)
                return TryPlanet(planets, order.PlanetId, out planet) && planet.Ownership == ship.Team;
            if (order.UpgradeTarget == BotUpgradeNoun.Ship)
                return TryPurchaseMoon(
                    em, shipEntity, planets, ship.Team, networkId, ship.ShipLevel, spawnedBot, out planet);
            return TryHome(planets, ship.Team, out planet)
                   || TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out planet);
        }

        /// <summary>
        /// Carries out an Upgrade order: mine gems, bring them to the right place, and go again until
        /// the order is over.
        /// <para>
        /// [TITAN-ORBIT] A planet or a new ship is paid for by landing on the moon. A turret is paid for
        /// by sitting still on its pad. Each ship takes its own pad. When all pads are busy, the gems go
        /// to the planet instead, because a higher planet allows more and stronger turrets.
        /// </para>
        /// </summary>
        /// <param name="mayMine">
        /// False when the commander switched mining off for this ship. It then only brings the gems it
        /// already has.
        /// </param>
        static void ApplyUpgradeOrder(
            ref BotShipBrain brain,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            float3 pos,
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            float now,
            bool spawnedBot,
            bool mayMine)
        {
            if (!TryUpgradeOrderPlanet(
                    order, shipEntity, ship, networkId, pos, planets, mapW, mapH, em, spawnedBot, out PlanetSnap planet))
            {
                BotOrderSplit.MarkFinished(order, ref brain);
                SetIdle(ref brain, pos);
                return;
            }

            // --- Bring gems ---
            // Half a hold is enough to set off. Once on the way, the ship delivers everything. Without
            // that second check it would leave again as soon as the first gems were paid in.
            bool hasGems = CargoBanks(ship, brain);
            bool onTheWay = brain.GoalPlanetId == planet.PlanetId &&
                            (brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.FundTurret);
            bool worthATrip = ship.CurrentGems >= ship.GemCapacity * OrderDeliverFill;
            if (hasGems && (onTheWay || worthATrip || !mayMine))
            {
                bool onAPad = order.UpgradeTarget == BotUpgradeNoun.Turret &&
                              TryBeginTurretBeat(
                                  ref brain, ship, networkId, pos, planet, ships, em, mapW, mapH, now, ordered: true);
                if (!onAPad)
                    SetDeposit(ref brain, planet);
                return;
            }

            if (!mayMine)
            {
                BotOrderSplit.MarkFinished(order, ref brain);
                SetIdle(ref brain, pos);
                return;
            }

            // --- Get gems ---
            // Also delivers a small hold when there is no rock left to mine.
            ContinueOriginGrind(
                ref brain, ship, networkId, pos, planet, rocks, gems, nearby, seen, mapW, mapH, em, claimNow);
        }

        /// <summary>
        /// True when there is nothing left to pay for, so an Upgrade order is over for this ship: the
        /// planet was lost, it is full, its turrets are done, or the ship is already the best one it can buy.
        /// </summary>
        static bool UpgradeOrderAccomplished(
            in BotTeamOrder order, in ShipState ship, NativeArray<PlanetSnap> planets, EntityManager em)
        {
            if (order.UpgradeTarget == BotUpgradeNoun.Ship && ship.ShipLevel >= MaxShipLevel)
                return true;
            if (order.PlanetId == 0)
                return false;
            if (!TryPlanet(planets, order.PlanetId, out PlanetSnap planet) || planet.Ownership != ship.Team)
                return true;
            return order.UpgradeTarget == BotUpgradeNoun.Turret ? TurretsMaxed(em, planet)
                : order.UpgradeTarget == BotUpgradeNoun.Planet && GemBankFull(planet);
        }

        /// <summary>
        /// Carries out a Regroup order: fly to the planet, fill the hold with troops there, then wait
        /// just outside the orbit ring so the next ship has room.
        /// <para>
        /// [TITAN-ORBIT] Everyone stays at this one planet, even when it runs out of spare troops. The
        /// ships still in its ring then share the new troops as they grow. Troops are only taken above
        /// half of the planet's maximum, the same as for a player.
        /// </para>
        /// </summary>
        /// <param name="inbound">Troops that are still flying to this ship.</param>
        /// <param name="mayLoad">
        /// False when the commander switched captures off for this ship. It then comes along without
        /// loading troops.
        /// </param>
        static void ApplyRegroupOrder(
            ref BotShipBrain brain,
            in ShipState ship,
            float3 pos,
            int inbound,
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            bool mayLoad)
        {
            if (!TryPlanet(planets, order.PlanetId, out PlanetSnap planet) || planet.Ownership != ship.Team)
            {
                BotOrderSplit.MarkFinished(order, ref brain);
                SetIdle(ref brain, pos);
                return;
            }

            // A full ship also stays until the last troops on their way are aboard.
            bool filling = ship.CurrentPeople < ship.PeopleCapacity || inbound > 0;
            // In the ring of a weak planet a ship gives its troops away instead of taking some. Nobody
            // should lose their troops by regrouping, so wait outside until the planet has recovered.
            bool wouldUnload = PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, planet.MaxPopulation);
            SetPlanet(
                ref brain, mayLoad && filling && !wouldUnload ? BotTaskKind.LoadTroops : BotTaskKind.Hold, planet);
        }

        static void ApplyOrder(
            ref BotShipBrain brain,
            Entity shipEntity,
            in ShipState ship,
            int networkId,
            float3 pos,
            int inbound,
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            float gunRange,
            EntityManager em,
            float claimNow,
            float now,
            bool spawnedBot,
            bool mayMine,
            bool mayLoad)
        {
            if (order.Task != BotTaskKind.Transport)
                ClearCapture(ref brain);

            float3 ping = order.HasWaypoint != 0 ? order.Waypoint : pos;
            switch (order.Task)
            {
                case BotTaskKind.Mine:
                    if (TryKeepMineRock(ref brain, rocks, pos, mapW, mapH))
                        return;
                    if (TryCollectBurst(ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
                        return;
                    if (TryNearestRock(rocks, pos, mapW, mapH, out RockSnap rock))
                    {
                        SetMine(ref brain, rock);
                    }
                    else
                    {
                        brain.Task = BotTaskKind.Advance;
                        brain.Goal = ping;
                        brain.GoalPlanetId = 0;
                        brain.GoalNetworkId = 0;
                    }
                    return;
                case BotTaskKind.Deposit:
                    if (TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap moon))
                        SetDeposit(ref brain, moon);
                    return;
                case BotTaskKind.Upgrade:
                    ApplyUpgradeOrder(
                        ref brain, shipEntity, ship, networkId, pos, order, planets, ships, rocks,
                        gems, nearby, seen, mapW, mapH, em, claimNow, now, spawnedBot, mayMine);
                    return;
                case BotTaskKind.Transport:
                    if (!AdvanceTroops(
                            ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound,
                            true, CaptureOrderPlanetId(order, planets, mapW, mapH)))
                    {
                        ClearCapture(ref brain);
                        brain.Task = BotTaskKind.Advance;
                        brain.Goal = ping;
                        brain.GoalPlanetId = 0;
                        brain.GoalNetworkId = 0;
                    }
                    return;
                case BotTaskKind.Attack:
                    if (order.SubjectNetworkId > 0 &&
                        TryShip(ships, order.SubjectNetworkId, out ShipSnap marked) &&
                        marked.Dead == 0 &&
                        marked.Team != ship.Team &&
                        marked.Team != TeamId.None &&
                        EnemyDistance(pos, marked, mapW, mapH) <= AttackDetectRange(gunRange))
                    {
                        SetAttack(ref brain, marked, now);
                        return;
                    }

                    int skip = brain.AvoidUntil > now ? brain.AvoidNetworkId : 0;
                    if (TryNearestEnemy(ships, pos, ship.Team, networkId, AttackDetectRange(gunRange), mapW, mapH, out ShipSnap enemy, skip))
                    {
                        SetAttack(ref brain, enemy, now);
                        return;
                    }

                    brain.Task = BotTaskKind.Attack;
                    brain.Goal = ping;
                    brain.GoalPlanetId = order.PlanetId;
                    brain.GoalNetworkId = 0;
                    brain.EngagePhase = BotEngagePhase.Acquire;
                    brain.EngageTries = 0;
                    brain.ApproachSide = 0;
                    brain.EngageDeadline = 0f;
                    return;
                case BotTaskKind.Defend:
                    if (order.PlanetId != 0 && TryPlanet(planets, order.PlanetId, out PlanetSnap planet))
                        SetPlanet(ref brain, BotTaskKind.Defend, planet);
                    else
                    {
                        // "Defend Me" guards a ship, and ships move. Go where it is now, not where it
                        // was when the order was given.
                        if (order.SubjectNetworkId > 0 &&
                            order.SubjectNetworkId != networkId &&
                            TryShip(ships, order.SubjectNetworkId, out ShipSnap guarded) &&
                            guarded.Dead == 0 &&
                            guarded.Team == ship.Team)
                            ping = guarded.Position;

                        brain.Task = BotTaskKind.Defend;
                        brain.Goal = ping;
                        brain.GoalPlanetId = 0;
                        brain.GoalNetworkId = 0;
                    }
                    return;
                case BotTaskKind.Follow:
                    if (order.SubjectNetworkId > 0 &&
                        TryShip(ships, order.SubjectNetworkId, out ShipSnap lead) &&
                        lead.Dead == 0 &&
                        lead.Team == ship.Team)
                    {
                        brain.Task = BotTaskKind.Follow;
                        brain.Goal = lead.Position;
                        brain.GoalNetworkId = lead.NetworkId;
                        brain.GoalPlanetId = 0;
                        return;
                    }

                    brain.Task = BotTaskKind.Hold;
                    brain.Goal = ping;
                    brain.GoalNetworkId = 0;
                    brain.GoalPlanetId = 0;
                    return;
                case BotTaskKind.Regroup:
                    ApplyRegroupOrder(ref brain, ship, pos, inbound, order, planets, mayLoad);
                    return;
                case BotTaskKind.Advance:
                    brain.Task = BotTaskKind.Advance;
                    brain.Goal = ping;
                    brain.GoalPlanetId = order.PlanetId;
                    brain.GoalNetworkId = 0;
                    return;
                default:
                    brain.Task = BotTaskKind.Hold;
                    brain.Goal = ping;
                    brain.GoalPlanetId = 0;
                    brain.GoalNetworkId = 0;
                    return;
            }
        }

        /// <summary>
        /// Next hull on the way to the lowest marked card this ship can still reach.
        /// The mark comes from the orbit menu. No mark, or none still reachable,
        /// returns false and leaves the random level-6 roll in charge.
        /// </summary>
        static bool TryRoutePurchaseBranch(
            EntityManager em,
            Entity ship,
            int fromLevel,
            int fromBranch,
            out int branch)
        {
            branch = fromBranch;
            if (!em.HasComponent<AiUpgradeRoute>(ship))
                return false;

            AiUpgradeRoute route = em.GetComponentData<AiUpgradeRoute>(ship);
            // Level 6 does not step by "stay or +1". Each hull unlocks exactly one
            // titan: branch / 2. The stay/rise test below would refuse that buy.
            if (fromLevel == 6)
            {
                byte titan = route.B7;
                int unlocked = fromBranch / 2;
                if (titan != AiUpgradeRoute.Unset &&
                    titan == unlocked &&
                    UpgradeTree.IsValidUpgradeStep(6, fromBranch, 7, unlocked))
                {
                    branch = unlocked;
                    return true;
                }

                return false;
            }

            int targetLevel = 0;
            int targetBranch = 0;
            for (int level = fromLevel + 1; level <= 7; level++)
            {
                byte marked = route.Get(level);
                if (marked == AiUpgradeRoute.Unset)
                    continue;
                if (!RouteCanReach(fromLevel, fromBranch, level, marked))
                    continue;
                targetLevel = level;
                targetBranch = marked;
                break;
            }

            if (targetLevel == 0)
                return false;

            int stayBranch = fromBranch;
            int riseBranch = fromBranch + 1;
            bool stay = RouteStepOk(fromLevel, fromBranch, stayBranch, targetLevel, targetBranch);
            bool rise = RouteStepOk(fromLevel, fromBranch, riseBranch, targetLevel, targetBranch);
            if (!stay && !rise)
                return false;
            if (stay && !rise)
            {
                branch = stayBranch;
                return true;
            }

            if (rise && !stay)
            {
                branch = riseBranch;
                return true;
            }

            // Both steps can still reach the mark. Prefer the card pinned at the
            // next level. Otherwise take the step closer to that mark.
            byte nextMark = route.Get(fromLevel + 1);
            if (nextMark == stayBranch)
                branch = stayBranch;
            else if (nextMark == riseBranch)
                branch = riseBranch;
            else
                branch = math.abs(stayBranch - targetBranch) <= math.abs(riseBranch - targetBranch)
                    ? stayBranch
                    : riseBranch;
            return true;
        }

        /// <summary>True when one legal upgrade step still reaches the marked card.</summary>
        static bool RouteStepOk(int fromLevel, int fromBranch, int nextBranch, int targetLevel, int targetBranch)
        {
            int nextLevel = fromLevel + 1;
            if (!UpgradeTree.IsValidUpgradeStep(fromLevel, fromBranch, nextLevel, nextBranch))
                return false;
            if (nextLevel == targetLevel)
                return nextBranch == targetBranch;
            return RouteCanReach(nextLevel, nextBranch, targetLevel, targetBranch);
        }

        /// <summary>
        /// Levels 2–6 can reach a later branch by staying or moving one higher each
        /// step. A Titan is reachable when some level-6 branch on that walk maps to it.
        /// </summary>
        static bool RouteCanReach(int fromLevel, int fromBranch, int toLevel, int toBranch)
        {
            if (fromLevel < 1 || toLevel <= fromLevel || toLevel > 7 || fromBranch < 0 || toBranch < 0)
                return false;
            if (toBranch >= UpgradeTree.GetShipCountForLevel(toLevel))
                return false;

            if (toLevel <= 6)
            {
                int steps = toLevel - fromLevel;
                return toBranch >= fromBranch && toBranch <= fromBranch + steps;
            }

            if (fromLevel >= 6)
                return fromLevel == 6 && toBranch == fromBranch / 2;

            int stepsToSix = 6 - fromLevel;
            int maxBranch = fromBranch + stepsToSix;
            if (maxBranch > 5)
                maxBranch = 5;
            for (int candidate = fromBranch; candidate <= maxBranch; candidate++)
            {
                if (candidate / 2 == toBranch)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Buys the next hull from the moon this ship is docked on, when that moon
        /// can already sell it. A marked ladder picks the card. Spawned bots and the
        /// player's autopilot both buy the titan that their level-6 hull unlocks,
        /// once this moon's gem bar is full. Ability ranks are bought later, out
        /// at the rocks, so this landing's cargo stays in the planet bank.
        /// </summary>
        static void TryBuy(
            EntityManager em,
            Entity shipEntity,
            ref ShipState ship,
            ref BotShipBrain brain,
            bool allowHullUpgrade)
        {
            if (!em.HasComponent<ShipMoonDockState>(shipEntity))
                return;
            int storePlanetId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
            if (storePlanetId == 0)
                return;

            int nextLevel = ship.ShipLevel + 1;
            bool route = TryRoutePurchaseBranch(
                em, shipEntity, ship.ShipLevel, ship.BranchIndex, out int branch);
            if (!route && ship.ShipLevel == MaxShipLevel && !IsAlreadyTitan(em, shipEntity))
            {
                // No ladder, or a ladder that never named a titan. This hull still
                // buys the titan the current level-6 branch unlocks. A ladder that
                // named a different titan does not get overwritten.
                bool namedTitan = em.HasComponent<AiUpgradeRoute>(shipEntity) &&
                                  em.GetComponentData<AiUpgradeRoute>(shipEntity).B7 != AiUpgradeRoute.Unset;
                int titan = ship.BranchIndex / 2;
                if (!namedTitan &&
                    UpgradeTree.IsValidUpgradeStep(ship.ShipLevel, ship.BranchIndex, 7, titan))
                {
                    branch = titan;
                    route = true;
                }
            }

            if (!route)
            {
                // A marked card this hull can still reach already returned above.
                // Marks that are no longer a legal step do not freeze the ladder.
                EnsureLevel6Goal(ref brain, ship.ShipLevel, ship.BranchIndex);
                route = nextLevel <= MaxShipLevel &&
                        brain.GoalLevel6Chosen != 0 &&
                        TryStepTowardLevel6Goal(
                            ship.ShipLevel, ship.BranchIndex, brain.GoalLevel6Branch, out branch);
            }

            if (allowHullUpgrade &&
                route &&
                UpgradeTree.IsValidUpgradeStep(ship.ShipLevel, ship.BranchIndex, nextLevel, branch))
            {
                if (MoonOrbitStoreSystem.TryPurchaseShipUpgradeForNetworkId(
                        em,
                        em.GetComponentData<GhostOwner>(shipEntity).NetworkId,
                        storePlanetId,
                        nextLevel,
                        branch,
                        out FixedString128Bytes message))
                {
                    ship = em.GetComponentData<ShipState>(shipEntity);
                    brain.LevelBuyBlocked = 0;
                }
                else if (!CargoBanks(ship, brain) &&
                         message.ToString() != "Planet level too low.")
                {
                    // The hold is already in the bank and this moon still will not
                    // sell the next hull. Leave and mine. A planet-level rejection
                    // does not set this: the next scan buys as soon as a deposit
                    // raises the home world.
                    brain.LevelBuyBlocked = 1;
                }
            }
        }

        /// <summary>
        /// One ability rank per mining outing before hull level 6, and only a rank
        /// that speeds the next hull: gem capacity so the next haul is larger,
        /// energy regen after the guns ran dry, firepower or energy cap once gem
        /// capacity is caught up and energy is plentiful, health after a death.
        /// At hull level 6 the outing fills every ability that is still short,
        /// one rank per scan, still leaving one deposit chunk in the hold.
        /// </summary>
        static void TrySpendHelpfulAbility(
            EntityManager em,
            Entity shipEntity,
            ref ShipState ship,
            ref BotShipBrain brain,
            int planetLevel)
        {
            if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                return;
            // Titans do not use the bottom bar. TryPurchase would refuse them anyway.
            if (em.HasComponent<MegaShipState>(shipEntity) &&
                em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                return;
            if (!em.HasComponent<ShipAttributeUpgradeState>(shipEntity))
                return;

            bool topHull = ship.ShipLevel >= MaxShipLevel;
            ShipAttributeUpgradeState attrs = em.GetComponentData<ShipAttributeUpgradeState>(shipEntity);
            if (!TryPickAbilityRank(ref brain, attrs, ship.ShipLevel, topHull, out int attribute))
            {
                brain.AttributeBoughtWhileLanded = topHull ? (byte)10 : (byte)1;
                return;
            }

            // Same chunk GemDepositSystem will move on the next beat. Leave at least that.
            // An attack or capture haul also keeps its health reserve.
            float keep = math.max(1f, ship.ShipLevel) * math.max(1f, planetLevel);
            if (brain.KeepGemBuffer != 0)
                keep = math.max(keep, BotGemReserve.HealthFloor(ship));
            if (!TryBuyOneHelpfulRank(em, shipEntity, ref ship, attribute, keep))
                return;

            if (attribute == 2)
                brain.WantsHealthRank = 0;
            else if (attribute == 5)
                brain.WantsEnergyRegen = 0;
            brain.AttributeBoughtWhileLanded = topHull
                ? (byte)math.min(10, brain.AttributeBoughtWhileLanded + 1)
                : (byte)1;
        }

        /// <summary>
        /// The one rank this outing should buy. Before level 6 that is health after
        /// a death, energy regen after running dry, otherwise gem capacity, and
        /// firepower or energy cap only once gem capacity already matches the hull.
        /// At level 6 it is whichever of the ten abilities is furthest behind.
        /// </summary>
        static bool TryPickAbilityRank(
            ref BotShipBrain brain,
            ShipAttributeUpgradeState attrs,
            int hullLevel,
            bool topHull,
            out int attribute)
        {
            attribute = -1;
            if (topHull)
            {
                // Catch the shortest bar first. Ties prefer the haul and the bars
                // that keep the hull alive, then the guns, then the rest.
                int bestLevel = int.MaxValue;
                // 8 gems, 2 health, 3 health regen, 5 energy regen, 0 firepower,
                // 4 energy cap, 6 move, 1 bullet, 7 turn, 9 troops.
                int order0 = 8, order1 = 2, order2 = 3, order3 = 5, order4 = 0;
                int order5 = 4, order6 = 6, order7 = 1, order8 = 7, order9 = 9;
                ConsiderAbility(attrs, hullLevel, order0, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order1, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order2, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order3, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order4, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order5, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order6, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order7, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order8, ref bestLevel, ref attribute);
                ConsiderAbility(attrs, hullLevel, order9, ref bestLevel, ref attribute);
                return attribute >= 0;
            }

            if (brain.WantsHealthRank != 0)
            {
                if (ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, 2) < hullLevel)
                {
                    attribute = 2;
                    return true;
                }

                brain.WantsHealthRank = 0;
            }

            if (brain.WantsEnergyRegen != 0)
            {
                if (ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, 5) < hullLevel)
                {
                    attribute = 5;
                    return true;
                }

                brain.WantsEnergyRegen = 0;
            }

            if (ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, 8) < hullLevel)
            {
                attribute = 8;
                return true;
            }

            if (brain.WantsOffenseRank != 0)
            {
                int fire = ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, 0);
                int energy = ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, 4);
                if (fire < hullLevel || energy < hullLevel)
                {
                    bool fireFirst = fire < hullLevel && (energy >= hullLevel || fire <= energy);
                    attribute = fireFirst ? 0 : 4;
                    return true;
                }

                brain.WantsOffenseRank = 0;
            }

            return false;
        }

        /// <summary>Keeps <paramref name="attribute"/> on the lowest rank still under the hull.</summary>
        static void ConsiderAbility(
            ShipAttributeUpgradeState attrs,
            int hullLevel,
            int index,
            ref int bestLevel,
            ref int attribute)
        {
            int level = ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, index);
            if (level >= hullLevel || level >= bestLevel)
                return;
            bestLevel = level;
            attribute = index;
        }

        /// <summary>
        /// One rank of <paramref name="attribute"/> when it is still under the hull
        /// level and the hold would still cover <paramref name="keep"/> gems afterward.
        /// </summary>
        static bool TryBuyOneHelpfulRank(
            EntityManager em,
            Entity shipEntity,
            ref ShipState ship,
            int attribute,
            float keep)
        {
            if (!em.HasComponent<ShipAttributeUpgradeState>(shipEntity))
                return false;
            ShipAttributeUpgradeState attrs = em.GetComponentData<ShipAttributeUpgradeState>(shipEntity);
            if (ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, attribute) >= ship.ShipLevel)
                return false;
            int cost = ShipAttributeUpgradeLogic.GetUpgradeCost(ship.ShipLevel);
            if (ship.CurrentGems - cost < keep - 0.01f)
                return false;
            if (!ShipAttributeUpgradeLogic.TryPurchase(em, shipEntity, attribute))
                return false;
            ship = em.GetComponentData<ShipState>(shipEntity);
            return true;
        }

        /// <summary>
        /// Rolls <see cref="BotShipBrain.GoalLevel6Branch"/> once, among level-6 branches
        /// this hull can still reach. A branch already on file is kept while the tree
        /// can still get there. Level 6 remembers the hull it is already flying.
        /// </summary>
        static void EnsureLevel6Goal(ref BotShipBrain brain, int shipLevel, int branchIndex)
        {
            int goal = brain.GoalLevel6Branch;
            if (brain.GoalLevel6Chosen != 0 && Level6GoalReachable(shipLevel, branchIndex, goal))
                return;

            if (shipLevel >= MaxShipLevel)
            {
                int count = UpgradeTree.GetShipCountForLevel(MaxShipLevel);
                if (branchIndex < 0 || branchIndex >= count)
                    return;
                brain.GoalLevel6Chosen = 1;
                brain.GoalLevel6Branch = (byte)branchIndex;
                return;
            }

            if (!TryRollReachableLevel6(shipLevel, branchIndex, out int rolled))
                return;
            brain.GoalLevel6Chosen = 1;
            brain.GoalLevel6Branch = (byte)rolled;
        }

        /// <summary>
        /// True when <paramref name="goal"/> is a level-6 branch this hull can still
        /// reach. Each step stays on the current branch or moves one higher, so the
        /// goal has to sit between the current branch and that branch plus the steps left.
        /// </summary>
        static bool Level6GoalReachable(int shipLevel, int branchIndex, int goal)
        {
            int count = UpgradeTree.GetShipCountForLevel(MaxShipLevel);
            if (goal < 0 || goal >= count || branchIndex < 0)
                return false;
            if (shipLevel >= MaxShipLevel)
                return shipLevel == MaxShipLevel && branchIndex == goal;
            if (shipLevel < 1)
                return false;
            int steps = MaxShipLevel - shipLevel;
            return goal >= branchIndex && goal <= branchIndex + steps;
        }

        /// <summary>Uniform pick among level-6 branches still reachable from this hull.</summary>
        static bool TryRollReachableLevel6(int shipLevel, int branchIndex, out int goal)
        {
            goal = 0;
            if (shipLevel < 1 || shipLevel >= MaxShipLevel || branchIndex < 0)
                return false;
            int steps = MaxShipLevel - shipLevel;
            int min = branchIndex;
            int max = branchIndex + steps;
            int cap = UpgradeTree.GetShipCountForLevel(MaxShipLevel) - 1;
            if (max > cap)
                max = cap;
            if (min > max)
                return false;
            int span = max - min + 1;
            goal = min + (int)(NextUpgradeRoll() % (uint)span);
            return true;
        }

        /// <summary>
        /// Next hull on the way to <paramref name="goal"/>. A step is legal when the
        /// tree allows it and the goal is still reachable afterward. When staying and
        /// moving up both still arrive, either purchase is taken.
        /// </summary>
        static bool TryStepTowardLevel6Goal(int fromLevel, int fromBranch, int goal, out int branch)
        {
            branch = fromBranch;
            bool stay = StepReachesLevel6Goal(fromLevel, fromBranch, fromBranch, goal);
            bool rise = StepReachesLevel6Goal(fromLevel, fromBranch, fromBranch + 1, goal);
            if (!stay && !rise)
                return false;
            if (stay && rise)
            {
                branch = (NextUpgradeRoll() & 1u) == 0u ? fromBranch : fromBranch + 1;
                return true;
            }

            branch = stay ? fromBranch : fromBranch + 1;
            return true;
        }

        static bool StepReachesLevel6Goal(int fromLevel, int fromBranch, int nextBranch, int goal)
        {
            int nextLevel = fromLevel + 1;
            if (!UpgradeTree.IsValidUpgradeStep(fromLevel, fromBranch, nextLevel, nextBranch))
                return false;
            return Level6GoalReachable(nextLevel, nextBranch, goal);
        }

        static uint NextUpgradeRoll()
        {
            uint x = _upgradeRoll;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            if (x == 0u)
                x = 0xC001D00Du;
            _upgradeRoll = x;
            return x;
        }

        /// <summary>
        /// Turns the current task into thrust, aim, fire, and deposit for this tick.
        /// <paramref name="chaseAcrossMap"/> keeps an Attack pin's quarry past gun range.
        /// <paramref name="titanTurrets"/> is a MEGA hull. When it has an enemy in
        /// range, <paramref name="titanGunAim"/> is set and <paramref name="titanGunPoint"/>
        /// is the lead. The caller copies the flight heading aside and aims the
        /// turrets at that point in any direction.
        /// <paramref name="siegeRange"/> is how close this ship has to be to a turret for its
        /// guns to hit it. It is <paramref name="gunRange"/>, except on a titan with lasers.
        /// <paramref name="hullReach"/> is how far this ship's hull box reaches from its
        /// center. It widens the gap kept from a moon.
        /// <paramref name="fighting"/> is true while the heading is a fight weave around
        /// a live ship, so the throttle follows that ship instead of the task goal.
        /// <paramref name="brake"/> is this ship's space-brake deceleration at its current mass.
        /// </summary>
        static ShipInput BuildInput(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            quaternion rotation,
            float3 velocity,
            float brake,
            bool landed,
            bool docking,
            byte moonThrustCut,
            bool inOrbit,
            int orbitPlanetId,
            int inbound,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            float gunRange,
            float siegeRange,
            float bulletSpeed,
            double orbitElapsed,
            float now,
            float dt,
            bool hasBullets,
            DynamicBuffer<BulletElement> bullets,
            EntityManager em,
            bool allowOverdrive,
            float energyRegen,
            float energyDrain,
            bool chaseAcrossMap,
            bool allowAttack,
            bool keepAutopilotCommand,
            byte focusByte,
            bool titanTurrets,
            float hullReach,
            out bool titanGunAim,
            out float3 titanGunPoint,
            out bool fighting)
        {
            titanGunAim = false;
            titanGunPoint = default;
            fighting = false;
            // Heading and thrust are separate, same as a player. AimPlanarDir is the
            // direction to face. ShipPhysicsDriveLogic turns the hull toward it at the
            // ship's rotation speed, then thrust accelerates along that facing.
            // Thrust latches off once brakes can finish the stop, and stays off until
            // the hull is clearly outside the hold. Flipping it every tick aliases
            // through the snapshot and looks like the client cannot catch the server.
            float speed = math.length(new float2(velocity.x, velocity.z));
            var input = new ShipInput();
            float3 aim = brain.Goal;
            bool thrust = true;
            bool releaseThrust = false;
            bool fire = false;
            bool deposit = false;

            switch (brain.Task)
            {
                case BotTaskKind.Deposit:
                case BotTaskKind.Upgrade:
                    if (TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap moonPlanet))
                    {
                        aim = MoonPosition(pos, moonPlanet, orbitElapsed, mapW, mapH);
                        deposit = landed && CargoBanks(ship, brain);
                        // Stay on thrust until the landing cinematic finishes. Letting go
                        // on the outer pad left the hull matching the moon's tangent and
                        // hovering outside the drawn shell. Fully landed is the release.
                        if (landed)
                        {
                            thrust = false;
                            releaseThrust = true;
                        }
                        else
                            thrust = true;
                    }
                    break;
                case BotTaskKind.FundTurret:
                    // Sit inside the pad. The deposit zone is about 2.5. Thrust here
                    // resets the still timer, so the pad never takes a chunk.
                    aim = brain.Goal;
                    {
                        float dist = ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH);
                        if (dist <= 1.2f)
                        {
                            thrust = false;
                            releaseThrust = true;
                            brain.ThrustHeld = 0;
                        }
                        else
                            thrust = CruiseToward(dist, 0.5f, speed, brake, ref brain.ThrustHeld, 1.2f);
                    }
                    break;
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                    if (TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap orbitPlanet))
                    {
                        // Pick one gap in the turrets and unload there. A pad is only shot
                        // when it covers that gap. Do it from outside the ring when the guns
                        // reach that far: a dwell in the ring launches the drop. Pads round
                        // the far side, or too short to reach, are left alone.
                        // Map width and height are the MapStateSingleton values for this tick.
                        bool guarded = false;
                        float3 turretPos = default;
                        if (brain.Task == BotTaskKind.UnloadTroops && orbitPlanet.Ownership != ship.Team)
                            PlanTroopDrop(
                                em, ref brain, in ship, in orbitPlanet, pos,
                                inOrbit && orbitPlanetId == orbitPlanet.PlanetId,
                                hullReach, orbitElapsed, now, mapW, mapH, out guarded, out turretPos);
                        else
                            brain.DropPhase = BotDropPhase.None;

                        if (brain.DropPhase == BotDropPhase.ClearingTurret)
                        {
                            // Laser titans have to come closer than the usual spot outside the
                            // ring, and at a home planet right into it.
                            float standRadius = SiegeStandRadius(
                                in orbitPlanet, siegeRange, out float slack, out bool closeIn);
                            float3 stand = TurretStandoff(
                                pos, in orbitPlanet, turretPos, brain.DropAngle, standRadius, siegeRange,
                                mapW, mapH);
                            float3 standoff = RouteAroundPlanet(
                                pos, in orbitPlanet, stand, mapW, mapH, out bool routed);
                            float standDist = ToroidalMapEcs.ToroidalDistance(pos, standoff, mapW, mapH);
                            float turretDist = ToroidalMapEcs.ToroidalDistance(pos, turretPos, mapW, mapH);
                            float radial = ToroidalMapEcs.ToroidalDistance(
                                pos, orbitPlanet.Position, mapW, mapH);
                            bool outside = (closeIn || !inOrbit) && radial > standRadius - SiegeInnerSlack;
                            bool onSpot = outside && !routed && standDist <= slack && speed < 3.5f;
                            // A ship that is flying back to its spot goes well inside first. Stopping
                            // right at the edge switched the thrust on and off many times a second
                            // while the turret kept pushing it out.
                            bool parked = onSpot && brain.ThrustHeld == 0;
                            // Stationary pad, moving hull. The lead includes this ship's
                            // own velocity so the burst meets the turret sphere.
                            float3 shot = LeadAim(
                                pos, velocity, turretPos, float3.zero,
                                bulletSpeed, gunRange, mapW, mapH);
                            // Facing the pad while still thrusting flies through the ring.
                            aim = parked ? shot : standoff;
                            if (!outside || routed)
                            {
                                thrust = true;
                                releaseThrust = false;
                                brain.ThrustHeld = 1;
                                fire = false;
                            }
                            else if (parked)
                            {
                                thrust = false;
                                releaseThrust = true;
                                brain.ThrustHeld = 0;
                            }
                            else
                                // Thrust comes back on before the ship is off its firing spot. With a
                                // gap between the two, a ship pushed away by the turret's shots sat
                                // there without shooting until it died.
                                thrust = CruiseToward(
                                    standDist, slack * 0.3f, speed, brake, ref brain.ThrustHeld, slack * 0.6f);

                            // On the way in, wait until every laser reaches. A beam that hits nothing
                            // still drains the energy. A titan that drifted in too close keeps
                            // shooting while it flies back out, because its guns turn on their own.
                            bool inRange = (outside || (titanTurrets && !routed)) &&
                                           turretDist <= (onSpot ? math.max(gunRange, siegeRange) : siegeRange);
                            if (titanTurrets && inRange)
                            {
                                fire = true;
                                titanGunAim = true;
                                titanGunPoint = shot;
                                if (!parked)
                                    aim = standoff;
                            }
                            else
                            {
                                fire = inRange && parked &&
                                       HullFaces(rotation, pos, shot, mapW, mapH, ShotFacingDot);
                            }

                            break;
                        }

                        // Flying to a chosen gap. Passing through the ring on the way is not
                        // the drop, so keep the jets on until PlanTroopDrop calls it open.
                        bool seekingGap = guarded && brain.DropPhase != BotDropPhase.Dropping;
                        aim = seekingGap
                            ? RouteAroundPlanet(
                                pos, in orbitPlanet,
                                DropRingPoint(
                                    pos, in orbitPlanet, brain.DropAngle, hullReach, orbitElapsed, mapW, mapH),
                                mapW, mapH, out _)
                            : RingPoint(pos, orbitPlanet, hullReach, orbitElapsed, mapW, mapH);
                        // Thrust in the ring ends the dwell. Stay on a load until the hold
                        // is full or this planet can no longer pack a full sphere. Stay on
                        // an unload until the hold is empty or the planet is captured. The
                        // hold helpers require this ring to be the goal planet, so a hull
                        // still on the friendly ring keeps thrusting toward the world it is taking.
                        bool stayForLoad = HoldOrbitForTroopLoad(
                            brain, ship, inOrbit, orbitPlanetId, inbound, planets);
                        bool stayForUnload = !seekingGap && HoldOrbitForTroopUnload(
                            brain, ship, inOrbit, orbitPlanetId, planets);
                        bool stayForTransfer = stayForLoad || stayForUnload;
                        thrust = !stayForTransfer;
                        releaseThrust = stayForTransfer;
                    }
                    break;
                case BotTaskKind.Mine:
                {
                    aim = brain.Goal;
                    float stop = math.max(2f, brain.GoalRadius);
                    float dist = ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH);
                    thrust = CruiseToward(dist, stop, speed, brake, ref brain.ThrustHeld);
                    break;
                }
                case BotTaskKind.Collect:
                    aim = brain.Goal;
                    // Keep closing. The mine-hold gap (7u) latches thrust off outside
                    // pickup range, and the old range check did the same once a crystal
                    // coasted past ~18u. Hull scoop is about 1u.
                    thrust = CruiseToward(
                        ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH),
                        CollectArrive, speed, brake, ref brain.ThrustHeld, CollectResumeGap);
                    break;
                case BotTaskKind.Attack:
                    aim = brain.Goal;
                    {
                        float dist = ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH);
                        bool haveTarget = TryShip(ships, brain.GoalNetworkId, out ShipSnap aimed);
                        TickEngage(
                            ref brain, now, haveTarget ? EnemyDistance(pos, aimed, mapW, mapH) : dist,
                            inOrbit, AttackDetectRange(gunRange), chaseAcrossMap);
                        bool trackingEnemy = brain.GoalNetworkId != 0;
                        // A ping with no hull still flies to the goal. A tracked hull
                        // uses the engage phase. Coasting inside a ring hands the ship
                        // to the passive orbit motor, and the brain holds fire there.
                        if (!trackingEnemy)
                        {
                            brain.EngagePhase = BotEngagePhase.Acquire;
                            if (inOrbit && TryPlanet(planets, orbitPlanetId, out PlanetSnap ring))
                                aim = HoldOutsideRing(pos, ring, hullReach, orbitElapsed, mapW, mapH);
                            thrust = inOrbit || CruiseToward(dist, 10f, speed, brake, ref brain.ThrustHeld);
                            fire = false;
                            break;
                        }

                        PlanetSnap orbiting = default;
                        bool leavingRing = inOrbit && TryPlanet(planets, orbitPlanetId, out orbiting);
                        float3 targetVel = haveTarget ? aimed.Velocity : float3.zero;
                        float3 lead = LeadAim(
                            pos, velocity, brain.Goal, targetVel, bulletSpeed, gunRange, mapW, mapH);
                        // A bullet adds one latched drift, still on that ship, so the
                        // hull can slide without spinning away.
                        sbyte evadeSide = brain.ApproachSide;
                        bool evading = !leavingRing && TryEvadeSide(
                            ref brain, now, hasBullets, bullets, pos, velocity, ship.Team, mapW, mapH,
                            out evadeSide);
                        float detectRange = AttackDetectRange(gunRange);
                        float hold = CombatHoldDistance(detectRange);
                        if (leavingRing)
                            aim = HoldOutsideRing(pos, orbiting, hullReach, orbitElapsed, mapW, mapH);
                        else
                        {
                            fighting = true;
                            sbyte side = evading ? evadeSide : brain.ApproachSide;
                            aim = CombatFlightAim(
                                ref brain, networkId, now, dt, pos, rotation, velocity, lead, dist, hold, detectRange,
                                haveTarget ? FightRoom(hullReach, titanTurrets, aimed) : 0f,
                                side, evading, titanTurrets, mapW, mapH);
                        }

                        // Keep thrusting through the fight. Braking at the hold band
                        // parked the hull on the lead and left it sitting still.
                        // HoldFlightLine only takes thrust away while the hull is moving
                        // sideways or overrunning, so neither ship is carried into a circle.
                        thrust = true;
                        brain.ThrustHeld = 1;

                        // A titan turret can yaw a full circle, so the shot does not
                        // wait for the hull. Point-mode guns fire while the lead stays
                        // in front of the nose. Forward-mode guns still wait for the cone.
                        bool inRange = !inOrbit && dist <= gunRange;
                        if (titanTurrets && inRange)
                        {
                            fire = true;
                            titanGunAim = true;
                            titanGunPoint = lead;
                        }
                        else
                        {
                            fire = inRange &&
                                   RegularCombatCanFire(rotation, pos, lead, mapW, mapH, evading);
                        }
                    }
                    break;
                case BotTaskKind.Defend:
                    if (brain.GoalPlanetId != 0 && TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap holdPlanet))
                        aim = HoldOutsideRing(pos, holdPlanet, hullReach, orbitElapsed, mapW, mapH);
                    else
                        aim = brain.Goal;
                    {
                        float hold = HoldDistance;
                        float3 cruise = aim;
                        bool fightingShip = TryStickyEnemy(
                            ref brain, ships, pos, ship.Team, networkId, mapW, mapH, now, out ShipSnap hostile);
                        if (fightingShip)
                        {
                            // Weave on the hull. The intercept sits ahead of a moving
                            // ship and is the wrong place to fly at or to stop.
                            fighting = true;
                            cruise = hostile.Position;
                            float3 defendLead = LeadAim(
                                pos, velocity, hostile.Position, hostile.Velocity,
                                bulletSpeed, gunRange, mapW, mapH);
                            hold = CombatHoldDistance(AttackDetectRange(gunRange));
                            float shotDist = ToroidalMapEcs.ToroidalDistance(
                                pos, hostile.Position, mapW, mapH);
                            aim = CombatFlightAim(
                                ref brain, networkId, now, dt, pos, rotation, velocity, defendLead, shotDist, hold,
                                AttackDetectRange(gunRange),
                                FightRoom(hullReach, titanTurrets, hostile),
                                brain.ApproachSide, false, titanTurrets, mapW, mapH);
                            bool inRange = !inOrbit && shotDist <= gunRange;
                            if (titanTurrets && inRange)
                            {
                                fire = true;
                                titanGunAim = true;
                                titanGunPoint = defendLead;
                            }
                            else
                            {
                                fire = inRange &&
                                       RegularCombatCanFire(
                                           rotation, pos, defendLead, mapW, mapH, false);
                            }
                        }

                        float dist = ToroidalMapEcs.ToroidalDistance(pos, cruise, mapW, mapH);
                        if (fightingShip)
                        {
                            thrust = true;
                            brain.ThrustHeld = 1;
                        }
                        else
                            thrust = CruiseToward(dist, hold, speed, brake, ref brain.ThrustHeld);
                    }
                    break;
                case BotTaskKind.Follow:
                    aim = brain.Goal;
                    thrust = CruiseToward(
                        ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH),
                        FollowDistance, speed, brake, ref brain.ThrustHeld);
                    break;
                case BotTaskKind.None:
                    // Every job is off. Face stays put. Thrust stays off so brakes
                    // settle the hull where the toggle landed.
                    aim = pos;
                    thrust = false;
                    releaseThrust = true;
                    fire = false;
                    break;
                default:
                    if (brain.GoalPlanetId != 0 && TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap holdHome))
                        aim = HoldOutsideRing(pos, holdHome, hullReach, orbitElapsed, mapW, mapH);
                    else
                        aim = brain.Goal;
                    thrust = CruiseToward(
                        ToroidalMapEcs.ToroidalDistance(pos, aim, mapW, mapH),
                        HoldDistance, speed, brake, ref brain.ThrustHeld);
                    break;
            }

            // Coasting must set releaseThrust. Otherwise the orbit override below
            // forces thrust back on inside a ring and the hull spirals instead of
            // settling on the passive orbit motor.
            if (!thrust)
                releaseThrust = true;

            // Releasing thrust inside the orbit annulus hands the hull to the passive
            // orbit motor, which keeps it on the ring facing the goal.
            // A landed ship with gems the bank will still take must keep thrust off
            // every tick. One thrust tick undocks and resets the deposit metronome.
            // A funding landing includes the whole hold. Attack and capture stop
            // once only the health reserve is left.
            bool unloadCargo = landed && CargoBanks(ship, brain);
            if (unloadCargo)
            {
                thrust = false;
                releaseThrust = true;
                deposit = true;
            }
            else if (!landed && docking &&
                     (brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade))
            {
                // Cinematic has started and the pivot is still on the rim. Thrust
                // keeps the hull moving in until the surface pull owns the motor.
                thrust = true;
                releaseThrust = false;
            }
            else if (landed && brain.Task != BotTaskKind.Deposit && brain.Task != BotTaskKind.Upgrade)
            {
                // Zone entry cuts a held thrust until it releases. CruiseToward latches
                // ThrustHeld every tick because the next goal is far, so that latch cannot
                // be the release. ThrustCut is the dock flag: one tick with thrust off
                // clears it, then a press leaves. A finished deposit already released,
                // so ThrustCut is 0 and this press takes off on the same tick.
                if (moonThrustCut != 0)
                {
                    thrust = false;
                    releaseThrust = true;
                    brain.ThrustHeld = 0;
                }
                else
                {
                    thrust = true;
                    brain.ThrustHeld = 1;
                }
            }
            else if (inOrbit && !releaseThrust)
                thrust = true;

            // Secondary target. The mine goal stays put. A regular hull turns its
            // guns onto a close enemy and brakes instead of chasing. A titan keeps
            // flying and lets the turrets yaw onto that ship.
            // A scoop is the exception: braking here left the drop on the ground while
            // the hull waited out the next scan. Deposit, docking, and orbit are left
            // alone so a level-up is not cut short.
            bool chasingLoot = false;
            if (brain.Task == BotTaskKind.Collect)
            {
                float lootDist = ToroidalMapEcs.ToroidalDistance(pos, brain.Goal, mapW, mapH);
                chasingLoot = lootDist > CollectArrive + CollectResumeGap;
            }

            bool shootShip = false;
            if (allowAttack &&
                !chasingLoot && !landed && !docking && !inOrbit && !unloadCargo &&
                (brain.Task == BotTaskKind.Mine || brain.Task == BotTaskKind.Collect) &&
                TrySecondaryShip(
                    ref brain, ships, pos, ship.Team, networkId, mapW, mapH, now, out ShipSnap threat))
            {
                float3 threatLead = LeadAim(
                    pos, velocity, threat.Position, threat.Velocity,
                    bulletSpeed, gunRange, mapW, mapH);
                if (titanTurrets)
                {
                    // Keep flying the rock or the gem. The turrets turn onto the ship.
                    fire = true;
                    titanGunAim = true;
                    titanGunPoint = threatLead;
                }
                else
                {
                    float threatDist = ToroidalMapEcs.ToroidalDistance(
                        pos, threat.Position, mapW, mapH);
                    aim = CombatFlightAim(
                        ref brain, networkId, now, dt, pos, rotation, velocity, threatLead, threatDist,
                        CombatHoldDistance(AttackDetectRange(gunRange)), AttackDetectRange(gunRange),
                        FightRoom(hullReach, titanTurrets, threat),
                        brain.ApproachSide, false,
                        false, mapW, mapH);
                    shootShip = true;
                    fighting = true;
                    thrust = true;
                    releaseThrust = false;
                    brain.ThrustHeld = 1;
                }
            }

            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(pos, aim, mapW, mapH);
            float len = math.length(new float2(offset.x, offset.z));
            if (len > 0.05f)
            {
                input.AimPlanarDir = new float2(offset.x / len, offset.z / len);
                input.AimDistance = len;
            }

            input.Thrust = thrust;
            if (shootShip)
            {
                // Point-mode barrels stay on the lead after the flight heading is
                // split off. Forward-mode still waits until the nose is on the shot.
                float3 shotLead = aim;
                if (TryShip(ships, brain.GoalNetworkId, out ShipSnap shotTarget))
                    shotLead = LeadAim(
                        pos, velocity, shotTarget.Position, shotTarget.Velocity,
                        bulletSpeed, gunRange, mapW, mapH);
                fire = RegularCombatCanFire(rotation, pos, shotLead, mapW, mapH, false);
            }
            else if (!titanGunAim && brain.Task == BotTaskKind.Mine && !inOrbit)
            {
                float3 toRock = ToroidalMapEcs.ShortestOffsetXZ(pos, brain.Goal, mapW, mapH);
                toRock.y = 0f;
                float rockDist = math.length(toRock);
                bool facing = len > 0.05f && rockDist > 0.05f &&
                              math.dot(
                                  new float2(offset.x / len, offset.z / len),
                                  new float2(toRock.x / rockDist, toRock.z / rockDist)) > 0.8f;
                // Guns use the same aim the hull is facing. A dodge or a brake-out
                // points elsewhere, so those ticks do not shoot. Point mode
                // converges the barrels on this rock while thrusting and while
                // gliding. A body on that line does not cancel the shot: the
                // bullet meets whatever is in front of the rock.
                fire = facing && MineTargetInRange(rockDist, brain.GoalRadius, gunRange);
            }

            if (fire)
            {
                var fireEvent = new InputEvent();
                fireEvent.Set();
                input.Fire = fireEvent;
            }

            input.WantDepositGems = deposit && !thrust;
            // The brain replaces ShipInput every tick. Leaving these at default
            // clears the owner's autopilot flag, and the next tick reads focus 0
            // as idle — the hull stops even though the toggles are still on.
            if (keepAutopilotCommand)
            {
                input.TheatricalAutopilot = true;
                input.TheatricalFocus = focusByte;
            }
            // Same Shift flag a player holds. The run is the shorter of the nose aim
            // and the task goal, so a close dodge or a close enemy does not burn
            // afterburn while the old goal is still far away. Map width and height
            // are the MapStateSingleton values already passed into this tick.
            float goalDist = ToroidalMapEcs.ToroidalDistance(pos, brain.Goal, mapW, mapH);
            float travel = len > 0.05f ? math.min(len, goalDist) : goalDist;
            input.Overdrive = allowOverdrive && WantAfterburn(
                ref brain, ship, thrust, landed, docking, inOrbit,
                travel, energyRegen, energyDrain);
            return input;
        }

        /// <summary>
        /// Holds afterburn on a thrust run of <see cref="OverdriveMinDistance"/> or more,
        /// the way a player holds Shift. Lets go inside that distance, in orbit, and
        /// while braking, docking, or landed.
        /// When energy regen covers <paramref name="energyDrain"/>, the bar stays full
        /// and the key stays down for the whole run. When the burn wins, the key
        /// releases near <see cref="OverdriveEnergyFloor"/> and comes back at
        /// <see cref="OverdriveEnergyResume"/> so the guns still have a shot.
        /// </summary>
        static bool WantAfterburn(
            ref BotShipBrain brain,
            in ShipState ship,
            bool thrust,
            bool landed,
            bool docking,
            bool inOrbit,
            float travel,
            float energyRegen,
            float energyDrain)
        {
            bool eligible = thrust && !landed && !docking && !inOrbit && travel >= OverdriveMinDistance;
            if (!eligible)
            {
                brain.OverdriveHeld = 0;
                return false;
            }

            float max = math.max(1f, ship.MaxEnergy);
            float energy = ship.CurrentEnergy;
            // Empty pool locks burst until the engage floor. Releasing Shift clears it,
            // so stay off until that floor rather than tapping the key on a dead bar.
            if (ship.OverdriveLockout && energy < ShipOverdriveTuning.EngageEnergyThreshold(max))
            {
                brain.OverdriveHeld = 0;
                return false;
            }

            bool sustainable = energyRegen + 0.25f >= math.max(0f, energyDrain);
            if (sustainable)
            {
                if (energy <= 1f)
                {
                    brain.OverdriveHeld = 0;
                    return false;
                }

                brain.OverdriveHeld = 1;
                return true;
            }

            float frac = energy / max;
            if (brain.OverdriveHeld != 0)
            {
                if (frac < OverdriveEnergyFloor)
                {
                    brain.OverdriveHeld = 0;
                    return false;
                }

                return true;
            }

            if (frac < OverdriveEnergyResume ||
                energy < ShipOverdriveTuning.EngageEnergyThreshold(max))
                return false;

            brain.OverdriveHeld = 1;
            return true;
        }

        /// <summary>
        /// Picks a heading toward the goal that stays clear of asteroids, planets, and
        /// moons for as long as possible, and shoots a rock on that line when destroying
        /// it is quicker than going around. Planets and moons are skirted. The hull
        /// thrusts along its nose, so the aim is the path.
        /// When every heading stays blocked and the hull has been under
        /// <see cref="AsteroidIdleSpeed"/> for <see cref="AsteroidPushIdleSeconds"/>,
        /// it aims at the rock on the goal line, fires, and thrusts through.
        /// The asteroid being mined is not an obstacle. The moon this hull is docking
        /// on is not an obstacle. While a shot is lined up, a body that only clips the
        /// pad does not steal the aim — the guns stay on the target. A mine target
        /// already inside gun range keeps that aim and fires even when another
        /// body blocks the lane.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// Nearby rocks come from the asteroid hash built on the decision scan.
        /// Planets and moons are a linear scan: few bodies, and moons orbit.
        /// A friendly moon lands any hull that enters its dock zone, so that zone is
        /// the obstacle. A goal inside the zone is waited for at the edge until the
        /// moon moves off it. <paramref name="hullReach"/> is how far the hull box reaches.
        /// <paramref name="slidingIntoMoon"/> is true when the hull's speed still carries it
        /// into such a zone, so <see cref="HoldFlightLine"/> leans the nose against that slide.
        /// <paramref name="brake"/> is this ship's space-brake deceleration at its current mass.
        /// </summary>
        void SteerAroundAsteroids(
            ref ShipInput input,
            ref BotShipBrain brain,
            float3 pos,
            quaternion rotation,
            float3 velocity,
            float brake,
            float shipScale,
            float hullReach,
            bool landed,
            bool docking,
            bool inOrbit,
            float mapW,
            float mapH,
            float gunRange,
            float siegeRange,
            float rockDps,
            float energy,
            float shotCost,
            float now,
            TeamId team,
            double orbitElapsed,
            NativeArray<PlanetSnap> planets,
            EntityManager em,
            ref bool titanGunAim,
            ref float3 titanGunPoint,
            out bool slidingIntoMoon)
        {
            slidingIntoMoon = false;
            bool clearingMoon = brain.ClearingMoon != 0;
            brain.ClearingMoon = 0;
            // Thrust inside the dock zone cancels landing. Leave the moon aim alone
            // once the hull is already in that zone. A pad sit must stay still —
            // a dodge thrust resets the turret deposit timer. The one thing it moves
            // for is a friendly moon about to land it, checked once the moons are known.
            bool padSit = brain.Task == BotTaskKind.FundTurret && !input.Thrust;

            if (landed || docking || InDestinationDockZone(in brain, input.AimDistance, planets))
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }

            float2 goalDir = input.AimPlanarDir;
            if (math.lengthsq(goalDir) < 0.01f)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }

            goalDir = math.normalizesafe(goalDir);
            float2 velFlat = new float2(velocity.x, velocity.z);
            float speed = math.length(velFlat);
            float2 velDir = speed > 1.5f ? velFlat / speed : goalDir;
            // Start the turn before the nose meets the body. Faster hulls look farther.
            float look = math.clamp(22f + speed * 1.35f, 24f, 58f);
            // A heavy hull at speed can need more room to stop than that. Look for moons at
            // least as far as its brakes will carry it.
            float moonLook = math.max(look, DockStopDistance(speed, brake));
            float lead = math.min(11f, speed * 0.5f);
            float shipR = BodyCollisionMath.GetShipHullRadiusWorld(math.max(0.25f, shipScale));
            // The stored goal is the planet center for a dock or a ring. The aim point
            // is the moon or the near ring point, and obstacles are measured against that.
            float goalDist = input.AimDistance > 0.5f
                ? input.AimDistance
                : ToroidalMapEcs.ToroidalDistance(pos, brain.Goal, mapW, mapH);
            // Far from the goal, clear the drawn puff. Close in, only clear the collider
            // so a crystal sitting beside a rock can still be scooped.
            float relax = math.saturate((goalDist - 3.5f) / 12f);

            FillNavBodies(
                planets, team, in brain, pos, shipR, hullReach, relax, moonLook, orbitElapsed, mapW, mapH);
            bool idle = speed < AsteroidIdleSpeed;
            // Parked where a moon is about to pass. A hull coasting in the ring moves with
            // the moon, so it is never in the way.
            bool swept = false;
            SteerBlock dockMoon = default;
            if ((idle || clearingMoon) && !(inOrbit && !input.Thrust))
            {
                float moonSpan = MoonDriftSpeed * (clearingMoon ? MoonClearSeconds : MoonSweepSeconds);
                swept = TryDockCourse(
                    pos, float2.zero, moonSpan, clearingMoon ? MoonClearGap : 0f, mapW, mapH, out dockMoon);
                brain.ClearingMoon = (byte)(swept ? 1 : 0);
            }

            // Moving, and the speed it has now ends on a moon.
            bool sliding = !swept && !idle &&
                           TryDockCourse(pos, velFlat, moonLook, 0f, mapW, mapH, out dockMoon);
            if (padSit && !swept && !sliding)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }

            // Too close to brake before the zone. Going around is the only way left.
            float brakeDist = speed * speed / (2f * brake);
            bool mustSkirt = sliding && dockMoon.Enter <= brakeDist;
            // Already coasting, and the brakes stop it short of the zone. Leave it to them:
            // a dodge thrust here carries a hull that was parking into the moon.
            bool coastStops = sliding && !input.Thrust && dockMoon.Enter > DockStopDistance(speed, brake);
            // Guns measure to the real goal. Steering may stop short of it below.
            float shotDist = goalDist;
            // A ship fight aims at a moving hull and never parks, so it skirts instead.
            bool shipFight = brain.GoalNetworkId != 0 && brain.Task != BotTaskKind.Follow;
            if (!shipFight && !mustSkirt && !swept &&
                GoalInDockZone(pos, goalDir, goalDist, mapW, mapH, out float rimDist))
            {
                if (rimDist > 0f && rimDist <= DockStopDistance(speed, brake))
                {
                    // At the edge. The moon keeps moving, so the goal comes clear.
                    brain.AvoidSide = 0;
                    ClearAsteroidPush(ref brain);
                    input.Thrust = false;
                    input.Overdrive = false;
                    input.WantDepositGems = false;
                    return;
                }

                // Fly straight up to the edge. A path that ends there does not
                // count the zone as a body in the way.
                goalDist = math.max(0.5f, math.min(goalDist, rimDist - 1f));
            }

            // The siege aim points at a pad inside this world's keep-out. Leaving
            // that circle in the steer list turns the nose off the turret, so the
            // guns never fire. Far approaches still walk around the body.
            DropSiegePlanet(planets, ref brain, pos, inOrbit, team, gunRange, siegeRange, mapW, mapH, em);
            bool haveRocks = _asteroidHash.IsCreated && _asteroidHash.Count > 0;
            if (haveRocks)
                _asteroidHash.GatherNearby(pos, look + 8f, _nearbyRocks, _nearbySeen);
            else
                _nearbyRocks.Clear();
            if (!haveRocks && _navBodies.Length == 0)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }

            NativeList<BulletObstacleEntry> entries = haveRocks ? _asteroidHash.Entries : default;
            SteerBlock inside = default;
            SteerBlock block0 = default;
            SteerBlock block1 = default;
            SteerBlock velBlock = default;

            for (int n = 0; n < _nearbyRocks.Length; n++)
            {
                int index = _nearbyRocks[n];
                BulletObstacleEntry rock = entries[index];
                if (rock.Kind != BulletObstacleKind.Asteroid)
                    continue;
                if (IsMineGoalRock(brain, rock.Position, mapW, mapH))
                    continue;

                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, rock.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                float clearance = AsteroidClearance(rock.Radius, shipR, relax);
                NoteCircle(
                    ref inside, ref block0, ref block1, ref velBlock,
                    to, clearance, rock.Radius, rock.Radius + shipR, true, rock.Entity, rock.Position,
                    goalDir, velDir, goalDist, look, speed);
            }

            for (int b = 0; b < _navBodies.Length; b++)
            {
                NavBody body = _navBodies[b];
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, body.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                NoteCircle(
                    ref inside, ref block0, ref block1, ref velBlock,
                    to, body.KeepOut, body.Solid, body.Grab, false, Entity.Null, body.Position,
                    goalDir, velDir, goalDist, look, speed);
            }

            // Leave a moon's path the same way as leaving its zone.
            if (swept)
                inside = dockMoon;

            if (!inside.Valid && !block0.Valid && !velBlock.Valid && !sliding)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }

            float2 forward = HullForward(rotation);
            float travelClear = HeadingClear(
                forward, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            if (speed > 2f)
            {
                travelClear = math.min(
                    travelClear,
                    HeadingClear(velDir, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries));
            }

            // A coast at a hold keeps its facing. A coast that is about to meet a body
            // still turns. Orbit rings keep the passive motor unless the hull is inside one.
            // A live ship fight ignores bodies that are not about to hit. Turning off
            // the target to skirt a distant asteroid is the snap this engagement avoids.
            // A dock zone needs a longer warning: the hull has to turn its speed, not its nose.
            bool dockSoon = sliding && !coastStops && dockMoon.Enter <= math.max(8f, speed * 2f);
            bool imminent = inside.Valid || dockSoon || travelClear < math.max(8f, speed * 0.55f);
            bool fighting = brain.Task == BotTaskKind.Attack && brain.GoalNetworkId != 0;
            if (fighting && !inside.Valid && !imminent)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }
            // The pad reaches past the collider. Overlap is the hull in the solid,
            // not a neighbor sitting beside the shot. A friendly moon counts from its
            // dock zone, because that is where it takes the hull.
            bool wedged = inside.Valid && (swept || inside.Dist <= inside.Grab + MoonGrabGap);
            // The moon rides the same ring at the same speed. A hull coasting there
            // beside the zone keeps its gap, and thrust would end the troop dwell.
            bool ridingRing = inOrbit && !input.Thrust && inside.Valid && !inside.Rock && !wedged;
            // A push already committed keeps thrusting. These coasts are a hold or an
            // orbit dwell, not a hull boxed in by a body.
            if ((!inside.Valid || ridingRing) && brain.AsteroidPushThrough == 0)
            {
                if (!input.Thrust && !imminent)
                {
                    ClearAsteroidPush(ref brain);
                    return;
                }
                if (!input.Thrust && inOrbit)
                {
                    ClearAsteroidPush(ref brain);
                    return;
                }
            }

            // Closest rock, already close enough that a bullet can reach it.
            // Steering must not trade that aim for a skirt: the shot is what
            // clears the body sitting on the line.
            bool mineInRange = brain.Task == BotTaskKind.Mine &&
                               brain.GoalNetworkId == 0 &&
                               MineTargetInRange(shotDist, brain.GoalRadius, gunRange) &&
                               !mustSkirt &&
                               !DockMoonOnLine(goalDir, shotDist, solid: true, pos, mapW, mapH);
            bool holdingShot = mineInRange || HoldingTargetAim(
                in brain, shotDist, gunRange, input.AimDistance, input.Fire.IsSet);
            // A shot passes over a friendly moon's dock zone. The hull does not. Mining
            // stops short of it, so it needs the braking distance. A fight goes around.
            float dockLook = mineInRange ? DockStopDistance(speed, brake) : math.max(8f, speed * 1.2f);
            bool dockAhead = dockSoon ||
                             DockMoonOnLine(goalDir, math.min(dockLook, shotDist), solid: false, pos, mapW, mapH);

            // Pad overlap still pushes a ship that is only traveling. A lined-up shot
            // stays on its target until the hull is actually in the collider.
            // A mine rock already in range is the exception: leave the aim on it
            // so the guns fire through the rock in the way. Planets still slide.
            if (inside.Valid &&
                !(mineInRange && inside.Rock) &&
                (!holdingShot || wedged || brain.AsteroidPushThrough != 0))
            {
                // Wedged in a rock. Sliding out is the first try. After three seconds
                // with no speed, shoot that rock and thrust toward the goal. A planet
                // or moon is only slid out of — those bodies are not shot.
                NoteAsteroidIdle(ref brain, blocked: true, idle && !inOrbit, now);
                if (inside.Rock &&
                    brain.AsteroidPushThrough != 0 &&
                    TryLiveRockHealth(
                        em, inside.Entity, inside.Position, mapW, mapH, out _, out _))
                {
                    ForcePushThrough(
                        ref input, ref brain, AsRock(inside), inside.To, goalDir,
                        energy, shotCost, gunRange, pos, rotation, mapW, mapH,
                        ref titanGunAim, ref titanGunPoint);
                    return;
                }

                slidingIntoMoon = sliding;
                PushOutOfRock(
                    ref input, ref brain, inside.To, inside.Rock, goalDir, goalDist, look, relax, shipR,
                    pos, mapW, mapH, entries, titanGunAim);
                return;
            }

            // In range of the mine rock. Keep the aim on it and leave the shot
            // set, including when another asteroid sits on the lane. Skirting
            // here is what parked the hull: close enough to stop, not aimed
            // at the rock, so it neither moved nor fired.
            if (mineInRange)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                if (dockAhead)
                {
                    // Close enough to shoot. Stop here instead of landing on the moon.
                    input.Thrust = false;
                    input.Overdrive = false;
                    input.WantDepositGems = false;
                }

                if (inside.Valid && speed > AsteroidIdleSpeed)
                {
                    float2 nose = HullForward(rotation);
                    if (math.dot(math.normalizesafe(inside.To), nose) > 0.45f)
                    {
                        input.Thrust = false;
                        input.Overdrive = false;
                        input.WantDepositGems = false;
                    }
                }

                return;
            }

            // A rock beside the shot used to replace the aim with a skirt. Point-mode
            // guns fire at that aim point, so the burst went past the target. The
            // avoidance pad is wider than a bullet: while the shot still reaches the
            // target, keep the nose there. A rock actually on that line still skirts.
            if (holdingShot && !dockAhead && brain.AsteroidPushThrough == 0 &&
                ShotsClearAlong(
                    goalDir, ShotHorizon(input.AimDistance, shotDist),
                    pos, mapW, mapH, in brain, entries))
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                if (inside.Valid && speed > AsteroidIdleSpeed)
                {
                    float2 nose = HullForward(rotation);
                    if (math.dot(math.normalizesafe(inside.To), nose) > 0.45f)
                    {
                        input.Thrust = false;
                        input.Overdrive = false;
                        input.WantDepositGems = false;
                    }
                }

                return;
            }

            float bestScore = -4f;
            float2 bestDir = goalDir;
            sbyte bestSide = 0;
            float pathClear = 0f;
            for (int s = -AsteroidFanSteps; s <= AsteroidFanSteps; s++)
            {
                AcceptHeading(
                    Rotate(goalDir, s * AsteroidFanStep), 0.2f, goalDir, goalDist, look, relax,
                    shipR, pos, brain.AvoidSide, mapW, mapH, brain, entries,
                    ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (block0.Valid)
            {
                AddRockTangents(
                    block0.To, TangentRadius(block0), lead, goalDir, goalDist, look, relax, shipR, pos, brain.AvoidSide,
                    mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (block1.Valid)
            {
                AddRockTangents(
                    block1.To, TangentRadius(block1), lead, goalDir, goalDist, look, relax, shipR, pos, brain.AvoidSide,
                    mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (velBlock.Valid && !SameBlock(velBlock, block0) && !SameBlock(velBlock, block1))
            {
                AddRockTangents(
                    velBlock.To, TangentRadius(velBlock), lead, goalDir, goalDist, look, relax, shipR, pos, brain.AvoidSide,
                    mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref pathClear);
            }

            if (math.dot(bestDir, goalDir) > 0.985f)
                bestSide = 0;

            bool goalOpen = math.dot(bestDir, goalDir) > 0.985f &&
                            pathClear >= math.min(goalDist, look) - 1.25f;
            bool travelOpen = travelClear >= math.max(10f, speed * 0.55f);
            if (goalOpen && travelOpen && !dockSoon)
            {
                brain.AvoidSide = 0;
                ClearAsteroidPush(ref brain);
                return;
            }

            // Every sampled heading still meets a rock soon, and the goal is not
            // already in hand. Sitting there for three seconds starts a ram: shoot
            // the rock on the goal line and thrust through the hole.
            bool atGoal = goalDist <= math.max(brain.GoalRadius + 3.5f, 6f);
            bool noWayAround = !atGoal && pathClear < AsteroidNoPathDistance(goalDist, look);
            NoteAsteroidIdle(ref brain, noWayAround, idle && !inOrbit, now);
            if (brain.AsteroidPushThrough != 0)
            {
                if (TryPickPushRock(
                        goalDir, look, relax, shipR, pos, mapW, mapH, brain, entries, em,
                        out int pushIndex, out float2 pushTo) &&
                    pushIndex >= 0)
                {
                    ForcePushThrough(
                        ref input, ref brain, entries[pushIndex], pushTo, goalDir,
                        energy, shotCost, gunRange, pos, rotation, mapW, mapH,
                        ref titanGunAim, ref titanGunPoint);
                    return;
                }

                ClearAsteroidPush(ref brain);
            }

            // Worlds are skirted. Only a living asteroid on the goal line is shot.
            bool mayShoot = block0.Rock && !inOrbit && brain.GoalNetworkId == 0 &&
                            brain.Task != BotTaskKind.Attack &&
                            brain.Task != BotTaskKind.Defend &&
                            energy >= shotCost &&
                            rockDps >= 4f;
            if (mayShoot &&
                TryShootBlocker(
                    ref input, AsRock(block0), block0.To, goalDir, bestDir, goalDist, look, pathClear,
                    block0.Clearance, shipR, speed, brake, gunRange, rockDps, energy, shotCost, pos, rotation,
                    mapW, mapH, em))
            {
                brain.AvoidSide = bestSide;
                return;
            }

            brain.AvoidSide = bestSide;
            input.AimPlanarDir = bestDir;
            slidingIntoMoon = sliding;
            float face = math.dot(forward, bestDir);
            // Thrust is along the nose. A rock still in front of that nose means the
            // hull should brake and yaw onto the open heading before it adds speed.
            bool noseIntoRock = face < 0.9f && travelClear < math.max(8f, speed * 0.5f);
            bool closingFast = pathClear < math.max(6.5f, speed * 0.38f);
            if (mustSkirt && !inOrbit)
            {
                // The engines turn this slide faster than the brakes stop it.
                // HoldFlightLine waits for the nose before it lets this thrust through.
                input.Thrust = true;
                input.Overdrive = false;
                input.WantDepositGems = false;
            }
            else if (noseIntoRock || closingFast)
            {
                // Thrust is along the nose. Braking lets the hull yaw off the rock
                // before more speed is added into it.
                input.Thrust = false;
                input.Overdrive = false;
                input.WantDepositGems = false;
            }
            else if (!input.Thrust && imminent && face > 0.72f && !inOrbit && !coastStops)
            {
                input.Thrust = true;
                input.WantDepositGems = false;
            }

            // Point-mode guns fire at this aim point. A bent heading puts that
            // point beside the target, so the burst waits until the nose is back
            // on the shot. Shooting the rock itself already returned above.
            // A titan turret is not tied to the nose, so the dodge does not
            // cancel a shot that is already on an enemy. A Point-mode ship fight
            // puts the lead back on AimPlanarDir after this steer, so a bent
            // flight heading does not dump the burst.
            bool pointShipFight = TitanOrbitDebugFlags.RegularShipGunsPoint &&
                                  brain.GoalNetworkId != 0;
            if (!titanGunAim && !pointShipFight && math.dot(bestDir, goalDir) < AvoidFireDot)
                input.Fire = default;
        }

        /// <summary>
        /// Already overlapping a rock. Aim out of it and thrust. Map width and height
        /// come from <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        void PushOutOfRock(
            ref ShipInput input,
            ref BotShipBrain brain,
            float2 toRock,
            bool rock,
            float2 goalDir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            float mapW,
            float mapH,
            NativeList<BulletObstacleEntry> entries,
            bool titanGunAim)
        {
            float dist = math.length(toRock);
            float2 dir = dist > 0.05f ? toRock / dist : goalDir;
            float2 perp = new float2(-dir.y, dir.x);
            float2 left = math.normalizesafe(-dir + perp, perp);
            float2 right = math.normalizesafe(-dir - perp, -perp);
            float clearL = HeadingClear(
                left, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            float clearR = HeadingClear(
                right, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            sbyte sideL = (sbyte)(goalDir.x * left.y - goalDir.y * left.x >= 0f ? 1 : -1);
            sbyte sideR = (sbyte)(goalDir.x * right.y - goalDir.y * right.x >= 0f ? 1 : -1);
            bool even = math.abs(clearL - clearR) < 1.5f;
            bool keepLeft;
            if (even && brain.AvoidSide != 0 && (sideL == brain.AvoidSide || sideR == brain.AvoidSide))
                keepLeft = brain.AvoidSide == sideL;
            else if (even && !rock)
                // Both ways off a moon are as open. Leave on the side the goal is on.
                keepLeft = math.dot(left, goalDir) >= math.dot(right, goalDir);
            else
                keepLeft = clearL >= clearR;
            float2 steered = keepLeft ? left : right;
            brain.AvoidSide = keepLeft ? sideL : sideR;
            input.AimPlanarDir = steered;
            input.Thrust = true;
            input.Overdrive = false;
            input.WantDepositGems = false;
            // Leaving the rock, not the target. Same aim-point rule as a skirt.
            // A titan keeps shooting the enemy while the hull slides out.
            if (!titanGunAim && math.dot(steered, goalDir) < AvoidFireDot)
                input.Fire = default;
        }

        /// <summary>
        /// True while this hull is lining up a shot. A side rock must not steal the
        /// aim during that window. <paramref name="goalDist"/> is the toroidal distance
        /// to <see cref="BotShipBrain.Goal"/>. <paramref name="aimDistance"/> is
        /// <see cref="ShipInput.AimDistance"/> (the lead, when that is the shot).
        /// </summary>
        static bool HoldingTargetAim(
            in BotShipBrain brain,
            float goalDist,
            float gunRange,
            float aimDistance,
            bool firing)
        {
            if (firing)
                return true;

            // Secondary ship shots store the enemy on GoalNetworkId. The mine or
            // defend goal position is a different point, so the aim length is the
            // distance that matters.
            if (brain.GoalNetworkId != 0)
            {
                float shot = aimDistance > 0.5f ? aimDistance : goalDist;
                return shot <= gunRange + 6f;
            }

            if (brain.Task == BotTaskKind.Mine)
                return goalDist <= math.max(2f, brain.GoalRadius) + MineShotReach + 4f;

            return false;
        }

        /// <summary>
        /// Turns the path into a nose heading and a throttle that arrive. Thrust is only along
        /// the nose, so a hull that faces its goal and holds thrust orbits it, and two ships
        /// doing that to each other circle for good. <see cref="ShipSteeringLogic"/> leans the
        /// nose against that drift and lets go of thrust while the goal is inside the turning
        /// circle. <paramref name="openAim"/> and <paramref name="openThrust"/> are what the
        /// task asked for before obstacle avoidance. A detour keeps its own heading, unless
        /// <paramref name="slidingIntoMoon"/> says the hull's speed still ends on a moon. Map width
        /// and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static void HoldFlightLine(
            ref ShipInput input,
            ref BotShipBrain brain,
            in ShipMotorConfig motor,
            in ShipState ship,
            float brake,
            float2 openAim,
            bool openThrust,
            bool slidingIntoMoon,
            bool fighting,
            bool titanGunAim,
            bool isTitan,
            float hullReach,
            bool landed,
            bool docking,
            bool inOrbit,
            float3 pos,
            quaternion rotation,
            float3 velocity,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float gunRange,
            float siegeRange,
            double orbitElapsed,
            float now,
            float mapW,
            float mapH)
        {
            if (landed || docking ||
                brain.Task == BotTaskKind.None ||
                brain.AsteroidPushThrough != 0 ||
                motor.MaxSpeed <= 0.01f ||
                math.lengthsq(openAim) < 0.01f ||
                InDestinationDockZone(in brain, input.AimDistance, planets))
            {
                brain.Steering = default;
                return;
            }

            // Same live cargo tax the motor flies with. A full hold turns wider.
            ShipMobilityResolution.TaxedMotorStats live = ShipMobilityResolution.ResolveLiveMotorStats(
                motor.MaxSpeed, motor.EngineThrust, motor.RotationSpeed,
                ship.CurrentGems, ship.CurrentPeople,
                ShipMassLogic.ResolveHullMass(motor.HullMassReference, motor.Mass),
                motor.SkipMassTax != 0);
            var hull = new ShipSteeringHull
            {
                Nose = HullForward(rotation),
                Velocity = new float2(velocity.x, velocity.z),
                MaxSpeed = live.MaxSpeed,
                Acceleration = live.EngineThrust,
                TurnRate = math.radians(live.RotationSpeed),
                Brake = brake,
            };
            // Pointing past the moon is not enough while the hull still drifts at it.
            if (slidingIntoMoon)
            {
                input.AimPlanarDir = ShipSteeringLogic.LeanAgainstDrift(
                    in hull, math.normalizesafe(input.AimPlanarDir, hull.Nose));
                // Thrust while the nose is still on the moon only adds to the slide.
                if (math.dot(hull.Nose, input.AimPlanarDir) < 0.25f)
                {
                    input.Thrust = false;
                    input.Overdrive = false;
                }
            }

            bool detour = openThrust != input.Thrust ||
                          math.dot(math.normalizesafe(input.AimPlanarDir), math.normalizesafe(openAim)) < 0.985f;
            float2 toGoal = math.normalizesafe(openAim) * input.AimDistance;
            float arrive;
            float resume = CruiseResumeGap;
            switch (brain.Task)
            {
                case BotTaskKind.Deposit:
                case BotTaskKind.Upgrade:
                    arrive = 2f;
                    if (TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap moonPlanet))
                    {
                        float3 moonVel = PlanetOrbitMath.GetMoonOrbitalVelocity(
                            moonPlanet.Scale, moonPlanet.Level, moonPlanet.PlanetId, orbitElapsed);
                        hull.Velocity -= new float2(moonVel.x, moonVel.z);
                        arrive = 0.8f * PlanetGemMoonMath.GetMoonDockZoneRadiusWorld(
                            moonPlanet.Scale, moonPlanet.IsHome != 0, DockShipRadius, DockZoneMultiplier);
                    }
                    break;
                case BotTaskKind.FundTurret:
                    arrive = 1.2f;
                    resume = 0.5f;
                    break;
                case BotTaskKind.Collect:
                    arrive = CollectArrive;
                    resume = CollectResumeGap;
                    break;
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                    arrive = 2f;
                    break;
                case BotTaskKind.Mine:
                    arrive = math.max(2f, brain.GoalRadius);
                    break;
                case BotTaskKind.Follow:
                    arrive = FollowDistance;
                    if (TryShip(ships, brain.GoalNetworkId, out ShipSnap leader))
                        hull.Velocity -= new float2(leader.Velocity.x, leader.Velocity.z);
                    break;
                default:
                    arrive = HoldDistance;
                    break;
            }

            bool ringTask = brain.Task == BotTaskKind.LoadTroops || brain.Task == BotTaskKind.UnloadTroops;
            bool moonTask = brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade;
            float2 heading = input.AimPlanarDir;
            bool thrust;
            if (fighting && TryShip(ships, brain.GoalNetworkId, out ShipSnap enemy))
            {
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, enemy.Position, mapW, mapH);
                toGoal = new float2(off.x, off.z);
                float2 ownVelocity = hull.Velocity;
                hull.Velocity -= new float2(enemy.Velocity.x, enemy.Velocity.z);
                float dist = math.length(toGoal);
                float room = FightRoom(hullReach, isTitan, enemy);
                if (detour || inOrbit || dist < 0.05f)
                {
                    // Going around a rock is no reason to fly into a titan.
                    if (!inOrbit && dist >= 0.05f && ShipSteeringLogic.KeepClear(
                            in hull, toGoal / dist, dist, room,
                            ref brain.ApproachSide, ref input.AimPlanarDir, ref input.Thrust))
                        input.Overdrive &= input.Thrust;
                    brain.Steering.Thrusting = (byte)(input.Thrust ? 1 : 0);
                    return;
                }

                float maxLean = dist > gunRange || isTitan ? CombatFarLean : CombatNearLean;
                bool strafing = room > 0f && brain.Steering.Mode != ShipSteeringMode.BreakAway;
                if (!strafing)
                    heading = ShipSteeringLogic.FightLean(
                        in brain.Steering, in hull, ownVelocity, toGoal / dist, math.normalizesafe(heading), maxLean);
                thrust = input.Thrust && ShipSteeringLogic.FightThrust(
                    ref brain.Steering, in hull, toGoal / dist, dist,
                    CombatHoldDistance(AttackDetectRange(gunRange)),
                    heading, ownVelocity, now);
                if (strafing)
                    thrust = ShipSteeringLogic.Strafe(
                        ref brain.Steering, in hull, toGoal / dist, dist, room, math.length(ownVelocity),
                        dist > gunRange || isTitan ? CombatFarLean : TitanStrafeLean,
                        now, ref brain.ApproachSide, ref heading);
                if (ShipSteeringLogic.KeepClear(
                        in hull, toGoal / dist, dist, room, ref brain.ApproachSide, ref heading, ref thrust))
                    brain.Steering.Thrusting = (byte)(thrust ? 1 : 0);
            }
            else
            {
                float dist = math.length(toGoal);
                // A turret shot from inside the ring is a place to park, not a ring to leave.
                // Treated as one, thrust would come on before the nose points the right way.
                bool siegeInRing = false;
                if (inOrbit && brain.Task == BotTaskKind.UnloadTroops &&
                    brain.DropPhase == BotDropPhase.ClearingTurret &&
                    TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap siege))
                    SiegeStandRadius(in siege, siegeRange, out _, out siegeInRing);
                var leg = new ShipSteeringLeg
                {
                    ToGoal = toGoal,
                    Heading = math.normalizesafe(heading),
                    ArriveRadius = arrive,
                    WantThrust = input.Thrust,
                    Detour = detour,
                    InOrbitRing = inOrbit && !siegeInRing,
                    RingInTheWay = !ringTask && !moonTask && dist > arrive + resume,
                    NeverCoast = ringTask || brain.Task == BotTaskKind.Attack,
                };
                thrust = ShipSteeringLogic.Travel(ref brain.Steering, in hull, in leg, out heading);
            }

            input.Thrust = thrust;
            if (thrust)
                input.WantDepositGems = false;
            else
                input.Overdrive = false;

            // A mining burst is aimed with AimPlanarDir. Lean only the hull, so the guns stay
            // on the rock. Nose guns cannot be split from the hull, so they do not lean.
            if (input.Fire.IsSet && !titanGunAim && !fighting)
            {
                if (isTitan || TitanOrbitDebugFlags.RegularShipGunsPoint)
                    input.MovePlanarDir = heading;
                return;
            }

            input.AimPlanarDir = heading;
        }

        /// <summary>Distance the current aim point sits along <see cref="ShipInput.AimPlanarDir"/>.</summary>
        static float ShotHorizon(float aimDistance, float goalDist)
        {
            if (aimDistance > 0.5f)
                return aimDistance;
            return math.max(goalDist, 0.5f);
        }

        /// <summary>
        /// Planet body and gem moon for every world near <paramref name="pos"/>.
        /// The moon a deposit or upgrade is flying to is left out so the dock zone stays reachable.
        /// Hostile shields use the shell and neutral moons use the body. A friendly moon
        /// uses its dock zone: <see cref="ShipMoonDockSystem"/> lands any hull that enters it.
        /// Planet keep-out stays inside the orbit-ring inner edge.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        void FillNavBodies(
            NativeArray<PlanetSnap> planets,
            TeamId team,
            in BotShipBrain brain,
            float3 pos,
            float shipR,
            float hullReach,
            float relax,
            float look,
            double orbitElapsed,
            float mapW,
            float mapH)
        {
            _navBodies.Clear();
            bool dockingMoon = brain.GoalPlanetId != 0 &&
                               (brain.Task == BotTaskKind.Deposit || brain.Task == BotTaskKind.Upgrade);
            float pad = math.lerp(WorldAvoidTightPad, WorldAvoidWidePad, relax);
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                float scale = math.max(0.25f, planet.Scale);
                bool home = planet.IsHome != 0;
                float body = BodyCollisionMath.GetPlanetBodyRadiusWorld(scale);
                PlanetOrbitMath.GetRingRadiiWorld(scale, planet.Level, out float inner, out _, out _);
                // Same keep-out the hull collider uses, plus a small early turn that
                // still ends before the orbit ring so a capture can enter it.
                float keepOut = PlanetOrbitMath.GetPlanetCollisionKeepOut(shipR, body, scale);
                float room = math.max(0f, inner - keepOut - 0.2f);
                float keep = keepOut + math.min(pad, room);
                float reach = look + keep;
                float3 planetOff = ToroidalMapEcs.ShortestOffsetXZ(pos, planet.Position, mapW, mapH);
                if (math.lengthsq(new float2(planetOff.x, planetOff.z)) <= reach * reach)
                {
                    _navBodies.Add(new NavBody
                    {
                        Position = planet.Position,
                        KeepOut = keep,
                        Solid = body,
                        Grab = body + shipR,
                    });
                }

                if (dockingMoon && planet.PlanetId == brain.GoalPlanetId)
                    continue;

                float moonBody = PlanetGemMoonMath.GetMoonBodyRadiusWorld(scale, home);
                float shield = planet.CurrentShield > 0.001f
                    ? PlanetGemMoonMath.GetMoonShieldOuterRadiusWorld(scale, home)
                    : 0f;
                bool hostileShield = shield > moonBody &&
                                     planet.Ownership != TeamId.None &&
                                     planet.Ownership != team;
                float solid = hostileShield ? shield : moonBody;
                bool friendly = team != TeamId.None && planet.Ownership == team;
                float grab = friendly ? MoonDockReach(planet, hullReach) : solid + shipR;
                float moonKeep = grab + pad;
                float3 moon = ToroidalMapEcs.Wrap(
                    PlanetOrbitMath.GetMoonWorldPositionNear(
                        pos, planet.Position, scale, planet.Level, planet.PlanetId,
                        orbitElapsed, mapW, mapH),
                    mapW, mapH);
                float moonReach = look + moonKeep;
                float3 moonOff = ToroidalMapEcs.ShortestOffsetXZ(pos, moon, mapW, mapH);
                if (math.lengthsq(new float2(moonOff.x, moonOff.z)) > moonReach * moonReach)
                    continue;

                _navBodies.Add(new NavBody
                {
                    Position = moon,
                    KeepOut = moonKeep,
                    Solid = solid,
                    Grab = grab,
                    Docks = friendly,
                    Velocity = PlanetOrbitMath.GetMoonOrbitalVelocity(
                        scale, planet.Level, planet.PlanetId, orbitElapsed).xz,
                });
            }
        }

        /// <summary>
        /// Ship-center distance at which a friendly moon can start landing this hull. Same
        /// zones as <see cref="ShipPhysicsDriveLogic.IsHullInMoonDockZone"/>: the padded dock
        /// zone, or the drawn shell plus the hull box when that reaches farther.
        /// </summary>
        static float MoonDockReach(in PlanetSnap planet, float hullReach)
        {
            float scale = math.max(0.25f, planet.Scale);
            bool home = planet.IsHome != 0;
            return math.max(
                PlanetGemMoonMath.GetMoonVisualShellOuterRadiusWorld(scale, home) + hullReach,
                PlanetGemMoonMath.GetMoonDockZoneRadiusWorld(scale, home, DockShipRadius, DockZoneMultiplier));
        }

        /// <summary>
        /// Room this hull needs to stop short of a dock zone, with a little to spare. The moon
        /// can be coming the other way for as long as the brakes take.
        /// <paramref name="brake"/> is this ship's deceleration at its current mass.
        /// </summary>
        static float DockStopDistance(float speed, float brake)
        {
            return speed * speed / (2f * brake) + speed / brake * MoonDriftSpeed + 1.5f;
        }

        /// <summary>
        /// Friendly moon this hull lands on if nothing changes. Motion is measured against the
        /// moon, so a zero <paramref name="velocity"/> finds a moon coming at a parked hull.
        /// Looks <paramref name="reach"/> units along that motion, with <paramref name="extraGap"/>
        /// added around the zone.
        /// </summary>
        bool TryDockCourse(
            float3 pos, float2 velocity, float reach, float extraGap, float mapW, float mapH, out SteerBlock moon)
        {
            moon = default;
            for (int b = 0; b < _navBodies.Length; b++)
            {
                NavBody body = _navBodies[b];
                if (!body.Docks)
                    continue;
                float2 closing = velocity - body.Velocity;
                float closingSpeed = math.length(closing);
                if (closingSpeed < 0.3f)
                    continue;
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, body.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                float radius = body.Grab + MoonGrabGap + extraGap;
                if (!RayEnter(to, closing / closingSpeed, radius, reach, out float enter) ||
                    (moon.Valid && enter >= moon.Enter))
                    continue;
                moon = MakeBlock(
                    math.length(to), body.KeepOut, body.Solid, body.Grab, to, false, Entity.Null, body.Position, enter);
            }

            return moon.Valid;
        }

        /// <summary>
        /// True when the goal is inside a friendly moon's keep-out. <paramref name="rimDist"/>
        /// is how far this hull is from that edge, and negative inside it.
        /// </summary>
        bool GoalInDockZone(
            float3 pos, float2 goalDir, float goalDist, float mapW, float mapH, out float rimDist)
        {
            rimDist = 0f;
            for (int b = 0; b < _navBodies.Length; b++)
            {
                NavBody body = _navBodies[b];
                if (!body.Docks)
                    continue;
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, body.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                if (math.distance(to, goalDir * goalDist) >= body.KeepOut)
                    continue;
                rimDist = math.length(to) - body.KeepOut;
                return true;
            }

            return false;
        }

        /// <summary>
        /// True when <paramref name="dir"/> meets a friendly moon within <paramref name="reach"/>.
        /// <paramref name="solid"/> tests the body a bullet hits instead of the dock zone.
        /// </summary>
        bool DockMoonOnLine(float2 dir, float reach, bool solid, float3 pos, float mapW, float mapH)
        {
            for (int b = 0; b < _navBodies.Length; b++)
            {
                NavBody body = _navBodies[b];
                if (!body.Docks)
                    continue;
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, body.Position, mapW, mapH);
                if (RayEnter(new float2(off.x, off.z), dir, solid ? body.Solid : body.KeepOut, reach, out _))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Removes this unload's planet from the steer list once the pad being cleared
        /// is already inside gun range and the hull is as far out as its firing spot
        /// (<see cref="SiegeStandRadius"/>), which is outside the orbit ring for most ships.
        /// The shot has to point inward at that pad. <see cref="PlanTroopDrop"/> named
        /// the pad earlier this tick. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        void DropSiegePlanet(
            NativeArray<PlanetSnap> planets,
            ref BotShipBrain brain,
            float3 pos,
            bool inOrbit,
            TeamId team,
            float gunRange,
            float siegeRange,
            float mapW,
            float mapH,
            EntityManager em)
        {
            if (brain.Task != BotTaskKind.UnloadTroops || brain.GoalPlanetId == 0 ||
                brain.DropPhase != BotDropPhase.ClearingTurret || brain.DropPlanetId != brain.GoalPlanetId)
                return;
            if (!TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap planet) ||
                planet.Ownership == team ||
                !em.Exists(planet.Entity) ||
                !em.HasBuffer<PlanetaryDefenseSlotElement>(planet.Entity))
                return;

            float standRadius = SiegeStandRadius(in planet, siegeRange, out _, out bool closeIn);
            if ((inOrbit && !closeIn) ||
                ToroidalMapEcs.ToroidalDistance(pos, planet.Position, mapW, mapH) <=
                standRadius - SiegeInnerSlack - 0.5f)
                return;
            int slots = math.min(
                em.GetBuffer<PlanetaryDefenseSlotElement>(planet.Entity, true).Length,
                PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level));
            float3 turret = PadPosition(
                pos, in planet, PlanetaryDefenseMath.GetEvenRingSlotAngle(brain.TurretSlot, slots), mapW, mapH);
            if (ToroidalMapEcs.ToroidalDistance(pos, turret, mapW, mapH) > math.max(gunRange, siegeRange) + 1.5f)
                return;

            for (int b = _navBodies.Length - 1; b >= 0; b--)
            {
                float bodyToPlanet = ToroidalMapEcs.ToroidalDistance(
                    _navBodies[b].Position, planet.Position, mapW, mapH);
                if (bodyToPlanet < 0.75f)
                    _navBodies.RemoveAtSwapBack(b);
            }
        }

        /// <summary>
        /// Folds one circle into the overlap, the two nearest goal-line hits, and the
        /// nearest velocity-line hit. Rocks keep the nearer center when several overlap.
        /// A planet or moon replaces them when the hull is deeper inside that solid.
        /// </summary>
        static void NoteCircle(
            ref SteerBlock inside,
            ref SteerBlock first,
            ref SteerBlock second,
            ref SteerBlock velocity,
            float2 to,
            float clearance,
            float solid,
            float grab,
            bool rock,
            Entity entity,
            float3 position,
            float2 goalDir,
            float2 velDir,
            float goalDist,
            float look,
            float speed)
        {
            float dist = math.length(to);
            if (dist < clearance)
            {
                ConsiderInside(ref inside, dist, clearance, solid, grab, to, rock, entity, position);
            }

            if (RayEnter(to, goalDir, clearance, look, out float goalEnter) &&
                goalEnter <= goalDist + 0.8f)
            {
                ConsiderAhead(ref first, ref second, goalEnter, dist, clearance, solid, grab, to, rock, entity, position);
            }

            if (speed > 2f &&
                RayEnter(to, velDir, clearance, look, out float velEnter))
            {
                SteerBlock ignored = default;
                ConsiderAhead(ref velocity, ref ignored, velEnter, dist, clearance, solid, grab, to, rock, entity, position);
            }
        }

        static void ConsiderInside(
            ref SteerBlock inside,
            float dist,
            float clearance,
            float solid,
            float grab,
            float2 to,
            bool rock,
            Entity entity,
            float3 position)
        {
            if (!inside.Valid)
            {
                inside = MakeBlock(dist, clearance, solid, grab, to, rock, entity, position, 0f);
                return;
            }

            if (rock && inside.Rock)
            {
                if (dist < inside.Dist)
                    inside = MakeBlock(dist, clearance, solid, grab, to, rock, entity, position, 0f);
                return;
            }

            float pen = clearance - dist;
            float kept = inside.Clearance - inside.Dist;
            if (pen > kept)
                inside = MakeBlock(dist, clearance, solid, grab, to, rock, entity, position, 0f);
        }

        static void ConsiderAhead(
            ref SteerBlock first,
            ref SteerBlock second,
            float enter,
            float dist,
            float clearance,
            float solid,
            float grab,
            float2 to,
            bool rock,
            Entity entity,
            float3 position)
        {
            SteerBlock block = MakeBlock(dist, clearance, solid, grab, to, rock, entity, position, enter);
            if (!first.Valid || enter < first.Enter)
            {
                second = first;
                first = block;
                return;
            }

            if (!second.Valid || enter < second.Enter)
                second = block;
        }

        static SteerBlock MakeBlock(
            float dist,
            float clearance,
            float solid,
            float grab,
            float2 to,
            bool rock,
            Entity entity,
            float3 position,
            float enter)
        {
            return new SteerBlock
            {
                Valid = true,
                Rock = rock,
                Entity = entity,
                Position = position,
                Clearance = clearance,
                Solid = solid,
                Grab = grab,
                To = to,
                Dist = dist,
                Enter = enter,
            };
        }

        /// <summary>
        /// True when a deposit or upgrade aim point is already inside that moon's dock zone.
        /// </summary>
        static bool InDestinationDockZone(
            in BotShipBrain brain,
            float aimDistance,
            NativeArray<PlanetSnap> planets)
        {
            if (aimDistance <= 0.5f)
                return false;
            if (brain.Task != BotTaskKind.Deposit && brain.Task != BotTaskKind.Upgrade)
                return false;
            if (brain.GoalPlanetId == 0 ||
                !TryPlanet(planets, brain.GoalPlanetId, out PlanetSnap planet))
                return false;

            float dockRadius = PlanetGemMoonMath.GetMoonDockZoneRadiusWorld(
                planet.Scale, planet.IsHome != 0, DockShipRadius, DockZoneMultiplier);
            return aimDistance <= dockRadius;
        }

        static bool SameBlock(in SteerBlock a, in SteerBlock b)
        {
            if (!a.Valid || !b.Valid || a.Rock != b.Rock)
                return false;
            if (a.Rock && a.Entity != Entity.Null)
                return a.Entity == b.Entity;
            return math.distancesq(a.Position, b.Position) < 0.25f;
        }

        static BulletObstacleEntry AsRock(in SteerBlock block)
        {
            return new BulletObstacleEntry
            {
                Entity = block.Entity,
                Position = block.Position,
                Radius = block.Solid,
                Kind = BulletObstacleKind.Asteroid,
            };
        }

        /// <summary>
        /// True when a bullet along <paramref name="dir"/> reaches <paramref name="shotDist"/>
        /// without entering another asteroid, planet, or moon. The ship avoidance pad is wider
        /// than that sphere and is not used here. The mine target is not an obstacle.
        /// The moon this hull is docking on is absent from <see cref="_navBodies"/>.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        bool ShotsClearAlong(
            float2 dir,
            float shotDist,
            float3 pos,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries)
        {
            if (shotDist < 0.5f || math.lengthsq(dir) < 0.25f)
                return true;

            dir = math.normalizesafe(dir);
            if (entries.IsCreated)
            {
                for (int n = 0; n < _nearbyRocks.Length; n++)
                {
                    int index = _nearbyRocks[n];
                    BulletObstacleEntry rock = entries[index];
                    if (rock.Kind != BulletObstacleKind.Asteroid)
                        continue;
                    if (IsMineGoalRock(brain, rock.Position, mapW, mapH))
                        continue;

                    float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, rock.Position, mapW, mapH);
                    float2 to = new float2(off.x, off.z);
                    if (RayEnter(to, dir, math.max(0.2f, rock.Radius), shotDist, out _))
                        return false;
                }
            }

            for (int b = 0; b < _navBodies.Length; b++)
            {
                NavBody body = _navBodies[b];
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, body.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                if (RayEnter(to, dir, math.max(0.2f, body.Solid), shotDist, out _))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// True for the rock this mine task is flying to. Its center is
        /// <see cref="BotShipBrain.Goal"/>.
        /// </summary>
        static bool IsMineGoalRock(in BotShipBrain brain, float3 rockPos, float mapW, float mapH)
        {
            if (brain.Task != BotTaskKind.Mine)
                return false;
            return ToroidalMapEcs.ToroidalDistance(rockPos, brain.Goal, mapW, mapH) <= 1.25f;
        }

        /// <summary>
        /// World clearance around one hashed asteroid. <paramref name="sweepRadius"/> is
        /// the bullet sweep stored on the hash (near the physics sphere).
        /// <paramref name="relax"/> is 1 far from the goal and 0 beside it.
        /// </summary>
        static float AsteroidClearance(float sweepRadius, float shipRadius, float relax)
        {
            float wide = sweepRadius * 1.5f + shipRadius + AsteroidAvoidWidePad;
            float tight = sweepRadius + shipRadius + AsteroidAvoidTightPad;
            return math.lerp(tight, wide, relax);
        }

        /// <summary>
        /// Distance along <paramref name="dir"/> until the circle around
        /// <paramref name="toCenter"/> is entered. 0 when the origin is already inside.
        /// False when the circle misses the ray or sits entirely behind it.
        /// <paramref name="toCenter"/> is a toroidal shortest offset on XZ.
        /// </summary>
        static bool RayEnter(float2 toCenter, float2 dir, float radius, float horizon, out float enter)
        {
            enter = horizon;
            float along = math.dot(toCenter, dir);
            float lat2 = math.lengthsq(toCenter - dir * along);
            float r2 = radius * radius;
            if (lat2 >= r2)
                return false;
            float half = math.sqrt(math.max(0f, r2 - lat2));
            if (along + half < 0f)
                return false;
            float hit = along - half;
            if (hit > horizon)
                return false;
            enter = math.max(0f, hit);
            return true;
        }

        /// <summary>Yaw <paramref name="dir"/> by <paramref name="radians"/> on XZ.</summary>
        static float2 Rotate(float2 dir, float radians)
        {
            float s = math.sin(radians);
            float c = math.cos(radians);
            return new float2(dir.x * c - dir.y * s, dir.x * s + dir.y * c);
        }

        /// <summary>Planar nose (+Z). Falls back to +Z when the hull is pitched straight up.</summary>
        static float2 HullForward(quaternion rotation)
        {
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.normalizesafe(new float2(forward.x, forward.z), new float2(0f, 1f));
        }

        /// <summary>Unit tangents of a circle. <paramref name="sinA"/> is radius / distance, clamped.</summary>
        static void TangentPair(float2 dir, float sinA, out float2 left, out float2 right)
        {
            sinA = math.saturate(sinA);
            float cosA = math.sqrt(math.max(0f, 1f - sinA * sinA));
            left = new float2(dir.x * cosA - dir.y * sinA, dir.x * sinA + dir.y * cosA);
            right = new float2(dir.x * cosA + dir.y * sinA, -dir.x * sinA + dir.y * cosA);
        }

        /// <summary>
        /// How far <paramref name="dir"/> stays clear of hashed asteroids and the
        /// planet and moon circles in <see cref="_navBodies"/>, capped at <paramref name="look"/>.
        /// Bodies past the goal are ignored. The mine target is not an obstacle.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        float HeadingClear(
            float2 dir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries)
        {
            float clear = look;
            if (entries.IsCreated)
            {
                for (int n = 0; n < _nearbyRocks.Length; n++)
                {
                    int index = _nearbyRocks[n];
                    BulletObstacleEntry rock = entries[index];
                    if (rock.Kind != BulletObstacleKind.Asteroid)
                        continue;
                    if (IsMineGoalRock(brain, rock.Position, mapW, mapH))
                        continue;

                    float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, rock.Position, mapW, mapH);
                    float2 to = new float2(off.x, off.z);
                    float clearance = AsteroidClearance(rock.Radius, shipR, relax);
                    if (!RayEnter(to, dir, clearance, look, out float enter))
                        continue;
                    if (enter > goalDist + 0.8f)
                        continue;
                    clear = math.min(clear, enter);
                }
            }

            for (int b = 0; b < _navBodies.Length; b++)
            {
                NavBody body = _navBodies[b];
                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, body.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                if (!RayEnter(to, dir, body.KeepOut, look, out float bodyEnter))
                    continue;
                if (bodyEnter > goalDist + 0.8f)
                    continue;
                clear = math.min(clear, bodyEnter);
            }

            return clear;
        }

        /// <summary>
        /// Keeps <paramref name="dir"/> when it points enough toward the goal and
        /// stays clear longer than the heading already chosen. A matching
        /// <paramref name="stickySide"/> gets a small bonus so the nose does not
        /// flip across a rock.
        /// </summary>
        void AcceptHeading(
            float2 dir,
            float minAlign,
            float2 goalDir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            sbyte stickySide,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries,
            ref float bestScore,
            ref float2 bestDir,
            ref sbyte bestSide,
            ref float bestClear)
        {
            dir = math.normalizesafe(dir);
            if (math.lengthsq(dir) < 0.25f)
                return;
            float align = math.dot(dir, goalDir);
            if (align < minAlign)
                return;

            float clear = HeadingClear(
                dir, goalDist, look, relax, shipR, pos, mapW, mapH, brain, entries);
            float need = math.max(4f, math.min(goalDist, look));
            float score = align * 0.55f + math.saturate(clear / need) * 1.45f;
            sbyte side = (sbyte)(goalDir.x * dir.y - goalDir.y * dir.x >= 0f ? 1 : -1);
            if (stickySide != 0 && side == stickySide)
                score += 0.1f;
            if (score <= bestScore)
                return;

            bestScore = score;
            bestDir = dir;
            bestSide = side;
            bestClear = clear;
        }

        /// <summary>
        /// Radius to graze. A planet or moon is a hair wider than its keep-out, so rounding
        /// cannot call its own tangent blocked.
        /// </summary>
        static float TangentRadius(in SteerBlock block) =>
            block.Rock ? block.Clearance : block.Clearance + 0.02f;

        /// <summary>
        /// Left and right grazes of one rock, widened by <paramref name="lead"/> while
        /// the hull is still far so the turn starts early.
        /// </summary>
        void AddRockTangents(
            float2 to,
            float clearance,
            float lead,
            float2 goalDir,
            float goalDist,
            float look,
            float relax,
            float shipR,
            float3 pos,
            sbyte stickySide,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries,
            ref float bestScore,
            ref float2 bestDir,
            ref sbyte bestSide,
            ref float bestClear)
        {
            float dist = math.length(to);
            float2 left;
            float2 right;
            if (dist <= clearance || dist < 0.05f)
            {
                float2 dir = dist > 0.05f ? to / dist : goalDir;
                float2 perp = new float2(-dir.y, dir.x);
                left = math.normalizesafe(-dir + perp, perp);
                right = math.normalizesafe(-dir - perp, -perp);
            }
            else
            {
                float steerR = clearance + lead;
                float useR = math.max(clearance, math.min(steerR, dist * 0.92f));
                TangentPair(to / dist, useR / dist, out left, out right);
            }

            AcceptHeading(
                left, -0.05f, goalDir, goalDist, look, relax, shipR, pos, stickySide,
                mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref bestClear);
            AcceptHeading(
                right, -0.05f, goalDir, goalDist, look, relax, shipR, pos, stickySide,
                mapW, mapH, brain, entries, ref bestScore, ref bestDir, ref bestSide, ref bestClear);
        }

        /// <summary>
        /// Clear distance that still counts as a way around. Shorter than this on the
        /// best heading means the field is blocked. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static float AsteroidNoPathDistance(float goalDist, float look)
        {
            return math.max(8f, math.min(14f, math.min(goalDist, look) * 0.4f));
        }

        /// <summary>Drops the idle clock and the push-through latch.</summary>
        static void ClearAsteroidPush(ref BotShipBrain brain)
        {
            brain.AsteroidIdleSince = 0f;
            brain.AsteroidPushThrough = 0;
        }

        /// <summary>
        /// Starts <see cref="BotShipBrain.AsteroidIdleSince"/> while <paramref name="blocked"/>
        /// and <paramref name="idle"/> stay true. After <see cref="AsteroidPushIdleSeconds"/>
        /// sets <see cref="BotShipBrain.AsteroidPushThrough"/>. A moving hull or an open
        /// heading clears the clock. A push already latched stays latched until
        /// <paramref name="blocked"/> goes false, so gaining speed does not abort the ram.
        /// </summary>
        static void NoteAsteroidIdle(ref BotShipBrain brain, bool blocked, bool idle, float now)
        {
            if (!blocked)
            {
                ClearAsteroidPush(ref brain);
                return;
            }

            if (brain.AsteroidPushThrough != 0)
                return;

            if (!idle)
            {
                brain.AsteroidIdleSince = 0f;
                return;
            }

            if (brain.AsteroidIdleSince <= 0f)
                brain.AsteroidIdleSince = math.max(now, 0.001f);
            else if (now - brain.AsteroidIdleSince >= AsteroidPushIdleSeconds)
                brain.AsteroidPushThrough = 1;
        }

        /// <summary>
        /// Nearest living asteroid the goal ray enters inside <paramref name="look"/>.
        /// The mine target is not a ram candidate. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        bool TryPickPushRock(
            float2 goalDir,
            float look,
            float relax,
            float shipR,
            float3 pos,
            float mapW,
            float mapH,
            in BotShipBrain brain,
            NativeList<BulletObstacleEntry> entries,
            EntityManager em,
            out int index,
            out float2 toRock)
        {
            index = -1;
            toRock = default;
            if (!entries.IsCreated)
                return false;
            float bestEnter = float.MaxValue;
            for (int n = 0; n < _nearbyRocks.Length; n++)
            {
                int candidate = _nearbyRocks[n];
                BulletObstacleEntry rock = entries[candidate];
                if (rock.Kind != BulletObstacleKind.Asteroid)
                    continue;
                if (IsMineGoalRock(brain, rock.Position, mapW, mapH))
                    continue;
                if (!TryLiveRockHealth(em, rock.Entity, rock.Position, mapW, mapH, out _, out _))
                    continue;

                float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, rock.Position, mapW, mapH);
                float2 to = new float2(off.x, off.z);
                float clearance = AsteroidClearance(rock.Radius, shipR, relax);
                if (!RayEnter(to, goalDir, clearance, look, out float enter))
                    continue;
                if (enter >= bestEnter)
                    continue;

                bestEnter = enter;
                index = candidate;
                toRock = to;
            }

            return index >= 0;
        }

        /// <summary>
        /// Aim at <paramref name="rock"/>, fire once the nose is on it, and thrust.
        /// Thrust stays on while the nose is still coming around, so the hull moves
        /// forward instead of sitting out the turn. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static void ForcePushThrough(
            ref ShipInput input,
            ref BotShipBrain brain,
            in BulletObstacleEntry rock,
            float2 toRock,
            float2 goalDir,
            float energy,
            float shotCost,
            float gunRange,
            float3 pos,
            quaternion rotation,
            float mapW,
            float mapH,
            ref bool titanGunAim,
            ref float3 titanGunPoint)
        {
            float center = math.length(toRock);
            float2 aim = math.normalizesafe(toRock, goalDir);
            input.AimPlanarDir = aim;
            input.AimDistance = math.max(center, 0.5f);
            input.Thrust = true;
            input.Overdrive = false;
            input.WantDepositGems = false;
            brain.ThrustHeld = 1;
            brain.AvoidSide = 1;

            bool inRange = center <= gunRange + math.max(0f, rock.Radius);
            // A titan turret can hit this rock without waiting for the nose.
            // The overlay after steering aims the guns here instead of the enemy.
            if (titanGunAim)
            {
                titanGunPoint = rock.Position;
                if (inRange && energy >= shotCost)
                {
                    var fireEvent = new InputEvent();
                    fireEvent.Set();
                    input.Fire = fireEvent;
                }
                else
                    input.Fire = default;
                return;
            }

            bool facing = HullFaces(rotation, pos, rock.Position, mapW, mapH, 0.86f);
            if (inRange && facing && energy >= shotCost)
            {
                var fireEvent = new InputEvent();
                fireEvent.Set();
                input.Fire = fireEvent;
            }
            else
                input.Fire = default;
        }

        /// <summary>
        /// Aim at <paramref name="rock"/> and fire when that kill is quicker than the
        /// detour already scored into <paramref name="pathClear"/>. Brakes when the
        /// hull would arrive before the rock breaks. Returns false when the rock
        /// should be steered around instead. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// <paramref name="brake"/> is this ship's deceleration at its current mass.
        /// </summary>
        static bool TryShootBlocker(
            ref ShipInput input,
            in BulletObstacleEntry rock,
            float2 toRock,
            float2 goalDir,
            float2 steerDir,
            float goalDist,
            float look,
            float pathClear,
            float clearance,
            float shipR,
            float speed,
            float brake,
            float gunRange,
            float rockDps,
            float energy,
            float shotCost,
            float3 pos,
            quaternion rotation,
            float mapW,
            float mapH,
            EntityManager em)
        {
            float center = math.length(toRock);
            float surface = center - rock.Radius - shipR;
            if (surface < 0.8f || surface > gunRange)
                return false;
            if (energy < shotCost)
                return false;
            if (!TryLiveRockHealth(em, rock.Entity, rock.Position, mapW, mapH, out float health, out bool inProgress))
                return false;
            // A fresh rock needs a few shots in the bank. One already being broken
            // is finished on whatever energy is left, so the hull does not abort
            // into the rock it just opened.
            if (!inProgress && energy < shotCost * 3f)
                return false;

            bool corridorBlocked = pathClear < math.min(math.max(8f, goalDist * 0.55f), 16f);
            // How far the open heading leaves the goal line. A gentle weave stays
            // under the floor below and is flown, not shot.
            float bend = 1f - math.saturate(math.dot(steerDir, goalDir));
            float detourSeconds = (bend * math.max(clearance, 4f) * 3.2f) / math.max(7f, speed);
            if (corridorBlocked)
                detourSeconds += (math.min(goalDist, look) - pathClear) / math.max(7f, speed);

            float kill = health / math.max(4f, rockDps);
            float maxKill = corridorBlocked ? AsteroidShootBlockedSeconds : AsteroidShootMaxSeconds;
            if (kill > maxKill || kill + 0.35f >= detourSeconds || detourSeconds <= 0.55f)
                return false;

            // Same stop strength the motor uses for this ship.
            float brakeDist = (speed * speed) / (2f * brake);
            bool killInTime = kill * math.max(speed, 4f) < surface * 0.8f;
            bool canStop = surface > brakeDist * 0.8f;
            bool facing = HullFaces(rotation, pos, rock.Position, mapW, mapH, 0.86f);
            if ((!killInTime && !canStop) || (!facing && !canStop))
                return false;

            input.AimPlanarDir = math.normalizesafe(toRock, goalDir);
            input.AimDistance = center;
            input.Overdrive = false;
            if (facing && killInTime)
                input.Thrust = true;
            else
            {
                input.Thrust = false;
                input.WantDepositGems = false;
            }

            if (facing)
            {
                var fireEvent = new InputEvent();
                fireEvent.Set();
                input.Fire = fireEvent;
            }
            else
                input.Fire = default;

            return true;
        }

        /// <summary>
        /// Live health of one hashed asteroid. A recycled entity or a rock that
        /// moved off the stored pose is treated as gone. One lookup — the hash
        /// itself is rebuilt on the decision scan, not every tick.
        /// </summary>
        static bool TryLiveRockHealth(
            EntityManager em,
            Entity rock,
            float3 hashPos,
            float mapW,
            float mapH,
            out float health,
            out bool inProgress)
        {
            health = 0f;
            inProgress = false;
            if (rock == Entity.Null || !em.Exists(rock))
                return false;
            if (!em.HasComponent<AsteroidState>(rock) || !em.HasComponent<LocalTransform>(rock))
                return false;

            AsteroidState state = em.GetComponentData<AsteroidState>(rock);
            if (!state.IsAliveForCombat)
                return false;
            float3 live = em.GetComponentData<LocalTransform>(rock).Position;
            if (ToroidalMapEcs.ToroidalDistance(live, hashPos, mapW, mapH) > 4f)
                return false;

            health = state.Health;
            float maxHealth = math.max(health, state.MaxHealth);
            inProgress = maxHealth > 1f && health < maxHealth * 0.9f;
            return health > 0.5f;
        }

        /// <summary>
        /// Player-style arrive: thrust stays on until space-brakes can finish the stop,
        /// then stays off until the hull is <see cref="CruiseResumeGap"/> past the hold.
        /// A raw <c>dist &gt; hold</c> test flips every tick as the hull crosses the line.
        /// It also stays off until the brakes have bled enough speed to stop well short of
        /// the hold. With a small gap or weak brakes, the resume line sits inside the
        /// braking distance, and thrust would switch back on one tick after it let go.
        /// <paramref name="brake"/> is this ship's deceleration at its current mass.
        /// </summary>
        static bool CruiseToward(
            float dist, float hold, float speed, float brake, ref byte held, float resumeGap = CruiseResumeGap)
        {
            bool thrusting = held != 0;
            // The 36 cap was set for full-strength brakes. A heavy ship needs more room from the
            // same speed, so its cap grows by as much as its brakes shrink.
            float brakeCap = 36f * math.max(1f, ShipMassLogic.ResolveBrakeDeceleration() / brake);
            float brakeDist = math.min(brakeCap, (speed * speed) / (2f * brake));
            if (thrusting)
            {
                if (dist <= hold + brakeDist)
                    thrusting = false;
            }
            else if (dist > hold + math.max(resumeGap, brakeDist * CruiseResumeBrakes))
                thrusting = true;

            held = (byte)(thrusting ? 1 : 0);
            return thrusting;
        }

        /// <summary>
        /// Enemy hull to shoot while a rock or gem stays the goal. Keeps the current
        /// ship through <see cref="CombatStickSeconds"/>, and until they leave
        /// <see cref="SecondaryShotRange"/> plus a small pad. After the stick, a new
        /// hull must be <see cref="CombatSwitchMargin"/> closer. Clears
        /// <see cref="BotShipBrain.GoalNetworkId"/> when nobody is close.
        /// </summary>
        static bool TrySecondaryShip(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float mapW,
            float mapH,
            float now,
            out ShipSnap best)
        {
            const float stickPad = 4f;
            float stickRange = SecondaryShotRange + stickPad;
            if (brain.GoalNetworkId != 0 &&
                TryShip(ships, brain.GoalNetworkId, out ShipSnap current) &&
                current.Dead == 0 &&
                current.Landed == 0 &&
                current.Team != TeamId.None &&
                current.Team != team &&
                !TeamTruces.AtPeaceOnServer(current.Team, team) &&
                EnemyDistance(from, current, mapW, mapH) <= stickRange)
            {
                best = current;
                bool locked = now < brain.CombatStickUntil;
                if (!locked &&
                    TryNearestEnemy(ships, from, team, selfId, SecondaryShotRange, mapW, mapH, out ShipSnap nearer) &&
                    nearer.NetworkId != current.NetworkId)
                {
                    float currentDist = EnemyDistance(from, current, mapW, mapH);
                    float nearerDist = EnemyDistance(from, nearer, mapW, mapH);
                    if (nearerDist + CombatSwitchMargin < currentDist)
                        best = nearer;
                }

                if (best.NetworkId != brain.GoalNetworkId)
                    brain.CombatStickUntil = now + CombatStickSeconds;
                brain.GoalNetworkId = best.NetworkId;
                return true;
            }

            if (!TryNearestEnemy(ships, from, team, selfId, SecondaryShotRange, mapW, mapH, out best))
            {
                brain.GoalNetworkId = 0;
                return false;
            }

            if (best.NetworkId != brain.GoalNetworkId)
                brain.CombatStickUntil = now + CombatStickSeconds;
            brain.GoalNetworkId = best.NetworkId;
            return true;
        }

        /// <summary>
        /// True when hull forward (+Z) is within <paramref name="minDot"/> of <paramref name="target"/>.
        /// The default 0.8 is about 37 degrees. Ship shots pass <see cref="ShotFacingDot"/>.
        /// </summary>
        static bool HullFaces(
            quaternion rotation, float3 from, float3 target, float mapW, float mapH, float minDot = 0.8f)
        {
            float3 toTarget = ToroidalMapEcs.ShortestOffsetXZ(from, target, mapW, mapH);
            toTarget.y = 0f;
            float targetLen = math.length(toTarget);
            if (targetLen < 0.05f)
                return true;

            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            forward.y = 0f;
            float forwardLen = math.length(forward);
            if (forwardLen < 0.01f)
                return false;

            return math.dot(forward / forwardLen, toTarget / targetLen) > minDot;
        }

        /// <summary>
        /// World point a shot should fly toward. Bullets spawn as aim × muzzle speed
        /// plus the shooter's velocity, so the intercept is solved in that relative frame.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>. A coincident target stays where it is.
        /// </summary>
        static float3 LeadAim(
            float3 from,
            float3 shooterVel,
            float3 targetPos,
            float3 targetVel,
            float bulletSpeed,
            float gunRange,
            float mapW,
            float mapH)
        {
            shooterVel.y = 0f;
            targetVel.y = 0f;
            if (MegaShipLeadAim.TryComputeFireSolution(
                    from,
                    shooterVel,
                    targetPos,
                    targetVel,
                    math.max(bulletSpeed, PlanetaryDefenseAimMath.MinBulletSpeed),
                    mapW,
                    mapH,
                    math.max(0.5f, gunRange),
                    out _,
                    out _,
                    out _,
                    out float3 aim))
                return aim;

            return targetPos;
        }

        /// <summary>
        /// Keeps the enemy this hull is already facing while they stay in range.
        /// Nearest-enemy every tick swaps the heading when two ships cross.
        /// </summary>
        static bool TryStickyEnemy(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float mapW,
            float mapH,
            float now,
            out ShipSnap best)
        {
            float stickRange = EngageRange * 1.35f;
            if (brain.GoalNetworkId != 0 &&
                TryShip(ships, brain.GoalNetworkId, out ShipSnap current) &&
                current.Dead == 0 &&
                current.Landed == 0 &&
                current.Team != TeamId.None &&
                current.Team != team &&
                !TeamTruces.AtPeaceOnServer(current.Team, team) &&
                EnemyDistance(from, current, mapW, mapH) <= stickRange)
            {
                best = current;
                bool locked = now < brain.CombatStickUntil;
                if (!locked &&
                    TryNearestEnemy(ships, from, team, selfId, EngageRange, mapW, mapH, out ShipSnap nearer) &&
                    nearer.NetworkId != current.NetworkId)
                {
                    float currentDist = EnemyDistance(from, current, mapW, mapH);
                    float nearerDist = EnemyDistance(from, nearer, mapW, mapH);
                    if (nearerDist + CombatSwitchMargin < currentDist)
                        best = nearer;
                }

                if (best.NetworkId != brain.GoalNetworkId)
                    brain.CombatStickUntil = now + CombatStickSeconds;
                brain.GoalNetworkId = best.NetworkId;
                return true;
            }

            if (!TryNearestEnemy(ships, from, team, selfId, EngageRange, mapW, mapH, out best))
                return false;

            if (best.NetworkId != brain.GoalNetworkId)
                brain.CombatStickUntil = now + CombatStickSeconds;
            brain.GoalNetworkId = best.NetworkId;
            return true;
        }

        static bool IsGoalPlanet(in BotShipBrain brain, in PlanetSnap planet) =>
            brain.GoalPlanetId == planet.PlanetId;

        static float3 MoonPosition(float3 near, in PlanetSnap planet, double elapsed, float mapW, float mapH) =>
            PlanetOrbitMath.GetMoonWorldPositionNear(
                near, planet.Position, math.max(0.25f, planet.Scale), planet.Level, planet.PlanetId,
                elapsed, mapW, mapH);

        /// <summary>
        /// Nearest point of the orbit ring that the gem moon is not covering. The moon rides
        /// this same ring, so the nearest point alone can be inside its dock zone.
        /// </summary>
        static float3 RingPoint(
            float3 shipPos, in PlanetSnap planet, float hullReach, double orbitElapsed, float mapW, float mapH)
        {
            PlanetOrbitMath.GetRingRadiiWorld(math.max(0.25f, planet.Scale), planet.Level, out _, out _, out float center);
            float3 planetNear = shipPos + ToroidalMapEcs.ShortestOffsetXZ(shipPos, planet.Position, mapW, mapH);
            float3 fromPlanet = shipPos - planetNear;
            fromPlanet.y = 0f;
            float radial = math.length(fromPlanet);
            float3 radialDir = radial > 0.05f ? fromPlanet / radial : new float3(1f, 0f, 0f);
            return StepOffMoon(
                shipPos, planetNear, radialDir * center, planet, hullReach, orbitElapsed, mapW, mapH);
        }

        /// <summary>The orbit ring at one angle around the planet, slid clear of the gem moon.</summary>
        static float3 DropRingPoint(
            float3 shipPos, in PlanetSnap planet, float angle, float hullReach, double orbitElapsed,
            float mapW, float mapH)
        {
            PlanetOrbitMath.GetRingRadiiWorld(math.max(0.25f, planet.Scale), planet.Level, out _, out _, out float center);
            float3 planetNear = shipPos + ToroidalMapEcs.ShortestOffsetXZ(shipPos, planet.Position, mapW, mapH);
            return StepOffMoon(
                shipPos, planetNear, new float3(math.cos(angle), 0f, math.sin(angle)) * center,
                planet, hullReach, orbitElapsed, mapW, mapH);
        }

        static float3 HoldOutsideRing(
            float3 shipPos, in PlanetSnap planet, float hullReach, double orbitElapsed, float mapW, float mapH)
        {
            PlanetOrbitMath.GetRingRadiiWorld(
                math.max(0.25f, planet.Scale), planet.Level, out _, out float outer, out _);
            float3 planetNear = shipPos + ToroidalMapEcs.ShortestOffsetXZ(shipPos, planet.Position, mapW, mapH);
            float3 fromPlanet = shipPos - planetNear;
            fromPlanet.y = 0f;
            float radial = math.length(fromPlanet);
            float3 radialDir = radial > 0.05f ? fromPlanet / radial : new float3(1f, 0f, 0f);
            return StepOffMoon(
                shipPos, planetNear, radialDir * (outer + 4f), planet, hullReach, orbitElapsed, mapW, mapH);
        }

        /// <summary>
        /// Slides a point around the planet until it is clear of the moon's dock zone. The
        /// distance from the planet does not change. An enemy or neutral moon uses the same
        /// gap, because a capture can turn it friendly while the ship is still unloading.
        /// <paramref name="fromPlanet"/> is the point's offset from <paramref name="planetNear"/>.
        /// </summary>
        static float3 StepOffMoon(
            float3 shipPos,
            float3 planetNear,
            float3 fromPlanet,
            in PlanetSnap planet,
            float hullReach,
            double orbitElapsed,
            float mapW,
            float mapH)
        {
            float3 moonOff = MoonPosition(shipPos, planet, orbitElapsed, mapW, mapH) - planetNear;
            float2 toPoint = fromPlanet.xz;
            float2 toMoon = moonOff.xz;
            float pointR = math.length(toPoint);
            float moonR = math.length(toMoon);
            if (pointR > 0.05f && moonR > 0.05f)
            {
                float clear = MoonDockReach(planet, hullReach) + MoonGoalGap;
                float cosGap = (pointR * pointR + moonR * moonR - clear * clear) / (2f * pointR * moonR);
                float gap = math.acos(math.clamp(cosGap, -1f, 1f));
                // Positive is behind the moon, which orbits clockwise.
                float ahead = math.atan2(
                    toMoon.x * toPoint.y - toMoon.y * toPoint.x, math.dot(toMoon, toPoint));
                if (math.abs(ahead) < gap)
                {
                    float2 dir = Rotate(toMoon / moonR, ahead >= -MoonTrailBias ? gap : -gap);
                    fromPlanet = new float3(dir.x, 0f, dir.y) * pointR;
                }
            }

            float3 point = planetNear + fromPlanet;
            point.y = 0f;
            return point;
        }

        static bool TurretSlotAlive(in PlanetaryDefenseSlotElement slot) =>
            slot.TurretLevel > 0 && slot.Health > 0.01f;

        /// <summary>
        /// Every living turret on an enemy world, with the range it really fires at: the
        /// planet's own turret recipe plus its bullet bank, the same lookup
        /// <see cref="PlanetaryDefenseCombatSystem"/> uses. Empty for an unowned world,
        /// whose turrets do not shoot.
        /// </summary>
        static void GatherDropPads(
            EntityManager em, in PlanetSnap planet, out FixedList128Bytes<TroopDropPad> pads)
        {
            pads = default;
            if (planet.Ownership == TeamId.None ||
                !em.Exists(planet.Entity) ||
                !em.HasBuffer<PlanetaryDefenseSlotElement>(planet.Entity))
                return;

            DynamicBuffer<PlanetaryDefenseSlotElement> buffer =
                em.GetBuffer<PlanetaryDefenseSlotElement>(planet.Entity, true);
            int count = math.min(
                buffer.Length, PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(planet.Level));
            PlanetaryDefenseConfig config = null;
            int bank = 0;
            for (int i = 0; i < count && pads.Length < pads.Capacity; i++)
            {
                PlanetaryDefenseSlotElement slot = buffer[i];
                if (!TurretSlotAlive(slot))
                    continue;
                if (config == null)
                {
                    PlanetState state = em.GetComponentData<PlanetState>(planet.Entity);
                    PlanetShipFamilyConfig families = PlanetShipFamilyConfig.LoadDefault();
                    config = PlanetaryDefenseConfig.ResolveForFamily(families, state.ShipFamilyConfigIndex);
                    bank = config.ResolveBulletBankIndex(
                        PlanetaryDefenseConfig.ResolveFamilyDefinition(families, state.ShipFamilyConfigIndex),
                        state.BulletBankIndex);
                }

                pads.Add(new TroopDropPad
                {
                    Angle = PlanetaryDefenseMath.GetEvenRingSlotAngle(i, count),
                    Reach = config.GetCombatLevelStats(slot.TurretLevel, bank).engageRange,
                    Health01 = math.saturate(slot.Health / math.max(1f, slot.MaxHealth)),
                    Slot = i,
                });
            }
        }

        /// <summary>
        /// Picks where on the ring this hull unloads, and which turret has to die first.
        /// The spot is fixed on the planet, not on the ship. Flying round to shoot one
        /// turret therefore does not bring the next one into play, which is what used to
        /// walk a hull around the whole planet. Sets <see cref="BotShipBrain.DropPhase"/>:
        /// clearing <paramref name="turretPos"/>, dropping right here, or neither while it
        /// flies to an open spot. <paramref name="guarded"/> is false with no living turret.
        /// Map width and height come from <see cref="MapStateSingleton"/> via
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static void PlanTroopDrop(
            EntityManager em,
            ref BotShipBrain brain,
            in ShipState ship,
            in PlanetSnap planet,
            float3 pos,
            bool inGoalRing,
            float hullReach,
            double orbitElapsed,
            float now,
            float mapW,
            float mapH,
            out bool guarded,
            out float3 turretPos)
        {
            turretPos = default;
            bool planned = brain.DropPlanetId == planet.PlanetId;
            bool dropping = planned && brain.DropPhase == BotDropPhase.Dropping;
            brain.DropPhase = BotDropPhase.None;

            GatherDropPads(em, in planet, out FixedList128Bytes<TroopDropPad> pads);
            guarded = pads.Length > 0;
            if (!guarded)
            {
                brain.DropPlanetId = 0;
                return;
            }

            // Big transports leave more slowly (2 × ship level troops a second), so a heavy load is
            // under fire for longer. The ring carries the hull round the planet meanwhile.
            int chunk = PeopleTransportMath.GetTransferChunk(ship.ShipLevel, planet.Level);
            int launches = math.max(1, PeopleTransportMath.GetEscortSlotCount(ship.CurrentPeople, chunk));
            float lastLaunch = PeopleTransportConstants.OrbitDwellBeforeTransferSeconds +
                               (launches - 1) * PeopleTransportMath.GetUnloadIntervalSeconds(
                                   (ship.CurrentPeople + launches - 1) / launches, ship.ShipLevel);

            float3 fromPlanet = ToroidalMapEcs.ShortestOffsetXZ(planet.Position, pos, mapW, mapH);
            float shipAngle = math.atan2(fromPlanet.z, fromPlanet.x);

            // Already in the ring with a gap overhead. Drop here instead of flying on.
            if (inGoalRing)
            {
                float limit = dropping ? DropHoldCover : DropEnterCover;
                if (DropBlockers(in pads, in planet, shipAngle, lastLaunch, limit, out _) == 0)
                {
                    brain.DropPlanetId = planet.PlanetId;
                    brain.DropAngle = shipAngle;
                    brain.DropPhase = BotDropPhase.Dropping;
                    return;
                }
            }

            if (!planned || now >= brain.DropPlanNext)
            {
                brain.DropAngle = ChooseDropAngle(
                    in pads, in planet, pos, shipAngle, planned, brain.DropAngle, lastLaunch,
                    hullReach, orbitElapsed, mapW, mapH);
                brain.DropPlanetId = planet.PlanetId;
                brain.DropPlanNext = now + DecisionInterval;
            }

            // Nearest turret in the way. The one already under fire is kept unless another
            // is much closer, so the nose does not hunt between two.
            int blockers = DropBlockers(
                in pads, in planet, brain.DropAngle, lastLaunch, DropOpenCover, out _);
            int best = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < pads.Length; i++)
            {
                if ((blockers & (1 << i)) == 0)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(
                    pos, PadPosition(pos, in planet, pads[i].Angle, mapW, mapH), mapW, mapH);
                if (pads[i].Slot == brain.TurretSlot)
                    dist -= 8f;
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = i;
            }

            if (best < 0)
                return;
            brain.TurretSlot = (byte)pads[best].Slot;
            brain.DropPhase = BotDropPhase.ClearingTurret;
            turretPos = PadPosition(pos, in planet, pads[best].Angle, mapW, mapH);
        }

        /// <summary>
        /// Turrets that have to go before troops can land at <paramref name="dropAngle"/>, as a
        /// bit per entry of <paramref name="pads"/>. The one with the longest shot goes first,
        /// until the fire left (<paramref name="left"/>) fits under <paramref name="limit"/>.
        /// 0 is an open gap.
        /// </summary>
        static int DropBlockers(
            in FixedList128Bytes<TroopDropPad> pads,
            in PlanetSnap planet,
            float dropAngle,
            float lastLaunch,
            float limit,
            out float left)
        {
            // A world has at most six pads. Eight lanes hold them without an allocation.
            float4x2 cover = default;
            left = 0f;
            for (int i = 0; i < pads.Length; i++)
            {
                TroopDropPad pad = pads[i];
                float c = TroopDropMath.DropCover(
                    in pad, dropAngle, math.max(0.25f, planet.Scale), planet.Level,
                    PeopleTransportConstants.OrbitDwellBeforeTransferSeconds, lastLaunch);
                cover[i >> 2][i & 3] = c;
                left += c;
            }

            int blockers = 0;
            while (left > limit)
            {
                int worst = -1;
                float most = 0f;
                for (int i = 0; i < pads.Length; i++)
                {
                    float c = cover[i >> 2][i & 3];
                    if ((blockers & (1 << i)) != 0 || c <= most)
                        continue;
                    most = c;
                    worst = i;
                }

                if (worst < 0)
                    break;
                blockers |= 1 << worst;
                left -= most;
            }

            return blockers;
        }

        /// <summary>
        /// Cheapest place on the ring to unload. Costs are in world units of flight: the way
        /// round to the spot, plus <see cref="DropKillUnits"/> for each turret that would have
        /// to be shot first. A gap a short way round beats fighting through the near side.
        /// </summary>
        static float ChooseDropAngle(
            in FixedList128Bytes<TroopDropPad> pads,
            in PlanetSnap planet,
            float3 pos,
            float shipAngle,
            bool planned,
            float plannedAngle,
            float lastLaunch,
            float hullReach,
            double orbitElapsed,
            float mapW,
            float mapH)
        {
            PlanetOrbitMath.GetRingRadiiWorld(
                math.max(0.25f, planet.Scale), planet.Level, out _, out _, out float center);
            float3 moon = ToroidalMapEcs.ShortestOffsetXZ(
                planet.Position, MoonPosition(pos, planet, orbitElapsed, mapW, mapH), mapW, mapH);
            float moonAngle = math.atan2(moon.z, moon.x);
            float moonClear = MoonDockReach(planet, hullReach) + MoonGoalGap;
            float moonGap = math.acos(math.clamp(
                1f - moonClear * moonClear / (2f * center * center), -1f, 1f));

            float bestAngle = shipAngle;
            float bestCost = float.MaxValue;
            for (int i = planned ? -1 : 0; i < DropCandidates; i++)
            {
                float angle = i < 0 ? plannedAngle : shipAngle + i * (2f * math.PI / DropCandidates);
                float cost = math.abs(TroopDropMath.AngleDelta(shipAngle, angle)) * center;
                if (i < 0)
                    cost -= DropStickUnits;
                if (math.abs(TroopDropMath.AngleDelta(moonAngle, angle)) < moonGap)
                    cost += DropMoonUnits;
                int blockers = DropBlockers(
                    in pads, in planet, angle, lastLaunch, DropOpenCover, out float left);
                cost += DropCoverUnits * left;
                for (int p = 0; p < pads.Length; p++)
                {
                    if ((blockers & (1 << p)) != 0)
                        cost += DropKillUnits * math.max(0.25f, pads[p].Health01);
                }

                if (cost >= bestCost)
                    continue;
                bestCost = cost;
                bestAngle = angle;
            }

            return bestAngle;
        }

        /// <summary>Point at an angle around the planet, on the map tile nearest the ship.</summary>
        static float3 AroundPlanetPoint(
            float3 shipPos, in PlanetSnap planet, float angle, float radius, float mapW, float mapH)
        {
            float3 point = shipPos + ToroidalMapEcs.ShortestOffsetXZ(shipPos, planet.Position, mapW, mapH) +
                           new float3(math.cos(angle), 0f, math.sin(angle)) * radius;
            point.y = 0f;
            return point;
        }

        static float3 PadPosition(float3 shipPos, in PlanetSnap planet, float angle, float mapW, float mapH) =>
            AroundPlanetPoint(
                shipPos, in planet, angle,
                PlanetaryDefenseMath.GetSlotRingRadiusWorld(math.max(0.25f, planet.Scale), planet.Level),
                mapW, mapH);

        /// <summary>
        /// Distance from the planet's center at which a ship parks to shoot a turret. Normally
        /// that is <see cref="SiegeRingGap"/> outside the orbit ring. Guns that do not reach the
        /// turret from there come closer, into the ring if they have to.
        /// <para>
        /// [TITAN-ORBIT] Titan lasers reach 12. The usual spot is 11 from a turret on a size 15
        /// planet and 16 on a size 25 home planet, so they used to park out of range and burn
        /// nothing until the turret killed them. Shooting in the ring is allowed, and it keeps
        /// the troops aboard until the turret is gone.
        /// </para>
        /// </summary>
        /// <param name="siegeRange">How close the ship has to be for its guns to hit.</param>
        /// <param name="slack">How far off that spot the ship may be and still hit the turret.</param>
        /// <param name="closeIn">True when the spot is closer than usual, so the ring is allowed.</param>
        static float SiegeStandRadius(
            in PlanetSnap planet, float siegeRange, out float slack, out bool closeIn)
        {
            float scale = math.max(0.25f, planet.Scale);
            PlanetOrbitMath.GetRingRadiiWorld(scale, planet.Level, out _, out float outer, out _);
            float pad = PlanetaryDefenseMath.GetSlotRingRadiusWorld(scale, planet.Level);
            float usual = outer + SiegeRingGap;
            float reach = siegeRange * SiegeReachShare;
            slack = math.min(SiegeMaxSlack, siegeRange - reach);
            closeIn = pad + reach < usual - 0.01f;
            return closeIn ? pad + reach : usual;
        }

        /// <summary>
        /// How close a titan has to be to a turret for all of its lasers to reach it, measured
        /// from the ship's center with the nose on the turret. A laser at the back of the hull
        /// needs the ship closer. Without a working laser this is <paramref name="gunRange"/>.
        /// </summary>
        static float TitanSiegeRange(EntityManager em, Entity ship, float shipScale, float gunRange)
        {
            if (!em.HasBuffer<ShipWeaponMountElement>(ship))
                return gunRange;
            DynamicBuffer<ShipWeaponMountElement> mounts = em.GetBuffer<ShipWeaponMountElement>(ship, true);
            DynamicBuffer<MegaShipGunnerSlotElement> gunners = em.HasBuffer<MegaShipGunnerSlotElement>(ship)
                ? em.GetBuffer<MegaShipGunnerSlotElement>(ship, true)
                : default;
            ShipWeaponArmState arm = ShipWeaponArmState.Resolve(em, ship);
            // Same scale as ShipWeaponPose, which is where the beam starts.
            float toWorld = BodyCollisionMath.ShipPresentationScale * math.max(0.25f, shipScale);
            float closest = float.MaxValue;
            for (int i = 0; i < mounts.Length; i++)
            {
                ShipWeaponMountElement mount = mounts[i];
                if (!ShipWeaponKind.IsCannonLaser(mount, gunners, i) || mount.FirePower <= 0.01f ||
                    !ShipWeaponArmState.IsArmed(in arm, i))
                    continue;
                float range = mount.BulletRange > 0.5f
                    ? mount.BulletRange
                    : MegaShipCatalog.DefaultCannonAcquireRange;
                // The barrel turns to the turret, so its length always counts forward.
                range += math.length(mount.MuzzleTipLocal.xz) * toWorld;
                float side = mount.LocalPosition.x * toWorld;
                closest = math.min(
                    closest,
                    mount.LocalPosition.z * toWorld + math.sqrt(math.max(0f, range * range - side * side)));
            }

            return closest < float.MaxValue ? math.max(4f, closest) : gunRange;
        }

        /// <summary>
        /// Firing point for a turret, <paramref name="stand"/> from the planet's center
        /// (<see cref="SiegeStandRadius"/>). It stays as close to the drop spot as gun range and a clear line
        /// past the planet allow, so the hull is not drawn round in front of other turrets.
        /// </summary>
        static float3 TurretStandoff(
            float3 shipPos,
            in PlanetSnap planet,
            float3 turretPos,
            float dropAngle,
            float stand,
            float siegeRange,
            float mapW,
            float mapH)
        {
            float scale = math.max(0.25f, planet.Scale);
            float pad = PlanetaryDefenseMath.GetSlotRingRadiusWorld(scale, planet.Level);
            float body = BodyCollisionMath.GetPlanetBodyRadiusWorld(scale);
            float3 turret = ToroidalMapEcs.ShortestOffsetXZ(planet.Position, turretPos, mapW, mapH);
            float turretAngle = math.atan2(turret.z, turret.x);

            float reach = siegeRange * SiegeReachShare;
            float inRange = math.acos(math.clamp(
                (stand * stand + pad * pad - reach * reach) / (2f * stand * pad), -1f, 1f));
            float inSight = math.acos(math.saturate(body / pad)) + math.acos(math.saturate(body / stand)) - 0.35f;
            float swing = math.max(0f, math.min(inRange, inSight));
            float angle = turretAngle +
                          math.clamp(TroopDropMath.AngleDelta(turretAngle, dropAngle), -swing, swing);
            return AroundPlanetPoint(shipPos, in planet, angle, stand, mapW, mapH);
        }

        /// <summary>
        /// Next point to fly at on the way to <paramref name="target"/>. That is the target
        /// itself when the planet is not in the way, and otherwise a point further round,
        /// outside the orbit ring.
        /// </summary>
        static float3 RouteAroundPlanet(
            float3 shipPos, in PlanetSnap planet, float3 target, float mapW, float mapH, out bool routed)
        {
            routed = false;
            PlanetOrbitMath.GetRingRadiiWorld(
                math.max(0.25f, planet.Scale), planet.Level, out float inner, out float outer, out _);
            float2 from = ToroidalMapEcs.ShortestOffsetXZ(planet.Position, shipPos, mapW, mapH).xz;
            float2 to = from + ToroidalMapEcs.ShortestOffsetXZ(shipPos, target, mapW, mapH).xz;
            float2 leg = to - from;
            float along = math.saturate(-math.dot(from, leg) / math.max(1e-4f, math.lengthsq(leg)));
            // A firing spot can lie inside the ring. Flying straight in to it is not flying past the planet.
            float clear = math.min(inner, math.min(math.length(from), math.length(to)));
            if (math.length(from + leg * along) >= clear - 0.05f)
                return target;

            routed = true;
            float lane = outer + 4f;
            float range = math.length(from);
            float fromAngle = math.atan2(from.y, from.x);
            float turn = TroopDropMath.AngleDelta(fromAngle, math.atan2(to.y, to.x));
            // From far off, the nearest point that clears the planet is the tangent.
            float step = math.max(0.7f, range > lane ? math.acos(lane / range) : 0f);
            return AroundPlanetPoint(
                shipPos, in planet, fromAngle + math.clamp(turn, -step, step), lane, mapW, mapH);
        }

        static void SetPlanet(ref BotShipBrain brain, BotTaskKind task, in PlanetSnap planet)
        {
            brain.Task = task;
            brain.Goal = planet.Position;
            brain.GoalRadius = 0f;
            brain.GoalPlanetId = planet.PlanetId;
            brain.GoalNetworkId = 0;
            if (task == BotTaskKind.UnloadTroops)
                brain.DeliverTroops = 1;
            else if (task == BotTaskKind.LoadTroops)
                brain.DeliverTroops = 0;
        }

        /// <summary>
        /// Deposit, and allow another hull purchase. The gems about to land in the bank
        /// are why the previous buy was refused.
        /// </summary>
        static void SetDeposit(ref BotShipBrain brain, in PlanetSnap planet)
        {
            brain.LevelBuyBlocked = 0;
            SetPlanet(ref brain, BotTaskKind.Deposit, planet);
        }

        static bool OrderNeedsRetask(in BotTeamOrder order, in BotShipBrain brain)
        {
            if (order.Task == brain.Task)
                return false;
            // Mining, scooping and paying in are all steps of an Upgrade order. Without this the ship
            // would think again on every tick instead of twice a second.
            if (order.Task == BotTaskKind.Upgrade)
                return brain.Task != BotTaskKind.Mine && brain.Task != BotTaskKind.Collect &&
                       brain.Task != BotTaskKind.Deposit && brain.Task != BotTaskKind.FundTurret;
            // Picking troops up and dropping them are both steps of a Capture order.
            if (order.Task == BotTaskKind.Transport)
                return brain.Task != BotTaskKind.LoadTroops && brain.Task != BotTaskKind.UnloadTroops;
            // Loading and waiting are both steps of a Regroup order, but only at its own planet. A ship
            // that is loading somewhere else for a capture has to turn around.
            if (order.Task == BotTaskKind.Regroup)
                return (brain.Task != BotTaskKind.LoadTroops && brain.Task != BotTaskKind.Hold) ||
                       brain.GoalPlanetId != order.PlanetId;
            // Scooping the burst is still the Mining order, not a new command.
            return !(order.Task == BotTaskKind.Mine && brain.Task == BotTaskKind.Collect);
        }

        /// <summary>
        /// True when this hull already finished <paramref name="order"/> and should
        /// be on its own program until that sentence is replaced.
        /// </summary>
        static bool OrderAlreadyFinished(in BotTeamOrder order, in BotShipBrain brain) =>
            BotOrderSplit.IsFinished(order, brain);

        /// <summary>
        /// Mine is done when the hold cannot take another scoop. Deposit is done when
        /// only the health reserve is left aboard. Capture is done once the target world belongs to
        /// this team. Upgrade is done when nothing is left
        /// to pay for. Regroup is only over when its planet is lost. Hold, follow, defend, and
        /// advance have no separate finish — they stay in force until the sentence expires.
        /// </summary>
        static bool CommanderTaskDone(
            in BotTeamOrder order,
            in BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets,
            EntityManager em,
            float mapW,
            float mapH)
        {
            if (order.Task == BotTaskKind.Upgrade)
                return UpgradeOrderAccomplished(order, ship, planets, em);
            if (order.Task == BotTaskKind.Regroup)
                return !TryPlanet(planets, order.PlanetId, out PlanetSnap meeting) || meeting.Ownership != ship.Team;
            if (order.Task == BotTaskKind.Mine)
                return ship.GemCapacity > 1f &&
                       ship.CurrentGems >= ship.GemCapacity - MineOrderFullGap;
            if (order.Task == BotTaskKind.Deposit)
                return !CargoBanks(ship, brain);
            if (order.Task == BotTaskKind.Transport)
                return TransportOrderAccomplished(order, brain, ship, planets, mapW, mapH);
            return false;
        }

        /// <summary>
        /// True when a capture sentence is over for this hull. An empty hold does not end it: the ship
        /// picks up troops and comes back, until the planet falls, the order runs out or a commander
        /// cancels it. A ship that cannot carry troops at all has nothing to do here. A sentence
        /// that resolves to no planet is over after one delivery, so it does not chain into the
        /// next world. Distances are toroidal; <paramref name="mapW"/> and
        /// <paramref name="mapH"/> come from <see cref="MapStateSingleton"/>.
        /// <para>
        /// It is also over when a truce starts with the owner of the ordered planet, because no troops
        /// can land on an ally.
        /// </para>
        /// <para>
        /// It is over once its world is friendly. A named planet
        /// is that world. A sentence with no planet uses the world this hull is
        /// already hauling to, so one capture does not chain into the next for the
        /// rest of the timer. A hull still dropping people onto a garrison under
        /// the 49% line finishes that drop first — the same crew must not be loaded
        /// straight back off the world it just took.
        /// </para>
        /// </summary>
        static bool TransportOrderAccomplished(
            in BotTeamOrder order,
            in BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets,
            float mapW,
            float mapH)
        {
            int orderedId = CaptureOrderPlanetId(order, planets, mapW, mapH);
            if (ship.CurrentPeople <= 0 &&
                (ship.PeopleCapacity <= 0 ||
                 (orderedId == 0 && brain.DeliverTroops != 0 && brain.CapturePlanetId != 0)))
                return true;

            int planetId = orderedId != 0 ? orderedId : brain.CapturePlanetId;
            if (planetId == 0 || !TryPlanet(planets, planetId, out PlanetSnap planet))
                return false;
            // Without a named planet the ship chose this one itself, and it can choose another.
            if (orderedId != 0 && TeamTruces.AtPeaceOnServer(planet.Ownership, ship.Team))
                return true;
            if (planet.Ownership != ship.Team)
                return false;

            bool toppingGarrison = ship.CurrentPeople > 0 &&
                (brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                brain.CapturePlanetId == planetId &&
                PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, planet.MaxPopulation);
            return !toppingGarrison;
        }

        /// <summary>
        /// Forgets the haul after a commander capture emptied this hold without taking
        /// the world. Left set, the ship's own program reads it as a capture still
        /// underway and flies off to reload for the same planet. The usual
        /// <see cref="CaptureRestSeconds"/> applies, so the hull goes back to its other
        /// work first. A world that did fall keeps its id for
        /// <see cref="NoteSecureAfterCapture"/>. A hull that had nothing aboard when the
        /// order came keeps whatever it was already doing.
        /// <paramref name="orderedPlanetId"/> is 0 when the sentence named no planet.
        /// </summary>
        static void EndOrderedDrop(
            ref BotShipBrain brain,
            in ShipState ship,
            NativeArray<PlanetSnap> planets,
            int orderedPlanetId,
            float now)
        {
            if (brain.DeliverTroops == 0 || ship.CurrentPeople > 0)
                return;
            if (orderedPlanetId != 0 && orderedPlanetId != brain.CapturePlanetId)
                return;
            if (TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap dropped) &&
                dropped.Ownership == ship.Team)
                return;

            ClearCapture(ref brain);
            brain.CaptureRestUntil = now + CaptureRestSeconds;
        }

        static void SetMine(ref BotShipBrain brain, in RockSnap rock)
        {
            brain.Task = BotTaskKind.Mine;
            brain.Goal = rock.Position;
            brain.GoalRadius = rock.Radius;
            brain.GoalPlanetId = 0;
            // GoalNetworkId stays. It is the secondary ship, not the rock.
        }

        static void SetCollect(ref BotShipBrain brain, float3 gemPos, float3 origin)
        {
            brain.Task = BotTaskKind.Collect;
            brain.Goal = gemPos;
            brain.CollectOrigin = origin;
            brain.GoalRadius = 0f;
            brain.GoalPlanetId = 0;
            // GoalNetworkId stays. It is the secondary ship, not the gem.
        }

        static void SetAttack(ref BotShipBrain brain, in ShipSnap enemy, float now)
        {
            bool same = brain.Task == BotTaskKind.Attack && brain.GoalNetworkId == enemy.NetworkId;
            brain.Task = BotTaskKind.Attack;
            brain.Goal = enemy.Position;
            brain.GoalNetworkId = enemy.NetworkId;
            brain.GoalPlanetId = 0;
            if (same)
                return;

            brain.CombatStickUntil = now + CombatStickSeconds;
            brain.EngagePhase = BotEngagePhase.Acquire;
            brain.EngageTries = 0;
            brain.ApproachSide = 0;
            brain.EngageDeadline = 0f;
            brain.EvadeUntil = 0f;
            brain.EvadeSide = 0;
            ClearCombatWeave(ref brain);
        }

        /// <summary>
        /// True while this hull is still closing on a hunt and has not had the
        /// target inside gun range. That chase may cross the leash. A commit
        /// that then loses the band is a break-off, not a chase.
        /// </summary>
        static bool IsClosingHunt(in BotShipBrain brain)
        {
            if (brain.TheatricalHunt == 0 || brain.GoalNetworkId == 0)
                return false;
            return brain.EngagePhase != BotEngagePhase.Commit;
        }

        /// <summary>
        /// Drops the current attack target and ignores it for
        /// <see cref="EngageAvoidSeconds"/>, so the next choose can mine, capture,
        /// or pick a different hull. <paramref name="now"/> is
        /// <see cref="SystemAPI.Time.ElapsedTime"/>.
        /// </summary>
        static void DisengageAttack(ref BotShipBrain brain, float now)
        {
            if (brain.GoalNetworkId != 0)
            {
                brain.AvoidNetworkId = brain.GoalNetworkId;
                brain.AvoidUntil = now + EngageAvoidSeconds;
            }

            brain.GoalNetworkId = 0;
            brain.TheatricalHunt = 0;
            brain.EngagePhase = BotEngagePhase.Acquire;
            brain.EngageTries = 0;
            brain.ApproachSide = 0;
            brain.EngageDeadline = 0f;
            brain.EvadeUntil = 0f;
            brain.EvadeSide = 0;
            brain.CombatStickUntil = 0f;
            ClearCombatWeave(ref brain);
            brain.NextDecisionTime = now;
        }

        /// <summary>
        /// True when an attack whose target left gun range was cleared this tick.
        /// A hunt that is still closing is kept. Death and landing stay on the
        /// lost-attack path. Distance is toroidal; <paramref name="mapW"/> and
        /// <paramref name="mapH"/> come from <see cref="MapStateSingleton"/>.
        /// </summary>
        static bool TryBreakOffOutOfRange(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            float gunRange,
            float mapW,
            float mapH,
            float now)
        {
            if (brain.Task != BotTaskKind.Attack || brain.GoalNetworkId == 0)
                return false;
            if (IsClosingHunt(brain))
                return false;
            if (!TryShip(ships, brain.GoalNetworkId, out ShipSnap engaged) ||
                engaged.Dead != 0 ||
                engaged.Landed != 0)
                return false;

            float dist = EnemyDistance(from, engaged, mapW, mapH);
            if (dist <= gunRange + CombatDisengagePad)
                return false;

            DisengageAttack(ref brain, now);
            return true;
        }

        /// <summary>
        /// One compare pass for an attack intercept. No scans. Acquire starts a
        /// close, approach becomes commit once the range closes, and a missed
        /// window becomes re-evaluate: leave the ring, then the same side and
        /// the same target. The nose does not swap.
        /// <paramref name="chaseAcrossMap"/> keeps a living quarry past gun range
        /// until the hunt leash. A fight that is not a closing hunt drops past
        /// <see cref="CombatDisengagePad"/>. Theatrical hunt (1) may cross the torus.
        /// Spawned nearby hunt (2) drops the quarry past <see cref="AttackNearbyRange"/>.
        /// </summary>
        static void TickEngage(
            ref BotShipBrain brain, float now, float dist, bool inOrbit, float gunRange, bool chaseAcrossMap)
        {
            if (brain.GoalNetworkId == 0)
            {
                brain.EngagePhase = BotEngagePhase.Acquire;
                return;
            }

            // Past the gun band the fight is over, except a hunt that has not
            // committed yet. That hunt may cross the torus (1) or stop at
            // AttackNearbyRange (2). Map width and height were already applied
            // to <paramref name="dist"/> by the caller.
            float leash = gunRange + CombatDisengagePad;
            if (chaseAcrossMap && brain.TheatricalHunt == 2)
                leash = AttackNearbyRange;
            else if (chaseAcrossMap)
                leash = float.MaxValue;
            if (dist > leash && !inOrbit)
            {
                DisengageAttack(ref brain, now);
                return;
            }

            switch (brain.EngagePhase)
            {
                case BotEngagePhase.None:
                case BotEngagePhase.Acquire:
                    if (dist <= gunRange && !inOrbit)
                    {
                        if (brain.ApproachSide == 0)
                            brain.ApproachSide = 1;
                        brain.EngagePhase = BotEngagePhase.Commit;
                        brain.EngageDeadline = now + EngageWindow;
                    }
                    else
                        BeginApproach(ref brain, now);
                    break;
                case BotEngagePhase.Approach:
                    if (dist <= gunRange && !inOrbit)
                    {
                        brain.EngagePhase = BotEngagePhase.Commit;
                        brain.EngageDeadline = now + EngageWindow;
                    }
                    else if (brain.EngageDeadline > 0f && now >= brain.EngageDeadline)
                        EnterReevaluate(ref brain, now, inOrbit);
                    break;
                case BotEngagePhase.Commit:
                    // Guns work in this band once the hull is off the ring. Refresh the
                    // window so a strafe in progress is not treated as a failed approach.
                    if (!inOrbit && dist <= gunRange)
                    {
                        brain.EngageTries = 0;
                        brain.EngageDeadline = now + EngageWindow;
                    }
                    else if (brain.EngageDeadline > 0f && now >= brain.EngageDeadline)
                        EnterReevaluate(ref brain, now, inOrbit);
                    break;
                case BotEngagePhase.Reevaluate:
                    if (!inOrbit || now >= brain.EngageDeadline)
                        FinishReevaluate(ref brain, now);
                    break;
            }
        }

        static void BeginApproach(ref BotShipBrain brain, float now)
        {
            if (brain.ApproachSide == 0)
                brain.ApproachSide = 1;
            brain.EngagePhase = BotEngagePhase.Approach;
            brain.EngageDeadline = now + EngageWindow;
        }

        static void EnterReevaluate(ref BotShipBrain brain, float now, bool inOrbit)
        {
            brain.EngageTries++;
            if (!inOrbit)
            {
                FinishReevaluate(ref brain, now);
                return;
            }

            brain.EngagePhase = BotEngagePhase.Reevaluate;
            brain.EngageDeadline = now + OrbitBreakWindow;
        }

        /// <summary>
        /// A missed window resumes the same side and the same hull. Leaving gun
        /// range, or the hunt leash, is what drops a target, not a timer.
        /// </summary>
        static void FinishReevaluate(ref BotShipBrain brain, float now)
        {
            if (brain.ApproachSide == 0)
                brain.ApproachSide = 1;
            brain.EngageTries = 0;
            brain.EngagePhase = BotEngagePhase.Approach;
            brain.EngageDeadline = now + EngageWindow;
        }

        /// <summary>
        /// Aim a few degrees off the lead so the hull can drift without leaving the
        /// shot. <paramref name="evading"/> uses the wider dodge bias. The sign stays
        /// on <paramref name="side"/> for the whole burst. Map width and height come
        /// from <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static float3 FocusEngageAim(
            float3 pos, float3 lead, sbyte side, bool evading, float mapW, float mapH)
        {
            float3 toLead = ToroidalMapEcs.ShortestOffsetXZ(pos, lead, mapW, mapH);
            toLead.y = 0f;
            float len = math.length(toLead);
            if (len < 0.05f)
                return lead;

            float2 dir = new float2(toLead.x, toLead.z) / len;
            float bias = evading ? EvadeBias : EngageOrbitBias;
            float sign = side >= 0 ? 1f : -1f;
            float2 perp = new float2(-dir.y, dir.x) * sign;
            float2 aimDir = math.normalizesafe(dir * math.cos(bias) + perp * math.sin(bias), dir);
            float3 aim = pos + new float3(aimDir.x, 0f, aimDir.y) * math.max(len, 8f);
            aim.y = 0f;
            return aim;
        }

        /// <summary>Band inside gun range a fight tries to hold while weaving.</summary>
        static float CombatHoldDistance(float gunRange)
        {
            return math.clamp(gunRange * 0.42f, 10f, 18f);
        }

        /// <summary>
        /// Center distance that keeps two fighting hulls apart when either one is a titan. 0
        /// between regular ships: they are small enough for a normal pass to miss.
        /// </summary>
        static float FightRoom(float ownReach, bool ownTitan, in ShipSnap enemy)
        {
            return ownTitan || enemy.IsTitan != 0 ? ownReach + enemy.HullReach + TitanPassGap : 0f;
        }

        /// <summary>
        /// Distance to an enemy for engage and break-off ranges. A titan counts from the edge of
        /// its hull: flying clear of one already uses up most of a range measured from its center.
        /// Map width and height come from <see cref="MapStateSingleton"/>.
        /// </summary>
        static float EnemyDistance(float3 from, in ShipSnap enemy, float mapW, float mapH)
        {
            float dist = ToroidalMapEcs.ToroidalDistance(from, enemy.Position, mapW, mapH);
            return enemy.IsTitan != 0 ? math.max(0f, dist - enemy.HullReach) : dist;
        }

        /// <summary>Ship detect and attack reach. 30% under the hull's bullet range.</summary>
        static float AttackDetectRange(float gunRange)
        {
            return math.max(8f, gunRange * AttackDetectScale);
        }

        static void ClearCombatWeave(ref BotShipBrain brain)
        {
            brain.Steering.FightBearing = float2.zero;
            brain.Steering.FightSweep = 0f;
            brain.CombatWeaveUntil = 0f;
            brain.CombatWeaveBias = 0f;
            brain.CombatWeaveBiasNow = 0f;
            brain.CombatWeaveJink = 0;
        }

        /// <summary>
        /// Picks a new weave side, offset, and hold time when the last one expires.
        /// The seed mixes this hull, the quarry, and the clock so two ships in the
        /// same fight do not copy each other.
        /// </summary>
        static void TickCombatWeave(ref BotShipBrain brain, int networkId, float now)
        {
            if (brain.ApproachSide != 0 && now < brain.CombatWeaveUntil)
                return;

            uint seed = math.hash(new uint3(
                (uint)networkId,
                (uint)brain.GoalNetworkId,
                (uint)(now * 16f) + 1u));
            var rng = new Random(seed == 0u ? 1u : seed);
            bool startJink = brain.CombatWeaveJink == 0;
            // Keep the same side for several beats. A rare flip is enough that
            // two hulls do not mirror, and the nose is not yanked left then right.
            if (brain.ApproachSide == 0 || rng.NextFloat() < 0.22f)
                brain.ApproachSide = rng.NextBool() ? (sbyte)1 : (sbyte)-1;

            if (startJink)
            {
                brain.CombatWeaveJink = 1;
                brain.CombatWeaveBias = rng.NextFloat(CombatWeaveJinkMin, CombatWeaveJinkMax);
                brain.CombatWeaveUntil = now + rng.NextFloat(1.15f, 1.85f);
            }
            else
            {
                brain.CombatWeaveJink = 0;
                brain.CombatWeaveBias = rng.NextFloat(CombatWeaveTrackMin, CombatWeaveTrackMax);
                brain.CombatWeaveUntil = now + rng.NextFloat(1.6f, 2.7f);
            }
        }

        /// <summary>
        /// Flight point for a live ship fight. Outside gun range the hull still
        /// closes on the lead. Inside it, the nose weaves off the lead, then
        /// turns back so the guns can fire. Close in, the hull flies straight past and
        /// comes back around (<see cref="ShipSteeringLogic.FightPass"/>). With a titan in the fight,
        /// <paramref name="room"/> (<see cref="FightRoom"/>) puts the whole run beside the hull
        /// instead of at its center. Map width and height come from
        /// <see cref="MapStateSingleton"/>.
        /// </summary>
        static float3 CombatFlightAim(
            ref BotShipBrain brain,
            int networkId,
            float now,
            float dt,
            float3 pos,
            quaternion rotation,
            float3 velocity,
            float3 lead,
            float dist,
            float hold,
            float gunRange,
            float room,
            sbyte side,
            bool evading,
            bool titanTurrets,
            float mapW,
            float mapH)
        {
            if (side == 0)
                side = 1;

            float3 toLead = ToroidalMapEcs.ShortestOffsetXZ(pos, lead, mapW, mapH);
            toLead.y = 0f;
            float len = math.length(toLead);
            if (len < 0.05f)
                return lead;

            // Fly passes instead of a circle. The way out goes through obstacle avoidance
            // like any other heading, so it cannot run the hull into a rock. Out of gun range
            // still counts, because a chase can circle too.
            float2 dir = new float2(toLead.x, toLead.z) / len;
            if (dist <= gunRange)
                TickCombatWeave(ref brain, networkId, now);
            sbyte passSide = brain.ApproachSide;
            if (ShipSteeringLogic.FightPass(
                    ref brain.Steering, HullForward(rotation), new float2(velocity.x, velocity.z), dir, dist,
                    hold * CombatBreakScale, gunRange * CombatReturnScale, room, now, dt, ref passSide, out float2 wayOut))
                return pos + new float3(wayOut.x, 0f, wayOut.y) * math.max(len, CombatBreakLook);
            brain.ApproachSide = passSide;
            // Dodging to the other side of a titan means crossing in front of its hull.
            if (!evading || room > 0f)
                side = passSide;
            if (dist > gunRange)
                return FocusEngageAim(pos, lead, side, evading, mapW, mapH);

            float bias = brain.CombatWeaveBias;
            if (bias < CombatWeaveTrackMin)
                bias = CombatWeaveTrackMin;
            if (evading)
                bias = math.max(bias, EvadeBias);
            if (dist > hold + 4f)
                bias *= 0.45f;
            else if (dist < hold - 2.5f)
                bias = math.max(bias, CombatWeaveJinkMin);

            bool pointOrTitan = titanTurrets || TitanOrbitDebugFlags.RegularShipGunsPoint;
            if (!pointOrTitan && dist >= hold - 2.5f)
                bias = math.min(bias, CombatForwardStrafeBias);

            float step = CombatWeaveBiasRate * math.clamp(dt, 0f, 0.05f);
            if (brain.CombatWeaveBiasNow <= 0.001f)
                brain.CombatWeaveBiasNow = bias;
            else if (brain.CombatWeaveBiasNow < bias)
                brain.CombatWeaveBiasNow = math.min(bias, brain.CombatWeaveBiasNow + step);
            else
                brain.CombatWeaveBiasNow = math.max(bias, brain.CombatWeaveBiasNow - step);
            bias = brain.CombatWeaveBiasNow;

            float sign = side >= 0 ? 1f : -1f;
            float2 perp = new float2(-dir.y, dir.x) * sign;
            float2 aimDir = math.normalizesafe(dir * math.cos(bias) + perp * math.sin(bias), dir);
            float3 aim = pos + new float3(aimDir.x, 0f, aimDir.y) * math.max(len, 8f);
            aim.y = 0f;
            return aim;
        }

        /// <summary>
        /// True when a regular hull may fire at <paramref name="lead"/>. Point-mode
        /// shots wait until the nose has turned back toward the lead after a jink.
        /// Forward-mode still waits for the tight cone. Map width and height come from
        /// <see cref="MapStateSingleton"/>.
        /// </summary>
        static bool RegularCombatCanFire(
            quaternion rotation,
            float3 pos,
            float3 lead,
            float mapW,
            float mapH,
            bool evading)
        {
            if (TitanOrbitDebugFlags.RegularShipGunsPoint)
                return HullFaces(rotation, pos, lead, mapW, mapH, CombatPointFireDot);

            float faceDot = evading ? EvadeFacingDot : ShotFacingDot;
            return HullFaces(rotation, pos, lead, mapW, mapH, faceDot);
        }

        /// <summary>
        /// Keeps the weave heading on <see cref="ShipInput.MovePlanarDir"/> and
        /// puts Point-mode guns back on <paramref name="lead"/>. Map width and
        /// height come from <see cref="MapStateSingleton"/>.
        /// </summary>
        static void ApplyRegularCombatGunAim(
            ref ShipInput input,
            float3 pos,
            float3 lead,
            float mapW,
            float mapH)
        {
            if (math.lengthsq(input.AimPlanarDir) < 0.01f)
                return;

            input.MovePlanarDir = math.normalizesafe(input.AimPlanarDir);
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(pos, lead, mapW, mapH);
            offset.y = 0f;
            float len = math.length(new float2(offset.x, offset.z));
            if (len <= 0.05f)
                return;

            input.AimPlanarDir = new float2(offset.x / len, offset.z / len);
            input.AimDistance = len;
        }

        /// <summary>
        /// Points a titan's guns at <paramref name="gunPoint"/>: every turret yaws to
        /// that world point, including behind the nose. The flight heading written here
        /// keeps the hull turning and the guns here even when the GameManager checkbox
        /// makes a player's Shift auto-target (<see cref="MegaShipWeaponAim.IsPointAim"/>).
        /// <see cref="ShipInput.AimPlanarDir"/> is the flight heading until this
        /// runs, and is copied to <see cref="ShipInput.MovePlanarDir"/> so the hull
        /// keeps turning. Map width and height come from <see cref="MapStateSingleton"/>.
        /// </summary>
        static void ApplyTitanTurretAim(
            ref ShipInput input,
            float3 pos,
            float3 gunPoint,
            float mapW,
            float mapH)
        {
            float3 gunOff = ToroidalMapEcs.ShortestOffsetXZ(pos, gunPoint, mapW, mapH);
            gunOff.y = 0f;
            float gunLen = math.length(gunOff);
            if (gunLen <= 0.05f)
                return;

            float2 flight = input.AimPlanarDir;
            if (math.lengthsq(flight) < 0.01f)
                flight = new float2(gunOff.x / gunLen, gunOff.z / gunLen);
            else
                flight = math.normalizesafe(flight);

            input.MovePlanarDir = flight;
            input.AimPlanarDir = new float2(gunOff.x / gunLen, gunOff.z / gunLen);
            input.AimDistance = gunLen;
            // With MovePlanarDir set, this bit means point aim. No speed burst on a MEGA.
            input.Overdrive = true;
        }

        /// <summary>
        /// Pulls the fight aim toward the nose's next step so a new lead, a dodge,
        /// or a rock tangent cannot reverse the command in one tick. The motor still
        /// yaws at the hull's own rotation speed, up to <see cref="CombatAimTurnRate"/>, or
        /// <see cref="CombatComeAboutRate"/> while turning back in after a pass.
        /// A titan copies this eased heading into its flight vector afterward, so
        /// the turret point is not pulled back onto the nose.
        /// </summary>
        static void EaseShipAim(ref ShipInput input, quaternion rotation, float dt)
        {
            float2 desired = input.AimPlanarDir;
            if (math.lengthsq(desired) < 0.01f)
                return;

            desired = math.normalizesafe(desired);
            float2 nose = HullForward(rotation);
            float off = math.acos(math.clamp(math.dot(nose, desired), -1f, 1f));
            float comeAbout = math.saturate((off - CombatComeAboutAngle) / CombatComeAboutAngle);
            float maxStep = math.lerp(CombatAimTurnRate, CombatComeAboutRate, comeAbout) *
                            math.clamp(dt, 0f, 0.05f);
            input.AimPlanarDir = RotateToward(nose, desired, maxStep);
        }

        /// <summary>Unit direction at most <paramref name="maxRadians"/> from <paramref name="from"/> toward <paramref name="to"/>.</summary>
        static float2 RotateToward(float2 from, float2 to, float maxRadians)
        {
            from = math.normalizesafe(from, new float2(0f, 1f));
            to = math.normalizesafe(to, from);
            float dot = math.clamp(math.dot(from, to), -1f, 1f);
            float cross = from.x * to.y - from.y * to.x;
            float signed = math.atan2(cross, dot);
            float step = math.clamp(signed, -maxRadians, maxRadians);
            return Rotate(from, step);
        }

        /// <summary>
        /// Gun reach, muzzle speed, and a rough asteroid DPS (damage × rate × barrels).
        /// Range falls back to
        /// <see cref="ShipWeaponConfig.DefaultBulletMaxDistance"/>. Speed falls back to 20,
        /// then to the first mount that carries its own <see cref="ShipWeaponMountElement.BulletSpeed"/>
        /// (regular hulls leave that at 0 and use the hull config). Bank modifiers are
        /// applied last, the same multiply <see cref="BulletShotMath.Build"/> uses at
        /// spawn. Leading with the chassis speed while Fireballs (0.65) or Ion Bolts
        /// (1.3) leave the barrel is a miss on any moving hull and a hit on a still one.
        /// </summary>
        static void ReadGuns(
            EntityManager em,
            Entity ship,
            out float range,
            out float bulletSpeed,
            out float rockDps,
            out float shotCost)
        {
            range = ShipWeaponConfig.DefaultBulletMaxDistance;
            bulletSpeed = 20f;
            float bulletDamage = 8f;
            float shotsPerSecond = 2f;
            shotCost = 8f;
            int barrels = 1;
            if (em.HasComponent<ShipWeaponConfig>(ship))
            {
                ShipWeaponConfig cfg = em.GetComponentData<ShipWeaponConfig>(ship);
                if (cfg.BulletMaxDistance > 0.5f)
                    range = cfg.BulletMaxDistance;
                if (cfg.BulletSpeed > 0.5f)
                    bulletSpeed = cfg.BulletSpeed;
                if (cfg.BulletDamage > 0.5f)
                    bulletDamage = cfg.BulletDamage;
                if (cfg.FireRate > 0.05f)
                    shotsPerSecond = cfg.FireRate;
                if (cfg.EnergyCostPerShot > 0.01f)
                    shotCost = cfg.EnergyCostPerShot;
            }

            if (em.HasBuffer<ShipWeaponMountElement>(ship))
            {
                DynamicBuffer<ShipWeaponMountElement> mounts =
                    em.GetBuffer<ShipWeaponMountElement>(ship, true);
                if (mounts.Length > 0)
                    barrels = math.min(mounts.Length, 4);
                for (int i = 0; i < mounts.Length; i++)
                {
                    float mountSpeed = mounts[i].BulletSpeed;
                    if (mountSpeed <= 0.01f)
                        continue;
                    bulletSpeed = BulletShotMath.ResolveMuzzleSpeed(mountSpeed, bulletSpeed);
                    if (mounts[i].BulletRange > 0.5f)
                        range = mounts[i].BulletRange;
                    break;
                }
            }

            // Same bank the bullet sim will stamp on this shot. Chassis BulletSpeed
            // does not include the category multiplier.
            int bankIndex = 0;
            if (em.HasComponent<ShipLoadoutState>(ship))
                bankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                    em.GetComponentData<ShipLoadoutState>(ship));

            int extras = 0;
            if (em.HasComponent<ShipState>(ship))
            {
                ShipState hull = em.GetComponentData<ShipState>(ship);
                int ability = 0;
                if (em.HasComponent<ShipAttributeUpgradeState>(ship))
                    ability = em.GetComponentData<ShipAttributeUpgradeState>(ship).FirePower;
                extras = BulletBankCombatLogic.CountFirePowerExtraLevels(hull.ShipLevel, ability);
            }

            float lifetime = 0f;
            BulletBankCombatLogic.ApplyFireModifiers(
                bankIndex, ref bulletDamage, ref bulletSpeed, ref range, ref lifetime, ref shotsPerSecond, extras);
            bulletSpeed = math.max(PlanetaryDefenseAimMath.MinBulletSpeed, bulletSpeed);
            range = math.max(0.5f, range);
            // One barrel's catalog rate, times a small barrel cap. Used only to decide
            // whether a blocking rock dies faster than the detour — not to spawn shots.
            rockDps = math.max(1f, bulletDamage) * math.max(0.25f, shotsPerSecond) * barrels;
            shotCost = math.max(1f, shotCost);
        }

        /// <summary>
        /// Enemy to fight. Keeps the hull already being shot through
        /// <see cref="CombatStickSeconds"/>, and for <see cref="CombatDisengagePad"/> past
        /// gun range after that, unless a different hull is
        /// <see cref="CombatSwitchMargin"/> closer.
        /// Death, landing, and leaving that pad do not wait the clock out.
        /// Distances are toroidal. Map width and height come from
        /// <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static bool TryCombatTarget(
            ref BotShipBrain brain,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float gunRange,
            float mapW,
            float mapH,
            float now,
            out ShipSnap best)
        {
            int skip = brain.AvoidUntil > now ? brain.AvoidNetworkId : 0;
            float stickRange = gunRange + CombatDisengagePad;
            if (brain.GoalNetworkId != 0 &&
                brain.GoalNetworkId != skip &&
                TryShip(ships, brain.GoalNetworkId, out ShipSnap current) &&
                current.Dead == 0 &&
                current.Landed == 0 &&
                current.Team != TeamId.None &&
                current.Team != team &&
                !TeamTruces.AtPeaceOnServer(current.Team, team) &&
                EnemyDistance(from, current, mapW, mapH) <= stickRange)
            {
                best = current;
                // The lock is a clock compare. A closer hull waits it out, then still
                // has to be clearly nearer. Dying or leaving range falls through below.
                bool locked = now < brain.CombatStickUntil;
                if (!locked &&
                    TryNearestEnemy(ships, from, team, selfId, gunRange, mapW, mapH, out ShipSnap nearer, skip) &&
                    nearer.NetworkId != current.NetworkId)
                {
                    float currentDist = EnemyDistance(from, current, mapW, mapH);
                    float nearerDist = EnemyDistance(from, nearer, mapW, mapH);
                    if (nearerDist + CombatSwitchMargin < currentDist)
                        best = nearer;
                }

                return true;
            }

            // A hull that just flew off is skipped by the long hunt, not by this
            // gun-range check. If they come back into range, the fight can start again.
            return TryNearestEnemy(ships, from, team, selfId, gunRange, mapW, mapH, out best);
        }

        /// <summary>
        /// Soonest enemy bullet that will pass through the hull. The side is latched
        /// so the next shot cannot flip it. The caller adds a few degrees of drift
        /// on that side and keeps the nose on the lead. Map width and height come
        /// from <see cref="MapStateSingleton"/> via <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// Friendly shots and mining bolts are ignored.
        /// </summary>
        static bool TryEvadeSide(
            ref BotShipBrain brain,
            float now,
            bool hasBullets,
            DynamicBuffer<BulletElement> bullets,
            float3 pos,
            float3 velocity,
            TeamId team,
            float mapW,
            float mapH,
            out sbyte side)
        {
            if (now < brain.EvadeUntil && brain.EvadeSide != 0)
            {
                side = brain.EvadeSide;
                return true;
            }

            side = 0;
            if (!hasBullets || bullets.Length == 0)
            {
                brain.EvadeSide = 0;
                return false;
            }

            float bestT = EvadeHorizon;
            bool found = false;
            sbyte picked = brain.ApproachSide != 0 ? brain.ApproachSide : (sbyte)1;
            float scanSq = EvadeScan * EvadeScan;
            float hitSq = EvadeRadius * EvadeRadius;
            for (int i = 0; i < bullets.Length; i++)
            {
                BulletElement bullet = bullets[i];
                if ((TeamId)bullet.OwnerTeam == team)
                    continue;
                if (bullet.DamageFilter == BulletDamageFilter.AsteroidsOnly)
                    continue;

                float3 raw = bullet.Position - pos;
                float ax = math.abs(raw.x);
                float az = math.abs(raw.z);
                if (mapW > 1f && ax > mapW * 0.5f)
                    ax = mapW - ax;
                if (mapH > 1f && az > mapH * 0.5f)
                    az = mapH - az;
                if (ax * ax + az * az > scanSq)
                    continue;

                float3 relVel = bullet.Velocity - velocity;
                relVel.y = 0f;
                float speedSq = math.lengthsq(new float2(relVel.x, relVel.z));
                if (speedSq < 4f)
                    continue;

                float3 rel = ToroidalMapEcs.ShortestOffsetXZ(bullet.Position, pos, mapW, mapH);
                float t = math.dot(rel, relVel) / speedSq;
                if (t < 0f || t >= bestT)
                    continue;

                float3 closest = rel - relVel * t;
                closest.y = 0f;
                if (math.lengthsq(new float2(closest.x, closest.z)) > hitSq)
                    continue;

                float2 velFlat = new float2(relVel.x, relVel.z);
                float velLen = math.length(velFlat);
                if (velLen < 0.01f)
                    continue;
                float2 left = new float2(-velFlat.y, velFlat.x) / velLen;
                float lateral = math.dot(new float2(closest.x, closest.z), left);
                sbyte bulletSide;
                if (math.abs(lateral) < 0.2f)
                    bulletSide = brain.ApproachSide != 0
                        ? brain.ApproachSide
                        : (sbyte)((bullet.Sequence & 1u) == 0u ? 1 : -1);
                else
                    bulletSide = (sbyte)(lateral >= 0f ? 1 : -1);

                bestT = t;
                picked = bulletSide;
                found = true;
            }

            if (!found)
            {
                brain.EvadeSide = 0;
                return false;
            }

            brain.EvadeSide = picked;
            brain.EvadeUntil = now + EvadeLatchSeconds;
            side = picked;
            return true;
        }

        NativeList<PlanetSnap> GatherPlanets(EntityManager em)
        {
            using var entities = _planets.ToEntityArray(Allocator.Temp);
            using var states = _planets.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var transforms = _planets.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            float referenceHomeScale = 1f;
            for (int i = 0; i < entities.Length; i++)
            {
                if (!states[i].IsHomePlanet)
                    continue;
                referenceHomeScale = math.max(0.5f, transforms[i].Scale);
                break;
            }

            var list = new NativeList<PlanetSnap>(entities.Length, Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                float bonus = 0f;
                if (em.HasComponent<PlanetGrowthState>(entities[i]))
                    bonus = em.GetComponentData<PlanetGrowthState>(entities[i]).ConnectionBonusFraction;
                float scale = math.max(0.5f, transforms[i].Scale);
                int maxPop = PlanetPopulationMath.GetEffectiveMaxPopulation(
                    scale, states[i].PlanetLevel, bonus);
                int half = math.max(1, maxPop / 2);
                list.Add(new PlanetSnap
                {
                    Entity = entities[i],
                    PlanetId = states[i].PlanetId,
                    Ownership = states[i].Ownership,
                    Position = transforms[i].Position,
                    Scale = scale,
                    Level = states[i].PlanetLevel,
                    Population = states[i].Population,
                    HalfPopulation = half,
                    MaxPopulation = maxPop,
                    IsHome = (byte)(states[i].IsHomePlanet ? 1 : 0),
                    CurrentGems = states[i].CurrentGems,
                    ReferenceHomeScale = referenceHomeScale,
                    CurrentShield = em.HasComponent<PlanetGemMoonState>(entities[i])
                        ? em.GetComponentData<PlanetGemMoonState>(entities[i]).CurrentShield
                        : 0f,
                });
            }

            return list;
        }

        /// <summary>
        /// Distance from the ship's pivot to the farthest corner of its collider. 0 before the
        /// collider is built.
        /// </summary>
        static float MeasureHullReach(EntityManager em, Entity ship, in LocalTransform transform)
        {
            if (!em.HasComponent<PhysicsCollider>(ship) ||
                !ShipPhysicsDriveLogic.TryGetHullOrbitBox(
                    em.GetComponentData<PhysicsCollider>(ship), transform,
                    out float3 center, out float2 half, out _))
                return 0f;
            return math.length(half) + math.distance(center.xz, transform.Position.xz);
        }

        NativeList<ShipSnap> GatherShips(EntityManager em)
        {
            using var states = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var transforms = _ships.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = _ships.ToEntityArray(Allocator.Temp);
            var list = new NativeList<ShipSnap>(entities.Length, Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                byte landed = 0;
                if (em.HasComponent<ShipMoonDockState>(entities[i]) &&
                    em.GetComponentData<ShipMoonDockState>(entities[i]).IsFullyLanded)
                    landed = 1;
                float3 velocity = float3.zero;
                if (em.HasComponent<ShipKinematics>(entities[i]))
                {
                    velocity = em.GetComponentData<ShipKinematics>(entities[i]).Velocity;
                    velocity.y = 0f;
                }
                byte commandable = (byte)(BotShipIds.IsBot(owners[i].NetworkId) ||
                                        em.HasComponent<TheatricalAutopilotTag>(entities[i])
                    ? 1
                    : 0);
                int capturePlanet = 0;
                byte fundingTurret = 0;
                int fundPlanetId = 0;
                byte fundSlot = 0;
                if (em.HasComponent<BotShipBrain>(entities[i]))
                {
                    BotShipBrain mate = em.GetComponentData<BotShipBrain>(entities[i]);
                    if (commandable != 0 && mate.SeekTroops != 0)
                        capturePlanet = mate.CapturePlanetId;
                    if (mate.Task == BotTaskKind.FundTurret)
                    {
                        fundingTurret = 1;
                        fundPlanetId = mate.GoalPlanetId;
                        fundSlot = mate.TurretSlot;
                    }
                }

                // Orbit lock and unload latch feed Defend. Same ship query — not a second gather.
                int orbitPlanetId = 0;
                byte orbitLocked = 0;
                byte unloadLatched = 0;
                if (em.HasComponent<ShipOrbitState>(entities[i]))
                {
                    ShipOrbitState orbit = em.GetComponentData<ShipOrbitState>(entities[i]);
                    if (orbit.OrbitLocked && orbit.OrbitPlanetId != 0)
                    {
                        orbitLocked = 1;
                        orbitPlanetId = orbit.OrbitPlanetId;
                    }
                }

                if (orbitLocked != 0 && em.HasComponent<ShipPeopleTransferState>(entities[i]))
                {
                    ShipPeopleTransferState transfer = em.GetComponentData<ShipPeopleTransferState>(entities[i]);
                    if (transfer.TransferDirection == PeopleTransferDirection.Unload)
                        unloadLatched = 1;
                }

                list.Add(new ShipSnap
                {
                    NetworkId = owners[i].NetworkId,
                    Team = states[i].Team,
                    Position = transforms[i].Position,
                    Velocity = velocity,
                    HullReach = MeasureHullReach(em, entities[i], transforms[i]),
                    IsTitan = (byte)(IsAlreadyTitan(em, entities[i]) ? 1 : 0),
                    Dead = (byte)(states[i].IsDead || states[i].AwaitingTeamSelection ? 1 : 0),
                    Landed = landed,
                    PeopleCapacity = states[i].PeopleCapacity,
                    ShipLevel = states[i].ShipLevel,
                    CurrentPeople = states[i].CurrentPeople,
                    OrbitPlanetId = orbitPlanetId,
                    OrbitLocked = orbitLocked,
                    UnloadLatched = unloadLatched,
                    CapturePlanetId = capturePlanet,
                    Commandable = commandable,
                    FundingTurret = fundingTurret,
                    FundPlanetId = fundPlanetId,
                    FundSlot = fundSlot,
                });
            }

            return list;
        }

        void RefreshAsteroidHash(float mapW, float mapH)
        {
            if (_asteroidHash.IsCreated)
                _asteroidHash.Dispose();

            using var states = _rocks.ToComponentDataArray<AsteroidState>(Allocator.Temp);
            using var transforms = _rocks.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var rockEntities = _rocks.ToEntityArray(Allocator.Temp);
            _asteroidHash = BulletObstacleSpatialHash.Create(mapW, mapH, states.Length, Allocator.Persistent);
            _mineRocks.Clear();
            for (int i = 0; i < states.Length; i++)
            {
                if (!states[i].IsAliveForCombat)
                    continue;

                float scale = math.max(0.1f, transforms[i].Scale);
                float sweep = BulletCollision.AsteroidHitRadiusForSweep(scale, 1f);
                // Entity lets a later tick read live health for one blocker without
                // rebuilding this hash. Positions are static between decision scans.
                _asteroidHash.Insert(new BulletObstacleEntry
                {
                    Entity = i < rockEntities.Length ? rockEntities[i] : Entity.Null,
                    Position = transforms[i].Position,
                    Radius = sweep,
                    Kind = BulletObstacleKind.Asteroid,
                });

                if (TryMineSnap(states[i], transforms[i], out RockSnap rock))
                    _mineRocks.Add(rock);
            }
        }

        /// <summary>
        /// Gem-bearing rocks only. Used between decision scans so a destroyed mine
        /// target is noticed on the next tick. Does not rebuild the bullet hash.
        /// </summary>
        void RefreshMineRocks()
        {
            using var states = _rocks.ToComponentDataArray<AsteroidState>(Allocator.Temp);
            using var transforms = _rocks.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            _mineRocks.Clear();
            for (int i = 0; i < states.Length; i++)
            {
                if (TryMineSnap(states[i], transforms[i], out RockSnap rock))
                    _mineRocks.Add(rock);
            }
        }

        /// <summary>
        /// Drawn mesh puffs past the physics sphere. The stop radius sits outside that puff.
        /// </summary>
        static bool TryMineSnap(in AsteroidState state, in LocalTransform transform, out RockSnap rock)
        {
            rock = default;
            if (!state.IsAliveForCombat || state.RemainingGems <= 0.01f)
                return false;

            float scale = math.max(0.1f, transform.Scale);
            float visual = scale * (BodyCollisionMath.AsteroidMeshBaseRadius +
                                    BodyCollisionMath.AsteroidVisualDisplacementLocal);
            rock = new RockSnap
            {
                Position = transform.Position,
                Radius = visual + MineSurfaceGap,
            };
            return true;
        }

        /// <summary>
        /// One shared gem hash for this tick. TempJob so it can outlive the scratch
        /// lists (Temp is a stack). Caller disposes before <c>OnUpdate</c> returns.
        /// </summary>
        GemSpatialHash BuildGemHash(float mapW, float mapH)
        {
            using var states = _gems.ToComponentDataArray<GemState>(Allocator.Temp);
            using var transforms = _gems.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var motions = _gems.ToComponentDataArray<GemMotionState>(Allocator.Temp);
            var entities = new NativeList<Entity>(states.Length, Allocator.Temp);
            var poses = new NativeList<LocalTransform>(states.Length, Allocator.Temp);
            var liveMotions = new NativeList<GemMotionState>(states.Length, Allocator.Temp);
            var source = _gems.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].IsConsumed || states[i].Value <= 0.01f)
                    continue;
                entities.Add(source[i]);
                poses.Add(transforms[i]);
                liveMotions.Add(motions[i]);
            }

            source.Dispose();
            GemSpatialHash hash = GemSpatialHash.Build(
                entities.AsArray(), poses.AsArray(), default, liveMotions.AsArray(),
                mapW, mapH, Allocator.TempJob);
            liveMotions.Dispose();
            poses.Dispose();
            entities.Dispose();
            return hash;
        }

        /// <summary>
        /// True when the current mine goal is still a gem-bearing rock.
        /// A rock already inside <see cref="MineShotReach"/> is kept so a dodge
        /// beside it does not swap targets. Otherwise the closest rock replaces
        /// it, and the stop radius is refreshed from that rock.
        /// </summary>
        static bool TryKeepMineRock(
            ref BotShipBrain brain,
            NativeArray<RockSnap> rocks,
            float3 pos,
            float mapW,
            float mapH)
        {
            if (brain.Task != BotTaskKind.Mine)
                return false;
            if (!rocks.IsCreated || rocks.Length == 0)
                return false;

            const float matchRadius = 2f;
            float matchBest = matchRadius;
            RockSnap kept = default;
            bool foundKept = false;
            float nearBest = float.MaxValue;
            RockSnap nearest = default;
            bool foundNear = false;
            for (int i = 0; i < rocks.Length; i++)
            {
                RockSnap rock = rocks[i];
                float fromGoal = ToroidalMapEcs.ToroidalDistance(brain.Goal, rock.Position, mapW, mapH);
                if (fromGoal <= matchBest)
                {
                    matchBest = fromGoal;
                    kept = rock;
                    foundKept = true;
                }

                float fromShip = ToroidalMapEcs.ToroidalDistance(pos, rock.Position, mapW, mapH);
                if (fromShip < nearBest)
                {
                    nearBest = fromShip;
                    nearest = rock;
                    foundNear = true;
                }
            }

            if (!foundKept)
                return false;

            float keptDist = ToroidalMapEcs.ToroidalDistance(pos, kept.Position, mapW, mapH);
            float stop = math.max(2f, kept.Radius);
            // Still closing, and another rock is nearer. That nearer rock is the
            // one the hull gets stuck behind when the goal stays on the far one.
            if (foundNear && keptDist > stop + MineShotReach && nearBest + 0.75f < keptDist)
            {
                SetMine(ref brain, nearest);
                brain.ThrustHeld = 1;
                return true;
            }

            SetMine(ref brain, kept);
            return true;
        }

        /// <summary>
        /// Rock is already gone. Chase this wreck's gems, then the next rock.
        /// Runs every tick so the hull does not wait out <see cref="DecisionInterval"/>
        /// parked on the old stop radius.
        /// </summary>
        static void TickLoot(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<RockSnap> rocks,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            BotTaskKind before = brain.Task;
            if (TryCollectBurst(
                    ref brain, ship, networkId, pos, gems, nearby, seen, mapW, mapH, em, claimNow))
            {
                if (brain.Task != before)
                    brain.ThrustHeld = 1;
                return;
            }

            // Hold is full enough that the next scan will deposit. Don't peel off to a new rock.
            if (ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity * DepositFill)
                return;

            if (!TryNearestRock(rocks, pos, mapW, mapH, out RockSnap rock))
                return;

            SetMine(ref brain, rock);
            if (brain.Task != before)
                brain.ThrustHeld = 1;
        }

        /// <summary>
        /// After a ship dies, scoop cargo gems already spilled within
        /// <see cref="WreckGemRadius"/> of that wreck. Search is around the wreck,
        /// not the hull, so a kill from gun range still counts. Distances are
        /// toroidal; <paramref name="mapW"/> and <paramref name="mapH"/> come from
        /// <see cref="MapStateSingleton"/>.
        /// </summary>
        static bool TryCollectKillWreck(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            float3 wreck,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            if (ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity - 0.5f)
                return false;
            if (!gems.IsCreated || gems.Count == 0 || !nearby.IsCreated || !seen.IsCreated)
                return false;
            if (!TryNearestGem(
                    gems, wreck, pos, networkId, nearby, seen, mapW, mapH, em, claimNow, out float3 gem))
                return false;

            brain.GoalNetworkId = 0;
            brain.TheatricalHunt = 0;
            SetCollect(ref brain, gem, wreck);
            return true;
        }

        /// <summary>
        /// After the mine target is gone, scoop loose gems within <see cref="WreckGemRadius"/>
        /// of that rock. The search is around the wreck, not the hull, so a kill from
        /// <see cref="MineShotReach"/> still counts. A gem reserved for another ship, or
        /// already tractored by one, is left alone. The same crystal is kept until it
        /// is scooped or leaves the wreck.
        /// Ship kills use <see cref="TryCollectKillWreck"/> with the same radius.
        /// </summary>
        static bool TryCollectBurst(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            in GemSpatialHash gems,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow)
        {
            bool gathering = brain.Task == BotTaskKind.Collect;
            bool wreck = brain.Task == BotTaskKind.Mine;
            if (!gathering && !wreck)
                return false;
            if (ship.GemCapacity > 1f && ship.CurrentGems >= ship.GemCapacity - 0.5f)
                return false;
            if (!gems.IsCreated || gems.Count == 0 || !nearby.IsCreated || !seen.IsCreated)
                return false;

            float3 origin = gathering ? brain.CollectOrigin : brain.Goal;
            if (gathering &&
                TryGemNear(
                    gems, brain.Goal, GemStickRadius, networkId, nearby, seen, mapW, mapH,
                    em, claimNow, out float3 kept) &&
                ToroidalMapEcs.ToroidalDistance(origin, kept, mapW, mapH) <= WreckGemRadius)
            {
                SetCollect(ref brain, kept, origin);
                return true;
            }

            if (!TryNearestGem(
                    gems, origin, pos, networkId, nearby, seen, mapW, mapH, em, claimNow, out float3 gem))
                return false;

            SetCollect(ref brain, gem, origin);
            return true;
        }

        static bool TryGemNear(
            in GemSpatialHash gems,
            float3 goal,
            float radius,
            int networkId,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            out float3 match)
        {
            match = default;
            gems.GatherNearby(goal, radius, nearby, seen);
            float best = radius;
            bool found = false;
            for (int n = 0; n < nearby.Length; n++)
            {
                GemSpatialEntry gem = gems.Entries[nearby[n]];
                if (SkipLootGem(em, gem, networkId, claimNow))
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(goal, gem.Position, mapW, mapH);
                if (dist > best)
                    continue;
                best = dist;
                match = gem.Position;
                found = true;
            }

            return found;
        }

        static bool TryNearestGem(
            in GemSpatialHash gems,
            float3 origin,
            float3 pos,
            int networkId,
            NativeList<int> nearby,
            NativeHashSet<int> seen,
            float mapW,
            float mapH,
            EntityManager em,
            float claimNow,
            out float3 match)
        {
            match = default;
            gems.GatherNearby(origin, WreckGemRadius, nearby, seen);
            float best = float.MaxValue;
            bool found = false;
            for (int n = 0; n < nearby.Length; n++)
            {
                GemSpatialEntry gem = gems.Entries[nearby[n]];
                if (SkipLootGem(em, gem, networkId, claimNow))
                    continue;
                if (ToroidalMapEcs.ToroidalDistance(origin, gem.Position, mapW, mapH) > WreckGemRadius)
                    continue;
                float fromShip = ToroidalMapEcs.ToroidalDistance(pos, gem.Position, mapW, mapH);
                if (fromShip >= best)
                    continue;
                best = fromShip;
                match = gem.Position;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// True when this hull should not fly to the crystal: another ship already has
        /// the tractor, or first-dibs / a self-spill block would reject the pickup.
        /// Chasing those is what left the bot sitting on a gem it could not take.
        /// </summary>
        static bool SkipLootGem(EntityManager em, in GemSpatialEntry gem, int networkId, float claimNow)
        {
            if (gem.TractorShipId != 0 && gem.TractorShipId != networkId)
                return true;
            if (networkId <= 0 || !em.Exists(gem.Entity) || !em.HasComponent<GemState>(gem.Entity))
                return true;
            return GemSelfPickupBlock.IsPickupBlockedForShip(
                em.GetComponentData<GemState>(gem.Entity), networkId, claimNow);
        }

        static bool TryRockAt(
            NativeArray<RockSnap> rocks,
            float3 goal,
            float mapW,
            float mapH,
            out RockSnap match)
        {
            match = default;
            if (!rocks.IsCreated || rocks.Length == 0)
                return false;

            // The goal is the rock position stored on the last decision. Asteroids do not move.
            const float matchRadius = 2f;
            float best = matchRadius;
            bool found = false;
            for (int i = 0; i < rocks.Length; i++)
            {
                float dist = ToroidalMapEcs.ToroidalDistance(goal, rocks[i].Position, mapW, mapH);
                if (dist > best)
                    continue;
                best = dist;
                match = rocks[i];
                found = true;
            }

            return found;
        }

        static bool TryNearestRock(
            NativeArray<RockSnap> rocks,
            float3 from,
            float mapW,
            float mapH,
            out RockSnap best)
        {
            best = default;
            if (!rocks.IsCreated || rocks.Length == 0)
                return false;

            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < rocks.Length; i++)
            {
                float dist = ToroidalMapEcs.ToroidalDistance(from, rocks[i].Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = rocks[i];
                found = true;
            }

            return found;
        }

        /// <summary>
        /// True when the mine rock is close enough to shoot. <paramref name="centerDist"/>
        /// is the toroidal distance to the rock center. <paramref name="goalRadius"/> is
        /// <see cref="BotShipBrain.GoalRadius"/> (visual body plus <see cref="MineSurfaceGap"/>).
        /// <paramref name="gunRange"/> is <see cref="ShipWeaponConfig.BulletMaxDistance"/>.
        /// The hull also opens fire inside <see cref="MineShotReach"/> of the stop radius,
        /// so a short-range gun still mines the rock it has already closed on.
        /// </summary>
        static bool MineTargetInRange(float centerDist, float goalRadius, float gunRange)
        {
            float stop = math.max(2f, goalRadius);
            if (centerDist <= stop + MineShotReach)
                return true;
            float body = math.max(0f, goalRadius - MineSurfaceGap);
            return centerDist - body <= math.max(0.5f, gunRange);
        }

        static bool TryNearestEnemy(
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            float range,
            float mapW,
            float mapH,
            out ShipSnap best,
            int skipNetworkId = 0)
        {
            best = default;
            float bestDist = range;
            bool found = false;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (other.Dead != 0 || other.Landed != 0)
                    continue;
                if (other.NetworkId == selfId || other.Team == TeamId.None || other.Team == team)
                    continue;
                // AI ships keep their team's word: no picking fights with a truce partner.
                if (TeamTruces.AtPeaceOnServer(other.Team, team))
                    continue;
                if (skipNetworkId != 0 && other.NetworkId == skipNetworkId)
                    continue;
                float dist = EnemyDistance(from, other, mapW, mapH);
                if (dist > bestDist)
                    continue;
                bestDist = dist;
                best = other;
                found = true;
            }

            return found;
        }

        static bool TryShip(NativeArray<ShipSnap> ships, int networkId, out ShipSnap ship)
        {
            for (int i = 0; i < ships.Length; i++)
            {
                if (ships[i].NetworkId != networkId)
                    continue;
                ship = ships[i];
                return true;
            }

            ship = default;
            return false;
        }

        static bool TryShipPosition(NativeArray<ShipSnap> ships, int networkId, out float3 position)
        {
            if (TryShip(ships, networkId, out ShipSnap ship) && ship.Dead == 0)
            {
                position = ship.Position;
                return true;
            }

            position = default;
            return false;
        }

        static bool TryPlanet(NativeArray<PlanetSnap> planets, int planetId, out PlanetSnap planet)
        {
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].PlanetId != planetId)
                    continue;
                planet = planets[i];
                return true;
            }

            planet = default;
            return false;
        }

        static bool TryHome(NativeArray<PlanetSnap> planets, TeamId team, out PlanetSnap home)
        {
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].IsHome == 0 || planets[i].Ownership != team)
                    continue;
                home = planets[i];
                return true;
            }

            home = default;
            return false;
        }

        /// <summary>Forgets the capture this hull was working on. Troops already aboard stay aboard.</summary>
        internal static void ClearCapture(ref BotShipBrain brain)
        {
            brain.SeekTroops = 0;
            brain.CapturePlanetId = 0;
            brain.CapturePeopleNeeded = 0;
            brain.DeliverTroops = 0;
            brain.PausePartialLoad = 0;
        }

        /// <summary>
        /// Autonomous capture loads this hull's share, then flies there and unloads.
        /// A commander order (<paramref name="orderedTransport"/>) does the same for
        /// <paramref name="forcedPlanetId"/>, but a ship with troops aboard skips the pickup
        /// and goes there at once.
        /// Distances are toroidal on the map size from
        /// <see cref="ToroidalMapEcs.TryGetMapSize"/> (passed in as <paramref name="mapW"/>
        /// and <paramref name="mapH"/>).
        /// </summary>
        static bool AdvanceTroops(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            int inbound,
            bool orderedTransport,
            int forcedPlanetId)
        {
            int forced = orderedTransport ? forcedPlanetId : 0;
            return TryCommitCapture(
                ref brain, ship, networkId, pos, planets, ships, mapW, mapH, inbound, forced);
        }

        static bool TryCommitCapture(
            ref BotShipBrain brain,
            in ShipState ship,
            int networkId,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float mapW,
            float mapH,
            int inbound,
            int forcedPlanetId)
        {
            // --- A truce started with the owner ---
            // Nobody can land troops on an ally. Forget that planet, or the ship would sit in its ring
            // with a full hold until the truce is over. The troops stay aboard for the next target.
            if (brain.CapturePlanetId != 0 &&
                TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap allied) &&
                TeamTruces.AtPeaceOnServer(allied.Ownership, ship.Team))
                ClearCapture(ref brain);

            // Just captured, or still sitting on a friendly world under the buffer.
            // Keep unloading until the planet reaches 49% so the 50% load line does
            // not pick the same crew back up.
            if ((brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                brain.CapturePlanetId != 0 &&
                (forcedPlanetId == 0 || forcedPlanetId == brain.CapturePlanetId) &&
                TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap reinforcing) &&
                reinforcing.Ownership == ship.Team &&
                ship.CurrentPeople > 0 &&
                PlanetPopulationMath.NeedsFriendlyGarrison(
                    reinforcing.Population, reinforcing.MaxPopulation))
            {
                brain.SeekTroops = 1;
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, reinforcing);
                return true;
            }

            // The launch quota was already met. Do not apply it again. The ship
            // debits a sphere on dispatch, before that sphere lands, so CurrentPeople
            // falls under pop+2 after the first launch and the old check flew home
            // with the rest of the hold. Stay until the hold is empty. Capture
            // (ownership flip) is handled above and tops the planet up to 49%.
            if ((brain.Task == BotTaskKind.UnloadTroops || brain.DeliverTroops != 0) &&
                brain.CapturePlanetId != 0 &&
                (forcedPlanetId == 0 || forcedPlanetId == brain.CapturePlanetId) &&
                TryPlanet(planets, brain.CapturePlanetId, out PlanetSnap dropping) &&
                dropping.Ownership != ship.Team &&
                dropping.Population > 0 &&
                ship.CurrentPeople > 0)
            {
                brain.SeekTroops = 1;
                brain.CapturePeopleNeeded = CaptureQuota(dropping, ship.PeopleCapacity);
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, dropping);
                return true;
            }

            // A Comms Matrix Capture names the world. A ship with troops aboard flies there
            // now and does not detour to fill its hold. An empty one picks up troops first.
            // Neither waits for the fleet to afford the garrison. The commander decided that.
            if (forcedPlanetId != 0)
                return BeginOrderedCapture(
                    ref brain, ship, pos, planets, mapW, mapH, inbound, forcedPlanetId);

            // The program has this ship upgrading. Do not start another capture. A
            // commander transport names a planet and is allowed through.
            if (brain.FundBeforeCapture != 0 && forcedPlanetId == 0)
                return false;

            if (ship.PeopleCapacity <= 0)
                return false;

            if (!TryPickCaptureTarget(
                    planets, ships, pos, ship.Team, networkId, ship.PeopleCapacity,
                    ship.CurrentPeople, inbound, mapW, mapH,
                    brain.CapturePlanetId, forcedPlanetId,
                    out PlanetSnap target, out int needed))
                return false;

            return BeginCaptureTrip(
                ref brain, ship, pos, planets, mapW, mapH, inbound, in target, needed);
        }

        /// <summary>
        /// Commander capture of <paramref name="planetId"/>. A ship with troops aboard goes there and
        /// drops them. An empty ship first loads at the nearest friendly planet that can spare troops,
        /// the same way it does for a capture of its own. After the drop it is empty again, so it
        /// fetches the next load. A friendly world is reinforced only while it still needs the 49%
        /// garrison, and nobody loads troops for that.
        /// </summary>
        static bool BeginOrderedCapture(
            ref BotShipBrain brain,
            in ShipState ship,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            float mapW,
            float mapH,
            int inbound,
            int planetId)
        {
            if (!TryPlanet(planets, planetId, out PlanetSnap ordered) ||
                TeamTruces.AtPeaceOnServer(ordered.Ownership, ship.Team))
                return false;

            bool hostile = ordered.Ownership != ship.Team;
            bool reinforce = ordered.Ownership == ship.Team &&
                PlanetPopulationMath.NeedsFriendlyGarrison(
                    ordered.Population, ordered.MaxPopulation);
            if (!hostile && !reinforce)
                return false;

            // --- Empty, or still filling up for this planet ---
            // The first few troops aboard must not end the pickup, so a load that has begun goes on.
            bool filling = brain.SeekTroops != 0 && brain.DeliverTroops == 0 &&
                           brain.CapturePlanetId == ordered.PlanetId;
            if (hostile && ship.PeopleCapacity > 0 && (ship.CurrentPeople <= 0 || filling))
            {
                int needed = CaptureQuota(ordered, ship.PeopleCapacity);
                int readyCrew = math.min(needed, (int)math.ceil(ship.PeopleCapacity * OrderTroopFill));
                return BeginCaptureTrip(
                    ref brain, ship, pos, planets, mapW, mapH, inbound, in ordered, needed, readyCrew);
            }

            // --- Troops aboard: go now ---
            if (ship.CurrentPeople <= 0)
                return false;

            brain.SeekTroops = 1;
            brain.CapturePlanetId = ordered.PlanetId;
            brain.CapturePeopleNeeded = math.max(1, ship.CurrentPeople);
            brain.PausePartialLoad = 0;
            SetPlanet(ref brain, BotTaskKind.UnloadTroops, ordered);
            return true;
        }

        /// <summary>
        /// Planet a Capture sentence named. A planet chip or a Here click on a disc
        /// already stores <see cref="BotTeamOrder.PlanetId"/>. A bare Here ping uses
        /// the world whose orbit ring contains that point. Distances are toroidal;
        /// <paramref name="mapW"/> and <paramref name="mapH"/> come from
        /// <see cref="MapStateSingleton"/>.
        /// </summary>
        static int CaptureOrderPlanetId(
            in BotTeamOrder order,
            NativeArray<PlanetSnap> planets,
            float mapW,
            float mapH)
        {
            if (order.PlanetId != 0)
                return order.PlanetId;
            if (order.HasWaypoint == 0)
                return 0;

            float3 ping = order.Waypoint;
            int bestId = 0;
            float bestDist = float.MaxValue;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                PlanetOrbitMath.GetRingRadiiWorld(
                    math.max(0.25f, planet.Scale), planet.Level, out _, out float outer, out _);
                float dist = ToroidalMapEcs.ToroidalDistance(ping, planet.Position, mapW, mapH);
                if (dist > outer + 2f || dist >= bestDist)
                    continue;
                bestDist = dist;
                bestId = planet.PlanetId;
            }

            return bestId;
        }

        /// <summary>
        /// People who must be aboard before the hull may leave for <paramref name="target"/>.
        /// One ship that can zero the garrison waits for two extra bodies when the hold
        /// has room. A shared capture fills this hold and leaves the rest to teammates.
        /// </summary>
        static int CaptureQuota(in PlanetSnap target, int capacity)
        {
            int pop = math.max(1, target.Population);
            if (capacity <= 0)
                return pop;
            if (capacity < pop)
                return capacity;
            return math.min(capacity, pop + 2);
        }

        /// <summary>
        /// Point the hull at a friendly surplus world until the hold is full, then at
        /// the enemy ring. Leave a loading ring when the hold is full, or when that
        /// planet's surplus can no longer fill one sphere (ship level × planet level).
        /// The next stop is the nearest friendly world in capture range that still can. A sphere still
        /// in flight seats before either departure. With no full sphere left anywhere,
        /// the hull trickles down to the 50% reserve, then delivers a partial crew.
        /// <para>
        /// <paramref name="readyCrew"/> is for commander orders, and 0 for a ship's own captures. A ship
        /// with that many troops aboard leaves as soon as its planet cannot fill the rest of the hold.
        /// With fewer it waits for the planets to refill, instead of crossing the map with a handful.
        /// </para>
        /// </summary>
        static bool BeginCaptureTrip(
            ref BotShipBrain brain,
            in ShipState ship,
            float3 pos,
            NativeArray<PlanetSnap> planets,
            float mapW,
            float mapH,
            int inbound,
            in PlanetSnap target,
            int needed,
            int readyCrew = 0)
        {
            int boarded = math.max(0, ship.CurrentPeople);
            int incoming = math.max(0, inbound);
            int capacity = math.max(0, ship.PeopleCapacity);
            int stickSource = brain.Task == BotTaskKind.LoadTroops ? brain.GoalPlanetId : 0;

            brain.SeekTroops = 1;
            brain.CapturePlanetId = target.PlanetId;
            // The bar to leave a loading world is a full hold, not the garrison quota.
            brain.CapturePeopleNeeded = math.max(1, capacity > 0 ? capacity : needed);

            int shipLevel = math.max(1, ship.ShipLevel);
            PlanetSnap loading = default;
            bool haveStick = stickSource != 0 &&
                TryPlanet(planets, stickSource, out loading) &&
                loading.Ownership == ship.Team;
            bool stickFullRate = haveStick && SuppliesAtFullRate(loading, shipLevel);
            // Nearest other friendly world that can still pack a full sphere.
            // Map size is the caller's MapStateSingleton. Declared up front: the &&
            // can skip the call, and the later hop still reads this snap.
            PlanetSnap nextFull = default;
            bool hopToFullRate = !stickFullRate &&
                TryNextFullRate(
                    planets, pos, ship.Team, shipLevel, mapW, mapH, stickSource, out nextFull);
            // An ordered ship with enough of a crew stays only while this planet can fill the
            // rest of its hold. Waiting for new troops to grow would keep the commander waiting too.
            bool crewReady = readyCrew > 0 && boarded >= readyCrew &&
                !(haveStick &&
                  loading.Population - loading.HalfPopulation >= capacity - boarded - incoming);
            // The nearest planet may be a small one with a handful to spare, while the capital
            // is full. An ordered ship that is still nearly empty goes where a whole crew waits.
            PlanetSnap supplier = default;
            bool toSupplier = readyCrew > 0 && boarded * 2 < readyCrew &&
                !(haveStick && loading.Population - loading.HalfPopulation >= readyCrew - boarded) &&
                TryNearestSupplier(planets, pos, ship.Team, readyCrew, mapW, mapH, out supplier);
            // Hold the next partial while spheres already in flight seat. Cleared
            // once this world can fill a sphere again, or once no other world can.
            // An ordered ship about to leave stops every launch. Otherwise there is always
            // one more sphere on its way, and the ship never gets to go.
            brain.PausePartialLoad = (byte)(crewReady || toSupplier ? 2 : hopToFullRate ? 1 : 0);

            // Launched transports have not locked into a seat yet. Thrust would end
            // the dwell and drop them. Stay on this ring until PeopleInTransit clears.
            // PausePartialLoad stops a new partial, so this wait ends and the hop runs.
            if (incoming > 0 && brain.Task == BotTaskKind.LoadTroops && brain.GoalPlanetId != 0)
                return true;

            bool holdFull = capacity > 0 && boarded >= capacity;
            if (holdFull || crewReady)
            {
                brain.PausePartialLoad = 0;
                brain.CapturePeopleNeeded = math.max(1, needed);
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, target);
                return true;
            }

            if (toSupplier)
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, supplier);
                return true;
            }

            // Surplus still covers one full sphere. Keep this world until the hold fills.
            if (stickFullRate)
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, loading);
                return true;
            }

            if (hopToFullRate)
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, nextFull);
                return true;
            }


            // No world left that can fill a sphere. Keep trickling above the 50% reserve.
            bool sourceDry = haveStick && loading.Population <= loading.HalfPopulation;
            if (!sourceDry && capacity > 0 &&
                TryLoadSource(planets, pos, ship.Team, mapW, mapH, stickSource, out PlanetSnap source))
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, source);
                return true;
            }

            // Reserve hit and the hold still has room. Next planet that can spare troops.
            if (TryNextSurplus(planets, pos, ship.Team, mapW, mapH, stickSource, out PlanetSnap next))
            {
                SetPlanet(ref brain, BotTaskKind.LoadTroops, next);
                return true;
            }

            // No world left above 50%. Deliver a partial crew. An empty hold stays
            // on the friendly ring until the reserve climbs again. So does an ordered ship
            // with too small a crew.
            if (boarded > 0 && readyCrew <= 0)
            {
                brain.CapturePeopleNeeded = math.max(1, needed);
                SetPlanet(ref brain, BotTaskKind.UnloadTroops, target);
                return true;
            }

            if (stickSource != 0 &&
                TryPlanet(planets, stickSource, out PlanetSnap stay) &&
                stay.Ownership == ship.Team)
            {
                if (brain.Task != BotTaskKind.LoadTroops || brain.GoalPlanetId != stay.PlanetId)
                    SetPlanet(ref brain, BotTaskKind.LoadTroops, stay);
                return true;
            }

            if (TryNearestFriendly(planets, pos, ship.Team, mapW, mapH, out PlanetSnap wait))
            {
                if (brain.Task != BotTaskKind.LoadTroops || brain.GoalPlanetId != wait.PlanetId)
                    SetPlanet(ref brain, BotTaskKind.LoadTroops, wait);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Jets stay off while this hull is in the ring it is unloading into and
        /// the hold still has people. A hostile world keeps the drop until it is
        /// captured. A world that just flipped keeps it until the 49% garrison line,
        /// so the 50% load reserve does not pick the same crew back up. Thrust
        /// would end the dwell. An ally's world takes no troops, so nothing holds the hull there.
        /// Map size is not used here.
        /// </summary>
        static bool HoldOrbitForTroopUnload(
            in BotShipBrain brain,
            in ShipState ship,
            bool inOrbit,
            int orbitPlanetId,
            NativeArray<PlanetSnap> planets)
        {
            if (!inOrbit || brain.Task != BotTaskKind.UnloadTroops)
                return false;
            if (orbitPlanetId == 0 || orbitPlanetId != brain.GoalPlanetId)
                return false;
            if (ship.CurrentPeople <= 0)
                return false;
            if (!TryPlanet(planets, orbitPlanetId, out PlanetSnap planet) ||
                TeamTruces.AtPeaceOnServer(planet.Ownership, ship.Team))
                return false;
            if (planet.Ownership != ship.Team)
                return true;
            return PlanetPopulationMath.NeedsFriendlyGarrison(planet.Population, planet.MaxPopulation);
        }

        /// <summary>
        /// Jets stay off while this task is still a load in the friendly ring and the
        /// hold is not yet full. A gun-range enemy changes the task to attack before
        /// this tick's input is built, so a fight is not held in the ring. People
        /// still in flight keep the jets off so they can lock into a seat while the
        /// task stays a load. Returns false once the goal is another planet (hold
        /// full, or this world can no longer pack a full sphere) so the hull can thrust.
        /// The orbit flag is the ring test. Map size is not used here.
        /// </summary>
        static bool HoldOrbitForTroopLoad(
            in BotShipBrain brain,
            in ShipState ship,
            bool inOrbit,
            int orbitPlanetId,
            int inbound,
            NativeArray<PlanetSnap> planets)
        {
            if (!inOrbit || brain.Task != BotTaskKind.LoadTroops)
                return false;
            if (orbitPlanetId == 0 || orbitPlanetId != brain.GoalPlanetId)
                return false;
            if (!TryPlanet(planets, orbitPlanetId, out PlanetSnap planet) ||
                planet.Ownership != ship.Team)
                return false;

            if (inbound > 0)
                return true;

            if (ship.PeopleCapacity > 0 && ship.CurrentPeople >= ship.PeopleCapacity)
                return false;

            // Still the load goal. Leaving for a world that can still pack a full
            // sphere changes GoalPlanetId first, which fails the match above and
            // lets the hull thrust. An empty hold with nowhere else to load keeps this ring.
            return true;
        }

        static bool TryPickCaptureTarget(
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            float3 from,
            TeamId team,
            int selfId,
            int capacity,
            int aboard,
            int inbound,
            float mapW,
            float mapH,
            int stickId,
            int forcedPlanetId,
            out PlanetSnap best,
            out int needed)
        {
            best = default;
            needed = 0;
            int surplus = FriendlySurplus(planets, team);
            if (forcedPlanetId != 0 &&
                TryPlanet(planets, forcedPlanetId, out PlanetSnap forced) &&
                CanAffordCapture(forced, ships, planets, team, selfId, inbound, surplus))
            {
                best = forced;
                needed = CaptureQuota(forced, capacity);
                return true;
            }

            // An empty hold joins the planet the most teammates are already hauling to.
            // A ship that already has people finishes the world it loaded for.
            if (aboard <= 0 &&
                TryTeamCapturePlanet(
                    planets, ships, team, selfId, inbound, surplus, out PlanetSnap grouped))
            {
                best = grouped;
                needed = CaptureQuota(grouped, capacity);
                return true;
            }

            if (stickId != 0 &&
                TryPlanet(planets, stickId, out PlanetSnap sticky) &&
                CanAffordCapture(sticky, ships, planets, team, selfId, inbound, surplus))
            {
                best = sticky;
                needed = CaptureQuota(sticky, capacity);
                return true;
            }

            if (aboard > 0 &&
                TryTeamCapturePlanet(
                    planets, ships, team, selfId, inbound, surplus, out PlanetSnap groupAfter))
            {
                best = groupAfter;
                needed = CaptureQuota(groupAfter, capacity);
                return true;
            }

            // 100 floor reaches the next world past a ~90 home separation. The cap
            // keeps a small map from treating the far side as nearby.
            float span = math.max(1f, math.min(mapW, mapH));
            float range = math.min(CaptureNearbyRange, math.max(100f, span * 0.34f));
            float bestDist = range;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (!CanAffordCapture(planet, ships, planets, team, selfId, inbound, surplus))
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist > range || dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            if (!found)
                return false;
            needed = CaptureQuota(best, capacity);
            return true;
        }

        /// <summary>
        /// Planet the most living teammates are already capturing. Ties take the lower
        /// planet id so two ships on the same tick pick the same world. Distances are
        /// not used here; the caller still rejects a world the fleet cannot carry.
        /// </summary>
        static bool TryTeamCapturePlanet(
            NativeArray<PlanetSnap> planets,
            NativeArray<ShipSnap> ships,
            TeamId team,
            int selfId,
            int inbound,
            int surplus,
            out PlanetSnap best)
        {
            best = default;
            int bestCount = 0;
            int bestPlanetId = int.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership == team || planet.Population <= 0)
                    continue;
                if (TeamTruces.AtPeaceOnServer(planet.Ownership, team))
                    continue;

                int count = 0;
                for (int s = 0; s < ships.Length; s++)
                {
                    ShipSnap mate = ships[s];
                    if (mate.NetworkId == selfId || mate.Dead != 0 || mate.Team != team)
                        continue;
                    if (mate.Commandable == 0 || mate.CapturePlanetId != planet.PlanetId)
                        continue;
                    count++;
                }

                if (count <= 0)
                    continue;
                if (!CanAffordCapture(planet, ships, planets, team, selfId, inbound, surplus))
                    continue;
                if (found && (count < bestCount || (count == bestCount && planet.PlanetId >= bestPlanetId)))
                    continue;

                found = true;
                bestCount = count;
                bestPlanetId = planet.PlanetId;
                best = planet;
            }

            return found;
        }

        static bool CanAffordCapture(
            in PlanetSnap planet,
            NativeArray<ShipSnap> ships,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int selfId,
            int inbound,
            int surplus)
        {
            if (planet.Ownership == team || planet.Population <= 0)
                return false;
            if (TeamTruces.AtPeaceOnServer(planet.Ownership, team))
                return false;
            int cap = TeamCaptureCapacity(ships, planets, team, planet.PlanetId, selfId);
            if (cap < planet.Population)
                return false;
            int pool = surplus + TeamTroopsAboard(
                ships, planets, team, planet.PlanetId, selfId, inbound);
            return pool >= planet.Population;
        }

        /// <summary>
        /// Hull level a teammate needs before its hold counts toward a shared capture.
        /// That is <see cref="ExpandLevel"/>, the level where <see cref="TryExpandCapture"/>
        /// lets it join, or home's level while home is still lower.
        /// </summary>
        static int ReadyLevelCap(NativeArray<PlanetSnap> planets, TeamId team)
        {
            if (!TryHome(planets, team, out PlanetSnap origin))
                return ExpandLevel;
            return math.min(ExpandLevel, math.max(1, origin.Level));
        }

        /// <summary>
        /// True when this bot's hold, or a theatrical autopilot hull's hold, can be
        /// sent at <paramref name="planetId"/>. A loaded haul to a different world
        /// is left to finish that delivery.
        /// </summary>
        static bool CountsForCapture(in ShipSnap other, TeamId team, int levelCap, int planetId, int selfId)
        {
            if (other.Dead != 0 || other.Team != team || other.Commandable == 0)
                return false;
            bool loadedElsewhere = other.CapturePlanetId != 0 &&
                                   other.CapturePlanetId != planetId &&
                                   other.CurrentPeople > 0;
            if (other.NetworkId == selfId)
                return !loadedElsewhere && (other.PeopleCapacity > 0 || other.CurrentPeople > 0);
            if (planetId != 0 && other.CapturePlanetId == planetId)
                return true;
            if (other.ShipLevel < levelCap || loadedElsewhere)
                return false;
            return true;
        }

        static int TeamCaptureCapacity(
            NativeArray<ShipSnap> ships,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int planetId,
            int selfId)
        {
            int levelCap = ReadyLevelCap(planets, team);
            int sum = 0;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (!CountsForCapture(other, team, levelCap, planetId, selfId))
                    continue;
                sum += math.max(0, other.PeopleCapacity);
            }

            return sum;
        }

        static int TeamTroopsAboard(
            NativeArray<ShipSnap> ships,
            NativeArray<PlanetSnap> planets,
            TeamId team,
            int planetId,
            int selfId,
            int inbound)
        {
            int levelCap = ReadyLevelCap(planets, team);
            int sum = 0;
            for (int i = 0; i < ships.Length; i++)
            {
                ShipSnap other = ships[i];
                if (!CountsForCapture(other, team, levelCap, planetId, selfId))
                    continue;
                sum += math.max(0, other.CurrentPeople);
                // People still in flight are off the planet and not in CurrentPeople yet.
                if (other.NetworkId == selfId)
                    sum += math.max(0, inbound);
            }

            return sum;
        }

        static int FriendlySurplus(NativeArray<PlanetSnap> planets, TeamId team)
        {
            int sum = 0;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership != team)
                    continue;
                int extra = planet.Population - planet.HalfPopulation;
                if (extra > 0)
                    sum += extra;
            }

            return sum;
        }

        static bool TryLoadSource(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            int stickPlanetId,
            out PlanetSnap best)
        {
            if (stickPlanetId != 0 &&
                TryPlanet(planets, stickPlanetId, out PlanetSnap stick) &&
                stick.Ownership == team &&
                stick.Population > stick.HalfPopulation)
            {
                best = stick;
                return true;
            }

            return TryFriendlySurplus(planets, from, team, mapW, mapH, out best);
        }

        /// <summary>
        /// True when surplus above the 50% reserve still covers one full load sphere.
        /// That sphere is <c>shipLevel × planetLevel</c>, the same pack
        /// <see cref="PeopleTransportMath.GetTransferChunk"/> dispatches. Below it the
        /// planet can only send a partial, which is the slow rate.
        /// </summary>
        static bool SuppliesAtFullRate(in PlanetSnap planet, int shipLevel)
        {
            int chunk = PeopleTransportMath.GetTransferChunk(shipLevel, planet.Level);
            return planet.Population - planet.HalfPopulation >= chunk;
        }

        /// <summary>
        /// Nearest friendly world that can still pack a full sphere for
        /// <paramref name="shipLevel"/>, within the same nearby reach capture
        /// uses, skipping <paramref name="excludePlanetId"/> (the planet that
        /// just dropped under that rate). Distance is toroidal on the map size
        /// from <see cref="ToroidalMapEcs.TryGetMapSize"/>.
        /// </summary>
        static bool TryNextFullRate(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            int shipLevel,
            float mapW,
            float mapH,
            int excludePlanetId,
            out PlanetSnap best)
        {
            best = default;
            float span = math.max(1f, math.min(mapW, mapH));
            float range = math.min(CaptureNearbyRange, math.max(100f, span * 0.34f));
            float bestDist = range;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.PlanetId == excludePlanetId || planet.Ownership != team)
                    continue;
                if (!SuppliesAtFullRate(planet, shipLevel))
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist > range || dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Nearest friendly planet that can spare <paramref name="crew"/> troops right now, at any
        /// distance. Only commander orders use it. False when no planet has that many.
        /// </summary>
        static bool TryNearestSupplier(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            int crew,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            best = default;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.Ownership != team || planet.Population - planet.HalfPopulation < crew)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Nearest friendly world still above its 50% reserve, skipping
        /// <paramref name="excludePlanetId"/> (the planet that just hit the line).
        /// </summary>
        static bool TryNextSurplus(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            int excludePlanetId,
            out PlanetSnap best)
        {
            best = default;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                if (planet.PlanetId == excludePlanetId || planet.Ownership != team)
                    continue;
                if (planet.Population <= planet.HalfPopulation)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }

        static bool TryNearestFriendly(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            return TryNearestPlanet(planets, from, team, mapW, mapH, friendly: true, surplusOnly: false, out best);
        }

        static bool TryNearestHostile(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            return TryNearestPlanet(planets, from, team, mapW, mapH, friendly: false, surplusOnly: false, out best);
        }

        static bool TryFriendlySurplus(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            out PlanetSnap best)
        {
            return TryNearestPlanet(planets, from, team, mapW, mapH, friendly: true, surplusOnly: true, out best);
        }

        static bool TryNearestPlanet(
            NativeArray<PlanetSnap> planets,
            float3 from,
            TeamId team,
            float mapW,
            float mapH,
            bool friendly,
            bool surplusOnly,
            out PlanetSnap best)
        {
            best = default;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetSnap planet = planets[i];
                bool isFriend = planet.Ownership == team;
                if (friendly != isFriend)
                    continue;
                if (surplusOnly && planet.Population <= planet.HalfPopulation)
                    continue;
                float dist = ToroidalMapEcs.ToroidalDistance(from, planet.Position, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                best = planet;
                found = true;
            }

            return found;
        }
    }
}

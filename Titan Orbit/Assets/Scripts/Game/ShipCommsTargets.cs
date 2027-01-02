using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Mathematics;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Works out which planet, ship or rock a Comms Matrix sentence is about.
    /// <para>
    /// [TITAN-ORBIT] This is what makes one word a full order. "Defend" alone picks the planet that is
    /// under attack, "Upgrade" picks the planet that needs the fewest gems, and so on. A leader in a
    /// fight has no time to look for the right planet, and AI ships need an exact one.
    /// </para>
    /// The player's own choice always wins: a click on the map first, then the planet under the mouse,
    /// and only then a pick from the rules below. Client only. The server checks the result again.
    /// </summary>
    public static class ShipCommsTargets
    {
        /// <summary>How far the mouse may be from a planet's edge and still count as pointing at it.</summary>
        const float PointerSlack = 1.15f;

        /// <summary>
        /// Score steps for <see cref="TryPickPlanet"/>. The lowest score wins, and each step is far
        /// larger than any distance on the map, so it always beats "a bit closer".
        /// </summary>
        const float BigStep = 1e5f;

        /// <summary>Planet ids of this match. Kept between calls so the search makes no garbage.</summary>
        static readonly List<int> s_PlanetIds = new List<int>(64);

        /// <summary>Nearest enemy ships, filled by the ship search.</summary>
        static readonly int[] s_Ships = new int[8];

        /// <summary>Team each ship had when it was last in view. Key: network id.</summary>
        static readonly Dictionary<int, TeamId> s_LastTeam = new Dictionary<int, TeamId>(64);

        // --- Fill in a sentence ---

        /// <summary>
        /// Adds the ship and the place to a sentence. A place that is already in it was clicked by the
        /// player and stays.
        /// </summary>
        /// <param name="message">Sentence with its words, speaker and any clicked place.</param>
        /// <param name="meaning">What those words mean.</param>
        /// <param name="team">Speaker's team.</param>
        public static void Bind(ref ShipCommsInbox.Callout message, in ShipCommsMeaning meaning, TeamId team)
        {
            Vector3 aim = Aim(message.NetworkId);
            message.YouNetworkId = PickShip(in message, in meaning, team, aim);

            if (message.HasWaypoint != 0)
            {
                // --- The player clicked the map ---
                message.FocusKind = ShipCommsInbox.FocusKind.MapPing;
                bool needsPlanet = meaning.Order == CommsOrder.Capture || meaning.Order == CommsOrder.Upgrade
                                   || meaning.Order == CommsOrder.Regroup;
                var spot = new Vector3(message.WaypointX, 0f, message.WaypointZ);
                if (needsPlanet && message.PlanetId == 0
                    && TryPickPlanet(meaning.Order, meaning.NamesTurret, meaning.OtherTeam, team, spot, nearest: true,
                        out int near, out Vector3 at))
                    SetPlanet(ref message, near, at, moon: false);
            }
            else if (meaning.Order != CommsOrder.None)
            {
                BindOrder(ref message, in meaning, team, aim);
            }
            else if (!meaning.IsAboutTruce)
            {
                BindTalk(ref message, in meaning, team, aim);
            }
        }

        /// <summary>Finds the target of an order when the player clicked nothing.</summary>
        static void BindOrder(
            ref ShipCommsInbox.Callout message, in ShipCommsMeaning meaning, TeamId team, Vector3 aim)
        {
            // --- Orders about a ship ---
            // "Follow You", "Attack Enemy" and "Defend Me" already say everything.
            if (meaning.IsAboutShip(message.YouNetworkId) || meaning.Order == CommsOrder.Follow
                || (meaning.Order == CommsOrder.Defend && meaning.AboutMe))
                return;

            // One ship told to upgrade buys its own next ship. "You Upgrade Turret" is about a planet.
            if (meaning.Order == CommsOrder.Upgrade && meaning.NamesYou && !meaning.NamesPlace && !meaning.NamesTurret)
                return;

            bool here = Says(in message, "Here");
            if (meaning.Order == CommsOrder.Mine)
            {
                // The team mines whatever rock is closest to each ship. One ship gets a line to a rock.
                if (here)
                    SetSpot(ref message, aim);
                else if (meaning.NamesYou)
                    SetRock(ref message, aim);
                return;
            }

            bool spotIsEnough = meaning.Order == CommsOrder.Attack || meaning.Order == CommsOrder.Defend;
            if (here && spotIsEnough)
            {
                SetSpot(ref message, aim);
                return;
            }

            // --- Orders about a planet ---
            bool turrets = meaning.NamesTurret;
            if (!TryPlanetAt(meaning.Order, turrets, meaning.OtherTeam, team, aim, out int planetId, out Vector3 position)
                && !TryPickPlanet(meaning.Order, turrets, meaning.OtherTeam, team,
                    here ? aim : ShipSpot(message.NetworkId, aim), here, out planetId, out position))
                return;
            SetPlanet(ref message, planetId, position, Says(in message, "Moon"));
        }

        /// <summary>Finds what news or talk is about, so the line and the ring point at it.</summary>
        static void BindTalk(
            ref ShipCommsInbox.Callout message, in ShipCommsMeaning meaning, TeamId team, Vector3 aim)
        {
            if (Says(in message, "Here"))
            {
                SetSpot(ref message, aim);
                return;
            }

            bool moon = Says(in message, "Moon");
            if (moon || meaning.NamesTurret || Says(in message, "Planet"))
            {
                // --- Whose planet ---
                // "Enemy Attack Planet" is about one of ours. "Enemy Planet" is about one of theirs.
                bool fight = meaning.Verb == CommsOrder.Attack || meaning.Verb == CommsOrder.Capture;
                bool ourLoss = fight && meaning.AboutTheirMove;
                bool theirs = fight ? !ourLoss
                    : meaning.OtherTeam != TeamId.None || Says(in message, "Enemy");
                // "Me Regroup Planet" means the planet where the team is meeting.
                CommsOrder like = theirs ? CommsOrder.Attack
                    : meaning.Verb == CommsOrder.Regroup ? CommsOrder.Regroup : CommsOrder.Defend;
                TeamId other = ourLoss ? TeamId.None : meaning.OtherTeam;
                bool nearest = meaning.Verb == CommsOrder.None;
                if (!TryPickPlanet(like, turrets: false, other, team, nearest ? aim : ShipSpot(message.NetworkId, aim),
                        nearest, out int planetId, out Vector3 position))
                    return;
                SetPlanet(ref message, planetId, position, moon);
                if (meaning.NamesTurret && !moon)
                {
                    // --- "Enemy Turret" points at one turret ---
                    // The drawing code rings the turret closest to this spot.
                    message.FocusKind = ShipCommsInbox.FocusKind.Turret;
                    message.WaypointX = aim.x;
                    message.WaypointZ = aim.z;
                }

                return;
            }

            if (Says(in message, "Gems"))
            {
                EcsWorldVisualizer world = EcsWorldVisualizer.Active;
                if (world != null && world.TryFindClosestGem(
                        aim, ShipCommsCalloutGraphics.YouSelectRange, out Vector3 gem, out _))
                {
                    SetSpot(ref message, gem);
                    message.PlanetId = 0;
                    message.FocusKind = ShipCommsInbox.FocusKind.Gem;
                }
            }
            else if (meaning.Verb == CommsOrder.Mine)
            {
                SetRock(ref message, aim);
            }
        }

        // --- Ships ---

        /// <summary>
        /// The ship a sentence is about. "You" is the ship that was locked when the player picked that
        /// word. "Enemy" is the closest enemy on screen, unless the sentence names a place instead.
        /// </summary>
        /// <returns>Network id, or 0 for nobody. Never the speaker.</returns>
        static int PickShip(
            in ShipCommsInbox.Callout message, in ShipCommsMeaning meaning, TeamId team, Vector3 aim)
        {
            if (meaning.NamesYou)
            {
                int locked = ShipCommsClientState.HasPendingYou ? ShipCommsClientState.PendingYouNetworkId : 0;
                // It had to be on screen to be picked, but it stays picked when it flies away. Ships
                // are fast, and the player may still be choosing the next word.
                return locked != message.NetworkId ? locked : 0;
            }

            bool truce = meaning.OffersTruce || meaning.EndsTruce;
            if (truce || meaning.NamesPlace || message.HasWaypoint != 0 || !Says(in message, "Enemy"))
                return 0;

            int found = ShipWeaponProxyRegistry.CollectClosestHulls(
                aim, ShipCommsCalloutGraphics.YouSelectRange, message.NetworkId, team,
                teammatesOnly: false, enemiesOnly: true, s_Ships, s_Ships.Length, onLocalScreenOnly: true);
            for (int i = 0; i < found; i++)
            {
                TeamId theirs = ShipTeam(s_Ships[i]);
                bool wanted = meaning.OtherTeam != TeamId.None
                    ? theirs == meaning.OtherTeam
                    : !TruceFeed.IsAlly(team, s_Ships[i], theirs, out _);
                if (wanted)
                    return s_Ships[i];
            }

            return 0;
        }

        /// <summary>
        /// Team of a ship, or None when this player has never seen it. Ships far away are not drawn, so
        /// for those this is the team they had when they were last in view.
        /// </summary>
        public static TeamId ShipTeam(int networkId)
        {
            if (ShipWeaponProxyRegistry.TryGetHull(networkId, out Transform hull))
            {
                TeamId team = ShipWeaponProxyRegistry.ReadPresentationTeam(hull);
                if (team != TeamId.None)
                {
                    s_LastTeam[networkId] = team;
                    return team;
                }
            }

            return s_LastTeam.TryGetValue(networkId, out TeamId last) ? last : TeamId.None;
        }

        // --- Planets ---

        /// <summary>The planet under the mouse, when it fits the order.</summary>
        static bool TryPlanetAt(
            CommsOrder order, bool turrets, TeamId other, TeamId team, Vector3 aim, out int planetId, out Vector3 position)
        {
            planetId = 0;
            position = default;
            EcsGameBridge.CopyKnownPlanetIds(s_PlanetIds);
            for (int i = 0; i < s_PlanetIds.Count; i++)
            {
                if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(s_PlanetIds[i], out float3 at, out float scale, out PlanetState planet)
                    || ToroidalMap.ToroidalDistance(aim, at) > scale * 0.5f * PointerSlack
                    || !Fits(order, turrets, s_PlanetIds[i], in planet, team, other))
                    continue;
                planetId = s_PlanetIds[i];
                position = at;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Picks the most useful planet for an order.
        /// <list type="bullet">
        /// <item>Defend: one that is under attack, our capital first. Otherwise the closest.</item>
        /// <item>Attack: the closest enemy planet, or an unclaimed one when there is no enemy left.</item>
        /// <item>Capture: close and lightly guarded.</item>
        /// <item>Upgrade: the one missing the fewest gems for its next level.</item>
        /// <item>Upgrade Turret: one of ours with turrets left to build, our capital first.</item>
        /// <item>Regroup: close and with many troops to spare.</item>
        /// </list>
        /// Repeating an order keeps its planet, and a planet another commander already ordered comes last.
        /// Regroup is the exception: it joins the other commander, so the team meets in one place.
        /// </summary>
        /// <param name="order">What should be done there.</param>
        /// <param name="turrets">True when the sentence says Turret.</param>
        /// <param name="other">Only planets of this team, or None for any.</param>
        /// <param name="team">Speaker's team.</param>
        /// <param name="from">Distances are measured from here.</param>
        /// <param name="nearest">True to ignore the rules above and take the closest one that fits.</param>
        /// <param name="planetId">The chosen planet.</param>
        /// <param name="position">Where it is.</param>
        /// <returns>False when no planet fits.</returns>
        public static bool TryPickPlanet(
            CommsOrder order, bool turrets, TeamId other, TeamId team, Vector3 from, bool nearest,
            out int planetId, out Vector3 position)
        {
            planetId = 0;
            position = default;
            float best = float.MaxValue;
            EcsGameBridge.CopyKnownPlanetIds(s_PlanetIds);
            for (int i = 0; i < s_PlanetIds.Count; i++)
            {
                int id = s_PlanetIds[i];
                if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(id, out float3 at, out float size, out PlanetState planet)
                    || !Fits(order, turrets, id, in planet, team, other))
                    continue;

                float score = ToroidalMap.ToroidalDistance(from, at);
                if (!nearest)
                    score = Score(order, turrets, id, in planet, size, score);
                if (score >= best)
                    continue;
                best = score;
                planetId = id;
                position = at;
            }

            return planetId > 0;
        }

        /// <summary>True when the order makes sense for this planet at all.</summary>
        static bool Fits(
            CommsOrder order, bool turrets, int planetId, in PlanetState planet, TeamId team, TeamId other)
        {
            switch (order)
            {
                case CommsOrder.Attack:
                case CommsOrder.Capture:
                    if (other != TeamId.None)
                        return planet.Ownership == other;
                    return planet.Ownership != team
                           && !TeamTruces.AtPeace(team, planet.Ownership, PlanetConnectionGraphSide.Client);
                case CommsOrder.Upgrade:
                    if (planet.Ownership != team)
                        return false;
                    return turrets
                        ? !EcsGameBridge.AreTurretsAtCap(planetId)
                        : planet.PlanetLevel < PlanetEconomyMath.MaxPlanetLevel;
                default:
                    return planet.Ownership == (other != TeamId.None ? other : team);
            }
        }

        /// <summary>Lower is better. Starts as the distance and adds the reason that matters more.</summary>
        static float Score(
            CommsOrder order, bool turrets, int planetId, in PlanetState planet, float size, float distance)
        {
            float score = distance;
            switch (order)
            {
                case CommsOrder.Attack:
                    if (planet.Ownership == TeamId.None)
                        score += BigStep;
                    break;
                case CommsOrder.Capture:
                    score += planet.Population;
                    break;
                case CommsOrder.Defend:
                    if (MatchAlertFeed.IsUnderAttack(planetId))
                        score -= planet.IsHomePlanet ? BigStep * 2f : BigStep;
                    break;
                case CommsOrder.Regroup:
                    // Ships can only take the troops above half of the maximum. One spare troop is worth
                    // one unit of distance. The bonus from linked planets is left out: this only ranks them.
                    score -= math.max(0, planet.Population - PlanetPopulationMath.GetMaxPopulation(size, planet.PlanetLevel) / 2);
                    break;
                case CommsOrder.Upgrade when turrets:
                    // The capital decides if a team stays in the match, so its turrets come first.
                    if (planet.IsHomePlanet)
                        score -= BigStep;
                    break;
                case CommsOrder.Upgrade:
                    score = math.max(0f, EcsGameBridge.GetPlanetLevelGemCap(planetId, planet.PlanetLevel) - planet.CurrentGems);
                    break;
            }

            // --- What the commanders already ordered ---
            BotTaskKind task = TaskFor(order);
            byte noun = turrets ? BotUpgradeNoun.Turret : BotUpgradeNoun.Planet;
            int me = EcsGameBridge.GetLocalNetworkId();
            for (int slot = 0; slot < TeamObjectiveRules.MaxOrders; slot++)
            {
                TeamObjectiveRpc live = TeamObjectiveFeed.Get(slot);
                if (live.PlanetId != planetId || live.Task != (byte)task || !TeamObjectiveFeed.IsActive(slot))
                    continue;
                // Leveling up a planet and building its turrets are two different jobs.
                if (order == CommsOrder.Upgrade && live.UpgradeTarget != noun)
                    continue;
                // Mine: say it again. Someone else's: that job is taken, so find another. Two meeting
                // points would split the team, so Regroup joins theirs instead.
                score += live.CommanderNetworkId == me ? BigStep * -10f
                    : order == CommsOrder.Regroup ? BigStep * -5f : BigStep * 10f;
            }

            return score;
        }

        /// <summary>The AI task behind an order, to compare it with the running ones.</summary>
        static BotTaskKind TaskFor(CommsOrder order)
        {
            switch (order)
            {
                case CommsOrder.Attack: return BotTaskKind.Attack;
                case CommsOrder.Capture: return BotTaskKind.Transport;
                case CommsOrder.Defend: return BotTaskKind.Defend;
                case CommsOrder.Upgrade: return BotTaskKind.Upgrade;
                case CommsOrder.Regroup: return BotTaskKind.Regroup;
                default: return BotTaskKind.None;
            }
        }

        /// <summary>True when the local player's team owns this planet.</summary>
        public static bool IsOurs(int planetId, TeamId team) =>
            team != TeamId.None
            && EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState planet)
            && planet.Ownership == team;

        /// <summary>True when a team that has a truce with the local player's team owns this planet.</summary>
        public static bool IsAllyPlanet(int planetId, TeamId team) =>
            EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState planet)
            && TeamTruces.AtPeace(team, planet.Ownership, PlanetConnectionGraphSide.Client);

        /// <summary>
        /// The name on the planet's own label, such as "Helios". Works for a planet this player cannot
        /// see right now, because capitals have low ids and other planets start at 100.
        /// </summary>
        /// <returns>The name, or an empty string for no planet.</returns>
        public static string PlanetName(int planetId)
        {
            if (planetId <= 0)
                return string.Empty;

            bool known = EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState planet);
            bool isHome = known ? planet.IsHomePlanet : planetId < PlanetDisplayNames.NeutralPlanetIdBase;
            PlanetShipFamilyConfig config = PlanetShipFamilyConfig.LoadDefault();
            string name = config != null
                ? config.GetPlanetDisplayName(planetId, isHome, known ? planet.ShipFamilyConfigIndex : -1)
                : PlanetDisplayNames.Resolve(planetId, isHome);
            return string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();
        }

        // --- Write a place into the sentence ---

        /// <summary>Points the sentence at a planet, or at its moon.</summary>
        static void SetPlanet(ref ShipCommsInbox.Callout message, int planetId, Vector3 position, bool moon)
        {
            message.PlanetId = planetId;
            message.HasWaypoint = 1;
            message.FocusKind = moon ? ShipCommsInbox.FocusKind.Moon : ShipCommsInbox.FocusKind.Planet;
            if (moon && PlanetGemMoonVisualRegistry.TryGetMoon(planetId, out var body) && body != null)
                position = body.MoonWorldPosition;
            message.WaypointX = position.x;
            message.WaypointZ = position.z;
        }

        /// <summary>Points the sentence at a spot. When that spot is on a planet, the planet is named too.</summary>
        static void SetSpot(ref ShipCommsInbox.Callout message, Vector3 spot)
        {
            message.HasWaypoint = 1;
            message.WaypointX = spot.x;
            message.WaypointZ = spot.z;
            message.FocusKind = ShipCommsInbox.FocusKind.MapPing;
            message.PlanetId = 0;

            EcsGameBridge.CopyKnownPlanetIds(s_PlanetIds);
            for (int i = 0; i < s_PlanetIds.Count; i++)
            {
                if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(s_PlanetIds[i], out float3 at, out float scale, out _)
                    || ToroidalMap.ToroidalDistance(spot, at) > scale * 0.5f * PointerSlack)
                    continue;
                message.PlanetId = s_PlanetIds[i];
                message.WaypointX = at.x;
                message.WaypointZ = at.z;
                return;
            }
        }

        /// <summary>Points the sentence at the rock closest to the mouse.</summary>
        static void SetRock(ref ShipCommsInbox.Callout message, Vector3 aim)
        {
            EcsWorldVisualizer world = EcsWorldVisualizer.Active;
            if (world == null || !world.TryFindClosestAsteroid(
                    aim, TeamId.None, out Vector3 rock, out _, TeamId.None, allowFallback: true))
                return;
            message.HasWaypoint = 1;
            message.WaypointX = rock.x;
            message.WaypointZ = rock.z;
            message.FocusKind = ShipCommsInbox.FocusKind.Asteroid;
        }

        // --- Small helpers ---

        /// <summary>True when the sentence contains this word.</summary>
        public static bool Says(in ShipCommsInbox.Callout message, string label)
        {
            if (!ShipCommsKeywordCatalog.LoadDefault().TryGetIndex(label, out byte index))
                return false;
            return (message.Count >= 1 && message.K0 == index)
                   || (message.Count >= 2 && message.K1 == index)
                   || (message.Count >= 3 && message.K2 == index);
        }

        /// <summary>Last spot in the world the mouse pointed at, or the ship itself.</summary>
        static Vector3 Aim(int speakerId)
        {
            if (ShipCommsClientState.HasLastPlayAim)
                return ShipCommsClientState.LastPlayAim;
            return ShipSpot(speakerId, Vector3.zero);
        }

        /// <summary>Where a ship is, or <paramref name="fallback"/> when it is not on this screen.</summary>
        static Vector3 ShipSpot(int networkId, Vector3 fallback) =>
            ShipWeaponProxyRegistry.TryGetHull(networkId, out Transform hull) && hull != null
                ? hull.position
                : fallback;
    }
}

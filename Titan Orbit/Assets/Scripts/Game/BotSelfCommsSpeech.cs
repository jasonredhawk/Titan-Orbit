using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Lets an AI ship say what it is about to do, in the same words players use: "Me Mine",
    /// "Me Attack Enemy", "Me Troops Planet".
    /// <para>
    /// [TITAN-ORBIT] The sentence starts with "Me", so it is news and never an order. The target comes
    /// from the ship's own aim. <see cref="ShipCommsTargets"/> is not used here, because it looks at the
    /// local player's mouse.
    /// </para>
    /// </summary>
    public static class BotSelfCommsSpeech
    {
        /// <summary>Builds the message for one change of plan.</summary>
        /// <param name="notice">The ship and what it is heading for.</param>
        /// <param name="callout">The finished team message.</param>
        /// <returns>False when the ship has no task, or its target is unknown.</returns>
        public static bool TryBuild(in BotSelfCommsNotice notice, out ShipCommsInbox.Callout callout)
        {
            callout = default;
            if (notice.NetworkId <= 0 || notice.Aim.Task == 0)
                return false;
            if (!TrySentence(notice.Aim, out string second, out string third, out byte focus, out bool shipTarget))
                return false;

            // --- Words ---
            ShipCommsKeywordCatalog words = ShipCommsKeywordCatalog.LoadDefault();
            byte last = 0;
            if (!words.TryGetIndex("Me", out byte me)
                || !words.TryGetIndex(second, out byte middle)
                || (third != null && !words.TryGetIndex(third, out last)))
                return false;

            callout.NetworkId = notice.NetworkId;
            callout.Count = third == null ? (byte)2 : (byte)3;
            callout.K0 = me;
            callout.K1 = middle;
            callout.K2 = last;
            callout.TeamOnly = (byte)ShipCommsChannel.Team;
            callout.SelfOrder = 1;
            callout.FocusKind = focus;

            // --- Target ---
            if (shipTarget)
            {
                callout.YouNetworkId = notice.Aim.TargetNetworkId;
                return callout.YouNetworkId > 0;
            }

            if (focus == ShipCommsInbox.FocusKind.Planet
                || focus == ShipCommsInbox.FocusKind.Moon
                || focus == ShipCommsInbox.FocusKind.Turret)
                callout.PlanetId = notice.Aim.PlanetId;

            if (notice.Aim.End == BotShipAimLogic.EndPoint)
            {
                callout.HasWaypoint = 1;
                callout.WaypointX = notice.Aim.PointX;
                callout.WaypointZ = notice.Aim.PointZ;
            }

            return true;
        }

        /// <summary>Picks the words after "Me" for a task, and what the line should point at.</summary>
        /// <param name="aim">Task and target of the ship.</param>
        /// <param name="second">Second word.</param>
        /// <param name="third">Third word, or null for a two-word sentence.</param>
        /// <param name="focus">What the line ends at, as a <see cref="ShipCommsInbox.FocusKind"/>.</param>
        /// <param name="shipTarget">True when the line ends at a ship.</param>
        static bool TrySentence(
            in BotShipAim aim, out string second, out string third, out byte focus, out bool shipTarget)
        {
            third = null;
            focus = ShipCommsInbox.FocusKind.None;
            shipTarget = false;
            bool atPlanet = aim.End != BotShipAimLogic.EndPoint && aim.PlanetId != 0;

            switch ((BotTaskKind)aim.Task)
            {
                case BotTaskKind.Mine:
                    second = "Mine";
                    focus = ShipCommsInbox.FocusKind.Asteroid;
                    return true;
                case BotTaskKind.Collect:
                    second = "Mine";
                    third = "Gems";
                    focus = ShipCommsInbox.FocusKind.Gem;
                    return true;
                case BotTaskKind.Deposit:
                    second = "Gems";
                    third = "Moon";
                    focus = ShipCommsInbox.FocusKind.Moon;
                    return true;
                case BotTaskKind.Upgrade when aim.End == BotShipAimLogic.EndPlanet:
                    second = "Upgrade";
                    third = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.Upgrade:
                    // Buying its next ship happens at a moon.
                    second = "Upgrade";
                    focus = ShipCommsInbox.FocusKind.Moon;
                    return true;
                case BotTaskKind.FundTurret:
                    second = "Upgrade";
                    third = "Turret";
                    focus = ShipCommsInbox.FocusKind.Turret;
                    return true;
                case BotTaskKind.LoadTroops:
                case BotTaskKind.Transport:
                    second = "Troops";
                    third = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.UnloadTroops:
                    second = "Capture";
                    third = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.Attack:
                    second = "Attack";
                    shipTarget = aim.End == BotShipAimLogic.EndShip;
                    third = shipTarget ? "Enemy" : "Here";
                    focus = shipTarget ? ShipCommsInbox.FocusKind.None : ShipCommsInbox.FocusKind.MapPing;
                    return true;
                case BotTaskKind.Defend:
                    second = "Defend";
                    third = aim.End == BotShipAimLogic.EndMoon ? "Moon"
                        : aim.End == BotShipAimLogic.EndPoint ? "Here" : "Planet";
                    focus = aim.End == BotShipAimLogic.EndMoon ? ShipCommsInbox.FocusKind.Moon
                        : aim.End == BotShipAimLogic.EndPoint ? ShipCommsInbox.FocusKind.MapPing
                        : ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.Follow:
                    second = "Follow";
                    shipTarget = aim.End == BotShipAimLogic.EndShip;
                    third = shipTarget ? "You" : "Here";
                    focus = shipTarget ? ShipCommsInbox.FocusKind.None : ShipCommsInbox.FocusKind.MapPing;
                    return true;
                case BotTaskKind.Hold:
                case BotTaskKind.Advance:
                    // "I am going there" needs no order word.
                    second = atPlanet ? "Planet" : "Here";
                    focus = atPlanet ? ShipCommsInbox.FocusKind.Planet : ShipCommsInbox.FocusKind.MapPing;
                    return true;
                default:
                    second = null;
                    return false;
            }
        }
    }
}

using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Turns one AI aim change into a three-word Comms Matrix sentence the ship
    /// sends to itself (Me, verb, target). The ghost aim is copied onto the callout.
    /// This does not call <see cref="ShipCommsCalloutGraphics.BindResolvedTargets"/> —
    /// that resolver uses the local mouse, not the bot's target.
    /// </summary>
    public static class BotSelfCommsSpeech
    {
        /// <summary>
        /// Fills a team-channel self-order. Returns false when the catalog has no
        /// matching words or the aim has no task.
        /// </summary>
        public static bool TryBuild(in BotSelfCommsNotice notice, out ShipCommsInbox.Callout callout)
        {
            callout = default;
            if (notice.NetworkId <= 0 || notice.Aim.Task == 0)
                return false;

            ShipCommsKeywordCatalog catalog = ShipCommsKeywordCatalog.LoadDefault();
            if (catalog == null)
                return false;
            if (!TrySentence(notice.Aim, out string verb, out string noun, out byte focus, out bool shipTarget))
                return false;
            if (!catalog.TryGetIndex("Me", out byte me)
                || !catalog.TryGetIndex(verb, out byte verbIndex)
                || !catalog.TryGetIndex(noun, out byte nounIndex))
                return false;

            callout.NetworkId = notice.NetworkId;
            callout.Count = 3;
            callout.K0 = me;
            callout.K1 = verbIndex;
            callout.K2 = nounIndex;
            callout.TeamOnly = (byte)ShipCommsChannel.Team;
            callout.SelfOrder = 1;
            callout.FocusKind = focus;

            if (shipTarget)
            {
                callout.YouNetworkId = notice.Aim.TargetNetworkId;
                return callout.YouNetworkId > 0;
            }

            if (focus == ShipCommsInbox.FocusKind.Planet
                || focus == ShipCommsInbox.FocusKind.Moon
                || focus == ShipCommsInbox.FocusKind.Pad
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

        static bool TrySentence(
            in BotShipAim aim, out string verb, out string noun, out byte focus, out bool shipTarget)
        {
            verb = null;
            noun = null;
            focus = ShipCommsInbox.FocusKind.None;
            shipTarget = false;

            switch ((BotTaskKind)aim.Task)
            {
                case BotTaskKind.Mine:
                    verb = "Mining";
                    noun = "Asteroid";
                    focus = ShipCommsInbox.FocusKind.Asteroid;
                    return true;
                case BotTaskKind.Collect:
                    verb = "Mining";
                    noun = "Gems";
                    focus = ShipCommsInbox.FocusKind.Gem;
                    return true;
                case BotTaskKind.Deposit:
                    verb = "Deposit";
                    noun = "Moon";
                    focus = ShipCommsInbox.FocusKind.Moon;
                    return true;
                case BotTaskKind.Upgrade:
                    // Same three-word shape as "Me Mining Asteroid". The moon end is a
                    // hull buy. The planet end is that world's level.
                    verb = "Upgrade";
                    if (aim.End == BotShipAimLogic.EndPlanet)
                    {
                        noun = "Planet";
                        focus = ShipCommsInbox.FocusKind.Planet;
                    }
                    else
                    {
                        noun = "Ship";
                        focus = ShipCommsInbox.FocusKind.Moon;
                    }
                    return true;
                case BotTaskKind.FundTurret:
                    verb = "Upgrade";
                    noun = "Turret";
                    focus = ShipCommsInbox.FocusKind.Turret;
                    return true;
                case BotTaskKind.LoadTroops:
                case BotTaskKind.Transport:
                    verb = "Transport";
                    noun = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.UnloadTroops:
                    verb = "Capture";
                    noun = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.Attack:
                    if (aim.End == BotShipAimLogic.EndShip)
                    {
                        verb = "Attack";
                        noun = "Enemy";
                        shipTarget = true;
                        return true;
                    }

                    verb = "Attack";
                    noun = "Here";
                    focus = ShipCommsInbox.FocusKind.MapPing;
                    return true;
                case BotTaskKind.Defend:
                    if (aim.End == BotShipAimLogic.EndMoon)
                    {
                        verb = "Defend";
                        noun = "Moon";
                        focus = ShipCommsInbox.FocusKind.Moon;
                        return true;
                    }

                    if (aim.End == BotShipAimLogic.EndPoint)
                    {
                        verb = "Defend";
                        noun = "Here";
                        focus = ShipCommsInbox.FocusKind.MapPing;
                        return true;
                    }

                    verb = "Defend";
                    noun = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.Follow:
                    if (aim.End == BotShipAimLogic.EndShip)
                    {
                        verb = "Follow";
                        noun = "Ship";
                        shipTarget = true;
                        return true;
                    }

                    verb = "Follow";
                    noun = "Here";
                    focus = ShipCommsInbox.FocusKind.MapPing;
                    return true;
                case BotTaskKind.Hold:
                    if (aim.End == BotShipAimLogic.EndPoint || aim.PlanetId == 0)
                    {
                        verb = "Wait";
                        noun = "Here";
                        focus = ShipCommsInbox.FocusKind.MapPing;
                        return true;
                    }

                    verb = "Wait";
                    noun = "Home";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                case BotTaskKind.Advance:
                    if (aim.End == BotShipAimLogic.EndPoint || aim.PlanetId == 0)
                    {
                        verb = "Advance";
                        noun = "Here";
                        focus = ShipCommsInbox.FocusKind.MapPing;
                        return true;
                    }

                    verb = "Advance";
                    noun = "Planet";
                    focus = ShipCommsInbox.FocusKind.Planet;
                    return true;
                default:
                    return false;
            }
        }
    }
}

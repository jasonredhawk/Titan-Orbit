using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>How the preview line is colored.</summary>
    public enum CommsTone : byte
    {
        /// <summary>Just a message.</summary>
        Quiet = 0,

        /// <summary>An order or a truce that will really happen.</summary>
        Action = 1,

        /// <summary>The words are sent, but nothing will come of them. The line says why.</summary>
        Problem = 2,
    }

    /// <summary>
    /// Turns the words on the card into a finished message, says in plain words what it will do, and
    /// sends it.
    /// <para>
    /// [TITAN-ORBIT] The preview and the sent message come from the same <see cref="Draft"/>, and the
    /// server judges orders with the same <see cref="ShipCommsMeaning"/>. So the card does not promise
    /// something else than what happens.
    /// </para>
    /// The card (<c>ShipCommsPanel</c>) only draws and passes clicks on. Client only.
    /// </summary>
    public static class ShipCommsComposer
    {
        /// <summary>A sentence that is ready to send, with everything that was worked out about it.</summary>
        public struct Draft
        {
            /// <summary>The message as it will go out.</summary>
            public ShipCommsInbox.Callout Message;

            /// <summary>What the words mean.</summary>
            public ShipCommsMeaning Meaning;

            /// <summary>Who will carry the order out.</summary>
            public CommsAudience Audience;

            /// <summary>True when the player holds a command seat, so orders and team truces are theirs to give.</summary>
            public bool IsCommander;

            /// <summary>
            /// All, Team or Commander, as it will really go out. Only Commander gives orders.
            /// </summary>
            public ShipCommsChannel Channel;

            /// <summary>The player's team.</summary>
            public TeamId Team;

            /// <summary>The words as the player picked them, for the SEND AGAIN list.</summary>
            public ShipCommsHistory.Sentence Said;
        }

        // --- Build ---

        /// <summary>Builds the message for a sentence. Cheap enough to run a few times per second.</summary>
        /// <param name="said">Words, and the place when the player clicked one.</param>
        public static Draft Build(ShipCommsHistory.Sentence said)
        {
            ShipCommsKeywordCatalog words = ShipCommsKeywordCatalog.LoadDefault();
            var draft = new Draft { Said = said, IsCommander = TeamObjectiveRpcClient.IsCommander() };
            draft.Channel = TeamCommanderRules.ResolveChannel(ShipCommsClientState.Channel, draft.IsCommander);
            if (EcsGameBridge.TryGetLocalShipState(out ShipState ship))
                draft.Team = ship.Team;

            var message = new ShipCommsInbox.Callout
            {
                NetworkId = EcsGameBridge.GetLocalNetworkId(),
                Count = said.Count,
                K0 = said.K0,
                K1 = said.K1,
                K2 = said.K2,
            };
            if (said.HasPlace)
            {
                message.HasWaypoint = 1;
                message.WaypointX = said.Place.x;
                message.WaypointZ = said.Place.z;
                message.PlanetId = said.PlanetId;
            }

            draft.Meaning = Read(words, draft.Team, in message);
            ShipCommsTargets.Bind(ref message, in draft.Meaning, draft.Team);

            // --- Say the target out loud ---
            // "Defend" becomes "Defend Planet", and the chip shows the planet's name. Then everyone
            // reads the target, and not only the player who had the card open.
            if (draft.Meaning.Order != CommsOrder.None && !draft.Meaning.NamesPlace
                && message.PlanetId > 0 && message.Count < ShipCommsKeywordCatalog.MaxSequenceLength
                && words.TryGetIndex("Planet", out byte planet))
            {
                if (message.Count == 1)
                    message.K1 = planet;
                else
                    message.K2 = planet;
                message.Count++;
                draft.Meaning = Read(words, draft.Team, in message);
            }

            int chosen = message.YouNetworkId;
            draft.Audience = draft.Meaning.AudienceFor(
                chosen, BotShipIds.IsBot(chosen),
                chosen > 0 && ShipCommsTargets.ShipTeam(chosen) == draft.Team,
                message.PlanetId, ShipCommsTargets.IsOurs(message.PlanetId, draft.Team),
                ShipCommsTargets.IsAllyPlanet(message.PlanetId, draft.Team),
                draft.Channel == ShipCommsChannel.Commander);

            // Turrets that cannot grow any further make no order. The server checks the same.
            if (draft.Meaning.Order == CommsOrder.Upgrade && draft.Meaning.NamesTurret
                && (message.PlanetId <= 0 || EcsGameBridge.AreTurretsAtCap(message.PlanetId)))
                draft.Audience = CommsAudience.Nobody;

            bool teamOrder = draft.Audience == CommsAudience.Team;
            message.Everyone = teamOrder ? (byte)1 : (byte)0;
            // "Red Ally" from anyone but a commander is only an idea for their own team, and "You Ally" is
            // personal, so it is never gold. The server does the same.
            bool teamTruce = draft.Meaning.OffersTruce || draft.Meaning.EndsTruce;
            bool personal = message.YouNetworkId > 0 && (draft.Meaning.OffersPlayerTruce || draft.Meaning.EndsPlayerTruce);
            if ((teamTruce && !draft.IsCommander) || (personal && draft.Channel == ShipCommsChannel.Commander))
                draft.Channel = ShipCommsChannel.Team;
            message.TeamOnly = (byte)draft.Channel;
            draft.Message = message;
            return draft;
        }

        /// <summary>
        /// True when only a commander can send this sentence and the player is not one. That is any
        /// sentence that starts with an order, like "Defend". "Me Defend" and "Enemy Attack Planet" are
        /// open to everyone, because they tell the team something instead of commanding it.
        /// </summary>
        public static bool IsLocked(in ShipCommsHistory.Sentence said)
        {
            if (TeamObjectiveRpcClient.IsCommander() || !EcsGameBridge.TryGetLocalShipState(out ShipState ship))
                return false;
            return ShipCommsMeaning.Read(
                ShipCommsKeywordCatalog.LoadDefault(), ship.Team, said.Count, said.K0, said.K1, said.K2)
                .IsCommanderSentence;
        }

        static ShipCommsMeaning Read(ShipCommsKeywordCatalog words, TeamId team, in ShipCommsInbox.Callout m) =>
            ShipCommsMeaning.Read(words, team, m.Count, m.K0, m.K1, m.K2);

        // --- Send ---

        /// <summary>Sends a sentence and remembers it for SEND AGAIN.</summary>
        /// <returns>False while jammed, when there is nothing to send, or for an order without a command seat.</returns>
        public static bool Send(ShipCommsHistory.Sentence said)
        {
            if (said.Count < 1 || ShipCommsRpcClient.IsLocalShipJammed() || IsLocked(in said))
                return false;

            Draft draft = Build(said);
            ShipCommsCalloutGraphics.StorePositions(ref draft.Message, draft.Team);
            ShipCommsRpcClient.SendOrQueue(in draft.Message);
            ShipCommsHistory.Record(said);
            return true;
        }

        // --- Preview ---

        /// <summary>One line in plain words: what happens when this sentence is sent.</summary>
        /// <param name="draft">Sentence from <see cref="Build"/>.</param>
        /// <param name="tone">How to color the line.</param>
        public static string Describe(in Draft draft, out CommsTone tone)
        {
            ShipCommsMeaning meaning = draft.Meaning;
            if (meaning.OffersTruce || meaning.EndsTruce)
                return DescribeTruce(in draft, out tone);

            int ship = draft.Message.YouNetworkId;
            if (meaning.NamesYou && ship <= 0)
            {
                tone = CommsTone.Problem;
                return "No ship chosen. Point at a ship, then pick YOU";
            }

            if (meaning.IsAboutTruce)
                return DescribePlayerTruce(in draft, out tone);

            if (meaning.Order == CommsOrder.None)
            {
                tone = CommsTone.Quiet;
                return DescribeReaders(draft.Channel);
            }

            // --- A commander who only wants to talk ---
            if (draft.IsCommander && draft.Channel != ShipCommsChannel.Commander)
            {
                tone = CommsTone.Quiet;
                return DescribeReaders(draft.Channel) + ". Pick COMMAND to make it an order";
            }

            string task = DescribeTask(in draft);
            switch (draft.Audience)
            {
                case CommsAudience.Team:
                    tone = CommsTone.Action;
                    return "Team order: " + task;
                case CommsAudience.OneShip:
                    tone = CommsTone.Action;
                    return "Order for " + EcsGameBridge.GetCachedPlayerDisplayName(ship) + ": " + task;
            }

            // --- Why it is not an order ---
            tone = CommsTone.Problem;
            if (!draft.IsCommander)
            {
                if (meaning.IsCommanderSentence)
                    return "Only commanders give orders. Say WHO first, like ME DEFEND";
                if (BotShipIds.IsBot(ship))
                    return "AI ships only follow commanders";
            }

            int planetId = draft.Message.PlanetId;
            if (planetId > 0)
            {
                bool ours = ShipCommsTargets.IsOurs(planetId, draft.Team);
                string name = ShipCommsTargets.PlanetName(planetId);
                if (ours && meaning.Order == CommsOrder.Capture)
                    return name + " is already ours";
                if (meaning.Order == CommsOrder.Capture && ShipCommsTargets.IsAllyPlanet(planetId, draft.Team))
                    return name + " is an ally's. We don't capture allied planets";
                if (!ours && meaning.Order == CommsOrder.Regroup)
                    return name + " is not our planet. Regroup at one of ours";
                if (!ours && (meaning.Order == CommsOrder.Defend || meaning.Order == CommsOrder.Upgrade))
                    return name + " is not our planet";
            }
            else if (meaning.Order == CommsOrder.Regroup)
            {
                return "We have no planet to regroup at";
            }

            if (meaning.Order == CommsOrder.Upgrade && meaning.NamesTurret && (planetId <= 0 || EcsGameBridge.AreTurretsAtCap(planetId)))
                return planetId > 0
                    ? "The turrets of " + ShipCommsTargets.PlanetName(planetId) + " are done. Upgrade the planet for more"
                    : "All our turrets are done. Upgrade a planet for more";

            if (meaning.NamesYou && !meaning.IsAboutShip(ship))
            {
                tone = CommsTone.Quiet;
                return "You ask " + EcsGameBridge.GetCachedPlayerDisplayName(ship) + ": " + task;
            }

            return "Just a message. That ship is on the wrong side for this";
        }

        /// <summary>Who reads a sentence that is not an order.</summary>
        static string DescribeReaders(ShipCommsChannel channel) =>
            channel == ShipCommsChannel.All ? "Message to everyone, enemies too"
            : channel == ShipCommsChannel.Commander ? "Message to your team, in command gold"
            : "Message to your team";

        /// <summary>The job in plain words: "defend Helios (under attack)".</summary>
        static string DescribeTask(in Draft draft)
        {
            ShipCommsInbox.Callout m = draft.Message;
            bool aboutShip = draft.Meaning.IsAboutShip(m.YouNetworkId);
            string ship = aboutShip ? EcsGameBridge.GetCachedPlayerDisplayName(m.YouNetworkId) : "you";

            // --- The place ---
            string place = ShipCommsTargets.PlanetName(m.PlanetId);
            if (place.Length > 0 && m.FocusKind == ShipCommsInbox.FocusKind.Moon)
                place = "the moon of " + place;
            bool hasSpot = place.Length == 0 && m.HasWaypoint != 0;

            switch (draft.Meaning.Order)
            {
                case CommsOrder.Attack:
                    if (aboutShip)
                        return "attack " + ship;
                    if (place.Length > 0)
                        return (ShipCommsTargets.IsOurs(m.PlanetId, draft.Team) ? "defend " : "attack ") + place;
                    return hasSpot ? "attack the marked spot" : "attack the nearest enemy";
                case CommsOrder.Capture:
                    return place.Length > 0 ? "bring troops to " + place : "bring troops";
                case CommsOrder.Defend:
                    if (place.Length > 0)
                        return "defend " + place + (MatchAlertFeed.IsUnderAttack(m.PlanetId) ? " (under attack)" : string.Empty);
                    return hasSpot ? "defend the marked spot" : "defend " + ship;
                case CommsOrder.Mine:
                    return hasSpot && m.FocusKind == ShipCommsInbox.FocusKind.MapPing ? "mine near the marked spot" : "mine gems";
                case CommsOrder.Upgrade when draft.Meaning.NamesTurret:
                    return place.Length > 0 ? "bring gems to the turrets of " + place : "bring gems to our turrets";
                case CommsOrder.Upgrade:
                    return place.Length > 0 ? "bring gems to level up " + place
                        : draft.Meaning.NamesYou ? "buy its next ship" : "level up our planets";
                case CommsOrder.Regroup:
                    return place.Length > 0 ? "come to " + place + " and load troops" : "regroup";
                default:
                    return "follow " + ship;
            }
        }

        /// <summary>What a truce sentence does right now. Follows <c>TeamTruceSystem</c> on the server.</summary>
        static string DescribeTruce(in Draft draft, out CommsTone tone)
        {
            TeamId other = draft.Meaning.OtherTeam;
            string name = other.ToColorName();
            if (!draft.IsCommander)
            {
                tone = CommsTone.Quiet;
                return "You suggest this to your team. Only commanders make truces with " + name;
            }

            if (draft.Channel == ShipCommsChannel.Team)
            {
                tone = CommsTone.Quiet;
                return "You suggest this to your team. Pick COMMAND to really do it";
            }

            tone = CommsTone.Problem;
            TruceFeed.Entry truce = TruceFeed.Get(draft.Team, other);
            bool theyOffered = truce.Phase == TrucePhase.Offered && truce.By == other;
            if (draft.Meaning.EndsTruce)
            {
                if (truce.Phase == TrucePhase.None)
                    return "There is no truce with " + name;
                if (truce.Phase == TrucePhase.Ending)
                    return "The truce with " + name + " is already ending";
                tone = CommsTone.Action;
                return truce.Phase == TrucePhase.Active ? "End the truce with " + name
                    : theyOffered ? "Turn down " + name + "'s truce" : "Take back your offer to " + name;
            }

            if (truce.Phase == TrucePhase.Active || truce.Phase == TrucePhase.Ending)
                return truce.Phase == TrucePhase.Active
                    ? "You already have a truce with " + name
                    : "The truce with " + name + " is ending";
            if (TeamsStanding() < 3)
                return "Truces need at least three teams";
            // --- One truce per team ---
            TeamId partner = TruceFeed.PartnerOf(draft.Team);
            if (partner != TeamId.None)
                return "Your team already has a truce with " + partner.ToColorName() + ". End that one first";
            partner = TruceFeed.PartnerOf(other);
            if (partner != TeamId.None)
                return name + " already has a truce with " + partner.ToColorName();
            if (truce.Phase == TrucePhase.Offered && !theyOffered)
                return "Waiting for " + name + " to answer";
            tone = CommsTone.Action;
            return theyOffered ? "Accept " + name + "'s truce" : "Offer " + name + " a truce";
        }

        /// <summary>
        /// What a truce between two players does right now. Follows <c>PlayerTruceSystem</c> on the server.
        /// </summary>
        static string DescribePlayerTruce(in Draft draft, out CommsTone tone)
        {
            int other = draft.Message.YouNetworkId;
            string name = EcsGameBridge.GetCachedPlayerDisplayName(other);
            tone = CommsTone.Problem;
            if (ShipCommsTargets.ShipTeam(other) == draft.Team)
                return name + " is already on your team";
            if (BotShipIds.IsBot(other))
                return "AI ships only follow truces between teams";

            TruceFeed.PlayerEntry truce = TruceFeed.GetPlayer(other);
            bool theyOffered = truce.Phase == TrucePhase.Offered && !truce.ByMe;
            if (truce.Phase == TrucePhase.Ending)
                return "Your truce with " + name + " is already ending";
            if (draft.Meaning.EndsPlayerTruce)
            {
                if (truce.Phase == TrucePhase.None)
                    return "You have no truce with " + name;
                tone = CommsTone.Action;
                return truce.Phase == TrucePhase.Active ? "End your truce with " + name
                    : theyOffered ? "Turn down " + name + "'s truce" : "Take back your offer to " + name;
            }

            if (truce.Phase == TrucePhase.Active)
                return "You already have a truce with " + name;
            if (truce.Phase == TrucePhase.Offered && !theyOffered)
                return "Waiting for " + name + " to answer";
            tone = CommsTone.Action;
            return (theyOffered ? "Accept " + name + "'s truce" : "Offer " + name + " a truce")
                   + ", just between you two";
        }

        /// <summary>How many teams still own a planet.</summary>
        static int TeamsStanding()
        {
            int standing = 0;
            for (TeamId team = (TeamId)1; team <= (TeamId)5; team++)
            {
                if (EcsGameBridge.TeamOwnsAnyPlanet(team))
                    standing++;
            }

            return standing;
        }
    }
}

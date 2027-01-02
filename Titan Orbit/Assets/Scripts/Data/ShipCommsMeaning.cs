using System;
using TitanOrbit.Core;

namespace TitanOrbit.Data
{
    /// <summary>The seven things a team can be told to do. One per button in the card's order row.</summary>
    public enum CommsOrder : byte
    {
        None = 0,
        Attack = 1,
        Capture = 2,
        Defend = 3,
        Mine = 4,
        Upgrade = 5,
        Follow = 6,

        /// <summary>Everyone comes to one of our planets, loads troops there and waits.</summary>
        Regroup = 7,
    }

    /// <summary>Who carries out an order.</summary>
    public enum CommsAudience : byte
    {
        /// <summary>No order is given. The words are still sent as a message.</summary>
        Nobody = 0,

        /// <summary>One AI ship that a commander picked with "You".</summary>
        OneShip = 1,

        /// <summary>The whole team, people and AI ships. Only a commander can do this.</summary>
        Team = 2,
    }

    /// <summary>
    /// What a Comms Matrix sentence means: an order, a truce, or just talk.
    /// <para>
    /// The card uses this to tell the player what will happen before they send. The server uses the
    /// same code to decide what does happen, so the two always agree.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] The rule players can learn: <b>start with the order word and it is an order.
    /// Start with who, and it is news.</b> "Attack Red" tells the team what to do. "Red Attack Planet"
    /// warns them. Adding "?" or "No" also turns an order into plain talk.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Anyone can talk. Only commanders give orders, move AI ships and decide about truces
    /// between teams. This class only reads the words. <see cref="AudienceFor"/> applies that rule.
    /// </para>
    /// </summary>
    public struct ShipCommsMeaning
    {
        /// <summary>The order being given, or None when the sentence is news, a question or talk.</summary>
        public CommsOrder Order;

        /// <summary>
        /// The order word in the sentence, even when it is only news. "Red Attack Planet" has the word
        /// Attack here and no <see cref="Order"/>.
        /// </summary>
        public CommsOrder Verb;

        /// <summary>
        /// True for news about someone else: "Enemy Attack Planet", "Red Capture Planet". Their attack
        /// is on one of our planets, while "Me Attack Planet" is about one of theirs.
        /// </summary>
        public bool AboutTheirMove;

        /// <summary>True when "You" is in the sentence.</summary>
        public bool NamesYou;

        /// <summary>
        /// True when "You" comes before the order word, so the order is for that ship: "You Attack".
        /// False for "Follow You", where that ship is what the order is about.
        /// </summary>
        public bool SpokenToYou;

        /// <summary>True when "Me" comes after the order word: "Defend Me", "Follow Me".</summary>
        public bool AboutMe;

        /// <summary>True when "Enemy" comes after the order word: "Attack Enemy".</summary>
        public bool AboutEnemy;

        /// <summary>True when the sentence says Here, Planet or Moon.</summary>
        public bool NamesPlace;

        /// <summary>True when the sentence says Turret. "Upgrade Turret" pays for turrets, not for the planet.</summary>
        public bool NamesTurret;

        /// <summary>
        /// True when the sentence starts with an order, so only a commander can use it. "Defend Planet"
        /// does. "You Defend" and "Enemy Attack Planet" name someone first, so anyone can say them.
        /// </summary>
        public bool IsCommanderSentence => Order != CommsOrder.None && !SpokenToYou;

        /// <summary>The one other team that is named, or None. Never the speaker's own team.</summary>
        public TeamId OtherTeam;

        /// <summary>True for "Red Ally": offer that team a truce, or accept theirs.</summary>
        public bool OffersTruce;

        /// <summary>True for "Red Enemy": end the truce with that team, or refuse their offer.</summary>
        public bool EndsTruce;

        /// <summary>
        /// True for "You Ally": offer the chosen player a truce, or accept theirs. Anyone may do this.
        /// It is only between the two players, not their teams.
        /// </summary>
        public bool OffersPlayerTruce;

        /// <summary>True for "You Enemy": end the truce with that player, or refuse their offer.</summary>
        public bool EndsPlayerTruce;

        /// <summary>True when the sentence is about a truce of either kind.</summary>
        public bool IsAboutTruce => OffersTruce || EndsTruce || OffersPlayerTruce || EndsPlayerTruce;

        /// <summary>
        /// Decides who carries the order out. The server uses this to place the order, and the card
        /// uses it to say so beforehand.
        /// </summary>
        /// <param name="chosenShip">Ship locked by "You" or "Enemy". 0 when there is none.</param>
        /// <param name="shipIsAi">True when that ship is flown by the server.</param>
        /// <param name="shipIsFriend">True when it is alive and on the speaker's team.</param>
        /// <param name="planetId">Planet the sentence is about. 0 when there is none.</param>
        /// <param name="planetIsOurs">True when the speaker's team owns that planet.</param>
        /// <param name="planetIsAlly">True when a team with a truce with the speaker's team owns it.</param>
        /// <param name="isCommander">True when the speaker holds a command seat.</param>
        public CommsAudience AudienceFor(
            int chosenShip, bool shipIsAi, bool shipIsFriend, int planetId, bool planetIsOurs, bool planetIsAlly,
            bool isCommander)
        {
            // Without a command seat the words are only a message, even to a single AI ship.
            if (Order == CommsOrder.None || !isCommander)
                return CommsAudience.Nobody;

            // --- Orders that make no sense for that planet ---
            // We cannot capture our own planet or an ally's, or defend and level up someone else's.
            // Regroup always needs a planet of ours, because only those give us troops.
            if (Order == CommsOrder.Regroup && planetId <= 0)
                return CommsAudience.Nobody;
            if (planetId > 0)
            {
                if (Order == CommsOrder.Capture && (planetIsOurs || planetIsAlly))
                    return CommsAudience.Nobody;
                bool needsOurs = Order == CommsOrder.Defend || Order == CommsOrder.Upgrade
                                 || Order == CommsOrder.Regroup;
                if (needsOurs && !planetIsOurs)
                    return CommsAudience.Nobody;
            }

            if (NamesYou && chosenShip > 0 && shipIsAi && shipIsFriend)
                return CommsAudience.OneShip;

            // [TITAN-ORBIT] "You" with nobody chosen is an empty address, not "everyone". "You" on a
            // person, before the order word, is a message to that person.
            if (NamesYou && (chosenShip <= 0 || SpokenToYou))
                return CommsAudience.Nobody;

            // Attack needs an enemy ship, everything else needs a friend.
            if (IsAboutShip(chosenShip) && (Order == CommsOrder.Attack) == shipIsFriend)
                return CommsAudience.Nobody;
            return CommsAudience.Team;
        }

        /// <summary>
        /// True when the order is about the chosen ship: "Follow You", "Attack Enemy". Regroup is always
        /// about a planet.
        /// </summary>
        public bool IsAboutShip(int chosenShip) =>
            chosenShip > 0 && !SpokenToYou && Order != CommsOrder.Regroup && (NamesYou || (Order == CommsOrder.Attack && AboutEnemy));

        /// <summary>Reads one sentence. Cheap enough to call whenever the player changes a word.</summary>
        /// <param name="words">Word list the bytes point into.</param>
        /// <param name="speakerTeam">Speaker's team, so naming your own color changes nothing.</param>
        /// <param name="count">How many words there are, 1 to 3.</param>
        /// <param name="k0">First word.</param>
        /// <param name="k1">Second word.</param>
        /// <param name="k2">Third word.</param>
        public static ShipCommsMeaning Read(
            ShipCommsKeywordCatalog words, TeamId speakerTeam, byte count, byte k0, byte k1, byte k2)
        {
            var meaning = new ShipCommsMeaning();
            if (words == null)
                return meaning;

            var verb = CommsOrder.None;
            bool isNews = false;     // Someone was named before the verb, so they are the one doing it.
            bool isTalk = false;     // No, ?, Thanks, Sorry or GG.
            bool askedYouToHelp = false;
            bool newsBeforeYou = false;
            bool ally = false;
            bool enemy = false;
            bool twoTeams = false;
            bool onlyTruceWords = true;
            bool namedOutsider = false;
            bool saysMeOrAllyFirst = false;

            for (int i = 0; i < count && i < ShipCommsKeywordCatalog.MaxSequenceLength; i++)
            {
                byte index = i == 0 ? k0 : i == 1 ? k1 : k2;
                if (!words.TryGetLabel(index, out string label))
                    continue;
                bool beforeVerb = verb == CommsOrder.None;

                // --- Order words ---
                // Only the first one counts. "Attack Defend" is an attack.
                CommsOrder order = OrderFor(label);
                if (order != CommsOrder.None)
                {
                    onlyTruceWords = false;
                    if (beforeVerb)
                        verb = order;
                    continue;
                }

                // --- Team colors ---
                if (TeamIdExtensions.TryParseColorName(label, out TeamId team))
                {
                    if (team == speakerTeam)
                        continue;
                    twoTeams |= meaning.OtherTeam != TeamId.None && meaning.OtherTeam != team;
                    meaning.OtherTeam = team;
                    isNews |= beforeVerb;
                    namedOutsider |= beforeVerb;
                    continue;
                }

                // --- Everything else ---
                switch (label)
                {
                    case "Me":
                        isNews |= beforeVerb;
                        saysMeOrAllyFirst |= beforeVerb;
                        meaning.AboutMe |= !beforeVerb;
                        break;
                    case "You":
                        newsBeforeYou = isNews;
                        meaning.NamesYou = true;
                        meaning.SpokenToYou |= beforeVerb;
                        break;
                    case "Ally":
                        ally = true;
                        isNews |= beforeVerb;
                        saysMeOrAllyFirst |= beforeVerb;
                        break;
                    case "Enemy":
                        enemy = true;
                        isNews |= beforeVerb;
                        namedOutsider |= beforeVerb;
                        meaning.AboutEnemy |= !beforeVerb;
                        break;
                    case "Yes":
                        break;
                    case "Help":
                        // "You Help" asks that ship. "Me Help You" says what I am doing.
                        askedYouToHelp |= meaning.NamesYou;
                        onlyTruceWords = false;
                        break;
                    case "Here":
                    case "Planet":
                    case "Moon":
                        meaning.NamesPlace = true;
                        onlyTruceWords = false;
                        break;
                    case "Turret":
                        // Not a place of its own, so the card still adds which planet's turrets.
                        meaning.NamesTurret = true;
                        onlyTruceWords = false;
                        break;
                    case "Titan":
                        // "Titan Attack Planet" warns about a Titan.
                        isNews |= beforeVerb;
                        namedOutsider |= beforeVerb;
                        onlyTruceWords = false;
                        break;
                    case "No":
                    case "?":
                    case "Thanks":
                    case "Sorry":
                    case "GG":
                        isTalk = true;
                        onlyTruceWords = false;
                        break;
                    default:
                        onlyTruceWords = false;
                        break;
                }
            }

            if (twoTeams)
                meaning.OtherTeam = TeamId.None;
            meaning.Verb = verb;
            meaning.AboutTheirMove = verb != CommsOrder.None && namedOutsider && !saysMeOrAllyFirst;

            // --- Truce ---
            // "Red Ally" and "Me Red Ally" are clear. Both words together, or two teams, are not.
            // "You" makes it personal, even next to a color: "Red You Ally" is about that one player.
            if (onlyTruceWords && ally != enemy && meaning.NamesYou)
            {
                meaning.OffersPlayerTruce = ally;
                meaning.EndsPlayerTruce = enemy;
                return meaning;
            }

            if (onlyTruceWords && ally != enemy && meaning.OtherTeam != TeamId.None)
            {
                meaning.OffersTruce = ally;
                meaning.EndsTruce = enemy;
                return meaning;
            }

            // --- Order ---
            // "You Help Me" is how people ask one ship to come over, so it counts as "You Defend Me".
            if (verb == CommsOrder.None && askedYouToHelp)
            {
                verb = CommsOrder.Defend;
                isNews = newsBeforeYou;
                meaning.SpokenToYou = true;
                meaning.AboutMe = !meaning.NamesPlace;
            }

            if (isNews || isTalk)
                return meaning;

            // Only an attack or a capture can be aimed at another team. "Defend Blue" is a message
            // to people, because AI ships cannot look after a planet that is not ours.
            if (meaning.OtherTeam != TeamId.None && verb != CommsOrder.Attack && verb != CommsOrder.Capture)
                return meaning;

            meaning.Order = verb;
            return meaning;
        }

        /// <summary>The order a word stands for, or None.</summary>
        static CommsOrder OrderFor(string label)
        {
            if (Same(label, "Attack")) return CommsOrder.Attack;
            if (Same(label, "Capture")) return CommsOrder.Capture;
            if (Same(label, "Defend")) return CommsOrder.Defend;
            if (Same(label, "Mine")) return CommsOrder.Mine;
            if (Same(label, "Upgrade")) return CommsOrder.Upgrade;
            if (Same(label, "Follow")) return CommsOrder.Follow;
            if (Same(label, "Regroup")) return CommsOrder.Regroup;
            return CommsOrder.None;
        }

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}

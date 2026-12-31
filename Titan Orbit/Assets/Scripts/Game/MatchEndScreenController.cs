using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.NetCode;
using TMPro;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Full-screen congrats card when one team is the only color left on the map.
    /// Neutral worlds can still be uncaptured. Shows the winning
    /// team's Command Deck (ace / miner / marshal), a match-wide scoreboard, and a
    /// button that disconnects back to the Main Menu.
    /// <para>
    /// Client presentation only. The server decides the winner in
    /// <see cref="CaptureSystem"/>. The match singleton is not a ghost, so the card
    /// reads the server world on a local host and <see cref="MatchWonRpc"/> on a
    /// remote client. A complete planet list with only one team color also opens it.
    /// Stats are the ghosted <see cref="ShipMatchStats"/> already on each ship
    /// (kills, gems deposited, troops delivered) plus a one-shot honor roster
    /// (damage, rocks, captures, and the rest). We copy them once when the win
    /// arrives — this overlay does not tick a scoreboard every frame. Hovering
    /// an honor opens a short void-glass tip that says what that line measures.
    /// </para>
    /// Paired with <see cref="NceGameFlowController"/> (hides the gameplay HUD while
    /// the match is won) and <see cref="GameplayCursorController"/> (OS arrow while
    /// <see cref="IsShowing"/>). Leave path matches
    /// <see cref="PlayerEliminatedScreenController"/>.
    /// </summary>
    public class MatchEndScreenController : MonoBehaviour
    {
        /// <summary>
        /// How long we wait for ship ghosts before painting an empty roster.
        /// A win can replicate one frame before the client world is readable.
        /// </summary>
        const float SnapshotRetrySeconds = 0.75f;

        /// <summary>
        /// Longer wait while ship gathers are illegal (join-settle / Instantiates).
        /// The menu button still works; we just hold the roster until the copy is safe.
        /// </summary>
        const float SnapshotBlockedSeconds = 4f;

        /// <summary>
        /// How long a dedicated client waits for <see cref="MatchCloseCompletedRpc"/>
        /// before leaving anyway. The lobby close starts when the match is won, so this
        /// only covers that signal — not spawning the next server process.
        /// </summary>
        const float DedicatedCloseWaitSeconds = 12f;

        /// <summary>Void glass fill — same family as the eliminated overlay.</summary>
        static readonly Color VoidFill = new Color(0.012f, 0.016f, 0.028f, 0.97f);

        /// <summary>Ice caption used for telemetry labels and the menu button.</summary>
        static readonly Color IceCaption = new Color(0.62f, 0.78f, 0.95f, 0.92f);

        /// <summary>Near-white body copy on the dark card.</summary>
        static readonly Color BodyText = new Color(0.88f, 0.92f, 0.98f, 1f);

        /// <summary>Dimmer body for a hull that is dead at the moment of victory.</summary>
        static readonly Color DeadText = new Color(0.62f, 0.68f, 0.76f, 0.85f);

        /// <summary>
        /// True while the congrats card is visible. <see cref="GameplayCursorController"/>
        /// reads this to restore the OS arrow over the menu button.
        /// </summary>
        public static bool IsShowing { get; private set; }

        /// <summary>
        /// [UNITY] Domain Reload off leaves this static hot. Called from
        /// <see cref="GameplayCursorController"/> before scene load.
        /// </summary>
        public static void ClearShowingFlag() => IsShowing = false;

        /// <summary>Root canvas. Hidden until a team wins.</summary>
        [SerializeField] GameObject overlayRoot;

        /// <summary>Big "{Team} Wins" line, tinted with that team's color.</summary>
        [SerializeField] TextMeshProUGUI titleText;

        /// <summary>Disconnect button. Wired once when the card is built.</summary>
        [SerializeField] Button continueButton;

        /// <summary>Thin team-color stripe along the left edge of the card.</summary>
        Image _teamRail;

        /// <summary>Frozen match length, captured the frame the win first arrives.</summary>
        TextMeshProUGUI _timeValue;

        /// <summary>Winning team's worlds over every world that can be owned.</summary>
        TextMeshProUGUI _worldsValue;

        /// <summary>Sum of combined scores on the winning team.</summary>
        TextMeshProUGUI _scoreValue;

        /// <summary>Ace, miner, and marshal cards. Index matches <see cref="SeatOrder"/>.</summary>
        readonly SeatWidgets[] _seats = new SeatWidgets[4];

        /// <summary>Scroll content. Rows are parented here once, then left alone.</summary>
        RectTransform _scrollContent;

        /// <summary>So the roster opens at the winning team, not the bottom of the list.</summary>
        ScrollRect _scroll;

        /// <summary>Shown inside the scroll area until the snapshot lands, then hidden.</summary>
        TextMeshProUGUI _boardStatus;

        /// <summary>Winning team we have already started painting. None = card is down.</summary>
        TeamId _shownWinner = TeamId.None;

        /// <summary>True after the roster has been copied. Update stops touching the card.</summary>
        bool _snapshotLocked;

        /// <summary>Unscaled time when we first saw this win, for the retry window.</summary>
        float _snapshotStartedAt;

        /// <summary>Match seconds frozen at the win, so the chip does not keep climbing.</summary>
        float _frozenMatchSeconds;

        /// <summary>True while <see cref="TitanOrbitSessionManager.ReturnToMainMenuAsync"/> is in flight.</summary>
        bool _leaving;

        /// <summary>
        /// True after Return is clicked until the match close finishes and the menu may appear.
        /// Update must not dismiss the card during this window.
        /// </summary>
        bool _holdingForClose;

        /// <summary>Button caption. Switches to CLOSING MATCH while the server close runs.</summary>
        TextMeshProUGUI _returnLabel;

        /// <summary>Same GameObject as this component. Clears menu latches before disconnect.</summary>
        NceGameFlowController _flow;

        /// <summary>Reused roster. Cleared on each snapshot attempt.</summary>
        readonly List<ScoreRow> _rows = new List<ScoreRow>(32);

        /// <summary>Honor lines for the snapshot we are painting. Cleared each paint.</summary>
        readonly List<HonorLine> _honorLines = new List<HonorLine>(14);

        /// <summary>Token already shown. The next win waits for a newer roster.</summary>
        int _lockedHonorToken;

        /// <summary>Roster token at the moment this card opened. Equal means the old match.</summary>
        int _honorBaseline;

        /// <summary>Section caption. Hidden when nobody earned an honor.</summary>
        GameObject _honorsLabel;

        /// <summary>Two-column grid of honor cells.</summary>
        RectTransform _honorsRoot;

        /// <summary>One horizontal pair. Hidden when both cells are empty.</summary>
        readonly GameObject[] _honorRows = new GameObject[7];

        /// <summary>Fourteen honor cells, row-major. Unused cells stay inactive.</summary>
        readonly HonorCell[] _honorCells = new HonorCell[14];

        /// <summary>
        /// Shared hover card for the honor grid. Built once under the overlay canvas.
        /// The UI assembly owns <c>ShipStatTooltipChrome</c>; this Game assembly cannot
        /// reference it, so the tip copies that same void-glass palette locally
        /// (same split as the death plaque).
        /// </summary>
        GameObject _honorTipRoot;

        /// <summary>Thin top rail. Recolored to the hovered pilot's team.</summary>
        Image _honorTipAccent;

        /// <summary>Honor title in the tip header.</summary>
        TextMeshProUGUI _honorTipCaption;

        /// <summary>One- or two-sentence meaning of the hovered honor.</summary>
        TextMeshProUGUI _honorTipBody;

        /// <summary>
        /// Cell currently under the pointer. An exit from a different cell must not
        /// hide a tip that a newer enter just opened.
        /// </summary>
        HonorHover _honorTipSource;

        /// <summary>Tip width in canvas units. Wide enough for two wrapped sentences.</summary>
        const float HonorTipWidth = 360f;

        /// <summary>Floor so a one-line blurb still looks like a card, not a sliver.</summary>
        const float HonorTipMinHeight = 78f;

        /// <summary>Planet ids borrowed from <see cref="EcsGameBridge.CopyKnownPlanetIds"/>.</summary>
        readonly List<int> _planetIds = new List<int>(32);

        /// <summary>Owned planets per team index (Team A = 0). Length 5.</summary>
        readonly int[] _planetsByTeam = new int[5];

        /// <summary>
        /// One pilot on the results card. Copied from ghosted ship stats, not live cargo.
        /// </summary>
        struct ScoreRow
        {
            /// <summary>[NETCODE] GhostOwner.NetworkId. Tie-break and name lookup.</summary>
            public int NetworkId;

            /// <summary>Team this hull was on when the match ended.</summary>
            public TeamId Team;

            /// <summary>Roster name, already truncated for the row.</summary>
            public string Name;

            /// <summary>Match-long enemy ships destroyed.</summary>
            public int Kills;

            /// <summary>Match-long gems deposited at moons.</summary>
            public int Gems;

            /// <summary>Match-long troops unloaded onto planets.</summary>
            public int People;

            /// <summary>Match-long gems given away that teammates then used.</summary>
            public int Shared;

            /// <summary>Ghosted match score. An enemy kill moves half of this onto the killer.</summary>
            public int Score;

            /// <summary>True for this machine's ship, so the row can be highlighted.</summary>
            public bool IsLocal;

            /// <summary>True when the hull was dead at the snapshot.</summary>
            public bool IsDead;

            /// <summary>1-based place across every team, by combined score.</summary>
            public int GlobalRank;
        }

        /// <summary>The three Command Deck cards. Built once, text swapped on snapshot.</summary>
        struct SeatWidgets
        {
            /// <summary>Card fill. Gold wash when someone earned the seat.</summary>
            public Image Background;

            /// <summary>Pilot name, or an em dash when nobody scored in that category.</summary>
            public TextMeshProUGUI Name;

            /// <summary>Winning stat, for example "12 KILLS".</summary>
            public TextMeshProUGUI Stat;
        }

        /// <summary>One painted honor: title, pilot, winning total, and the hover blurb.</summary>
        struct HonorLine
        {
            public string Title;
            public string Name;
            public string Value;
            public string Description;
            public TeamId Team;
            public bool IsLocal;
        }

        /// <summary>One cell in the honors grid. Built once, filled on snapshot.</summary>
        struct HonorCell
        {
            public GameObject Root;
            public Image Background;
            public TextMeshProUGUI Title;
            public TextMeshProUGUI Name;
            public TextMeshProUGUI Value;
            public HonorHover Hover;
        }

        /// <summary>Build the card once and keep it hidden until a team wins.</summary>
        void Awake()
        {
            _flow = GetComponent<NceGameFlowController>();
            EnsureUi();
            Hide();
        }

        /// <summary>
        /// Watches the ghosted match singleton. The frame a winner appears we open the
        /// card and copy stats. After that copy lands, this method does nothing until
        /// the winner clears (leave match, or a new session on the same scene).
        /// </summary>
        void Update()
        {
            // Close is still running. Keep this card up and leave the main menu hidden.
            if (_holdingForClose)
            {
                EnsureUi();
                if (overlayRoot != null && !overlayRoot.activeSelf)
                    overlayRoot.SetActive(true);
                IsShowing = true;
                return;
            }

            // --- No winner ---
            // Also clears the leave latch. Disconnect keeps this component alive on
            // the menu root; if _leaving stayed true, the next match could never open.
            bool haveWinner = EcsGameBridge.TryGetMatchState(out var match) && match.WinningTeam != TeamId.None;
            if (!haveWinner)
            {
                if (_shownWinner != TeamId.None || IsShowing || _leaving)
                    Dismiss();
                return;
            }

            // The button already hid the card. Do not pop it again while disconnect runs.
            if (_leaving)
                return;

            if (_shownWinner != match.WinningTeam)
                BeginShow(match.WinningTeam, match.MatchTimer);
            else if (!_snapshotLocked)
                TrySnapshot();
        }

        /// <summary>
        /// Opens the card immediately with the team name and frozen clock, then starts
        /// the short wait for ship ghosts.
        /// </summary>
        /// <param name="team">Winning team from the ghosted match singleton.</param>
        /// <param name="matchSeconds">Elapsed seconds at the moment we first saw the win.</param>
        void BeginShow(TeamId team, float matchSeconds)
        {
            // --- Latch this win ---
            // Drop any roster left over from a previous match on this same scene.
            _rows.Clear();
            _shownWinner = team;
            _frozenMatchSeconds = matchSeconds;
            _snapshotStartedAt = Time.unscaledTime;
            _snapshotLocked = false;
            _honorBaseline = _lockedHonorToken;

            EnsureUi();
            if (overlayRoot != null)
                overlayRoot.SetActive(true);
            IsShowing = true;

            PaintHeader(team);
            PaintSeatsUnclaimed();
            HideHonors();
            if (_boardStatus != null)
            {
                _boardStatus.gameObject.SetActive(true);
                _boardStatus.text = "READING MATCH TELEMETRY";
            }

            if (continueButton != null)
                continueButton.interactable = true;

            TrySnapshot();
        }

        /// <summary>
        /// Copies ships and planet ownership once they are readable. Retries for
        /// <see cref="SnapshotRetrySeconds"/>, or up to <see cref="SnapshotBlockedSeconds"/>
        /// while ship gathers are illegal, then paints whatever we have (even an
        /// empty roster) so the button is never stuck behind a spinner.
        /// </summary>
        void TrySnapshot()
        {
            // [TITAN-ORBIT] Do not ToEntityArray ships while join-settle forbids it.
            // Hold the "reading" line instead of freezing an empty roster.
            bool gatherBlocked = ClientJoinSettleCache.ShouldSkipShipEntityQueries;
            bool gotShips = !gatherBlocked && TryCopyShips();
            bool honorsFresh = MatchHonorRoster.HasArrived
                && MatchHonorRoster.Token != 0
                && MatchHonorRoster.Token != _honorBaseline;
            if (!gotShips || !honorsFresh)
            {
                float limit = gatherBlocked ? SnapshotBlockedSeconds : SnapshotRetrySeconds;
                if (Time.unscaledTime - _snapshotStartedAt < limit)
                    return;
            }

            // --- Freeze the card ---
            // [TITAN-ORBIT] One copy. The server keeps simulating after the win, but
            // the congrats numbers stay the moment domination landed.
            AssignGlobalRanks();
            PaintHeader(_shownWinner);
            PaintCommandDeck(_shownWinner);
            PaintHonors(honorsFresh);
            PaintScoreboard(_shownWinner);
            if (honorsFresh)
                _lockedHonorToken = MatchHonorRoster.Token;
            _snapshotLocked = true;
        }

        /// <summary>
        /// One ship-archetype read on the client presentation world. Skipped while
        /// join-settle still forbids ship gathers — we retry next frame instead.
        /// </summary>
        /// <returns>True when at least one teamed ship was copied.</returns>
        bool TryCopyShips()
        {
            _rows.Clear();

            // [TITAN-ORBIT] Same gate as minimap ship sync. A gather during ship
            // Instantiates has crashed the client; waiting out the retry window is safer.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            World world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;

            // Names first, then the ship copy, so the roster does not paint "Player N"
            // for someone whose name was already announced.
            EcsGameBridge.RefreshPlayerDisplayNameCache();

            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);

            int localId = EcsGameBridge.GetLocalNetworkId();
            for (int i = 0; i < entities.Length; i++)
            {
                ShipState ship = states[i];
                if (ship.Team == TeamId.None || ship.AwaitingTeamSelection)
                    continue;

                int networkId = owners[i].NetworkId;
                int kills = 0;
                int gems = 0;
                int people = 0;
                int shared = 0;
                int score = 0;
                if (em.HasComponent<ShipMatchStats>(entities[i]))
                {
                    ShipMatchStats stats = em.GetComponentData<ShipMatchStats>(entities[i]);
                    kills = Mathf.Max(0, stats.Kills);
                    gems = Mathf.Max(0, stats.GemsDeposited);
                    people = Mathf.Max(0, stats.PeopleDelivered);
                    shared = Mathf.Max(0, stats.GemsShared);
                    score = Mathf.Max(0, stats.Score);
                }

                _rows.Add(new ScoreRow
                {
                    NetworkId = networkId,
                    Team = ship.Team,
                    Name = TruncateName(EcsGameBridge.GetCachedPlayerDisplayName(networkId)),
                    Kills = kills,
                    Gems = gems,
                    People = people,
                    Shared = shared,
                    Score = score,
                    IsLocal = networkId > 0 && networkId == localId,
                    IsDead = ship.IsDead,
                });
            }

            return _rows.Count > 0;
        }

        /// <summary>
        /// Writes 1-based places. Higher combined score wins; kills break ties; then
        /// the lower NetworkId, matching the in-match leaderboard.
        /// </summary>
        void AssignGlobalRanks()
        {
            _rows.Sort(CompareScoreDesc);
            for (int i = 0; i < _rows.Count; i++)
            {
                ScoreRow row = _rows[i];
                row.GlobalRank = i + 1;
                _rows[i] = row;
            }
        }

        /// <summary>Score, then kills, then lower NetworkId. Used by <see cref="List{T}.Sort"/>.</summary>
        static int CompareScoreDesc(ScoreRow a, ScoreRow b)
        {
            int c = b.Score.CompareTo(a.Score);
            if (c != 0)
                return c;
            c = b.Kills.CompareTo(a.Kills);
            if (c != 0)
                return c;
            return a.NetworkId.CompareTo(b.NetworkId);
        }

        /// <summary>Team name, clock, worlds held, and the winning team's combined score.</summary>
        /// <param name="team">Winning team. Colors the title and the side rail.</param>
        void PaintHeader(TeamId team)
        {
            Color teamColor = team.ToColor();
            if (_teamRail != null)
                _teamRail.color = teamColor;

            if (titleText != null)
            {
                titleText.text = team.ToDisplayName().ToUpperInvariant() + " WINS";
                titleText.color = teamColor;
            }

            CountPlanets(out int capturable);
            int teamIndex = (int)team - 1;
            int owned = teamIndex >= 0 && teamIndex < _planetsByTeam.Length
                ? _planetsByTeam[teamIndex]
                : 0;

            int teamScore = 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Team == team)
                    teamScore += _rows[i].Score;
            }

            if (_timeValue != null)
                _timeValue.text = FormatMatchTime(_frozenMatchSeconds);
            if (_worldsValue != null)
            {
                // Empty cache means the planet list is not ready. A win no longer
                // implies every world was taken, so we do not invent a full tally.
                _worldsValue.text = _planetIds.Count == 0
                    ? "—"
                    : owned + "/" + capturable;
            }
            if (_scoreValue != null)
                _scoreValue.text = _snapshotLocked || _rows.Count > 0
                    ? FormatInt(teamScore)
                    : "—";
        }

        /// <summary>
        /// Tallies owned worlds from the bridge planet cache (no new map-body query)
        /// and the session recipe so the denominator is every capturable planet.
        /// </summary>
        /// <param name="capturable">Worlds that can be owned. At least 1.</param>
        void CountPlanets(out int capturable)
        {
            for (int i = 0; i < _planetsByTeam.Length; i++)
                _planetsByTeam[i] = 0;

            int teamCount = 2;
            if (EcsGameBridge.TryGetActiveTeamCount(out int active) && active > 0)
                teamCount = Mathf.Clamp(active, 1, 5);
            else if (MapSessionMetaCache.TeamCount > 0)
                teamCount = Mathf.Clamp(MapSessionMetaCache.TeamCount, 1, 5);

            // [HYBRID] CopyKnownPlanetIds reads the per-frame cache EcsGameBridge
            // already maintains. It does not walk the map when join-settle skipped it.
            EcsGameBridge.CopyKnownPlanetIds(_planetIds);
            for (int i = 0; i < _planetIds.Count; i++)
            {
                if (!EcsGameBridge.TryGetPlanetStateByPlanetId(_planetIds[i], out PlanetState planet))
                    continue;
                int index = (int)planet.Ownership - 1;
                if (index < 0 || index >= teamCount || index >= _planetsByTeam.Length)
                    continue;
                _planetsByTeam[index]++;
            }

            int metaTotal = 0;
            if (MapSessionMetaCache.LivePlanetCount > 0)
                metaTotal = MapSessionMetaCache.LivePlanetCount;
            else if (MapSessionMetaCache.TeamCount > 0 || MapSessionMetaCache.NeutralPlanetCount > 0)
            {
                metaTotal = Mathf.Max(0, MapSessionMetaCache.TeamCount)
                            + Mathf.Max(0, MapSessionMetaCache.NeutralPlanetCount);
            }

            capturable = Mathf.Max(_planetIds.Count, metaTotal);
            if (capturable <= 0)
                capturable = Mathf.Max(1, teamCount);
        }

        /// <summary>Clears the four seats while we are still waiting on ship ghosts.</summary>
        void PaintSeatsUnclaimed()
        {
            for (int i = 0; i < _seats.Length; i++)
                PaintSeat(_seats[i], claimed: false, "—", "UNCLAIMED");
        }

        /// <summary>
        /// Names the winning team's category leaders from lifetime match totals.
        /// Dead hulls still qualify — an ace who died on the last push keeps the seat.
        /// Zero in a category leaves that card unclaimed. One pilot can hold all four.
        /// </summary>
        /// <param name="team">Winning team. Other teams are not on the Command Deck.</param>
        void PaintCommandDeck(TeamId team)
        {
            int aceId = 0, minerId = 0, marshalId = 0, quartermasterId = 0;
            int aceStat = 0, minerStat = 0, marshalStat = 0, quartermasterStat = 0;
            string aceName = "—", minerName = "—", marshalName = "—", quartermasterName = "—";

            for (int i = 0; i < _rows.Count; i++)
            {
                ScoreRow row = _rows[i];
                if (row.Team != team || row.NetworkId <= 0)
                    continue;

                if (TeamCommandRoleRules.IsBetterTop(row.Kills, row.NetworkId, aceStat, aceId))
                {
                    aceStat = row.Kills;
                    aceId = row.NetworkId;
                    aceName = row.Name;
                }

                if (TeamCommandRoleRules.IsBetterTop(row.Gems, row.NetworkId, minerStat, minerId))
                {
                    minerStat = row.Gems;
                    minerId = row.NetworkId;
                    minerName = row.Name;
                }

                if (TeamCommandRoleRules.IsBetterTop(row.People, row.NetworkId, marshalStat, marshalId))
                {
                    marshalStat = row.People;
                    marshalId = row.NetworkId;
                    marshalName = row.Name;
                }

                if (TeamCommandRoleRules.IsBetterTop(row.Shared, row.NetworkId, quartermasterStat, quartermasterId))
                {
                    quartermasterStat = row.Shared;
                    quartermasterId = row.NetworkId;
                    quartermasterName = row.Name;
                }
            }

            PaintSeat(_seats[0], aceId > 0, aceName, FormatInt(aceStat) + " KILLS");
            PaintSeat(_seats[1], minerId > 0, minerName, FormatInt(minerStat) + " GEMS");
            PaintSeat(_seats[2], marshalId > 0, marshalName, FormatInt(marshalStat) + " TROOPS");
            PaintSeat(_seats[3], quartermasterId > 0, quartermasterName, FormatInt(quartermasterStat) + " GIVEN");
        }

        /// <summary>Hides the honors block while the roster is still in flight.</summary>
        void HideHonors()
        {
            HideHonorTip(null);
            if (_honorsLabel != null)
                _honorsLabel.SetActive(false);
            if (_honorsRoot != null)
                _honorsRoot.gameObject.SetActive(false);
        }

        /// <summary>
        /// Match-wide awards. Empty categories stay hidden. Bots compete for the
        /// same lines as players.
        /// <paramref name="useRoster"/> is false when the win RPC arrived without a
        /// fresh honor broadcast, so the strip stays empty rather than repeating
        /// the previous match.
        /// </summary>
        void PaintHonors(bool useRoster)
        {
            _honorLines.Clear();
            if (useRoster)
            {
                AddBestInt("ASTEROIDS DESTROYED", static row => row.AsteroidsDestroyed, "");
                AddBestInt("PLANETS CAPTURED", static row => row.PlanetsCaptured, "");
                AddBestFloat("GEMS GIFTED", static row => row.GemsGifted, "");
                AddBestFloat("DAMAGE TAKEN", static row => row.DamageTaken, "");
                AddBestInt("MOST DEATHS", static row => row.Deaths, "");
                AddBestFloat("DAMAGE DEALT", static row => row.DamageDealt, "");
                AddBestFloat("BEST HEALER", static row => row.HealingDone, "");
                AddBestFloat("GEMS MINED", static row => row.GemsMined, "");
                AddBestInt("TROOPS STOLEN", static row => row.TroopsStolen, "");
                AddBestFloat("RAM DAMAGE", static row => row.RamDamage, "");
                AddBestInt("BIGGEST HAUL", static row => row.LargestDeposit, "");
                AddNamed("FIRST BLOOD", MatchHonorRoster.FirstBloodNetworkId, "1ST KILL");
                AddNamed("WINNING CAPTURE", MatchHonorRoster.MatchPointNetworkId, "LAST WORLD");
            }

            ApplyHonorLines();
        }

        void AddBestInt(string title, System.Func<MatchHonorRow, int> read, string suffix)
        {
            int bestId = 0;
            int bestStat = 0;
            MatchHonorRow best = default;
            for (int i = 0; i < MatchHonorRoster.Count; i++)
            {
                MatchHonorRow row = MatchHonorRoster.Get(i);
                if (row.NetworkId <= 0)
                    continue;
                int stat = read(row);
                if (!TeamCommandRoleRules.IsBetterTop(stat, row.NetworkId, bestStat, bestId))
                    continue;
                bestStat = stat;
                bestId = row.NetworkId;
                best = row;
            }

            if (bestId <= 0)
                return;
            AddLine(title, best.NetworkId, best.Team, FormatInt(bestStat) + suffix);
        }

        void AddBestFloat(string title, System.Func<MatchHonorRow, float> read, string suffix)
        {
            int bestId = 0;
            float bestStat = 0f;
            MatchHonorRow best = default;
            for (int i = 0; i < MatchHonorRoster.Count; i++)
            {
                MatchHonorRow row = MatchHonorRoster.Get(i);
                if (row.NetworkId <= 0)
                    continue;
                float stat = read(row);
                if (!IsBetterFloat(stat, row.NetworkId, bestStat, bestId))
                    continue;
                bestStat = stat;
                bestId = row.NetworkId;
                best = row;
            }

            if (bestId <= 0)
                return;
            AddLine(title, best.NetworkId, best.Team, FormatAmount(bestStat) + suffix);
        }

        void AddNamed(string title, int networkId, string value)
        {
            if (networkId <= 0)
                return;

            TeamId team = TeamId.None;
            for (int i = 0; i < MatchHonorRoster.Count; i++)
            {
                MatchHonorRow row = MatchHonorRoster.Get(i);
                if (row.NetworkId != networkId)
                    continue;
                team = row.Team;
                break;
            }

            AddLine(title, networkId, team, value);
        }

        void AddLine(string title, int networkId, TeamId team, string value)
        {
            bool isLocal = false;
            string name = "Pilot";
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].NetworkId != networkId)
                    continue;
                name = _rows[i].Name;
                isLocal = _rows[i].IsLocal;
                if (team == TeamId.None)
                    team = _rows[i].Team;
                break;
            }

            if (name == "Pilot")
                name = TruncateName(EcsGameBridge.GetCachedPlayerDisplayName(networkId));
            if (!isLocal)
                isLocal = networkId > 0 && networkId == EcsGameBridge.GetLocalNetworkId();

            _honorLines.Add(new HonorLine
            {
                Title = title,
                Name = name,
                Value = value,
                Description = DescribeHonor(title),
                Team = team,
                IsLocal = isLocal,
            });
        }

        /// <summary>
        /// Player-facing meaning of one honor title. Kept next to the paint path so the
        /// hover tip and the roster use the same words. Biggest Haul is the most gems
        /// unloaded in one continuous moon deposit, summed across every beat of that sit-down.
        /// </summary>
        /// <param name="title">Exact title string passed to <see cref="AddLine"/>.</param>
        static string DescribeHonor(string title)
        {
            switch (title)
            {
                case "ASTEROIDS DESTROYED":
                    return "Rocks this pilot broke. Credit goes to whoever removed the most health, or the miner who emptied the rock.";
                case "PLANETS CAPTURED":
                    return "Worlds this pilot led the troop siege on when ownership flipped.";
                case "GEMS GIFTED":
                    return "Gem value teammates picked up after this ship dumped cargo on purpose.";
                case "DAMAGE TAKEN":
                    return "Hull health this ship actually lost.";
                case "MOST DEATHS":
                    return "Times this hull was destroyed, including rocks and rams.";
                case "DAMAGE DEALT":
                    return "Hull health this pilot removed from enemy ships.";
                case "BEST HEALER":
                    return "Health restored on a teammate's hull. Self-heals do not count.";
                case "GEMS MINED":
                    return "Gem value pulled out of rocks. Separate from gems deposited at a moon.";
                case "TROOPS STOLEN":
                    return "Enemy troops drained by unloads that did not capture the world.";
                case "RAM DAMAGE":
                    return "Hull health removed from enemy ships by ramming.";
                case "BIGGEST HAUL":
                    return "Most gems unloaded in one continuous deposit. The whole cargo drop counts, not each beat.";
                case "FIRST BLOOD":
                    return "First pilot to destroy an enemy ship this match.";
                case "WINNING CAPTURE":
                    return "Top troop contributor on the last world this match captured.";
                default:
                    return string.Empty;
            }
        }

        void ApplyHonorLines()
        {
            if (_honorsRoot == null)
                return;

            int count = _honorLines.Count;
            bool show = count > 0;
            if (_honorsLabel != null)
                _honorsLabel.SetActive(show);
            _honorsRoot.gameObject.SetActive(show);
            if (!show)
                return;

            int rowCount = (count + 1) / 2;
            var rootLe = _honorsRoot.GetComponent<LayoutElement>();
            if (rootLe != null)
            {
                float height = rowCount * 22f;
                rootLe.preferredHeight = height;
                rootLe.minHeight = height;
            }

            for (int i = 0; i < _honorRows.Length; i++)
            {
                if (_honorRows[i] != null)
                    _honorRows[i].SetActive(i < rowCount);
            }

            for (int i = 0; i < _honorCells.Length; i++)
            {
                HonorCell cell = _honorCells[i];
                if (cell.Root == null)
                    continue;
                bool on = i < count;
                cell.Root.SetActive(on);
                if (!on)
                {
                    // A hidden cell can still be the one the pointer was on.
                    if (cell.Hover != null && cell.Hover == _honorTipSource)
                        HideHonorTip(null);
                    continue;
                }

                HonorLine line = _honorLines[i];
                Color teamColor = line.Team != TeamId.None ? line.Team.ToColor() : BodyText;
                if (cell.Hover != null)
                {
                    cell.Hover.Title = line.Title;
                    cell.Hover.Body = line.Description;
                    cell.Hover.Accent = teamColor;
                }
                if (cell.Background != null)
                {
                    cell.Background.color = line.IsLocal
                        ? new Color(teamColor.r, teamColor.g, teamColor.b, 0.22f)
                        : new Color(0.03f, 0.04f, 0.07f, 0.9f);
                }

                if (cell.Title != null)
                    cell.Title.text = line.Title;
                if (cell.Name != null)
                {
                    cell.Name.text = line.Name;
                    cell.Name.color = line.IsLocal ? Color.white : teamColor;
                }

                if (cell.Value != null)
                    cell.Value.text = line.Value;
            }

            // Names were just written. Rebuild once so ellipsis uses the locked columns
            // instead of each name's preferred width.
            LayoutRebuilder.ForceRebuildLayoutImmediate(_honorsRoot);
        }

        /// <summary>Higher value wins. Equal value → lower NetworkId.</summary>
        static bool IsBetterFloat(float candidate, int candidateId, float current, int currentId)
        {
            if (currentId <= 0)
                return candidate > 0.0001f;
            if (candidate > current + 0.0001f)
                return true;
            if (candidate < current - 0.0001f)
                return false;
            return candidateId > 0 && candidateId < currentId;
        }

        /// <summary>Writes one Command Deck card. Gold wash only when the seat was earned.</summary>
        static void PaintSeat(SeatWidgets seat, bool claimed, string name, string stat)
        {
            if (seat.Background != null)
            {
                seat.Background.color = claimed
                    ? new Color(TeamCommanderRules.Gold.r, TeamCommanderRules.Gold.g, TeamCommanderRules.Gold.b, 0.16f)
                    : new Color(0.03f, 0.04f, 0.07f, 0.95f);
            }

            if (seat.Name != null)
            {
                seat.Name.text = name;
                seat.Name.color = claimed ? TeamCommanderRules.Gold : DeadText;
            }

            if (seat.Stat != null)
            {
                seat.Stat.text = claimed ? stat : "UNCLAIMED";
                seat.Stat.color = claimed ? BodyText : IceCaption;
            }
        }

        /// <summary>
        /// Rebuilds the scrolling roster. Winning team first, then the other teams
        /// in A–E order. Rows stay in global score order inside each team.
        /// </summary>
        /// <param name="winner">Team that just won. Their block is on top.</param>
        void PaintScoreboard(TeamId winner)
        {
            if (_scrollContent == null)
                return;

            for (int i = _scrollContent.childCount - 1; i >= 0; i--)
                Destroy(_scrollContent.GetChild(i).gameObject);

            if (_rows.Count == 0)
            {
                if (_boardStatus != null)
                {
                    _boardStatus.gameObject.SetActive(true);
                    _boardStatus.text = "NO CREW TELEMETRY";
                }

                return;
            }

            if (_boardStatus != null)
                _boardStatus.gameObject.SetActive(false);

            int teamCount = 5;
            if (EcsGameBridge.TryGetActiveTeamCount(out int active) && active > 0)
                teamCount = Mathf.Clamp(active, 1, 5);

            AddTeamBlock(winner);
            for (int i = 0; i < teamCount; i++)
            {
                TeamId team = (TeamId)(i + 1);
                if (team == winner)
                    continue;
                AddTeamBlock(team);
            }

            if (_scroll != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_scrollContent);
                _scroll.verticalNormalizedPosition = 1f;
            }
        }

        /// <summary>One team header plus that team's pilots. Skips a team with nobody on it.</summary>
        /// <param name="team">Faction to append under the current scroll cursor.</param>
        void AddTeamBlock(TeamId team)
        {
            int count = 0;
            int teamScore = 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Team != team)
                    continue;
                count++;
                teamScore += _rows[i].Score;
            }

            if (count == 0)
                return;

            Color teamColor = team.ToColor();
            var header = CreateText(_scrollContent, "TeamHeader", 15f, FontStyles.Bold, TextAlignmentOptions.MidlineLeft);
            header.color = teamColor;
            header.text = team.ToDisplayName().ToUpperInvariant() + "    " + FormatInt(teamScore);
            var headerLe = header.gameObject.AddComponent<LayoutElement>();
            headerLe.preferredHeight = 26f;
            headerLe.minHeight = 26f;

            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Team != team)
                    continue;
                AddScoreRow(_rows[i], teamColor);
            }
        }

        /// <summary>One pilot line: place, name, score, and the three raw stats.</summary>
        /// <param name="row">Already ranked snapshot row.</param>
        /// <param name="teamColor">Used as a hairline on the local player's row.</param>
        void AddScoreRow(ScoreRow row, Color teamColor)
        {
            var go = new GameObject("Row", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            go.transform.SetParent(_scrollContent, false);

            var bg = go.GetComponent<Image>();
            bg.raycastTarget = false;
            bg.color = row.IsLocal
                ? new Color(teamColor.r, teamColor.g, teamColor.b, 0.22f)
                : new Color(0.03f, 0.04f, 0.07f, 0.72f);

            var layout = go.GetComponent<HorizontalLayoutGroup>();
            layout.padding = new RectOffset(8, 8, 0, 0);
            layout.spacing = 6f;
            layout.childAlignment = TextAnchor.MiddleLeft;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;

            var le = go.GetComponent<LayoutElement>();
            le.preferredHeight = 28f;
            le.minHeight = 28f;

            Color text = row.IsDead ? DeadText : BodyText;
            string name = row.Name;

            AddCell(go.transform, "#" + row.GlobalRank, 52f, text, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
            AddCell(go.transform, name, 0f, row.IsLocal ? Color.white : text, TextAlignmentOptions.MidlineLeft, FontStyles.Normal);
            AddCell(go.transform, FormatInt(row.Score), 88f, text, TextAlignmentOptions.MidlineRight, FontStyles.Bold);
            AddCell(go.transform, row.Kills + " K", 64f, IceCaption, TextAlignmentOptions.MidlineRight, FontStyles.Normal);
            AddCell(go.transform, row.Gems + " G", 72f, IceCaption, TextAlignmentOptions.MidlineRight, FontStyles.Normal);
            AddCell(go.transform, row.People + " T", 64f, IceCaption, TextAlignmentOptions.MidlineRight, FontStyles.Normal);
        }

        /// <summary>
        /// Fixed-width stat cell, or a flexible name cell when <paramref name="width"/> is 0.
        /// </summary>
        static void AddCell(
            Transform parent,
            string text,
            float width,
            Color color,
            TextAlignmentOptions align,
            FontStyles style)
        {
            var tmp = CreateText(parent, "Cell", 15f, style, align);
            tmp.color = color;
            tmp.text = text;
            var cell = tmp.gameObject.AddComponent<LayoutElement>();
            if (width <= 0f)
            {
                cell.flexibleWidth = 1f;
                cell.minWidth = 80f;
            }
            else
            {
                cell.preferredWidth = width;
                cell.minWidth = width;
            }
        }

        /// <summary>
        /// Menu button. Dedicated clients wait briefly for the server's close signal,
        /// then disconnect. The main menu is allowed only after that.
        /// </summary>
        void OnReturnToMenuClicked()
        {
            if (_leaving)
                return;

            _leaving = true;
            _holdingForClose = true;
            MatchCloseGate.BeginClientWait();
            if (continueButton != null)
                continueButton.interactable = false;
            if (_returnLabel != null)
                _returnLabel.text = "CLOSING MATCH";
            if (_boardStatus != null)
            {
                _boardStatus.gameObject.SetActive(true);
                _boardStatus.text = "CLOSING MATCH";
            }

            StartCoroutine(LeaveAfterMatchClose());
        }

        /// <summary>
        /// Waits for the dedicated close signal on the player loop, then disconnects.
        /// A coroutine is required here: <c>Task.Delay</c> never resumes on WebGL, so the
        /// old async wait left the button on CLOSING MATCH forever.
        /// </summary>
        IEnumerator LeaveAfterMatchClose()
        {
            var session = TitanOrbitSessionManager.Instance;
            if (session == null)
            {
                FinishCloseLeave(restoreCard: true);
                yield break;
            }

            yield return WaitForDedicatedMatchClose();

            var leave = session.ReturnToMainMenuAsync();
            while (leave != null && !leave.IsCompleted)
                yield return null;

            if (leave != null && leave.IsFaulted)
            {
                Debug.LogError("[MatchEnd] Leave failed: " + leave.Exception.GetBaseException().Message);
                FinishCloseLeave(restoreCard: true);
                yield break;
            }

            if (_flow != null)
                _flow.NotifyReturningToMainMenu();
            Hide();
            FinishCloseLeave(restoreCard: false);
        }

        /// <summary>
        /// Dedicated clients stay on the card until the server reports the finished game
        /// is closed, or <see cref="DedicatedCloseWaitSeconds"/> passes. A dropped
        /// connection counts as closed. Local play skips this — disposing the server
        /// world happens inside the leave call that follows.
        /// </summary>
        IEnumerator WaitForDedicatedMatchClose()
        {
            if (!TitanOrbitSessionManager.IsDedicatedOnlineClient)
                yield break;
            if (MatchCloseGate.ServerCloseCompleted)
                yield break;

            float start = Time.unscaledTime;
            while (!MatchCloseGate.ServerCloseCompleted)
            {
                if (!EcsGameBridge.HasClientNetworkId())
                    yield break;
                if (Time.unscaledTime - start >= DedicatedCloseWaitSeconds)
                {
                    Debug.LogWarning("[MatchEnd] Match close did not confirm before timeout — showing the main menu.");
                    yield break;
                }

                yield return null;
            }
        }

        /// <summary>Drops the menu hold. Optionally puts the card back if leave failed early.</summary>
        void FinishCloseLeave(bool restoreCard)
        {
            _holdingForClose = false;
            MatchCloseGate.Release();
            if (!restoreCard)
            {
                _leaving = false;
                return;
            }

            _leaving = false;
            if (continueButton != null)
                continueButton.interactable = true;
            if (_returnLabel != null)
                _returnLabel.text = "RETURN TO MAIN MENU";
            if (_shownWinner != TeamId.None && overlayRoot != null)
            {
                overlayRoot.SetActive(true);
                IsShowing = true;
            }
        }

        /// <summary>Drops the win latch so a later match on this scene can show the card again.</summary>
        void Dismiss()
        {
            _shownWinner = TeamId.None;
            _snapshotLocked = false;
            _leaving = false;
            Hide();
        }

        /// <summary>Hides the canvas and clears <see cref="IsShowing"/> so combat cursors can return.</summary>
        void Hide()
        {
            HideHonorTip(null);
            if (overlayRoot != null)
                overlayRoot.SetActive(false);
            IsShowing = false;
        }

        /// <summary>[UNITY] Clears the static flag if this instance was the one showing.</summary>
        void OnDestroy()
        {
            if (IsShowing)
                IsShowing = false;
        }

        /// <summary>
        /// Builds the void-glass card if this component does not already own one.
        /// A hot-reload leftover named MatchEndOverlay is destroyed and replaced,
        /// because the old card was only a title and a Continue button.
        /// </summary>
        void EnsureUi()
        {
            if (overlayRoot != null && titleText != null && continueButton != null && _scrollContent != null && _honorsRoot != null)
                return;

            Transform existing = transform.Find("MatchEndOverlay");
            if (existing != null)
                Destroy(existing.gameObject);

            var canvasGo = new GameObject("MatchEndOverlay");
            canvasGo.transform.SetParent(transform, false);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 9000;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();
            overlayRoot = canvasGo;

            // Dim the match behind the card so the roster reads as the focus.
            var backdrop = CreateImage(canvasGo.transform, "Backdrop", new Color(0f, 0f, 0f, 0.62f));
            Stretch(backdrop.rectTransform);
            backdrop.raycastTarget = true;

            var card = CreateImage(canvasGo.transform, "Card", VoidFill);
            var cardRt = card.rectTransform;
            cardRt.anchorMin = cardRt.anchorMax = new Vector2(0.5f, 0.5f);
            cardRt.pivot = new Vector2(0.5f, 0.5f);
            cardRt.sizeDelta = new Vector2(1040f, 900f);

            var cardLayout = card.gameObject.AddComponent<VerticalLayoutGroup>();
            cardLayout.padding = new RectOffset(28, 28, 18, 22);
            cardLayout.spacing = 8f;
            cardLayout.childAlignment = TextAnchor.UpperCenter;
            cardLayout.childControlWidth = true;
            cardLayout.childControlHeight = true;
            cardLayout.childForceExpandWidth = true;
            cardLayout.childForceExpandHeight = false;

            _teamRail = CreateImage(card.transform, "TeamRail", Color.white);
            var railLe = _teamRail.gameObject.AddComponent<LayoutElement>();
            railLe.ignoreLayout = true;
            var railRt = _teamRail.rectTransform;
            railRt.anchorMin = new Vector2(0f, 0f);
            railRt.anchorMax = new Vector2(0f, 1f);
            railRt.pivot = new Vector2(0f, 0.5f);
            railRt.sizeDelta = new Vector2(4f, 0f);
            railRt.anchoredPosition = Vector2.zero;
            _teamRail.raycastTarget = false;

            var caption = CreateText(card.transform, "Caption", 16f, FontStyles.Bold, TextAlignmentOptions.Center);
            caption.text = "VICTORY";
            caption.color = IceCaption;
            caption.characterSpacing = 6f;
            SetPreferredHeight(caption.gameObject, 22f);

            titleText = CreateText(card.transform, "Title", 46f, FontStyles.Bold, TextAlignmentOptions.Center);
            titleText.text = "TEAM WINS";
            titleText.characterSpacing = 1.6f;
            SetPreferredHeight(titleText.gameObject, 58f);

            BuildTelemetryRow(card.transform);
            BuildSectionLabel(card.transform, "COMMAND DECK");
            BuildSeatRow(card.transform);
            BuildHonors(card.transform);
            BuildSectionLabel(card.transform, "SCOREBOARD");
            BuildColumnHeader(card.transform);
            BuildScroll(card.transform);
            BuildMenuButton(card.transform);
        }

        /// <summary>Three chips under the title: time, worlds, winning-team score.</summary>
        void BuildTelemetryRow(Transform card)
        {
            var row = new GameObject("Telemetry", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            row.transform.SetParent(card, false);
            var layout = row.GetComponent<HorizontalLayoutGroup>();
            layout.spacing = 10f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = true;
            SetPreferredHeight(row, 68f);

            _timeValue = BuildChip(row.transform, "TIME");
            _worldsValue = BuildChip(row.transform, "WORLDS");
            _scoreValue = BuildChip(row.transform, "TEAM SCORE");
        }

        /// <summary>One telemetry chip: small ice caption, large value. Returns the value label.</summary>
        /// <param name="caption">Uppercase chip title, for example TIME.</param>
        TextMeshProUGUI BuildChip(Transform parent, string caption)
        {
            var chip = CreateImage(parent, caption + "Chip", new Color(0.03f, 0.045f, 0.07f, 0.95f));
            var layout = chip.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(8, 8, 6, 6);
            layout.spacing = 0f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            var cap = CreateText(chip.transform, "Caption", 13f, FontStyles.Bold, TextAlignmentOptions.Center);
            cap.text = caption;
            cap.color = IceCaption;
            cap.characterSpacing = 2.2f;
            SetPreferredHeight(cap.gameObject, 18f);

            var value = CreateText(chip.transform, "Value", 26f, FontStyles.Bold, TextAlignmentOptions.Center);
            value.text = "—";
            value.color = BodyText;
            SetPreferredHeight(value.gameObject, 32f);
            return value;
        }

        /// <summary>Uppercase section caption between the chips, the deck, and the roster.</summary>
        static void BuildSectionLabel(Transform card, string text)
        {
            var label = CreateText(card, text, 14f, FontStyles.Bold, TextAlignmentOptions.MidlineLeft);
            label.text = text;
            label.color = IceCaption;
            label.characterSpacing = 2.4f;
            SetPreferredHeight(label.gameObject, 20f);
        }

        /// <summary>Ace / Miner / Marshal / Quartermaster cards in a horizontal row.</summary>
        void BuildSeatRow(Transform card)
        {
            var row = new GameObject("Seats", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            row.transform.SetParent(card, false);
            var layout = row.GetComponent<HorizontalLayoutGroup>();
            layout.spacing = 10f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = true;
            SetPreferredHeight(row, 96f);

            _seats[0] = BuildSeat(row.transform, "ACE");
            _seats[1] = BuildSeat(row.transform, "MINER");
            _seats[2] = BuildSeat(row.transform, "MARSHAL");
            _seats[3] = BuildSeat(row.transform, "QUARTERMASTER");
        }

        /// <summary>One Command Deck card. Role is fixed; name and stat are filled later.</summary>
        /// <param name="role">ACE, MINER, MARSHAL, or QUARTERMASTER.</param>
        static SeatWidgets BuildSeat(Transform parent, string role)
        {
            var bg = CreateImage(parent, role, new Color(0.03f, 0.04f, 0.07f, 0.95f));
            var layout = bg.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(12, 12, 8, 8);
            layout.spacing = 2f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            var roleLabel = CreateText(bg.transform, "Role", 13f, FontStyles.Bold, TextAlignmentOptions.Center);
            roleLabel.text = role;
            roleLabel.color = IceCaption;
            roleLabel.characterSpacing = 2f;
            SetPreferredHeight(roleLabel.gameObject, 18f);

            var name = CreateText(bg.transform, "Name", 20f, FontStyles.Bold, TextAlignmentOptions.Center);
            name.text = "—";
            name.color = TeamCommanderRules.Gold;
            SetPreferredHeight(name.gameObject, 28f);

            var stat = CreateText(bg.transform, "Stat", 14f, FontStyles.Normal, TextAlignmentOptions.Center);
            stat.text = "UNCLAIMED";
            stat.color = IceCaption;
            SetPreferredHeight(stat.gameObject, 20f);

            return new SeatWidgets
            {
                Background = bg,
                Name = name,
                Stat = stat,
            };
        }

        /// <summary>Match honors under the command deck. Cells stay hidden until a snapshot fills them.</summary>
        void BuildHonors(Transform card)
        {
            var label = CreateText(card, "MATCH HONORS", 14f, FontStyles.Bold, TextAlignmentOptions.MidlineLeft);
            label.text = "MATCH HONORS";
            label.color = IceCaption;
            label.characterSpacing = 2.4f;
            SetPreferredHeight(label.gameObject, 20f);
            _honorsLabel = label.gameObject;

            var root = new GameObject("Honors", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            root.transform.SetParent(card, false);
            _honorsRoot = root.GetComponent<RectTransform>();
            var layout = root.GetComponent<VerticalLayoutGroup>();
            layout.spacing = 2f;
            layout.childAlignment = TextAnchor.UpperCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            for (int row = 0; row < _honorRows.Length; row++)
            {
                // No horizontal group here. A long name used to raise that cell's
                // preferred width and shove the other column. Each cell is pinned
                // to half the row, including a row with only one award.
                var rowGo = new GameObject("HonorRow", typeof(RectTransform), typeof(LayoutElement));
                rowGo.transform.SetParent(root.transform, false);
                SetPreferredHeight(rowGo, 22f);
                _honorRows[row] = rowGo;
                HonorCell left = BuildHonorCell(rowGo.transform, leftColumn: true);
                HonorCell right = BuildHonorCell(rowGo.transform, leftColumn: false);
                if (left.Hover != null)
                    left.Hover.Owner = this;
                if (right.Hover != null)
                    right.Hover.Owner = this;
                _honorCells[row * 2] = left;
                _honorCells[row * 2 + 1] = right;
            }

            HideHonors();
        }

        /// <summary>
        /// One honor cell: title, pilot, value. Title and value are fixed columns.
        /// The pilot name is the only flexible slot, so a longer name ellipsizes
        /// instead of pushing the total.
        /// </summary>
        /// <param name="leftColumn">True pins the cell to the left half of the row.</param>
        static HonorCell BuildHonorCell(Transform parent, bool leftColumn)
        {
            var bg = CreateImage(parent, "Honor", new Color(0.03f, 0.04f, 0.07f, 0.9f));
            // The rest of this card ignores rays. This fill is the hover target.
            bg.raycastTarget = true;
            var hover = bg.gameObject.AddComponent<HonorHover>();
            var rt = bg.rectTransform;
            rt.anchorMin = new Vector2(leftColumn ? 0f : 0.5f, 0f);
            rt.anchorMax = new Vector2(leftColumn ? 0.5f : 1f, 1f);
            rt.offsetMin = new Vector2(leftColumn ? 0f : 4f, 0f);
            rt.offsetMax = new Vector2(leftColumn ? -4f : 0f, 0f);
            rt.pivot = new Vector2(0.5f, 0.5f);

            var layout = bg.gameObject.AddComponent<HorizontalLayoutGroup>();
            layout.padding = new RectOffset(8, 8, 0, 0);
            layout.spacing = 6f;
            layout.childAlignment = TextAnchor.MiddleLeft;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;

            var title = CreateText(bg.transform, "Title", 12f, FontStyles.Bold, TextAlignmentOptions.MidlineLeft);
            title.color = IceCaption;
            title.text = "HONOR";
            // Priority above TMP so the glyph width cannot resize the column.
            var titleLe = title.gameObject.AddComponent<LayoutElement>();
            titleLe.layoutPriority = 1;
            titleLe.preferredWidth = 196f;
            titleLe.minWidth = 196f;
            titleLe.flexibleWidth = 0f;

            var name = CreateText(bg.transform, "Name", 14f, FontStyles.Bold, TextAlignmentOptions.MidlineLeft);
            name.text = "—";
            var nameLe = name.gameObject.AddComponent<LayoutElement>();
            nameLe.layoutPriority = 1;
            nameLe.minWidth = 48f;
            nameLe.preferredWidth = 48f;
            nameLe.flexibleWidth = 1f;

            var value = CreateText(bg.transform, "Value", 13f, FontStyles.Normal, TextAlignmentOptions.MidlineRight);
            value.color = BodyText;
            value.text = "—";
            var valueLe = value.gameObject.AddComponent<LayoutElement>();
            valueLe.layoutPriority = 1;
            valueLe.preferredWidth = 108f;
            valueLe.minWidth = 108f;
            valueLe.flexibleWidth = 0f;

            return new HonorCell
            {
                Root = bg.gameObject,
                Background = bg,
                Title = title,
                Name = name,
                Value = value,
                Hover = hover,
            };
        }

        /// <summary>
        /// Opens the shared honor tip above <paramref name="source"/>. Called from the
        /// cell's pointer-enter. Empty blurbs stay quiet so a title we forgot to
        /// describe does not pop a blank card.
        /// </summary>
        /// <param name="source">Cell under the pointer.</param>
        void ShowHonorTip(HonorHover source)
        {
            if (source == null || string.IsNullOrEmpty(source.Body))
                return;

            EnsureHonorTip();
            if (_honorTipRoot == null || overlayRoot == null)
                return;

            _honorTipSource = source;
            if (_honorTipCaption != null)
                _honorTipCaption.text = string.IsNullOrEmpty(source.Title) ? "HONOR" : source.Title;
            if (_honorTipBody != null)
                _honorTipBody.text = source.Body;
            if (_honorTipAccent != null)
            {
                Color accent = source.Accent.a > 0.01f ? source.Accent : IceCaption;
                accent.a = 0.95f;
                _honorTipAccent.color = accent;
            }

            // Active before the measure. An inactive TMP rect can report 0 height.
            _honorTipRoot.SetActive(true);
            _honorTipRoot.transform.SetAsLastSibling();

            RectTransform tip = _honorTipRoot.GetComponent<RectTransform>();
            tip.sizeDelta = new Vector2(HonorTipWidth, tip.sizeDelta.y);
            if (_honorTipBody != null)
                _honorTipBody.ForceMeshUpdate(true);
            float bodyH = _honorTipBody != null ? _honorTipBody.preferredHeight : 0f;
            // Accent + caption band sit above the body inset (see EnsureHonorTip).
            float tipH = Mathf.Max(HonorTipMinHeight, bodyH + 46f);
            tip.sizeDelta = new Vector2(HonorTipWidth, tipH);

            var canvasRt = overlayRoot.transform as RectTransform;
            var self = source.transform as RectTransform;
            if (canvasRt == null || self == null)
                return;

            // Overlay canvas has no camera. Screen point → canvas local, then clamp.
            Vector3[] corners = new Vector3[4];
            self.GetWorldCorners(corners);
            Vector2 screen = RectTransformUtility.WorldToScreenPoint(null, corners[1]);
            RectTransformUtility.ScreenPointToLocalPointInRectangle(
                canvasRt, screen, null, out Vector2 local);
            tip.pivot = new Vector2(0f, 0f);
            tip.anchoredPosition = ClampHonorTip(canvasRt, local + new Vector2(0f, 8f), tip.sizeDelta);
        }

        /// <summary>
        /// Hides the honor tip. A null <paramref name="source"/> always hides (card
        /// closing, honors cleared). An exit only hides when that cell still owns the tip,
        /// so sliding onto the next honor does not flash it closed.
        /// </summary>
        /// <param name="source">Cell that left, or null to force-close.</param>
        void HideHonorTip(HonorHover source)
        {
            if (source != null && _honorTipSource != source)
                return;
            _honorTipSource = null;
            if (_honorTipRoot != null)
                _honorTipRoot.SetActive(false);
        }

        /// <summary>
        /// Builds the honor hover card once. Dark fill, thin team rail, ice caption,
        /// near-white body — the same void-glass language as the ship-stat tips.
        /// Rays stay off so the card never steals the pointer from the cell under it.
        /// </summary>
        void EnsureHonorTip()
        {
            if (_honorTipRoot != null || overlayRoot == null)
                return;

            var root = new GameObject("HonorTip", typeof(RectTransform));
            root.transform.SetParent(overlayRoot.transform, false);
            var rt = root.GetComponent<RectTransform>();
            rt.pivot = new Vector2(0f, 0f);
            rt.sizeDelta = new Vector2(HonorTipWidth, HonorTipMinHeight);

            Image fill = CreateImage(root.transform, "Fill", new Color(0.012f, 0.016f, 0.028f, 1f));
            Stretch(fill.rectTransform);
            // [UNITY] Outline needs a Graphic on the same object. The root is only a rect.
            var outline = fill.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0.22f, 0.32f, 0.45f, 0.55f);
            outline.effectDistance = new Vector2(1.25f, -1.25f);

            _honorTipAccent = CreateImage(root.transform, "Accent", IceCaption);
            RectTransform accentRt = _honorTipAccent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.anchoredPosition = new Vector2(0f, -4f);
            accentRt.sizeDelta = new Vector2(-16f, 3f);

            _honorTipCaption = CreateText(root.transform, "Caption", 11f, FontStyles.Bold, TextAlignmentOptions.MidlineLeft);
            _honorTipCaption.color = IceCaption;
            _honorTipCaption.characterSpacing = 2.2f;
            _honorTipCaption.text = "HONOR";
            RectTransform captionRt = _honorTipCaption.rectTransform;
            captionRt.anchorMin = new Vector2(0f, 1f);
            captionRt.anchorMax = new Vector2(1f, 1f);
            captionRt.pivot = new Vector2(0.5f, 1f);
            captionRt.anchoredPosition = new Vector2(0f, -8f);
            captionRt.sizeDelta = new Vector2(-24f, 18f);

            _honorTipBody = CreateText(root.transform, "Body", 14f, FontStyles.Normal, TextAlignmentOptions.TopLeft);
            _honorTipBody.color = BodyText;
            _honorTipBody.enableWordWrapping = true;
            _honorTipBody.overflowMode = TextOverflowModes.Overflow;
            _honorTipBody.text = string.Empty;
            RectTransform bodyRt = _honorTipBody.rectTransform;
            bodyRt.anchorMin = Vector2.zero;
            bodyRt.anchorMax = Vector2.one;
            bodyRt.offsetMin = new Vector2(12f, 8f);
            bodyRt.offsetMax = new Vector2(-12f, -32f);

            root.SetActive(false);
            _honorTipRoot = root;
        }

        /// <summary>
        /// Keeps the hover card inside the overlay. Pivot is bottom-left, so the
        /// card grows up and to the right from <paramref name="bottomLeft"/>.
        /// </summary>
        static Vector2 ClampHonorTip(RectTransform canvasRt, Vector2 bottomLeft, Vector2 size)
        {
            if (canvasRt == null)
                return bottomLeft;

            Rect area = canvasRt.rect;
            const float margin = 8f;
            float maxX = area.xMax - size.x - margin;
            float maxY = area.yMax - size.y - margin;
            bottomLeft.x = Mathf.Clamp(bottomLeft.x, area.xMin + margin, Mathf.Max(area.xMin + margin, maxX));
            bottomLeft.y = Mathf.Clamp(bottomLeft.y, area.yMin + margin, Mathf.Max(area.yMin + margin, maxY));
            return bottomLeft;
        }

        /// <summary>Column captions above the scroll so they stay put while the roster moves.</summary>
        static void BuildColumnHeader(Transform card)
        {
            var row = new GameObject("Columns", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            row.transform.SetParent(card, false);
            var layout = row.GetComponent<HorizontalLayoutGroup>();
            layout.padding = new RectOffset(8, 8, 0, 0);
            layout.spacing = 6f;
            layout.childAlignment = TextAnchor.MiddleLeft;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;
            SetPreferredHeight(row, 18f);

            AddHeaderCell(row.transform, "#", 52f, TextAlignmentOptions.MidlineLeft);
            AddHeaderCell(row.transform, "PILOT", 0f, TextAlignmentOptions.MidlineLeft);
            AddHeaderCell(row.transform, "SCORE", 88f, TextAlignmentOptions.MidlineRight);
            AddHeaderCell(row.transform, "K", 64f, TextAlignmentOptions.MidlineRight);
            AddHeaderCell(row.transform, "G", 72f, TextAlignmentOptions.MidlineRight);
            AddHeaderCell(row.transform, "T", 64f, TextAlignmentOptions.MidlineRight);
        }

        /// <summary>One column caption. Width 0 means the flexible pilot column.</summary>
        static void AddHeaderCell(Transform parent, string text, float width, TextAlignmentOptions align)
        {
            var tmp = CreateText(parent, text, 12f, FontStyles.Bold, align);
            tmp.text = text;
            tmp.color = IceCaption;
            tmp.characterSpacing = 1.4f;
            var cell = tmp.gameObject.AddComponent<LayoutElement>();
            if (width <= 0f)
            {
                cell.flexibleWidth = 1f;
                cell.minWidth = 80f;
            }
            else
            {
                cell.preferredWidth = width;
                cell.minWidth = width;
            }
        }

        /// <summary>Scroll view that eats the leftover card height under the column captions.</summary>
        void BuildScroll(Transform card)
        {
            var scrollGo = new GameObject("Scroll", typeof(RectTransform), typeof(ScrollRect), typeof(LayoutElement));
            scrollGo.transform.SetParent(card, false);
            var scrollLe = scrollGo.GetComponent<LayoutElement>();
            scrollLe.flexibleHeight = 1f;
            scrollLe.minHeight = 180f;
            scrollLe.preferredHeight = 360f;

            _scroll = scrollGo.GetComponent<ScrollRect>();
            _scroll.horizontal = false;
            _scroll.vertical = true;
            _scroll.movementType = ScrollRect.MovementType.Clamped;
            _scroll.scrollSensitivity = 28f;

            var viewportGo = new GameObject("Viewport", typeof(RectTransform), typeof(Image), typeof(RectMask2D));
            viewportGo.transform.SetParent(scrollGo.transform, false);
            Stretch(viewportGo.GetComponent<RectTransform>());
            var vpImage = viewportGo.GetComponent<Image>();
            vpImage.color = new Color(0f, 0f, 0f, 0.01f);
            vpImage.raycastTarget = true;

            var contentGo = new GameObject("Content", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
            contentGo.transform.SetParent(viewportGo.transform, false);
            _scrollContent = contentGo.GetComponent<RectTransform>();
            _scrollContent.anchorMin = new Vector2(0f, 1f);
            _scrollContent.anchorMax = new Vector2(1f, 1f);
            _scrollContent.pivot = new Vector2(0.5f, 1f);
            _scrollContent.anchoredPosition = Vector2.zero;
            _scrollContent.sizeDelta = new Vector2(0f, 0f);

            var contentLayout = contentGo.GetComponent<VerticalLayoutGroup>();
            contentLayout.spacing = 3f;
            contentLayout.padding = new RectOffset(0, 0, 2, 8);
            contentLayout.childAlignment = TextAnchor.UpperCenter;
            contentLayout.childControlWidth = true;
            contentLayout.childControlHeight = true;
            contentLayout.childForceExpandWidth = true;
            contentLayout.childForceExpandHeight = false;

            var fitter = contentGo.GetComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            _scroll.viewport = viewportGo.GetComponent<RectTransform>();
            _scroll.content = _scrollContent;

            _boardStatus = CreateText(viewportGo.transform, "Status", 16f, FontStyles.Bold, TextAlignmentOptions.Center);
            Stretch(_boardStatus.rectTransform);
            _boardStatus.text = "READING MATCH TELEMETRY";
            _boardStatus.color = IceCaption;
            _boardStatus.raycastTarget = false;
        }

        /// <summary>Bottom call to action. Leaves the match; it does not dismiss into spectate.</summary>
        void BuildMenuButton(Transform card)
        {
            var buttonGo = new GameObject("ReturnButton", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            buttonGo.transform.SetParent(card, false);
            SetPreferredHeight(buttonGo, 48f);

            var image = buttonGo.GetComponent<Image>();
            image.color = new Color(0.10f, 0.14f, 0.20f, 0.95f);
            continueButton = buttonGo.GetComponent<Button>();
            var colors = continueButton.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(0.82f, 0.9f, 1f, 1f);
            colors.pressedColor = new Color(0.65f, 0.74f, 0.86f, 1f);
            colors.selectedColor = colors.highlightedColor;
            colors.disabledColor = new Color(0.5f, 0.5f, 0.5f, 0.6f);
            continueButton.colors = colors;
            continueButton.onClick.AddListener(OnReturnToMenuClicked);

            var label = CreateText(buttonGo.transform, "Label", 20f, FontStyles.Bold, TextAlignmentOptions.Center);
            Stretch(label.rectTransform);
            label.text = "RETURN TO MAIN MENU";
            label.color = IceCaption;
            label.characterSpacing = 1.8f;
            _returnLabel = label;
        }

        /// <summary>Solid-color UI image. Raycasts off unless a caller turns them on.</summary>
        static Image CreateImage(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var image = go.GetComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        /// <summary>TMP label using the HUD Rajdhani face when that asset is in Resources.</summary>
        static TextMeshProUGUI CreateText(
            Transform parent,
            string name,
            float fontSize,
            FontStyles style,
            TextAlignmentOptions align)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.alignment = align;
            tmp.fontSize = fontSize;
            tmp.fontStyle = style;
            tmp.color = BodyText;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.raycastTarget = false;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            else if (TMP_Settings.defaultFontAsset != null)
                tmp.font = TMP_Settings.defaultFontAsset;
            return tmp;
        }

        /// <summary>Pins a rect to its parent. Used by the backdrop, scroll viewport, and button label.</summary>
        static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        /// <summary>Tells the card's vertical layout how tall this block wants to be.</summary>
        static void SetPreferredHeight(GameObject go, float height)
        {
            var le = go.GetComponent<LayoutElement>();
            if (le == null)
                le = go.AddComponent<LayoutElement>();
            le.preferredHeight = height;
            le.minHeight = height;
        }

        /// <summary>Keeps a long roster name from blowing the pilot column.</summary>
        static string TruncateName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "Pilot";
            if (name.Length > 22)
                return name.Substring(0, 22);
            return name;
        }

        /// <summary>Thousands separators so a 4-digit score scans as a score, not a blob.</summary>
        static string FormatInt(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>Rounded honor total. A fraction that earned the line still reads as 1.</summary>
        static string FormatAmount(float value)
        {
            int n = Mathf.RoundToInt(value);
            if (n <= 0 && value > 0.0001f)
                n = 1;
            return FormatInt(n);
        }

        /// <summary>Clock chip. Under a minute stays "42s"; longer matches read "12:05".</summary>
        static string FormatMatchTime(float seconds)
        {
            int total = Mathf.Max(0, Mathf.RoundToInt(seconds));
            int minutes = total / 60;
            int secs = total % 60;
            if (minutes <= 0)
                return secs + "s";
            return minutes + ":" + secs.ToString("00");
        }

        /// <summary>
        /// Pointer target on one honor cell. The end-screen controller owns the
        /// shared tip; this only forwards enter and exit. Lives on the cell fill,
        /// which is the only raycast target in that row.
        /// </summary>
        sealed class HonorHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
        {
            /// <summary>Card that paints and positions the shared tip.</summary>
            public MatchEndScreenController Owner;

            /// <summary>Honor title copied onto the tip caption.</summary>
            public string Title;

            /// <summary>Short meaning. Empty means no tip.</summary>
            public string Body;

            /// <summary>Team color for the tip's thin top rail.</summary>
            public Color Accent;

            /// <summary>[UNITY] Pointer entered this honor row.</summary>
            public void OnPointerEnter(PointerEventData eventData)
            {
                if (Owner != null)
                    Owner.ShowHonorTip(this);
            }

            /// <summary>[UNITY] Pointer left this honor row.</summary>
            public void OnPointerExit(PointerEventData eventData)
            {
                if (Owner != null)
                    Owner.HideHonorTip(this);
            }
        }
    }
}

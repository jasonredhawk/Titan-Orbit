using Shapes;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Draws a Comms Matrix sentence in the world: lines from who to where, and rings around both.
    /// Targets were already chosen by <see cref="ShipCommsTargets"/> on the speaker's machine and came
    /// with the message, so every viewer sees the same ones.
    /// <para>
    /// Word order is the direction of the line: "Me Planet" goes from the speaker to the planet. A
    /// lone place implies the speaker, unless the sentence named someone else: "Enemy Here" is only a
    /// ring. A team order starts at every teammate, whatever its words are. An order word gives the
    /// line its color.
    /// </para>
    /// <para>
    /// Lines grow toward the target and repeat, so the direction is clear. Rings disappear with the
    /// words after four seconds. The line of a team order stays ten seconds longer, thinner and
    /// quieter. The top three players of a team get a thicker line.
    /// </para>
    /// Map size comes from <see cref="ToroidalMap"/>. Client presentation only, no ECS searches.
    /// </summary>
    public static class ShipCommsCalloutGraphics
    {
        public const float YouSelectRange = 120f;
        public const int MaxEveryone = 8;
        /// <summary>
        /// How many ships may show the words of an order below them.
        /// Larger than <see cref="MaxEveryone"/> line seats so a full squad still sees the order.
        /// </summary>
        public const int MaxTaggedPlayers = 16;

        /// <summary>
        /// Chip row lifetime. Paths are full rank width with the travel pulse for this long.
        /// Commander orders then linger as a quieter ghost.
        /// </summary>
        public const float CalloutChipLifetimeSeconds = 4f;

        /// <summary>
        /// After the chip row fades, commander-keyword paths stay this many more seconds
        /// as a thin ghost so the order remains readable without covering the fight.
        /// </summary>
        public const float CommanderPathLingerSeconds = 10f;

        /// <summary>Full-opacity path core while the 4s chips are still up.</summary>
        public const float PathLineLiveAlpha = 0.95f;

        /// <summary>
        /// Ghost-path opacity after the chips fade. Low enough that hulls and beams
        /// stay readable; high enough that a teammate can still follow the order.
        /// </summary>
        public const float PathLineLingerAlpha = 0.38f;

        /// <summary>
        /// Rank stroke shrinks to this fraction during linger (rank-1 6px → ~2.3px).
        /// Floored by <see cref="PathLineLingerMinPixels"/> so it cannot vanish.
        /// </summary>
        public const float PathLineLingerStrokeScale = 0.38f;

        /// <summary>Smallest linger core in screen pixels.</summary>
        public const float PathLineLingerMinPixels = 1.15f;

        /// <summary>
        /// Capture verb tint. Shared with the local "full of troops" guide so that
        /// hint uses the same color as a Comms Matrix Capture order.
        /// </summary>
        public static readonly Color CaptureActionColor = new Color(0.92f, 0.28f, 0.62f, 1f);

        /// <summary>Regroup button, chip and lines.</summary>
        static readonly Color RegroupActionColor = new Color(0.36f, 0.84f, 0.50f, 1f);

        /// <summary>Line grows from source to dest, then repeats so direction is readable.</summary>
        const float PathTravelOnSeconds = 0.55f;
        const float PathTravelGapSeconds = 0.12f;
        const float PathLineThinPixels = 2f;
        const float PathLineRank3Pixels = 3.4f;
        const float PathLineRank2Pixels = 4.6f;
        const float PathLineRank1Pixels = 6f;
        const float PathLineMinimapScale = 0.92f;
        /// <summary>Last slice of the linger window fades the ghost instead of popping off.</summary>
        const float PathLingerFadeSeconds = 0.65f;

        const int MaxPaths = 8;
        const float NodeRadius = 0.34f;
        const float PlayPlaneY = 0.14f;
        const float DefaultPingRadius = 0.38f;
        /// <summary>
        /// Tight halo just outside the collider. Thickness is pixels so the ring
        /// stays readable from the gameplay camera.
        /// </summary>
        const float RingSmallScale = 1.28f;
        const float RingSmallPad = 0.38f;
        const float RingSmallMax = 5f;
        const float RingLargeScale = 1.08f;
        const float RingLargePad = 0.32f;
        const float RingMinRadius = 0.62f;
        const float RingThicknessPixels = 2.8f;

        static readonly int[] s_IdScratch = new int[MaxEveryone];
        static readonly int[] s_AnchorScratch = new int[8];
        static readonly int[] s_TagIdScratch = new int[MaxTaggedPlayers];
        static readonly Vector3[] s_TagPosScratch = new Vector3[MaxTaggedPlayers];
        static readonly Vector3[] s_PosScratch = new Vector3[MaxEveryone];
        static readonly Vector3[] s_ExpandA = new Vector3[MaxEveryone];
        static readonly Vector3[] s_ExpandB = new Vector3[MaxEveryone];
        static readonly Vector3[] s_PathFrom = new Vector3[MaxPaths];
        static readonly Vector3[] s_PathTo = new Vector3[MaxPaths];
        static readonly float[] s_PathFromR = new float[MaxPaths];
        static readonly float[] s_PathToR = new float[MaxPaths];
        static readonly Color[] s_PathColor = new Color[MaxPaths];
        static readonly Color[] s_AnchorInbound = new Color[8];
        static readonly float[] s_RadiusA = new float[MaxEveryone];
        static readonly float[] s_RadiusB = new float[MaxEveryone];
        static int s_LastNodeCount;
        static int s_ExtraRockKey;
        static Vector3 s_ExtraRock;
        static float s_ExtraRockR;
        static bool s_ExtraRockOk;

        /// <summary>
        /// Text for a place word on a chip. "Here" and "Planet" become the planet's own name, because
        /// "DEFEND HELIOS" says more than "DEFEND PLANET".
        /// </summary>
        /// <param name="callout">The message, with the planet it is about.</param>
        /// <param name="label">Word from the list.</param>
        /// <param name="display">The planet's name, or the word itself.</param>
        /// <returns>True when a name replaced the word.</returns>
        public static bool TryResolvePlaceLabel(in ShipCommsInbox.Callout callout, string label, out string display)
        {
            display = label;
            if (callout.PlanetId <= 0 || (!Eq(label, "Here") && !Eq(label, "Planet")))
                return false;
            string name = ShipCommsTargets.PlanetName(callout.PlanetId);
            if (name.Length == 0)
                return false;
            display = name;
            return true;
        }

        /// <summary>
        /// Adds the current positions of the ships in a sentence. Viewers follow the live ships and only
        /// use these when a ship is gone or was never on their screen.
        /// </summary>
        /// <param name="callout">Message that is about to be sent.</param>
        /// <param name="team">Speaker's team.</param>
        public static void StorePositions(ref ShipCommsInbox.Callout callout, TeamId team)
        {
            if (TryHullPos(callout.NetworkId, out Vector3 me))
            {
                callout.MeX = me.x;
                callout.MeZ = me.z;
            }

            if (callout.YouNetworkId > 0 && TryHullPos(callout.YouNetworkId, out Vector3 you))
            {
                callout.YouX = you.x;
                callout.YouZ = you.z;
            }

            int n = callout.Everyone != 0
                ? ShipWeaponProxyRegistry.CollectHullsOnTeam(team, s_IdScratch, s_PosScratch, MaxEveryone)
                : 0;
            callout.GroupCount = (byte)n;
            for (int i = 0; i < MaxEveryone; i++)
                SetGroup(ref callout, i, i < n ? s_PosScratch[i] : Vector3.zero);
        }

        /// <summary>
        /// The ship "You" means: the closest one to the mouse that is on screen and within
        /// <see cref="YouSelectRange"/>. Never the speaker.
        /// </summary>
        /// <param name="aim">World spot the mouse points at.</param>
        /// <param name="excludeNetworkId">The speaker.</param>
        /// <param name="networkId">The ship, or 0.</param>
        public static bool TryResolveYou(Vector3 aim, int excludeNetworkId, out int networkId)
        {
            int n = ShipWeaponProxyRegistry.CollectClosestHulls(
                aim, YouSelectRange, excludeNetworkId, TeamId.None,
                teammatesOnly: false, enemiesOnly: false, s_IdScratch, 1, onLocalScreenOnly: true);
            networkId = n > 0 ? s_IdScratch[0] : 0;
            return networkId > 0;
        }

        /// <summary>
        /// Ships that a team order is for, so its words can also show below each of them. Never the
        /// speaker, who already has the words above their own ship.
        /// </summary>
        /// <param name="callout">The order.</param>
        /// <param name="dst">Receives the network ids, each one once.</param>
        /// <returns>How many ids were written.</returns>
        public static int CollectTaggedPlayerIds(in ShipCommsInbox.Callout callout, int[] dst)
        {
            if (dst == null || dst.Length == 0)
                return 0;

            int speaker = callout.NetworkId;
            int n = 0;
            if (callout.Everyone != 0)
            {
                // Looked up again each time, so a teammate who just arrived sees it too.
                int found = ShipWeaponProxyRegistry.CollectHullsOnTeam(
                    ReadSpeakerTeam(speaker), s_TagIdScratch, s_TagPosScratch, MaxTaggedPlayers);
                for (int i = 0; i < found; i++)
                    AddUniqueTagged(dst, ref n, s_TagIdScratch[i], speaker);
            }

            return n;
        }

        /// <summary>Appends <paramref name="id"/> when it is a real other ship not already listed.</summary>
        static void AddUniqueTagged(int[] dst, ref int n, int id, int speaker)
        {
            if (id <= 0 || id == speaker || n >= dst.Length)
                return;
            for (int i = 0; i < n; i++)
            {
                if (dst[i] == id)
                    return;
            }

            dst[n++] = id;
        }

        /// <summary>
        /// True when the local viewer is the speaker or on the speaker's team.
        /// False when this client muted the speaker — lingering commander paths
        /// must not draw for one extra frame after chips are dropped.
        /// </summary>
        /// <param name="speakerNetworkId">GhostOwner.NetworkId of the ship that sent the sentence.</param>
        public static bool LocalViewerCanSeePaths(int speakerNetworkId)
        {
            // [TITAN-ORBIT] Mute hides chips and path pings. Check first so a
            // lingering DrawIntent call cannot paint after TickBubbles queued destroy.
            if (CommsMuteList.IsMuted(speakerNetworkId))
                return false;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId > 0 && localId == speakerNetworkId)
                return true;
            TeamId local = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            TeamId speaker = ReadSpeakerTeam(speakerNetworkId);
            return local != TeamId.None && speaker != TeamId.None && local == speaker;
        }

        /// <summary>Action-word tint used by both path lines and matrix tile fonts.</summary>
        public static readonly Color ChipIdleFill = new Color(0.03f, 0.05f, 0.09f, 0.96f);
        public static readonly Color ChipSelectedFill = new Color(0.05f, 0.12f, 0.22f, 0.98f);
        public static readonly Color ChipLabel = new Color(0.88f, 0.92f, 0.98f, 1f);
        public static readonly Color ChipDefaultAccent = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        /// <summary>Default world-chip border — steel, not cyan or team-channel amber.</summary>
        public static readonly Color ChipNeutralFrame = new Color(0.40f, 0.48f, 0.56f, 0.90f);

        public static bool TryGetLineColor(string label, out Color color)
        {
            return TryActionColor(label, out color);
        }

        /// <summary>
        /// Same fill / font / accent as a matrix tile so world chips match the HUD.
        /// Team words get a faction wash; tactical words keep a grey button and colored font.
        /// </summary>
        public static void ResolveChipPaint(
            string label, bool selected, out Color fill, out Color labelColor, out Color accent)
        {
            accent = ChipDefaultAccent;
            bool isTeam = TeamIdExtensions.TryParseColorName(label, out TeamId team);
            bool isLine = false;
            if (isTeam)
                accent = team.ToColor();
            else if (TryActionColor(label, out Color line))
            {
                accent = line;
                isLine = true;
            }

            Color idle = isTeam ? Color.Lerp(ChipIdleFill, accent, 0.28f) : ChipIdleFill;
            Color picked = isTeam ? Color.Lerp(ChipSelectedFill, accent, 0.4f) : ChipSelectedFill;
            fill = selected ? picked : idle;
            labelColor = isTeam || isLine
                ? Color.Lerp(ChipLabel, accent, isLine ? 0.75f : 0.55f)
                : ChipLabel;
        }

        /// <summary>
        /// World-chip border: faction / action tint when that word owns a color, otherwise steel.
        /// Team-only channel is not a border color.
        /// </summary>
        public static Color ResolveChipFrameColor(string label)
        {
            if (TeamIdExtensions.TryParseColorName(label, out TeamId team))
                return team.ToColor();
            if (TryActionColor(label, out Color line))
                return line;
            return ChipNeutralFrame;
        }

        /// <summary>Action-word line color for a live callout, or false when the path stays white.</summary>
        public static bool TryGetCalloutLineColor(in ShipCommsInbox.Callout callout, out Color color)
        {
            color = ResolveActionColor(in callout);
            return color.a > 0.01f && (color.r + color.g + color.b) < 2.85f;
        }

        /// <summary>
        /// True when the line stays a while after the words fade: for a team order, and for an AI ship
        /// that says what it is about to do.
        /// </summary>
        public static bool ShouldLingerCommanderPaths(in ShipCommsInbox.Callout callout) =>
            callout.Count > 0 && (callout.SelfOrder != 0 || callout.Everyone != 0);

        /// <summary>
        /// How the path should look at <paramref name="age"/>. Before
        /// <paramref name="chipLifetime"/> the stroke is full rank width and the
        /// grow-and-repeat travel pulse stays on. After that (commander linger)
        /// the line is thinner, partly transparent, and drawn full-length so it
        /// stops flashing.
        /// </summary>
        /// <param name="age">Seconds since this callout appeared.</param>
        /// <param name="chipLifetime">Chip-row lifetime (4s). Linger starts here.</param>
        /// <param name="lingerSeconds">Extra seconds after chips fade. 0 = no linger.</param>
        /// <param name="strokeScale">1 while live; &lt;1 during linger.</param>
        /// <param name="lineAlpha">Core opacity for world and minimap strokes.</param>
        /// <param name="useTravelPulse">False during linger so the ghost stays still.</param>
        /// <returns>False when this callout should no longer draw.</returns>
        public static bool TryResolvePathPresentation(
            float age,
            float chipLifetime,
            float lingerSeconds,
            out float strokeScale,
            out float lineAlpha,
            out bool useTravelPulse)
        {
            strokeScale = 1f;
            lineAlpha = PathLineLiveAlpha;
            useTravelPulse = true;

            float expireAt = chipLifetime + Mathf.Max(0f, lingerSeconds);
            if (age >= expireAt)
                return false;

            // --- Live chips ---
            // Same look as before: thick rank stroke, on/off travel pulse.
            if (age < chipLifetime || lingerSeconds <= 0f)
                return true;

            // --- Commander ghost ---
            // [TITAN-ORBIT] After the message chips fade, keep the path stroke as a
            // quiet reminder. Rings stay off. No travel pulse — a repeating grow
            // would stay loud.
            useTravelPulse = false;
            strokeScale = PathLineLingerStrokeScale;
            lineAlpha = PathLineLingerAlpha;

            float fadeStart = expireAt - PathLingerFadeSeconds;
            if (age > fadeStart && PathLingerFadeSeconds > 0.01f)
                lineAlpha *= 1f - Mathf.Clamp01((age - fadeStart) / PathLingerFadeSeconds);

            return lineAlpha > 0.01f;
        }

        /// <summary>
        /// Shrinks a resolved rank stroke for the linger window. Shared by world
        /// Shapes lines and the minimap overlay so both stay in lockstep.
        /// </summary>
        /// <param name="corePx">Rank core thickness (pixels). Scaled in place.</param>
        /// <param name="outlinePx">Optional outline thickness. Scaled in place.</param>
        public static void ApplyLingerStroke(ref float corePx, ref float outlinePx)
        {
            corePx = Mathf.Max(PathLineLingerMinPixels, corePx * PathLineLingerStrokeScale);
            outlinePx *= PathLineLingerStrokeScale;
        }

        /// <summary>
        /// On/off path lines + waypoint discs for one callout. Must run inside an
        /// existing Shapes <c>Draw.Command</c>. Hulls and planets are live; ping /
        /// asteroid stay frozen. After <paramref name="lifetime"/> a commander
        /// sentence keeps a thinner, quieter path ghost for
        /// <see cref="CommanderPathLingerSeconds"/> — rings do not linger.
        /// </summary>
        public static void DrawIntent(in ShipCommsInbox.Callout callout, float age, float lifetime, float alpha)
        {
            if (callout.Count < 1)
                return;
            if (!LocalViewerCanSeePaths(callout.NetworkId))
                return;

            float lingerSeconds = ShouldLingerCommanderPaths(in callout)
                ? CommanderPathLingerSeconds
                : 0f;
            if (!TryResolvePathPresentation(
                    age, lifetime, lingerSeconds,
                    out float strokeScale, out float lineAlpha, out bool useTravelPulse))
                return;

            ParseWords(in callout, out ParsedWords words);
            Color color = ResolveActionColor(in words);
            ResolveLineStroke(callout.NetworkId, forMinimap: false, out float corePx, out float outlinePx, out Color outline);
            if (strokeScale < 0.999f)
                ApplyLingerStroke(ref corePx, ref outlinePx);

            int pathCount = BuildPaths(in callout, in words, s_PathFrom, s_PathTo, s_PathFromR, s_PathToR, MaxPaths);

            bool drawStroke = pathCount > 0;
            float travelT = 1f;
            if (drawStroke && useTravelPulse)
                drawStroke = TryGetTravelT(age, out travelT);

            if (drawStroke)
            {
                Draw.ThicknessSpace = ThicknessSpace.Pixels;
                for (int p = 0; p < pathCount; p++)
                {
                    Color line = s_PathColor[p].a > 0.01f ? s_PathColor[p] : color;
                    line.a = lineAlpha;
                    Vector3 from = Lift(s_PathFrom[p]);
                    Vector3 to = Lift(UnwrapToward(s_PathFrom[p], s_PathTo[p]));
                    if (!TryTrimToRings(from, to, s_PathFromR[p], s_PathToR[p], out Vector3 a, out Vector3 b))
                        continue;
                    if (!TryTravelSegment(a, b, travelT, out Vector3 sa, out Vector3 sb))
                        continue;
                    if (outlinePx > corePx)
                    {
                        Color ghostOutline = outline;
                        ghostOutline.a *= lineAlpha / PathLineLiveAlpha;
                        Draw.Line(sa, sb, outlinePx, LineEndCap.None, ghostOutline);
                    }
                    Draw.Line(sa, sb, corePx, LineEndCap.None, line);
                }
            }

            // Rings are part of the 4s message, not the ghost. After chips fade,
            // only the path stroke stays.
            if (age < lifetime)
                DrawNodes(in callout, in words, color, alpha, pathCount);
        }

        /// <summary>
        /// Local coaching path: this hull → nearest planet to capture. Same schedule as a
        /// commander order: full stroke and travel pulse for <see cref="CalloutChipLifetimeSeconds"/>,
        /// then a thinner ghost for <see cref="CommanderPathLingerSeconds"/>, then it fades out.
        /// The destination ring does not linger. Must run inside an existing Shapes <c>Draw.Command</c>.
        /// </summary>
        /// <param name="shipWorld">Local hull position.</param>
        /// <param name="planetWorld">Target planet position.</param>
        /// <param name="planetRadius">Planet body radius. The stroke stops at the visual ring.</param>
        /// <param name="age">Seconds since this hint appeared.</param>
        public static void DrawLocalCaptureGuide(
            Vector3 shipWorld,
            Vector3 planetWorld,
            float planetRadius,
            float age)
        {
            if (!TryResolvePathPresentation(
                    age,
                    CalloutChipLifetimeSeconds,
                    CommanderPathLingerSeconds,
                    out float strokeScale,
                    out float lineAlpha,
                    out bool useTravelPulse))
                return;

            int localId = EcsGameBridge.GetLocalNetworkId();
            ResolveLineStroke(localId, forMinimap: false, out float corePx, out float outlinePx, out Color outline);
            if (strokeScale < 0.999f)
                ApplyLingerStroke(ref corePx, ref outlinePx);

            Vector3 from = Lift(shipWorld);
            Vector3 to = Lift(UnwrapToward(shipWorld, planetWorld));
            // Same visual rings a Capture order uses: the stroke stops on the ring, not the collider.
            float bodyR = Mathf.Max(0.5f, planetRadius);
            float fromR = VisualRingRadius(HullRadius(localId));
            float toR = VisualRingRadius(bodyR);
            if (!TryTrimToRings(from, to, fromR, toR, out Vector3 a, out Vector3 b))
                return;

            bool drawStroke = true;
            float travelT = 1f;
            if (useTravelPulse)
                drawStroke = TryGetTravelT(age, out travelT);
            if (drawStroke && TryTravelSegment(a, b, travelT, out Vector3 sa, out Vector3 sb))
            {
                Color line = CaptureActionColor;
                line.a = lineAlpha;
                Draw.ThicknessSpace = ThicknessSpace.Pixels;
                Draw.LineGeometry = LineGeometry.Billboard;
                if (outlinePx > corePx)
                {
                    Color ghostOutline = outline;
                    ghostOutline.a *= lineAlpha / PathLineLiveAlpha;
                    Draw.Line(sa, sb, outlinePx, LineEndCap.None, ghostOutline);
                }

                Draw.Line(sa, sb, corePx, LineEndCap.None, line);
            }

            // Ring is part of the live hint. The ghost is stroke only, same as a commander order.
            if (age < CalloutChipLifetimeSeconds)
            {
                Color ring = CaptureActionColor;
                ring.a = PathLineLiveAlpha;
                DrawHollowRing(to, bodyR, ring, 0, RingThicknessPixels);
            }
        }

        /// <summary>
        /// Persistent semi-transparent aim line from each AI ship to its current
        /// target. Same Shapes stroke as a lingering Comms Matrix path: billboard,
        /// pixel thickness, ring-trimmed, shortest torus path. No travel pulse and
        /// no fade. Only the local viewer's team is drawn — enemy bots stay blank.
        /// Hulls in <paramref name="skipNetworkIds"/> are omitted while their self-order
        /// path is still up, so the two strokes are not drawn on top of each other.
        /// Must run inside an existing Shapes <c>Draw.Command</c>.
        /// Map size comes from <see cref="ToroidalMap"/> via <see cref="UnwrapToward"/>.
        /// </summary>
        /// <param name="skipNetworkIds">
        /// Hulls whose self-order path is still drawing. Pass null when nothing should be skipped.
        /// </param>
        /// <param name="skipCount">How many ids in <paramref name="skipNetworkIds"/> are live.</param>
        public static void DrawTeamBotAims(int[] skipNetworkIds, int skipCount)
        {
            int count = BotShipAimLines.Count;
            if (count <= 0)
                return;

            TeamId local = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            if (local == TeamId.None)
                return;

            Draw.ThicknessSpace = ThicknessSpace.Pixels;
            Draw.LineGeometry = LineGeometry.Billboard;

            int n = count < BotShipAimLines.Max ? count : BotShipAimLines.Max;
            for (int i = 0; i < n; i++)
            {
                BotShipAimLine line = BotShipAimLines.Slots[i];
                if (line.Team != local || line.NetworkId <= 0 || line.Task == 0)
                    continue;
                if (IsSelfOrderSpeaking(line.NetworkId, skipNetworkIds, skipCount))
                    continue;
                if (!TryHullPos(line.NetworkId, out Vector3 shipPos))
                    continue;
                if (!TryBotAimEnd(in line, out Vector3 target, out float targetRadius))
                    continue;

                Vector3 from = Lift(shipPos);
                Vector3 to = Lift(UnwrapToward(shipPos, target));
                float fromR = VisualRingRadius(HullRadius(line.NetworkId));
                float toR = VisualRingRadius(targetRadius);
                if (!TryTrimToRings(from, to, fromR, toR, out Vector3 a, out Vector3 b))
                    continue;

                ResolveLineStroke(line.NetworkId, forMinimap: false, out float corePx, out float outlinePx, out _);
                ApplyLingerStroke(ref corePx, ref outlinePx);
                Color color = BotTaskLineColor((BotTaskKind)line.Task);
                color.a = PathLineLingerAlpha;
                Draw.Line(a, b, corePx, LineEndCap.None, color);
            }
        }


        static bool IsSelfOrderSpeaking(int networkId, int[] skipNetworkIds, int skipCount)
        {
            if (skipNetworkIds == null || skipCount <= 0)
                return false;
            int n = skipCount < skipNetworkIds.Length ? skipCount : skipNetworkIds.Length;
            for (int i = 0; i < n; i++)
            {
                if (skipNetworkIds[i] == networkId)
                    return true;
            }

            return false;
        }

        /// <summary>Action-word tint for an AI task, matching Comms Matrix verb colors.</summary>
        public static Color BotTaskLineColor(BotTaskKind task)
        {
            switch (task)
            {
                case BotTaskKind.Attack:
                    return new Color(0.92f, 0.18f, 0.16f, 1f);
                case BotTaskKind.Defend:
                    return new Color(0.22f, 0.45f, 0.95f, 1f);
                case BotTaskKind.Follow:
                    return new Color(0.55f, 0.82f, 1f, 1f);
                case BotTaskKind.Hold:
                    return new Color(0.16f, 0.30f, 0.72f, 1f);
                case BotTaskKind.Mine:
                case BotTaskKind.Collect:
                    return new Color(0.95f, 0.55f, 0.12f, 1f);
                case BotTaskKind.Deposit:
                case BotTaskKind.Upgrade:
                case BotTaskKind.FundTurret:
                    return new Color(0.95f, 0.78f, 0.22f, 1f);
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                case BotTaskKind.Transport:
                    return CaptureActionColor;
                case BotTaskKind.Regroup:
                    return RegroupActionColor;
                case BotTaskKind.Advance:
                    return new Color(0.70f, 0.72f, 0.78f, 1f);
                default:
                    return new Color(0.88f, 0.92f, 0.98f, 1f);
            }
        }

        static bool TryBotAimEnd(in BotShipAimLine line, out Vector3 pos, out float radius)
        {
            pos = default;
            radius = NodeRadius;
            switch (line.End)
            {
                case BotShipAimLogic.EndShip:
                    if (line.TargetNetworkId <= 0 || !TryHullPos(line.TargetNetworkId, out pos))
                        return false;
                    radius = HullRadius(line.TargetNetworkId);
                    return true;
                case BotShipAimLogic.EndPlanet:
                    return TryPlanetBody(line.PlanetId, out pos, out radius);
                case BotShipAimLogic.EndMoon:
                    if (line.PlanetId <= 0
                        || !PlanetGemMoonVisualRegistry.TryGetMoon(line.PlanetId, out var moon)
                        || moon == null)
                        return false;
                    pos = moon.MoonWorldPosition;
                    radius = Mathf.Max(0.15f, moon.MoonBodyRadiusWorld);
                    return true;
                case BotShipAimLogic.EndPoint:
                    pos = new Vector3(line.PointX, 0f, line.PointZ);
                    radius = Mathf.Max(0.35f, line.PointRadius);
                    return true;
                default:
                    return false;
            }
        }

        static bool TryPlanetBody(int planetId, out Vector3 pos, out float radius)
        {
            pos = default;
            radius = NodeRadius;
            if (planetId <= 0)
                return false;
            EcsWorldVisualizer viz = EcsWorldVisualizer.Active;
            if (viz == null || !viz.TryGetPlanetWorldPosition(planetId, out pos))
                return false;
            if (!viz.TryGetPlanetColliderRadius(planetId, out radius))
                radius = NodeRadius;
            return true;
        }

        /// <summary>Compose-time pointer on a locked "You" hull.</summary>
        public static void DrawPendingYou(float alpha)
        {
            if (!ShipCommsClientState.HasPendingYou)
                return;
            if (!TryHullPos(ShipCommsClientState.PendingYouNetworkId, out Vector3 pos))
                return;

            Color c = new Color(0.35f, 0.72f, 0.95f, 0.85f * alpha);
            DrawHollowRing(
                Lift(pos),
                HullRadius(ShipCommsClientState.PendingYouNetworkId),
                c,
                ShipCommsClientState.PendingYouNetworkId,
                RingThicknessPixels);
        }

        /// <summary>0–1 grow along the path this cycle, or false during the short gap.</summary>
        public static bool TryGetTravelT(float age, out float t)
        {
            float cycle = PathTravelOnSeconds + PathTravelGapSeconds;
            if (cycle < 0.05f)
            {
                t = 1f;
                return true;
            }

            float u = age % cycle;
            if (u >= PathTravelOnSeconds)
            {
                t = 0f;
                return false;
            }

            t = u / PathTravelOnSeconds;
            return true;
        }

        static bool TryTravelSegment(Vector3 from, Vector3 to, float t, out Vector3 a, out Vector3 b)
        {
            a = from;
            b = Vector3.Lerp(from, to, Mathf.Clamp01(t));
            return (b - a).sqrMagnitude > 0.0004f;
        }

        /// <summary>
        /// Live path segments for the minimap (already ring-trimmed, shortest wrap).
        /// Returns how many entries were written from <paramref name="start"/>.
        /// Commander linger writes a quieter alpha and sets <paramref name="linger"/>
        /// so the map stroke can shrink to match the world ghost.
        /// </summary>
        /// <param name="chipLifetime">Same 4s chip window the world drawer uses.</param>
        /// <param name="linger">Optional per-slot flag. True = apply linger stroke.</param>
        public static int CopyVisiblePaths(
            in ShipCommsInbox.Callout callout,
            float age,
            float chipLifetime,
            Vector3[] from,
            Vector3[] to,
            Color[] colors,
            int[] ranks,
            bool[] linger,
            int start,
            int max)
        {
            if (from == null || to == null || colors == null || start >= max)
                return 0;
            if (!LocalViewerCanSeePaths(callout.NetworkId))
                return 0;

            float lingerSeconds = ShouldLingerCommanderPaths(in callout)
                ? CommanderPathLingerSeconds
                : 0f;
            if (!TryResolvePathPresentation(
                    age, chipLifetime, lingerSeconds,
                    out _, out float lineAlpha, out bool useTravelPulse))
                return 0;

            float travelT = 1f;
            if (useTravelPulse && !TryGetTravelT(age, out travelT))
                return 0;

            ParseWords(in callout, out ParsedWords words);
            int n = BuildPaths(in callout, in words, s_PathFrom, s_PathTo, s_PathFromR, s_PathToR, MaxPaths);
            if (n <= 0)
                return 0;

            Color fallback = ResolveActionColor(in words);
            int rank = ReadSpeakerTeamRank(callout.NetworkId);
            bool lingering = lingerSeconds > 0f && age >= chipLifetime;
            int written = 0;
            for (int i = 0; i < n && start + written < max; i++)
            {
                Vector3 a = s_PathFrom[i];
                Vector3 b = UnwrapToward(a, s_PathTo[i]);
                if (!TryTrimToRings(a, b, s_PathFromR[i], s_PathToR[i], out Vector3 ta, out Vector3 tb))
                    continue;
                if (!TryTravelSegment(ta, tb, travelT, out Vector3 sa, out Vector3 sb))
                    continue;
                int slot = start + written;
                from[slot] = sa;
                to[slot] = sb;
                Color painted = s_PathColor[i].a > 0.01f ? s_PathColor[i] : fallback;
                painted.a = lineAlpha;
                colors[slot] = painted;
                if (ranks != null)
                    ranks[slot] = rank;
                if (linger != null)
                    linger[slot] = lingering;
                written++;
            }

            return written;
        }

        /// <summary>
        /// Destination world XZ points for the minimap target icon. Independent of
        /// the grow-and-repeat travel pulse so the bullseye stays up for the whole
        /// message, including commander linger. Dedupes Everyone / Us fans that share
        /// one planet. A world-only sentence (empty You + Asteroid) still writes
        /// that rock even when no line grew.
        /// </summary>
        /// <param name="chipLifetime">Same 4s chip window the world drawer uses.</param>
        /// <param name="linger">Optional per-slot flag. True = quieter linger chrome.</param>
        /// <returns>How many unique dests were written from <paramref name="start"/>.</returns>
        public static int CopyVisibleTargets(
            in ShipCommsInbox.Callout callout,
            float age,
            float chipLifetime,
            Vector3[] positions,
            Color[] colors,
            bool[] linger,
            int start,
            int max)
        {
            if (positions == null || colors == null || start >= max)
                return 0;
            if (!LocalViewerCanSeePaths(callout.NetworkId))
                return 0;

            // --- Lifetime ---
            // Same window as the path stroke. World rings die at 4s; these dest
            // icons ride the commander ghost so the map still names the target.
            float lingerSeconds = ShouldLingerCommanderPaths(in callout)
                ? CommanderPathLingerSeconds
                : 0f;
            if (!TryResolvePathPresentation(
                    age, chipLifetime, lingerSeconds,
                    out _, out float lineAlpha, out _))
                return 0;

            ParseWords(in callout, out ParsedWords words);
            int n = BuildPaths(in callout, in words, s_PathFrom, s_PathTo, s_PathFromR, s_PathToR, MaxPaths);
            Color fallback = ResolveActionColor(in words);
            bool lingering = lingerSeconds > 0f && age >= chipLifetime;
            int written = 0;

            // --- Path destinations ---
            // Word order is direction, so the target is the `to` seat (Planet in
            // "Me Planet", You in "Me Attack You"). Shared dests write once.
            for (int i = 0; i < n && start + written < max; i++)
            {
                Color painted = s_PathColor[i].a > 0.01f ? s_PathColor[i] : fallback;
                painted.a = lineAlpha;
                TryWriteUniqueTarget(
                    positions, colors, linger, start, ref written, max,
                    s_PathTo[i], painted, lingering);
            }

            if (written > 0)
                return written;

            // --- World ring, no line ---
            // "You Asteroid" with nobody locked still plants a rock circle. The
            // minimap should keep that mark even though BuildPaths wrote 0 segments.
            Color worldPaint = fallback;
            worldPaint.a = lineAlpha;
            int worldN = s_LastNodeCount;
            for (int i = 0; i < worldN && start + written < max; i++)
            {
                int hits = ExpandAnchor(in callout, s_AnchorScratch[i], s_ExpandA, s_RadiusA);
                for (int h = 0; h < hits && start + written < max; h++)
                {
                    TryWriteUniqueTarget(
                        positions, colors, linger, start, ref written, max,
                        s_ExpandA[h], worldPaint, lingering);
                }
            }

            return written;
        }

        /// <summary>
        /// Writes <paramref name="world"/> when no already-written dest sits on the
        /// same XZ seat. Everyone → one planet would otherwise stack 8 icons.
        /// </summary>
        static void TryWriteUniqueTarget(
            Vector3[] positions,
            Color[] colors,
            bool[] linger,
            int start,
            ref int written,
            int max,
            Vector3 world,
            Color color,
            bool lingering)
        {
            if (start + written >= max)
                return;

            const float sameSq = 3f * 3f;
            for (int i = 0; i < written; i++)
            {
                Vector3 delta = positions[start + i] - world;
                delta.y = 0f;
                if (delta.sqrMagnitude <= sameSq)
                    return;
            }

            int slot = start + written;
            positions[slot] = world;
            colors[slot] = color;
            if (linger != null)
                linger[slot] = lingering;
            written++;
        }

        /// <summary>1-based team rank of the speaker, or 0 when unknown.</summary>
        public static int ReadSpeakerTeamRank(int networkId)
        {
            return ShipMatchScoreLogic.TryGetTeamRank(networkId, out int rank) ? rank : 0;
        }

        /// <summary>
        /// Stroke width for the speaker's team rank. Top 3 are thicker; no medal outline.
        /// </summary>
        public static void ResolveLineStroke(
            int networkId, bool forMinimap, out float corePx, out float outlinePx, out Color outlineColor)
        {
            int rank = ReadSpeakerTeamRank(networkId);
            ResolveLineStrokeForRank(rank, forMinimap, out corePx, out outlinePx, out outlineColor);
        }

        public static void ResolveLineStrokeForRank(
            int teamRank, bool forMinimap, out float corePx, out float outlinePx, out Color outlineColor)
        {
            outlineColor = default;
            outlinePx = 0f;
            switch (teamRank)
            {
                case 1:
                    corePx = PathLineRank1Pixels;
                    break;
                case 2:
                    corePx = PathLineRank2Pixels;
                    break;
                case 3:
                    corePx = PathLineRank3Pixels;
                    break;
                default:
                    corePx = PathLineThinPixels;
                    break;
            }

            if (forMinimap)
            {
                corePx *= PathLineMinimapScale;
                outlinePx *= PathLineMinimapScale;
            }
        }

        static int BuildPaths(
            in ShipCommsInbox.Callout callout,
            in ParsedWords words,
            Vector3[] from,
            Vector3[] to,
            float[] fromR,
            float[] toR,
            int maxPaths)
        {
            int nodeCount = CollectOrderedAnchors(in callout, in words, s_AnchorScratch, s_AnchorInbound);
            nodeCount = CompactAnchors(in callout, in words, s_AnchorScratch, s_AnchorInbound, nodeCount);
            s_LastNodeCount = nodeCount;
            if (nodeCount <= 0)
                return 0;

            Color fallback = ResolveActionColor(in callout);
            int written = 0;

            // Word order is direction: first noun → next. "Me Asteroid Moon" is two segments.
            for (int i = 0; i < nodeCount - 1 && written < maxPaths; i++)
            {
                int fromN = ExpandAnchor(in callout, s_AnchorScratch[i], s_ExpandA, s_RadiusA);
                int toN = ExpandAnchor(in callout, s_AnchorScratch[i + 1], s_ExpandB, s_RadiusB);
                if (fromN <= 0 || toN <= 0)
                    continue;

                Color seg = s_AnchorInbound[i + 1].a > 0.01f ? s_AnchorInbound[i + 1] : fallback;

                if (fromN == 1 && toN == 1)
                {
                    WritePath(from, to, fromR, toR, ref written,
                        s_ExpandA[0], s_ExpandB[0], s_RadiusA[0], s_RadiusB[0], seg);
                    continue;
                }

                if (fromN > 1 && toN == 1)
                {
                    for (int a = 0; a < fromN && written < maxPaths; a++)
                    {
                        WritePath(from, to, fromR, toR, ref written,
                            s_ExpandA[a], s_ExpandB[0], s_RadiusA[a], s_RadiusB[0], seg);
                    }

                    continue;
                }

                if (fromN == 1 && toN > 1)
                {
                    for (int b = 0; b < toN && written < maxPaths; b++)
                    {
                        WritePath(from, to, fromR, toR, ref written,
                            s_ExpandA[0], s_ExpandB[b], s_RadiusA[0], s_RadiusB[b], seg);
                    }

                    continue;
                }

                for (int a = 0; a < fromN && written < maxPaths; a++)
                {
                    int tb = a % toN;
                    WritePath(from, to, fromR, toR, ref written,
                        s_ExpandA[a], s_ExpandB[tb], s_RadiusA[a], s_RadiusB[tb], seg);
                }
            }

            // Lone world noun still gets Me → target so a solo "Moon" reads.
            // [TITAN-ORBIT] "Enemy Here" is about someone else, so it must not grow a line
            // from the speaker.
            if (written == 0
                && !NamesAnotherSpeaker(in callout, in words)
                && TryLiveMe(in callout, out Vector3 speaker))
            {
                Color loneColor = fallback;
                if (nodeCount >= 1 && s_AnchorInbound[0].a > 0.01f)
                    loneColor = s_AnchorInbound[0];
                if (TryFocusPos(in callout, out Vector3 lone, out float loneR))
                {
                    WritePath(from, to, fromR, toR, ref written,
                        speaker, lone, HullRadius(callout.NetworkId), loneR, loneColor);
                }
                else if (TryLiveYou(in callout, out Vector3 you))
                {
                    WritePath(from, to, fromR, toR, ref written,
                        speaker, you, HullRadius(callout.NetworkId), HullRadius(callout.YouNetworkId), loneColor);
                }
            }

            return written;
        }

        /// <summary>
        /// Lists the people and places of a sentence in word order, as <see cref="AnchorId"/> values.
        /// Order words are not places. They color the next line instead. A team order starts with every
        /// teammate, and a target that is not in the words (an AI ship's rock) goes last.
        /// </summary>
        static int CollectOrderedAnchors(
            in ShipCommsInbox.Callout callout,
            in ParsedWords words,
            int[] dst,
            Color[] inbound)
        {
            int n = 0;
            if (callout.Everyone != 0)
            {
                inbound[n] = default;
                dst[n++] = AnchorId.Everyone;
            }

            Color pending = default;
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            CollectWord(catalog, callout.K0, callout.Count >= 1, dst, inbound, ref n, ref pending);
            CollectWord(catalog, callout.K1, callout.Count >= 2, dst, inbound, ref n, ref pending);
            CollectWord(catalog, callout.K2, callout.Count >= 3, dst, inbound, ref n, ref pending);

            // "Follow" with nobody named means "follow me".
            if (callout.Everyone != 0 && n == 1 && words.HasFollow)
            {
                inbound[n] = pending;
                dst[n++] = AnchorId.Me;
            }

            if (callout.HasWaypoint != 0
                || callout.FocusKind == ShipCommsInbox.FocusKind.Planet
                || callout.FocusKind == ShipCommsInbox.FocusKind.Moon
                || callout.FocusKind == ShipCommsInbox.FocusKind.Pad
                || callout.FocusKind == ShipCommsInbox.FocusKind.Turret)
            {
                bool already = false;
                for (int i = 0; i < n; i++)
                {
                    if (IsWorldAnchor(dst[i]))
                    {
                        already = true;
                        break;
                    }
                }

                if (!already && n < dst.Length)
                {
                    int extra;
                    if (callout.FocusKind == ShipCommsInbox.FocusKind.Turret)
                        extra = AnchorId.Turret;
                    else if (callout.FocusKind == ShipCommsInbox.FocusKind.Pad)
                        extra = AnchorId.Pad;
                    else if (callout.FocusKind == ShipCommsInbox.FocusKind.Moon)
                        extra = AnchorId.Moon;
                    else if (callout.FocusKind == ShipCommsInbox.FocusKind.Planet)
                        extra = AnchorId.Planet;
                    else if (callout.FocusKind == ShipCommsInbox.FocusKind.Asteroid)
                        extra = AnchorId.Asteroid;
                    else if (callout.FocusKind == ShipCommsInbox.FocusKind.Gem)
                        extra = AnchorId.Gems;
                    else
                        extra = AnchorId.Here;
                    inbound[n] = pending;
                    dst[n++] = extra;
                }
            }

            return n;
        }

        /// <summary>
        /// Drops everything that has no position right now, and puts the speaker in front of a lone
        /// place: "Moon" means "me to the moon".
        /// </summary>
        static int CompactAnchors(
            in ShipCommsInbox.Callout callout,
            in ParsedWords words,
            int[] dst,
            Color[] inbound,
            int n)
        {
            // --- Drop dead nouns ---
            // ExpandAnchor returns 0 when that seat has no live pose (You with
            // NetworkId 0, a despawned moon, and so on). Those words leave the chain.
            int write = 0;
            for (int i = 0; i < n; i++)
            {
                int a = dst[i];
                if (ExpandAnchor(in callout, a, s_ExpandA, s_RadiusA) <= 0)
                    continue;
                dst[write] = a;
                inbound[write] = inbound[i];
                write++;
            }

            // --- Classify survivors ---
            // hasShipSrc is a live You or Everyone. An empty You was already dropped above.
            bool hasMe = false;
            bool hasShipSrc = false;
            bool hasWorld = false;
            for (int i = 0; i < write; i++)
            {
                int a = dst[i];
                if (a == AnchorId.Me)
                    hasMe = true;
                else if (a == AnchorId.You || a == AnchorId.Everyone)
                    hasShipSrc = true;
                else if (IsWorldAnchor(a))
                    hasWorld = true;
            }

            // --- Optional Me prefix ---
            // "Moon" alone reads as Me → moon. "Enemy Moon" is about someone else.
            if (!hasMe
                && hasWorld
                && !hasShipSrc
                && !NamesAnotherSpeaker(in callout, in words)
                && write < dst.Length
                && ExpandAnchor(in callout, AnchorId.Me, s_ExpandA, s_RadiusA) > 0)
            {
                for (int i = write; i > 0; i--)
                {
                    dst[i] = dst[i - 1];
                    inbound[i] = inbound[i - 1];
                }

                dst[0] = AnchorId.Me;
                inbound[0] = default;
                write++;
            }

            return write;
        }

        /// <summary>Adds one word to the list, or remembers its color for the next line.</summary>
        static void CollectWord(
            ShipCommsKeywordCatalog catalog,
            byte index,
            bool live,
            int[] dst,
            Color[] inbound,
            ref int n,
            ref Color pending)
        {
            if (!live || n >= dst.Length || !catalog.TryGetLabel(index, out string label))
                return;

            Classify(label, out WordKind kind, out Color color);
            // An order word always sets the color. "Gems" and "Troops" only do when there is none yet.
            if (kind == WordKind.Action || pending.a < 0.01f)
                pending = color.a > 0.01f ? color : pending;

            int id = KindToAnchor(kind);
            if (id == 0)
                return;
            inbound[n] = pending;
            dst[n++] = id;
            pending = default;
        }

        /// <summary>
        /// True when the sentence is about someone who has no ship on the map: an enemy, another team,
        /// or a "You" that nobody was chosen for. Such a sentence gets a ring, but no line from the
        /// speaker.
        /// </summary>
        static bool NamesAnotherSpeaker(in ShipCommsInbox.Callout callout, in ParsedWords words) =>
            (words.HasYou || words.HasOther)
            && (callout.YouNetworkId <= 0 || callout.YouNetworkId == callout.NetworkId);

        static bool IsWorldAnchor(int id)
        {
            return id == AnchorId.Here || id == AnchorId.Asteroid || id == AnchorId.Gems
                || id == AnchorId.Planet || id == AnchorId.Moon
                || id == AnchorId.Pad || id == AnchorId.Turret;
        }

        static void WritePath(
            Vector3[] from, Vector3[] to, float[] fromR, float[] toR, ref int written,
            Vector3 a, Vector3 b, float ra, float rb, Color color)
        {
            from[written] = a;
            to[written] = b;
            fromR[written] = VisualRingRadius(ra);
            toR[written] = VisualRingRadius(rb);
            s_PathColor[written] = color;
            written++;
        }

        /// <summary>Turns one entry of the list into world positions and ring sizes.</summary>
        /// <returns>How many positions were written. 0 when there is nothing to point at.</returns>
        static int ExpandAnchor(
            in ShipCommsInbox.Callout callout, int anchor, Vector3[] dst, float[] radii)
        {
            switch (anchor)
            {
                case AnchorId.Me:
                    if (!TryLiveMe(in callout, out dst[0]))
                        return 0;
                    radii[0] = HullRadius(callout.NetworkId);
                    return 1;
                case AnchorId.You:
                    if (!TryLiveYou(in callout, out dst[0]))
                        return 0;
                    radii[0] = HullRadius(callout.YouNetworkId);
                    return 1;
                case AnchorId.Everyone:
                    return ReadLiveEveryone(in callout, dst, radii);
                case AnchorId.Here:
                    return TryHerePos(in callout, out dst[0], out radii[0]) ? 1 : 0;
                case AnchorId.Asteroid:
                    return TryAsteroidPos(in callout, out dst[0], out radii[0]) ? 1 : 0;
                case AnchorId.Gems:
                    return TryGemPos(in callout, out dst[0], out radii[0]) ? 1 : 0;
                case AnchorId.Planet:
                    return TryPlanetPos(in callout, out dst[0], out radii[0]) ? 1 : 0;
                case AnchorId.Moon:
                    return TryMoonPos(in callout, out dst[0], out radii[0]) ? 1 : 0;
                case AnchorId.Pad:
                    return TryDefensePos(in callout, turretOnly: false, out dst[0], out radii[0]) ? 1 : 0;
                case AnchorId.Turret:
                    return TryDefensePos(in callout, turretOnly: true, out dst[0], out radii[0]) ? 1 : 0;
                default:
                    return 0;
            }
        }

        static bool TryLiveMe(in ShipCommsInbox.Callout callout, out Vector3 pos)
        {
            if (TryHullPos(callout.NetworkId, out pos))
                return true;
            pos = new Vector3(callout.MeX, 0f, callout.MeZ);
            return pos.x != 0f || pos.z != 0f;
        }

        static bool TryLiveYou(in ShipCommsInbox.Callout callout, out Vector3 pos)
        {
            pos = default;
            if (callout.YouNetworkId <= 0 || callout.YouNetworkId == callout.NetworkId)
                return false;
            if (TryHullPos(callout.YouNetworkId, out pos))
                return true;
            pos = new Vector3(callout.YouX, 0f, callout.YouZ);
            return pos.x != 0f || pos.z != 0f;
        }

        static int ReadLiveEveryone(in ShipCommsInbox.Callout callout, Vector3[] dst, float[] radii)
        {
            if (dst == null)
                return 0;

            TeamId team = ReadSpeakerTeam(callout.NetworkId);
            int n = ShipWeaponProxyRegistry.CollectHullsOnTeam(
                team, s_IdScratch, dst, Mathf.Min(MaxEveryone, dst.Length));
            if (n > 0)
            {
                if (radii != null)
                {
                    for (int i = 0; i < n; i++)
                        radii[i] = HullRadius(s_IdScratch[i]);
                }

                return n;
            }

            return ReadFrozenGroup(in callout, dst, radii);
        }

        static int ReadFrozenGroup(in ShipCommsInbox.Callout callout, Vector3[] dst, float[] radii)
        {
            int n = Mathf.Min(callout.GroupCount, dst.Length);
            int written = 0;
            for (int i = 0; i < n; i++)
            {
                if (!TryGetGroup(in callout, i, out dst[written]))
                    continue;
                if (radii != null)
                    radii[written] = NodeRadius;
                written++;
            }

            return written;
        }

        static void SetGroup(ref ShipCommsInbox.Callout callout, int i, Vector3 p)
        {
            switch (i)
            {
                case 0: callout.G0X = p.x; callout.G0Z = p.z; break;
                case 1: callout.G1X = p.x; callout.G1Z = p.z; break;
                case 2: callout.G2X = p.x; callout.G2Z = p.z; break;
                case 3: callout.G3X = p.x; callout.G3Z = p.z; break;
                case 4: callout.G4X = p.x; callout.G4Z = p.z; break;
                case 5: callout.G5X = p.x; callout.G5Z = p.z; break;
                case 6: callout.G6X = p.x; callout.G6Z = p.z; break;
                case 7: callout.G7X = p.x; callout.G7Z = p.z; break;
            }
        }

        static bool TryGetGroup(in ShipCommsInbox.Callout callout, int i, out Vector3 pos)
        {
            pos = default;
            switch (i)
            {
                case 0: pos = new Vector3(callout.G0X, 0f, callout.G0Z); break;
                case 1: pos = new Vector3(callout.G1X, 0f, callout.G1Z); break;
                case 2: pos = new Vector3(callout.G2X, 0f, callout.G2Z); break;
                case 3: pos = new Vector3(callout.G3X, 0f, callout.G3Z); break;
                case 4: pos = new Vector3(callout.G4X, 0f, callout.G4Z); break;
                case 5: pos = new Vector3(callout.G5X, 0f, callout.G5Z); break;
                case 6: pos = new Vector3(callout.G6X, 0f, callout.G6Z); break;
                case 7: pos = new Vector3(callout.G7X, 0f, callout.G7Z); break;
                default: return false;
            }

            return true;
        }

        static bool TryMoonPos(in ShipCommsInbox.Callout callout, out Vector3 pos, out float radius)
        {
            radius = NodeRadius;
            if (callout.PlanetId > 0
                && PlanetGemMoonVisualRegistry.TryGetMoon(callout.PlanetId, out var moon)
                && moon != null)
            {
                pos = moon.MoonWorldPosition;
                radius = Mathf.Max(0.15f, moon.MoonBodyRadiusWorld);
                return true;
            }

            if (callout.FocusKind == ShipCommsInbox.FocusKind.Moon)
                return TryFrozenWaypoint(in callout, out pos);
            pos = default;
            return false;
        }

        static bool TryPlanetPos(in ShipCommsInbox.Callout callout, out Vector3 pos, out float radius)
        {
            radius = NodeRadius;
            if (callout.PlanetId > 0)
            {
                var viz = EcsWorldVisualizer.Active;
                if (viz != null && viz.TryGetPlanetWorldPosition(callout.PlanetId, out pos))
                {
                    if (!viz.TryGetPlanetColliderRadius(callout.PlanetId, out radius))
                        radius = NodeRadius;
                    return true;
                }
            }

            if (callout.FocusKind == ShipCommsInbox.FocusKind.Planet)
                return TryFrozenWaypoint(in callout, out pos);
            pos = default;
            return false;
        }

        static bool TryDefensePos(
            in ShipCommsInbox.Callout callout, bool turretOnly, out Vector3 pos, out float radius)
        {
            radius = NodeRadius;
            Vector3 near = new Vector3(callout.WaypointX, 0f, callout.WaypointZ);
            if (callout.PlanetId > 0
                && PlanetaryDefenseVisualDriver.TryGetDefenseSlotPose(
                    callout.PlanetId, near, turretOnly, out pos, out radius))
                return true;

            if ((turretOnly && callout.FocusKind == ShipCommsInbox.FocusKind.Turret)
                || (!turretOnly && callout.FocusKind == ShipCommsInbox.FocusKind.Pad))
                return TryFrozenWaypoint(in callout, out pos);
            pos = default;
            return false;
        }

        static bool TryFrozenWaypoint(in ShipCommsInbox.Callout callout, out Vector3 pos)
        {
            pos = default;
            if (callout.HasWaypoint == 0)
                return false;
            pos = new Vector3(callout.WaypointX, 0f, callout.WaypointZ);
            return true;
        }

        static bool TryFocusPos(in ShipCommsInbox.Callout callout, out Vector3 pos, out float radius)
        {
            radius = DefaultPingRadius;
            if (callout.FocusKind == ShipCommsInbox.FocusKind.Moon)
                return TryMoonPos(in callout, out pos, out radius);
            if (callout.FocusKind == ShipCommsInbox.FocusKind.Planet)
                return TryPlanetPos(in callout, out pos, out radius);
            if (callout.FocusKind == ShipCommsInbox.FocusKind.Pad)
                return TryDefensePos(in callout, turretOnly: false, out pos, out radius);
            if (callout.FocusKind == ShipCommsInbox.FocusKind.Turret)
                return TryDefensePos(in callout, turretOnly: true, out pos, out radius);
            if (callout.FocusKind == ShipCommsInbox.FocusKind.Asteroid)
                return TryAsteroidPos(in callout, out pos, out radius);
            if (callout.FocusKind == ShipCommsInbox.FocusKind.Gem)
                return TryGemPos(in callout, out pos, out radius);

            return TryHerePos(in callout, out pos, out radius);
        }

        /// <summary>The marked spot. When it is on a planet, the ring goes around that planet.</summary>
        static bool TryHerePos(in ShipCommsInbox.Callout callout, out Vector3 pos, out float radius)
        {
            if (TryPlanetBody(callout.PlanetId, out pos, out radius))
                return true;
            radius = DefaultPingRadius;
            return TryFrozenWaypoint(in callout, out pos);
        }

        static bool TryAsteroidPos(in ShipCommsInbox.Callout callout, out Vector3 pos, out float radius)
        {
            pos = default;
            radius = NodeRadius;
            if (callout.FocusKind != ShipCommsInbox.FocusKind.Asteroid)
                return false;

            int key = CalloutDrawKey(in callout);
            if (s_ExtraRockKey == key)
            {
                pos = s_ExtraRock;
                radius = s_ExtraRockR;
                return s_ExtraRockOk;
            }

            // One proxy walk per callout — radius comes from the rock's collider scale.
            s_ExtraRockKey = key;
            var viz = EcsWorldVisualizer.Active;
            Vector3 aim = callout.HasWaypoint != 0
                ? new Vector3(callout.WaypointX, 0f, callout.WaypointZ)
                : ResolveAim(callout.NetworkId);
            s_ExtraRockOk = viz != null
                && viz.TryFindClosestAsteroid(
                    aim, TeamId.None, out s_ExtraRock, out s_ExtraRockR);
            if (s_ExtraRockOk)
            {
                pos = s_ExtraRock;
                radius = s_ExtraRockR;
                return true;
            }

            return TryFrozenWaypoint(in callout, out pos);
        }

        static bool TryGemPos(in ShipCommsInbox.Callout callout, out Vector3 pos, out float radius)
        {
            radius = DefaultPingRadius;
            pos = default;
            if (callout.FocusKind != ShipCommsInbox.FocusKind.Gem)
                return false;
            return TryFrozenWaypoint(in callout, out pos);
        }

        static int CalloutDrawKey(in ShipCommsInbox.Callout callout)
        {
            unchecked
            {
                int h = callout.NetworkId;
                h = h * 31 + callout.Count;
                h = h * 31 + callout.K0;
                h = h * 31 + callout.K1;
                h = h * 31 + callout.K2;
                h = h * 31 + callout.FocusKind;
                h = h * 31 + callout.PlanetId;
                h = h * 31 + callout.HasWaypoint;
                h = h * 31 + (int)(callout.WaypointX * 10f);
                h = h * 31 + (int)(callout.WaypointZ * 10f);
                return h;
            }
        }

        static void DrawNodes(
            in ShipCommsInbox.Callout callout, in ParsedWords words, Color color, float alpha, int pathCount)
        {
            Color c = color;
            c.a = alpha * 0.85f;
            bool drewSpeaker = TryLiveMe(in callout, out Vector3 me)
                && (words.HasMe || SpeakerOnPath(me, pathCount));
            if (drewSpeaker)
            {
                DrawHollowRing(Lift(me), HullRadius(callout.NetworkId), c, callout.NetworkId, RingThicknessPixels);
            }

            if (TryLiveYou(in callout, out Vector3 you))
                DrawHollowRing(Lift(you), HullRadius(callout.YouNetworkId), c, callout.YouNetworkId, RingThicknessPixels);

            int group = callout.Everyone != 0 ? ReadLiveEveryone(in callout, s_ExpandA, s_RadiusA) : 0;
            for (int i = 0; i < group; i++)
            {
                int owner = i < s_IdScratch.Length ? s_IdScratch[i] : 0;
                // The speaker is on the team too and may already have a ring.
                if (drewSpeaker && owner == callout.NetworkId)
                    continue;
                DrawHollowRing(Lift(s_ExpandA[i]), s_RadiusA[i], c, owner > 0 ? owner : callout.NetworkId, RingThicknessPixels);
            }

            int worldN = s_LastNodeCount;
            for (int i = 0; i < worldN; i++)
            {
                int anchor = s_AnchorScratch[i];
                if (anchor == AnchorId.Me || anchor == AnchorId.You || anchor == AnchorId.Everyone)
                    continue;
                int hits = ExpandAnchor(in callout, anchor, s_ExpandA, s_RadiusA);
                for (int h = 0; h < hits; h++)
                    DrawHollowRing(Lift(s_ExpandA[h]), s_RadiusA[h], c, callout.NetworkId, RingThicknessPixels);
            }
        }

        static bool SpeakerOnPath(Vector3 speaker, int pathCount)
        {
            const float nearSq = 0.45f * 0.45f;
            for (int i = 0; i < pathCount; i++)
            {
                Vector3 a = s_PathFrom[i] - speaker;
                Vector3 b = s_PathTo[i] - speaker;
                a.y = 0f;
                b.y = 0f;
                if (a.sqrMagnitude <= nearSq || b.sqrMagnitude <= nearSq)
                    return true;
            }

            return false;
        }

        static Vector3 ResolveAim(int speakerId)
        {
            if (ShipCommsClientState.HasLastPlayAim)
                return ShipCommsClientState.LastPlayAim;
            if (TryHullPos(speakerId, out Vector3 me))
                return me;
            return Vector3.zero;
        }

        static TeamId ReadSpeakerTeam(int networkId)
        {
            if (!ShipWeaponProxyRegistry.TryGetHull(networkId, out Transform hull) || hull == null)
                return ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            TeamId team = ShipWeaponProxyRegistry.ReadPresentationTeam(hull);
            if (team == TeamId.None)
                team = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            return team;
        }

        static bool TryHullPos(int networkId, out Vector3 pos)
        {
            pos = default;
            if (!ShipWeaponProxyRegistry.TryGetHull(networkId, out Transform hull) || hull == null)
                return false;
            pos = hull.position;
            return true;
        }

        static Vector3 Lift(Vector3 p)
        {
            p.y = PlayPlaneY;
            return p;
        }

        static float HullRadius(int networkId)
        {
            if (networkId > 0
                && ShipWeaponProxyRegistry.TryGetCachedHullClearance(networkId, out _, out float xz)
                && xz > 0.05f)
                return xz;
            return NodeRadius;
        }

        static float VisualRingRadius(float colliderRadius)
        {
            float r = Mathf.Max(0.05f, colliderRadius);
            if (r <= RingSmallMax)
                return Mathf.Max(RingMinRadius, r * RingSmallScale + RingSmallPad);
            return r * RingLargeScale + RingLargePad;
        }

        static void DrawHollowRing(Vector3 pos, float radius, Color color, int ownerNetworkId, float thicknessPixels)
        {
            _ = ownerNetworkId;
            Draw.Ring(pos, Vector3.up, VisualRingRadius(radius), thicknessPixels, color);
        }

        static bool TryTrimToRings(
            Vector3 from, Vector3 to, float r0, float r1, out Vector3 a, out Vector3 b)
        {
            a = from;
            b = to;
            Vector3 delta = to - from;
            float len = delta.magnitude;
            r0 = Mathf.Max(0f, r0);
            r1 = Mathf.Max(0f, r1);
            if (len <= r0 + r1 + 0.08f)
                return false;

            Vector3 dir = delta / len;
            a = from + dir * r0;
            b = to - dir * r1;
            return true;
        }

        /// <summary>
        /// Shortest-path tip so a wrap-edge mark does not stretch the long way.
        /// Map size from <see cref="ToroidalMap"/> (unset → Euclidean).
        /// </summary>
        static Vector3 UnwrapToward(Vector3 from, Vector3 dest)
        {
            Vector3 off = ToroidalMap.ShortestWorldOffsetXZ(from, dest);
            return new Vector3(from.x + off.x, dest.y, from.z + off.z);
        }

        static Color ResolveActionColor(in ShipCommsInbox.Callout callout)
        {
            ParseWords(in callout, out ParsedWords words);
            return ResolveActionColor(in words);
        }

        static Color ResolveActionColor(in ParsedWords words)
        {
            if (words.ActionColor.a > 0.01f)
                return words.ActionColor;
            if (words.ColorTeam != TeamId.None)
                return words.ColorTeam.ToColor();
            return Color.white;
        }

        /// <summary>Reads the parts of a sentence that the drawing code asks about more than once.</summary>
        static void ParseWords(in ShipCommsInbox.Callout callout, out ParsedWords words)
        {
            words = default;
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            ApplyWord(catalog, callout.K0, callout.Count >= 1, ref words);
            ApplyWord(catalog, callout.K1, callout.Count >= 2, ref words);
            ApplyWord(catalog, callout.K2, callout.Count >= 3, ref words);
        }

        static void ApplyWord(
            ShipCommsKeywordCatalog catalog, byte index, bool live, ref ParsedWords words)
        {
            if (!live || !catalog.TryGetLabel(index, out string label))
                return;

            Classify(label, out WordKind kind, out Color color);
            if (color.a > 0.01f && (kind == WordKind.Action || words.ActionColor.a < 0.01f))
                words.ActionColor = color;
            words.HasMe |= kind == WordKind.Me;
            words.HasYou |= kind == WordKind.You;
            words.HasOther |= kind == WordKind.Enemy || kind == WordKind.Other;
            words.HasFollow |= Eq(label, "Follow");
            if (TeamIdExtensions.TryParseColorName(label, out TeamId team))
                words.ColorTeam = team;
        }

        /// <summary>What a word is for the drawing code, and the line color it brings.</summary>
        static void Classify(string label, out WordKind kind, out Color color)
        {
            color = default;
            if (TryActionColor(label, out color))
                kind = WordKind.Action;
            else if (Eq(label, "Me"))
                kind = WordKind.Me;
            else if (Eq(label, "You"))
                kind = WordKind.You;
            else if (Eq(label, "Enemy"))
                kind = WordKind.Enemy;
            else if (Eq(label, "Ally") || Eq(label, "Titan") || TeamIdExtensions.TryParseColorName(label, out _))
                kind = WordKind.Other;
            else if (Eq(label, "Here"))
                kind = WordKind.Here;
            else if (Eq(label, "Planet"))
                kind = WordKind.Planet;
            else if (Eq(label, "Moon"))
                kind = WordKind.Moon;
            else if (Eq(label, "Gems"))
            {
                kind = WordKind.Gems;
                color = GemLineColor;
            }
            else
            {
                // "Turret" is not a place here. The line goes to the planet named beside it, or to the
                // turret in the message's focus ("Enemy Turret").
                kind = WordKind.None;
                if (Eq(label, "Troops"))
                    color = TroopLineColor;
            }
        }

        static int KindToAnchor(WordKind kind)
        {
            switch (kind)
            {
                case WordKind.Me: return AnchorId.Me;
                case WordKind.You:
                case WordKind.Enemy: return AnchorId.You;
                case WordKind.Here: return AnchorId.Here;
                case WordKind.Planet: return AnchorId.Planet;
                case WordKind.Moon: return AnchorId.Moon;
                case WordKind.Gems: return AnchorId.Gems;
                default: return 0;
            }
        }

        /// <summary>Line of a ship that brings gems to a bank.</summary>
        static readonly Color GemLineColor = new Color(0.95f, 0.78f, 0.22f);

        /// <summary>Line of a ship that picks up troops.</summary>
        static readonly Color TroopLineColor = new Color(0.38f, 0.72f, 0.98f);

        /// <summary>Color of an order word, on its button and on its line. False for other words.</summary>
        static bool TryActionColor(string label, out Color color)
        {
            color = default;
            if (Eq(label, "Attack")) { color = new Color(0.92f, 0.18f, 0.16f); return true; }
            if (Eq(label, "Capture")) { color = CaptureActionColor; return true; }
            if (Eq(label, "Defend")) { color = new Color(0.22f, 0.45f, 0.95f); return true; }
            if (Eq(label, "Mine")) { color = new Color(0.95f, 0.55f, 0.12f); return true; }
            if (Eq(label, "Upgrade")) { color = new Color(0.95f, 0.78f, 0.22f); return true; }
            if (Eq(label, "Follow")) { color = new Color(0.55f, 0.82f, 1f); return true; }
            if (Eq(label, "Regroup")) { color = RegroupActionColor; return true; }
            if (Eq(label, "Help")) { color = new Color(0.18f, 0.88f, 0.95f); return true; }
            return false;
        }

        static bool Eq(string label, string word)
        {
            return string.Equals(label, word, System.StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>What a word means for drawing.</summary>
        enum WordKind : byte
        {
            None = 0,
            Me,
            You,
            Enemy,
            /// <summary>Someone else without one ship to point at: Ally, Titan, or a team color.</summary>
            Other,
            Here,
            Planet,
            Moon,
            Gems,
            /// <summary>An order word or "Help". It colors the line.</summary>
            Action,
        }

        static class AnchorId
        {
            public const int Me = 1;
            public const int You = 2;
            public const int Everyone = 4;
            public const int Here = 5;
            public const int Planet = 6;
            public const int Asteroid = 7;
            public const int Moon = 8;
            public const int Pad = 9;
            public const int Turret = 10;
            public const int Gems = 11;
        }

        /// <summary>Answers about a sentence that several drawing steps need.</summary>
        struct ParsedWords
        {
            public bool HasMe;
            public bool HasYou;
            /// <summary>An enemy, an ally, a Titan or a team color is named.</summary>
            public bool HasOther;
            public bool HasFollow;
            public TeamId ColorTeam;
            /// <summary>Color of the order word. Clear when there is none.</summary>
            public Color ActionColor;
        }
    }
}

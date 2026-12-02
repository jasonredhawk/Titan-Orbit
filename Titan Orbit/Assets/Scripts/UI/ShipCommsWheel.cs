using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.Services;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Sentence wheel for <see cref="ShipCommsPanel"/>. The player fills one slot at a
    /// time — who, then verb, then where — from a vertical list whose center row stays
    /// put while the words scroll. Social chips send a single word on their own.
    /// Number keys 1–9 and 0 send a RECENT row. This is the same behaviour as the
    /// compose card, split out so the wheel stays readable.
    /// </summary>
    public sealed partial class ShipCommsPanel
    {
        /// <summary>How many word rows are alive at once. The middle one is the pick.</summary>
        const int WheelRowCount = 7;

        /// <summary>Index of the highlighted row inside <see cref="WheelRowCount"/>.</summary>
        const int WheelCenterRow = 3;

        /// <summary>Pixels between wheel rows. The list slides by this much per word.</summary>
        const float WheelStride = 32f;

        /// <summary>Hit height of one wheel row.</summary>
        const float WheelRowHeight = 28f;

        /// <summary>Width of the who / verb / where column. The sentence well matches it.</summary>
        const float WheelWidth = 168f;

        /// <summary>Quick social chip. Wider than a wheel row so "NO PROBLEM" fits.</summary>
        const float SocialChipWidth = 78f;

        /// <summary>Quick social chip height.</summary>
        const float SocialChipHeight = 22f;

        /// <summary>Gap between social chips.</summary>
        const float SocialChipGap = 4f;

        /// <summary>Who-slot labels, in wheel order. Wire bytes come from the catalog.</summary>
        static readonly string[] WhoLabels =
        {
            "Me", "You", "Us", "Everyone", "Escort",
            "Red", "Blue", "Green", "Orange", "Purple",
        };

        /// <summary>Verb-slot labels. Command-deck verbs stay locked until a title is earned.</summary>
        static readonly string[] VerbLabels =
        {
            "Attack", "Kill", "Capture", "Push", "Incoming",
            "Defend", "Hold", "Retreat", "Help", "Heal",
            "Mining", "Transport", "Deposit", "Follow", "Wait",
            "Form Up", "Spread", "Focus", "Advance", "Cover",
            "Orders", "Report", "Status",
        };

        /// <summary>Where-slot labels. "Here" still plants the minimap ping.</summary>
        static readonly string[] WhereLabels =
        {
            "Planet", "Moon", "Home", "Base", "Asteroid", "Enemy", "Ally", "Here",
            "Gems", "Pad", "Turret", "Ship", "Titan", "Troops", "Mines", "Rocket", "Team",
        };

        /// <summary>
        /// One-tap words. They do not enter the three-slot sentence — the click sends
        /// that word alone and closes the card.
        /// </summary>
        static readonly string[] SocialLabels =
        {
            "Yes", "No", "GG", "Thanks", "No Problem", "Sorry", "Ready", "Go",
            "Good", "Bad", "Oops", "Good Luck", "Nice", "Wow", "Later",
        };

        /// <summary>Empty sentence slot caption. Index matches the compose slot.</summary>
        static string SlotRoleName(int slot)
        {
            switch (slot)
            {
                case 0: return "WHO";
                case 1: return "VERB";
                case 2: return "WHERE";
                default: return string.Empty;
            }
        }

        /// <summary>One pooled row in the word wheel. Reused while the list scrolls.</summary>
        struct WheelRow
        {
            public RectTransform Rect;
            public Image Fill;
            public TextMeshProUGUI Label;
            public TextMeshProUGUI LockLabel;
            public Button Button;
            /// <summary>Index into <see cref="_wheelItems"/> this row is showing. -1 when empty.</summary>
            public int ItemIndex;
        }

        /// <summary>
        /// Drag surface on the wheel. Moving the pointer up brings the next word into
        /// the center row. The nested type can see the panel's private list.
        /// </summary>
        sealed class WheelScrollPad : MonoBehaviour, IBeginDragHandler, IDragHandler
        {
            /// <summary>Card that owns the list. Assigned when the wheel is built.</summary>
            public ShipCommsPanel Owner;

            /// <summary>Pixels gathered until they add up to one row.</summary>
            float _drag;

            /// <summary>Starts a new drag so a previous leftover does not skip a word.</summary>
            public void OnBeginDrag(PointerEventData eventData)
            {
                _drag = 0f;
            }

            /// <summary>
            /// Drag up (positive Y) advances to the next word. Drag down goes back.
            /// </summary>
            public void OnDrag(PointerEventData eventData)
            {
                if (Owner == null)
                    return;

                _drag += eventData.delta.y;
                const float step = 28f;
                while (_drag >= step)
                {
                    _drag -= step;
                    Owner.NudgeWheel(1);
                }

                while (_drag <= -step)
                {
                    _drag += step;
                    Owner.NudgeWheel(-1);
                }
            }
        }

        /// <summary>Catalog bytes for the who list. Built once.</summary>
        byte[] _whoWords = Array.Empty<byte>();

        /// <summary>Catalog bytes for the verb list.</summary>
        byte[] _verbWords = Array.Empty<byte>();

        /// <summary>Catalog bytes for the where list.</summary>
        byte[] _whereWords = Array.Empty<byte>();

        /// <summary>Catalog bytes for the social quick row.</summary>
        byte[] _socialWords = Array.Empty<byte>();

        /// <summary>The seven wheel rows. Never grown after <see cref="BuildWheel"/>.</summary>
        WheelRow[] _wheelRows = Array.Empty<WheelRow>();

        /// <summary>Words currently in the wheel, in scroll order.</summary>
        readonly List<byte> _wheelItems = new List<byte>(24);

        /// <summary>True when the center row is WATCH AD instead of a verb or a place.</summary>
        bool _wheelIsAd;

        /// <summary>Which sentence slot the wheel is filling. 0 who, 1 verb, 2 where.</summary>
        int _activeSlot;

        /// <summary>Index in <see cref="_wheelItems"/> the center row is settling on.</summary>
        int _wheelFocus;

        /// <summary>Animated index. Lerps toward <see cref="_wheelFocus"/> so the list slides.</summary>
        float _wheelVisual;

        /// <summary>Parent of the three sentence chips. Its X shifts so the active slot stays centered.</summary>
        RectTransform _sentenceTrack;

        /// <summary>Width of the sentence well. The track centers a slot inside this.</summary>
        float _sentenceWellWidth;

        /// <summary>
        /// Resolves the four label lists to catalog bytes. Hidden rows (Mine, the old
        /// subject Transport, Dock) are skipped so the tactical Transport is the one that shows.
        /// </summary>
        void BuildRoleLists()
        {
            ShipCommsKeywordCatalog catalog = ShipCommsKeywordCatalog.LoadDefault();
            IReadOnlyList<ShipCommsKeyword> words = catalog.GetEffectiveKeywords();
            _whoWords = CollectRole(words, WhoLabels);
            _verbWords = CollectRole(words, VerbLabels);
            _whereWords = CollectRole(words, WhereLabels);
            _socialWords = CollectRole(words, SocialLabels);
        }

        /// <summary>
        /// Copies catalog indices for <paramref name="labels"/>, skipping hidden rows.
        /// Order follows the label array, not the catalog.
        /// </summary>
        static byte[] CollectRole(IReadOnlyList<ShipCommsKeyword> words, string[] labels)
        {
            var found = new List<byte>(labels.Length);
            for (int n = 0; n < labels.Length; n++)
            {
                if (TryResolveVisibleLabel(words, labels[n], out byte index))
                    found.Add(index);
            }

            return found.ToArray();
        }

        /// <summary>
        /// First non-hidden catalog row whose chip text matches <paramref name="label"/>.
        /// </summary>
        static bool TryResolveVisibleLabel(IReadOnlyList<ShipCommsKeyword> words, string label, out byte index)
        {
            for (int i = 0; i < words.Count; i++)
            {
                if (ShipCommsKeywordCatalog.IsHiddenFromMatrix(words[i]))
                    continue;
                if (!string.Equals(words[i].label, label, StringComparison.OrdinalIgnoreCase))
                    continue;

                index = (byte)i;
                return true;
            }

            index = 0;
            return false;
        }

        /// <summary>
        /// Height of the social strip for <paramref name="width"/>. Used while the card
        /// is being measured, before the chips exist.
        /// </summary>
        float MeasureSocialHeight(float width)
        {
            int count = _socialWords != null ? _socialWords.Length : 0;
            if (count < 1)
                return 0f;

            int cols = SocialColumns(width);
            int rows = Mathf.CeilToInt(count / (float)cols);
            return rows * SocialChipHeight + Mathf.Max(0, rows - 1) * SocialChipGap;
        }

        /// <summary>How many social chips fit on one line at <paramref name="width"/>.</summary>
        static int SocialColumns(float width)
        {
            float stride = SocialChipWidth + SocialChipGap;
            if (stride < 1f)
                return 1;
            return Mathf.Max(1, Mathf.FloorToInt((width + SocialChipGap) / stride));
        }

        /// <summary>
        /// Builds the seven wheel rows and the drag pad. Rows are pooled — scrolling
        /// only moves them and swaps their labels.
        /// </summary>
        /// <param name="parent">Body rect, top-left of the wheel column.</param>
        /// <param name="width">Column width.</param>
        /// <param name="height">Column height. The center row sits in the middle of this.</param>
        void BuildWheel(RectTransform parent, float width, float height)
        {
            var rootGo = new GameObject("Wheel", typeof(RectTransform), typeof(Image));
            rootGo.transform.SetParent(parent, false);
            var root = rootGo.GetComponent<RectTransform>();
            root.anchorMin = new Vector2(0f, 1f);
            root.anchorMax = new Vector2(0f, 1f);
            root.pivot = new Vector2(0f, 1f);
            root.anchoredPosition = Vector2.zero;
            root.sizeDelta = new Vector2(width, height);
            var plate = rootGo.GetComponent<Image>();
            plate.color = new Color(0.02f, 0.04f, 0.07f, 0.35f);
            plate.raycastTarget = true;

            var pad = rootGo.AddComponent<WheelScrollPad>();
            pad.Owner = this;

            _wheelRows = new WheelRow[WheelRowCount];
            for (int i = 0; i < WheelRowCount; i++)
            {
                int row = i;
                var go = new GameObject("Row" + i, typeof(RectTransform), typeof(Image), typeof(Button));
                go.transform.SetParent(root, false);
                var rt = go.GetComponent<RectTransform>();
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(width - 8f, WheelRowHeight);

                var fill = go.GetComponent<Image>();
                fill.color = TileIdle;
                fill.raycastTarget = true;
                var button = go.GetComponent<Button>();
                button.transition = Selectable.Transition.None;
                button.onClick.AddListener(() => OnWheelRowClicked(row));
                var rowPad = go.AddComponent<WheelScrollPad>();
                rowPad.Owner = this;

                var label = CreateLabel(go.transform, "Label", string.Empty, 11f, BodyTextColor, TextAlignmentOptions.Center);
                Stretch(label.rectTransform, 4f);
                label.enableWordWrapping = false;

                var lockLabel = CreateLabel(go.transform, "Lock", string.Empty, 8f, CommanderLockedStamp, TextAlignmentOptions.Center);
                Stretch(lockLabel.rectTransform, 2f);
                lockLabel.fontStyle = FontStyles.Bold;
                lockLabel.enabled = false;

                _wheelRows[i] = new WheelRow
                {
                    Rect = rt,
                    Fill = fill,
                    Label = label,
                    LockLabel = lockLabel,
                    Button = button,
                    ItemIndex = -1,
                };
            }

            // The ad row uses the same hotspot as the old unlock plate.
            if (_wheelRows[WheelCenterRow].Button != null)
                _wheelRows[WheelCenterRow].Button.gameObject.AddComponent<TitanOrbitRewardedHotspot>();
        }

        /// <summary>
        /// Lays the quick social chips under the wheel. A click sends that one word
        /// and closes. These taps do not spend the keyword ad.
        /// </summary>
        void BuildSocialRow(Transform parent, ref float y, float width)
        {
            int count = _socialWords != null ? _socialWords.Length : 0;
            if (count < 1)
                return;

            float height = MeasureSocialHeight(width);
            RectTransform row = CreateTopLeft(parent, "Social", 0f, y, width, height);
            int cols = SocialColumns(width);
            for (int i = 0; i < count; i++)
            {
                int col = i % cols;
                int line = i / cols;
                float x = col * (SocialChipWidth + SocialChipGap);
                float chipY = line * (SocialChipHeight + SocialChipGap);
                byte index = _socialWords[i];
                ShipCommsKeywordCatalog.LoadDefault().TryGetLabel(index, out string word);
                Image tile = CreateTile(row, "Social" + i, x, chipY, SocialChipWidth, SocialChipHeight, TileIdle);
                var label = CreateLabel(tile.transform, "Label", (word ?? string.Empty).ToUpperInvariant(), 8f, BodyTextColor, TextAlignmentOptions.Center);
                Stretch(label.rectTransform, 2f);
                label.enableWordWrapping = false;
                byte captured = index;
                tile.GetComponent<Button>().onClick.AddListener(() => OnSocialClicked(captured));
            }

            y += height;
        }

        /// <summary>
        /// Points the wheel at the list for <see cref="_activeSlot"/>. Past the free
        /// word, the list is empty and <see cref="_wheelIsAd"/> is set instead.
        /// </summary>
        void RefreshWheelList()
        {
            _wheelItems.Clear();
            int allowed = ShipCommsClientState.AllowedSequenceLength;
            _wheelIsAd = _activeSlot >= allowed;
            if (_wheelIsAd)
            {
                _wheelFocus = 0;
                return;
            }

            byte[] src = _activeSlot <= 0 ? _whoWords : _activeSlot == 1 ? _verbWords : _whereWords;
            if (src == null)
                return;

            for (int i = 0; i < src.Length; i++)
                _wheelItems.Add(src[i]);

            if (_wheelItems.Count < 1)
                _wheelFocus = 0;
            else if (_wheelFocus >= _wheelItems.Count)
                _wheelFocus = _wheelItems.Count - 1;
            else if (_wheelFocus < 0)
                _wheelFocus = 0;
        }

        /// <summary>
        /// Writes each visible row's word. Positions are updated every frame by
        /// <see cref="TickWheelMotion"/> so this stays off the scroll path.
        /// </summary>
        void PaintWheel()
        {
            if (_wheelRows == null || _wheelRows.Length == 0)
                return;

            ShipCommsKeywordCatalog catalog = ShipCommsKeywordCatalog.LoadDefault();
            bool commanderLive = CommanderKeywordsUnlocked();
            for (int i = 0; i < _wheelRows.Length; i++)
            {
                WheelRow row = _wheelRows[i];
                bool center = i == WheelCenterRow;
                if (_wheelIsAd)
                {
                    bool show = center;
                    if (row.Rect != null)
                        row.Rect.gameObject.SetActive(show);
                    if (!show)
                        continue;
                    if (row.Label != null)
                    {
                        row.Label.text = "WATCH AD";
                        row.Label.color = BonusPlateTitle;
                        row.Label.fontStyle = FontStyles.Bold;
                    }

                    if (row.Fill != null)
                        row.Fill.color = AdGatePlate;
                    if (row.LockLabel != null)
                        row.LockLabel.enabled = false;
                    row.ItemIndex = 0;
                    _wheelRows[i] = row;
                    continue;
                }

                if (row.Rect != null && !row.Rect.gameObject.activeSelf)
                    row.Rect.gameObject.SetActive(true);
                _wheelRows[i] = row;
            }

            // Labels that depend on the centered index are refreshed with the motion
            // pass so a scroll does not wait for another sentence paint.
            PlaceWheelRows(catalog, commanderLive);
        }

        /// <summary>
        /// Slides the wheel and the sentence track. Called from LateUpdate while the
        /// card is open. No allocations — seven rects and one track.
        /// </summary>
        void TickWheelMotion()
        {
            if (_wheelRows == null || _wheelRows.Length == 0)
                return;

            float dt = Time.unscaledDeltaTime;
            _wheelVisual = Mathf.MoveTowards(_wheelVisual, _wheelFocus, dt * 16f);
            if (_sentenceTrack != null)
            {
                Vector2 pos = _sentenceTrack.anchoredPosition;
                float target = SentenceTrackTargetX();
                pos.x = Mathf.MoveTowards(pos.x, target, dt * 900f);
                _sentenceTrack.anchoredPosition = pos;
            }

            PlaceWheelRows(ShipCommsKeywordCatalog.LoadDefault(), CommanderKeywordsUnlocked());
        }

        /// <summary>
        /// X of the sentence track so <see cref="_activeSlot"/> sits in the middle of the well.
        /// </summary>
        float SentenceTrackTargetX()
        {
            float stride = TileWidth + TileGap;
            float slotCenter = _activeSlot * stride + TileWidth * 0.5f;
            float well = _sentenceWellWidth > 1f ? _sentenceWellWidth : WheelWidth;
            return well * 0.5f - slotCenter;
        }

        /// <summary>
        /// Moves the pooled rows. The center window does not move — the words do.
        /// Far rows fade. A command word this ship cannot send shows LOCK.
        /// </summary>
        void PlaceWheelRows(ShipCommsKeywordCatalog catalog, bool commanderLive)
        {
            if (_wheelRows == null)
                return;

            if (_wheelIsAd)
            {
                for (int i = 0; i < _wheelRows.Length; i++)
                {
                    WheelRow row = _wheelRows[i];
                    if (row.Rect == null)
                        continue;
                    bool center = i == WheelCenterRow;
                    row.Rect.gameObject.SetActive(center);
                    if (!center)
                        continue;
                    row.Rect.anchoredPosition = Vector2.zero;
                    row.Rect.localScale = new Vector3(1.06f, 1.06f, 1f);
                    row.ItemIndex = 0;
                    _wheelRows[i] = row;
                }

                return;
            }

            int count = _wheelItems.Count;
            float focusFloor = Mathf.Floor(_wheelVisual);
            float frac = _wheelVisual - focusFloor;
            for (int i = 0; i < _wheelRows.Length; i++)
            {
                WheelRow row = _wheelRows[i];
                if (row.Rect == null)
                    continue;

                int item = Mathf.FloorToInt(focusFloor) + (i - WheelCenterRow);
                bool visible = count > 0 && item >= 0 && item < count;
                row.Rect.gameObject.SetActive(visible);
                row.ItemIndex = visible ? item : -1;
                if (!visible)
                {
                    _wheelRows[i] = row;
                    continue;
                }

                float y = (WheelCenterRow - i + frac) * WheelStride;
                row.Rect.anchoredPosition = new Vector2(0f, y);
                float dist = Mathf.Abs(y) / WheelStride;
                float scale = Mathf.Lerp(1.08f, 0.92f, Mathf.Clamp01(dist));
                row.Rect.localScale = new Vector3(scale, scale, 1f);
                float alpha = Mathf.Lerp(1f, 0.28f, Mathf.Clamp01(dist / 2.2f));

                byte keyword = _wheelItems[item];
                string word = catalog != null && catalog.TryGetLabel(keyword, out string painted) ? painted : string.Empty;
                bool commanderLocked = catalog != null && catalog.IsCommanderKeyword(keyword) && !commanderLive;
                ShipCommsCalloutGraphics.ResolveChipPaint(word, selected: dist < 0.35f, out Color fill, out Color labelColor, out Color accent);
                if (commanderLocked)
                {
                    fill = CommanderLockedFill;
                    labelColor = CommanderLockedWord;
                    accent = CommanderLockedStamp;
                }

                fill.a *= alpha;
                labelColor.a *= alpha;
                if (row.Fill != null)
                    row.Fill.color = dist < 0.35f ? Color.Lerp(fill, accent, 0.35f) : fill;
                if (row.Label != null)
                {
                    row.Label.text = commanderLocked ? string.Empty : word.ToUpperInvariant();
                    row.Label.color = labelColor;
                    row.Label.fontStyle = dist < 0.35f ? FontStyles.Bold : FontStyles.Normal;
                }

                if (row.LockLabel != null)
                {
                    row.LockLabel.enabled = commanderLocked;
                    row.LockLabel.text = commanderLocked ? "LOCK" : string.Empty;
                    row.LockLabel.color = CommanderLockedStamp;
                }

                if (row.Button != null)
                    row.Button.interactable = !commanderLocked;
                _wheelRows[i] = row;
            }
        }

        /// <summary>Moves the centered word by <paramref name="delta"/> rows. Clamped to the list.</summary>
        void NudgeWheel(int delta)
        {
            if (_wheelIsAd || _wheelItems.Count < 1 || delta == 0)
                return;
            _wheelFocus = Mathf.Clamp(_wheelFocus + delta, 0, _wheelItems.Count - 1);
        }

        /// <summary>
        /// Click on a wheel row. The center row commits that word. A neighbor scrolls
        /// into the center and commits the same click. WATCH AD starts the keyword video.
        /// </summary>
        void OnWheelRowClicked(int row)
        {
            if (!ShipCommsClientState.IsOpen || ShipCommsRpcClient.IsLocalShipJammed())
                return;
            if (_wheelIsAd)
            {
                TryUnlockNextSlot();
                return;
            }

            if (_wheelRows == null || row < 0 || row >= _wheelRows.Length)
                return;

            int item = _wheelRows[row].ItemIndex;
            if (item < 0 || item >= _wheelItems.Count)
                return;

            byte index = _wheelItems[item];
            ShipCommsKeywordCatalog catalog = ShipCommsKeywordCatalog.LoadDefault();
            if (catalog.IsCommanderKeyword(index) && !CommanderKeywordsUnlocked())
                return;

            _wheelFocus = item;
            CommitWord(index);
        }

        /// <summary>
        /// Writes <paramref name="index"/> into the active sentence slot, clears anything
        /// after it, then advances. The verb and the place stay on WATCH AD until the
        /// keyword video (or Orbit Unlocked) opens them.
        /// </summary>
        void CommitWord(byte index)
        {
            int slot = Mathf.Clamp(_activeSlot, 0, ShipCommsKeywordCatalog.ComposeMaxLength - 1);
            if (slot >= ShipCommsClientState.AllowedSequenceLength)
            {
                TryUnlockNextSlot();
                return;
            }

            if (slot < _sequence.Count)
                _sequence.RemoveRange(slot, _sequence.Count - slot);
            if (_sequence.Count < slot)
                return;

            _sequence.Add(index);
            TryLockYouOnClick(index);
            TryLockUsOnClick(index);
            if (!SequenceHasYou())
                ShipCommsClientState.ClearPendingYou();
            if (!SequenceHasUs())
                ShipCommsClientState.ClearPendingUs();
            if (!SequenceHasHere())
                ShipCommsClientState.ClearPendingWaypoint();

            // --- Next slot ---
            // The last word stays put so the player can still read the finished sentence
            // and SEND it. Earlier words advance the wheel onto the next list.
            if (slot + 1 < ShipCommsKeywordCatalog.ComposeMaxLength)
            {
                _activeSlot = slot + 1;
                _wheelFocus = 0;
                _wheelVisual = 0f;
            }
            else
            {
                _activeSlot = slot;
                _wheelVisual = _wheelFocus;
            }

            PaintSequence();
            RebuildComposeDraft();
        }

        /// <summary>
        /// Sends one social word and closes. The three-slot sentence is discarded
        /// for this tap — Yes does not become the who-word of a longer order.
        /// </summary>
        void OnSocialClicked(byte index)
        {
            if (!ShipCommsClientState.IsOpen || ShipCommsRpcClient.IsLocalShipJammed())
                return;

            _sequence.Clear();
            _sequence.Add(index);
            _activeSlot = 0;
            TrySendSequence();
            SetOpen(false, clearSequence: true);
        }

        /// <summary>
        /// Map click fills the where slot with Here when the verb is already chosen.
        /// A ping before that stays on the disc until the player reaches the place word.
        /// </summary>
        void EnsureMapPointChip()
        {
            if (ShipCommsClientState.AllowedSequenceLength < ShipCommsKeywordCatalog.ComposeMaxLength)
                return;
            if (_sequence.Count < 2)
                return;

            ShipCommsKeywordCatalog catalog = ShipCommsKeywordCatalog.LoadDefault();
            if (!catalog.TryGetIndex("Here", out byte here))
                return;

            _activeSlot = 2;
            if (_sequence.Count > 2)
                _sequence.RemoveRange(2, _sequence.Count - 2);
            _sequence.Add(here);
            // Load the where list before looking up Here, or the index is from the verb list.
            RefreshWheelList();
            _wheelFocus = IndexOfWheelItem(here);
            _wheelVisual = _wheelFocus;
            PaintSequence();
            RebuildComposeDraft();
        }

        /// <summary>Index of <paramref name="keyword"/> in the current wheel list, or 0.</summary>
        int IndexOfWheelItem(byte keyword)
        {
            for (int i = 0; i < _wheelItems.Count; i++)
            {
                if (_wheelItems[i] == keyword)
                    return i;
            }

            return 0;
        }

        /// <summary>
        /// Resolves the current rail into a local callout and hands it to the minimap.
        /// Not an RPC. Runs on word changes only — the map copies the stored result each frame.
        /// </summary>
        void RebuildComposeDraft()
        {
            if (!ShipCommsClientState.IsOpen || _sequence.Count < 1)
            {
                ShipCommsCalloutGraphics.ClearComposeDraft();
                return;
            }

            int allowed = Mathf.Min(
                ShipCommsClientState.AllowedSequenceLength,
                ShipCommsKeywordCatalog.ComposeMaxLength);
            int count = _sequence.Count;
            if (count > allowed)
                count = allowed;
            if (count < 1)
            {
                ShipCommsCalloutGraphics.ClearComposeDraft();
                return;
            }

            byte hasWaypoint = 0;
            float waypointX = 0f;
            float waypointZ = 0f;
            if (ShipCommsClientState.HasPendingWaypoint && SequenceHasHere())
            {
                hasWaypoint = 1;
                Vector3 ping = ShipCommsClientState.PendingWaypoint;
                waypointX = ping.x;
                waypointZ = ping.z;
            }

            var draft = new ShipCommsInbox.Callout
            {
                NetworkId = EcsGameBridge.GetLocalNetworkId(),
                Count = (byte)count,
                K0 = _sequence[0],
                K1 = count >= 2 ? _sequence[1] : (byte)0,
                K2 = count >= 3 ? _sequence[2] : (byte)0,
                TeamOnly = (byte)ShipCommsClientState.Channel,
                HasWaypoint = hasWaypoint,
                WaypointX = waypointX,
                WaypointZ = waypointZ,
            };

            ShipCommsCalloutGraphics.BindResolvedTargets(ref draft);
            ShipCommsCalloutGraphics.SetComposeDraft(draft);
        }

        /// <summary>
        /// Opens a fresh sentence. C and the on-screen COMMS button both land here.
        /// The card stays up until C, CLOSE, SEND, a social chip, or a number key.
        /// </summary>
        void OpenFresh()
        {
            _sequence.Clear();
            _activeSlot = 0;
            _wheelFocus = 0;
            _wheelVisual = 0f;
            _recentCursor = -1;
            SetOpen(true, clearSequence: false);
        }

        /// <summary>
        /// C pressed this frame. Prefers <see cref="PlayerInputHandler.CommsPressed"/>,
        /// then the keyboard, so a Game view without the handler still toggles.
        /// </summary>
        bool IsCommsKeyPressed()
        {
            if (PlayerInputHandler.IsTextEntryFocused())
                return false;
            if (_input != null && _input.CommsPressed)
                return true;

            Keyboard keyboard = Keyboard.current;
            if (keyboard == null)
                keyboard = _cachedKeyboard;
            if (keyboard == null)
            {
                foreach (var device in InputSystem.devices)
                {
                    if (device is Keyboard found)
                    {
                        keyboard = found;
                        break;
                    }
                }
            }

            _cachedKeyboard = keyboard;
            return keyboard != null && keyboard.cKey.wasPressedThisFrame;
        }

        /// <summary>
        /// While the card is open: Enter sends the sentence, 1–9 and 0 send a RECENT
        /// row, and the mouse wheel scrolls the word list.
        /// </summary>
        void TryComposeHotkeys()
        {
            if (PlayerInputHandler.IsTextEntryFocused())
                return;

            Keyboard keyboard = Keyboard.current;
            if (keyboard == null)
                keyboard = _cachedKeyboard;
            if (keyboard != null)
            {
                if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
                {
                    if (_sequence.Count > 0)
                    {
                        TrySendSequence();
                        SetOpen(false, clearSequence: true);
                    }

                    return;
                }

                int recent = RecentIndexFromKey(keyboard);
                if (recent >= 0)
                {
                    SendRecentIndex(recent);
                    return;
                }
            }

            if (TryReadScrollY(out float scrollY))
                NudgeWheel(scrollY > 0f ? -1 : 1);
        }

        /// <summary>
        /// Digit keys map onto RECENT rows. 1 is the newest, 0 is the tenth.
        /// Returns -1 when none of those keys were pressed this frame.
        /// </summary>
        static int RecentIndexFromKey(Keyboard keyboard)
        {
            if (keyboard.digit1Key.wasPressedThisFrame) return 0;
            if (keyboard.digit2Key.wasPressedThisFrame) return 1;
            if (keyboard.digit3Key.wasPressedThisFrame) return 2;
            if (keyboard.digit4Key.wasPressedThisFrame) return 3;
            if (keyboard.digit5Key.wasPressedThisFrame) return 4;
            if (keyboard.digit6Key.wasPressedThisFrame) return 5;
            if (keyboard.digit7Key.wasPressedThisFrame) return 6;
            if (keyboard.digit8Key.wasPressedThisFrame) return 7;
            if (keyboard.digit9Key.wasPressedThisFrame) return 8;
            if (keyboard.digit0Key.wasPressedThisFrame) return 9;
            return -1;
        }

        /// <summary>
        /// Sends RECENT row <paramref name="index"/> and closes. Rows 4–10 offer the
        /// recent ad first. A command sentence without a title does not send.
        /// An empty row does nothing.
        /// </summary>
        void SendRecentIndex(int index)
        {
            if (!ShipCommsClientState.IsRecentRowUnlocked(index))
            {
                TryUnlockRecentRows(index, sendAfterLoad: true);
                return;
            }

            if (IsRecentCommanderLocked(index))
                return;
            if (!ShipCommsHistory.TryGet(index, out ShipCommsHistory.Sentence sentence) || sentence.Count < 1)
                return;

            ApplyRecentSentence(index);
            TrySendSequence();
            SetOpen(false, clearSequence: true);
        }

        /// <summary>Caption on a RECENT row: 1–9, then 0 for the tenth.</summary>
        static string RecentHotkeyCaption(int index)
        {
            if (index >= 0 && index <= 8)
                return (index + 1).ToString();
            if (index == 9)
                return "0";
            return string.Empty;
        }
    }
}

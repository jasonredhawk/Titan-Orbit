using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// The Comms Matrix: hold C, click up to three words, let go to send.
    /// <para>
    /// [TITAN-ORBIT] Top to bottom the card shows the sentence, one line that says what it will do, four
    /// rows of words (ORDER, WHO, WHERE and TALK), and five sentences to send again with one click or
    /// one number key. Beside it is the map, where a click means "Here". The map takes all the room the
    /// screen has left, because telling small planets apart is the hard part.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] ALL and TEAM only talk. COMMAND gives orders, and only commanders can pick it. So a
    /// commander can also say "Attack Planet" as an idea.
    /// </para>
    /// <para>
    /// This class only draws and passes clicks on. <see cref="ShipCommsComposer"/> works out the
    /// target, writes the line and sends. <see cref="ShipCommsMeaning"/> decides what the words mean.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] The ORDER row belongs to commanders. For everyone else its words are locked at the
    /// start of a sentence, because that would be an order. After a WHO word they open up, so every
    /// player can still say "Me Attack Planet" or "Enemy Capture Planet".
    /// </para>
    /// Two ways to open it: hold C (letting go sends), or the COMMS button (stays open, with SEND and
    /// CLOSE). Client only. [UNITY] Runs after the input handler, so it sees this frame's keys.
    /// </summary>
    [DefaultExecutionOrder(66240)]
    [DisallowMultipleComponent]
    public sealed class ShipCommsPanel : MonoBehaviour
    {
        // --- Sizes, in pixels of a 1920 x 1080 screen ---
        const float Pad = 16f;
        const float CaptionWidth = 66f;
        const float TileWidth = 92f;
        const float TileHeight = 40f;
        const float TileGap = 6f;
        const float RowGap = 8f;
        const float HeaderHeight = 30f;
        const float SlotWidth = 176f;
        const float SlotHeight = 46f;
        const float PreviewHeight = 26f;
        const float AgainHeight = 46f;
        const float ChannelWidth = 84f;
        const float CommandWidth = 116f;

        /// <summary>Space between the words and SEND AGAIN, with a line in the middle.</summary>
        const float SectionGap = 20f;

        /// <summary>Space between the card and the map.</summary>
        const float RootGap = 14f;

        /// <summary>Space that stays free at the edge of the screen.</summary>
        const float ScreenMargin = 20f;

        /// <summary>Most tiles in one row: Me, You, Ally, Enemy and four other teams.</summary>
        const int MostTiles = 8;
        const int RowCount = 4;
        const int AgainColumns = 3;
        const int AgainRows = (ShipCommsHistory.Slots + AgainColumns - 1) / AgainColumns;
        const float MainWidth = CaptionWidth + MostTiles * TileWidth + (MostTiles - 1) * TileGap;
        const float WordsHeight = RowCount * TileHeight + (RowCount - 1) * RowGap;
        const float CardWidth = Pad + MainWidth + Pad;
        const float CardHeight = Pad + HeaderHeight + 8f + SlotHeight + 4f + PreviewHeight + 8f + WordsHeight
                                 + SectionGap + AgainRows * AgainHeight + (AgainRows - 1) * TileGap + Pad;

        /// <summary>
        /// Smallest and biggest side of the map. The biggest is close to the full map on M, so planets
        /// are as easy to tell apart here as there.
        /// </summary>
        const float MapSideLeast = 240f;
        const float MapSideMost = 880f;
        const float MinimapCircleInset = 14f;

        /// <summary>How often the target and its line are worked out again while nothing is clicked.</summary>
        const float RefreshSeconds = 0.25f;

        // --- Colors ---
        static readonly Color FillColor = new Color(0.012f, 0.016f, 0.028f, 0.97f);
        static readonly Color FrameTint = new Color(0.35f, 0.72f, 0.95f, 0.025f);
        static readonly Color AccentColor = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        static readonly Color BracketColor = new Color(0.35f, 0.72f, 0.95f, 0.65f);
        static readonly Color CaptionTextColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyTextColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color LabelOutline = new Color(0f, 0f, 0f, 0.85f);
        static readonly Color TileIdle = new Color(0.055f, 0.085f, 0.13f, 0.98f);
        static readonly Color TileSelected = new Color(0.11f, 0.2f, 0.3f, 1f);
        static readonly Color SlotEmpty = new Color(0.03f, 0.045f, 0.075f, 0.95f);
        static readonly Color ProblemColor = new Color(1f, 0.62f, 0.3f, 1f);
        static readonly Color JamVeil = new Color(0.02f, 0.01f, 0.015f, 0.82f);
        static readonly Color JamPlate = new Color(0.08f, 0.015f, 0.02f, 0.97f);
        static readonly Color JamStamp = new Color(1f, 0.32f, 0.28f, 1f);

        /// <summary>One word button.</summary>
        sealed class WordTile
        {
            public byte Index;
            public string Word;
            public Image Fill;
            public Outline Outline;
            public TextMeshProUGUI Label;

            /// <summary>Team of a color word, None for the others.</summary>
            public TeamId Team;

            /// <summary>True for the seven words of the ORDER row.</summary>
            public bool IsOrder;
        }

        /// <summary>One of the three places in the sentence.</summary>
        sealed class SentenceSlot
        {
            public Image Fill;
            public TextMeshProUGUI Label;
        }

        /// <summary>One row of the SEND AGAIN list.</summary>
        sealed class AgainRow
        {
            public GameObject Root;
            public Image Stripe;
            public TextMeshProUGUI Label;

            /// <summary>Fades the whole row while the player may not send it.</summary>
            public CanvasGroup Fade;
        }

        static ShipCommsPanel s_instance;

        readonly List<byte> _words = new List<byte>(ShipCommsKeywordCatalog.MaxSequenceLength);
        readonly List<WordTile> _tiles = new List<WordTile>(32);
        readonly SentenceSlot[] _slots = new SentenceSlot[ShipCommsKeywordCatalog.MaxSequenceLength];
        readonly AgainRow[] _again = new AgainRow[ShipCommsHistory.Slots];

        Canvas _canvas;
        CanvasGroup _group;
        RectTransform _panel;
        RectTransform _minimapDock;
        RectTransform _minimapHost;
        GameObject _jamOverlay;
        GameObject _jamMinimapOverlay;
        TextMeshProUGUI _hint;
        TextMeshProUGUI _preview;
        TextMeshProUGUI _orderCaption;
        GameObject _sendButton;
        GameObject _closeButton;
        Image _allFill;
        Image _teamFill;
        Image _commandFill;
        TextMeshProUGUI _allLabel;
        TextMeshProUGUI _teamLabel;
        TextMeshProUGUI _commandLabel;

        PlayerInputHandler _input;
        Keyboard _cachedKeyboard;
        UnityEngine.Camera _playAimCamera;
        bool _built;
        bool _wasHeld;
        bool _pinned;
        bool _suppressHoldUntilRelease;
        bool _minimapDocked;
        bool _jamOverlayVisible;

        /// <summary>True when the words changed and the card has to be drawn again.</summary>
        bool _dirty;
        float _nextRefresh;
        int _shownHistory = -1;

        /// <summary>Whether the SEND AGAIN list was last drawn for a commander.</summary>
        bool _shownForCommander;

        /// <summary>A short note that replaces the preview line until this time, such as "Point at a ship first".</summary>
        float _noteUntil;
        string _note;

        // --- Life cycle ---

        /// <summary>
        /// [UNITY] Creates the HUD once after the first scene load.
        /// Do not wrap this in <c>#if UNITY_SERVER</c> — the Editor Dedicated Server build
        /// target defines that symbol and would strip the panel in Play Mode. Use
        /// <see cref="TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation"/> instead
        /// (true in Editor, false only on a real headless binary).
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (FindFirstObjectByType<ShipCommsPanel>() != null)
                return;

            var go = new GameObject(nameof(ShipCommsPanel));
            DontDestroyOnLoad(go);
            go.AddComponent<ShipCommsPanel>();
        }

        /// <summary>Builds the card once and starts hidden.</summary>
        void Awake()
        {
            s_instance = this;
            // [TITAN-ORBIT] Two test players on one machine share PlayerPrefs, so each gets its own key.
            ShipCommsClientState.BindPrefsKey(
                TitanOrbitPlayModeUtility.GetInstancePlayerPrefsKey(ShipCommsClientState.TeamOnlyPrefsKey));
            ShipCommsHistory.BindPrefsKey(
                TitanOrbitPlayModeUtility.GetInstancePlayerPrefsKey(ShipCommsHistory.HistoryPrefsKey));
            SeedStarters();
            BuildUi();
            SetOpen(false);
        }

        /// <summary>Gives the map back and unmutes the guns when the scene is torn down.</summary>
        void OnDestroy()
        {
            if (s_instance == this)
                s_instance = null;
            UndockMinimap();
            HUDController.SetCommsMatrixObscuresHud(false);
            if (ShipCommsClientState.IsOpen)
                ShipCommsClientState.SetOpen(false);
        }

        /// <summary>
        /// Opens and closes the card with the C key, sends when the key is let go, and keeps the target
        /// up to date while the card is open.
        /// </summary>
        void LateUpdate()
        {
            if (!_built)
                return;
            ShipCommsRpcClient.FlushWaiting();
            if (_input == null)
                _input = FindFirstObjectByType<PlayerInputHandler>();

            bool held = IsCommsKeyHeld();
            bool canUse = CanUseComms();

            // --- C is still down after SEND, CLOSE or SEND AGAIN ---
            // Count it as up until the player lets go, or the card would pop open again.
            if (_suppressHoldUntilRelease)
            {
                if (!held)
                    _suppressHoldUntilRelease = false;
                held = false;
            }

            if (!canUse)
            {
                if (ShipCommsClientState.IsOpen || _wasHeld || _pinned)
                    SetOpen(false);
                _wasHeld = false;
                return;
            }

            if (_pinned)
            {
                _wasHeld = false;
            }
            else if (held)
            {
                if (!ShipCommsClientState.IsOpen)
                    SetOpen(true);
                _wasHeld = true;
            }
            else if (ShipCommsClientState.IsOpen)
            {
                // --- C up --- Words are sent. An empty card is a cancel.
                if (_wasHeld)
                    SendWords();
                SetOpen(false);
                _wasHeld = false;
            }
            else if (_minimapDocked)
            {
                UndockMinimap();
            }

            if (ShipCommsClientState.IsOpen)
                UpdateOpenCard();
        }

        /// <summary>Everything that only matters while the card is up. A closed card costs nothing.</summary>
        void UpdateOpenCard()
        {
            TrySamplePlayAim();

            // A ship can cross into enemy space while its player is still choosing words.
            bool jammed = ShipCommsRpcClient.IsLocalShipJammed();
            PaintJamLock(jammed);
            if (jammed)
                return;

            if (ShipCommsClientState.ConsumeWaypointChipDirty())
                AddMapWord();
            if (TryReadNumberKey(out int number) && SendAgain(number))
                return;

            if (_dirty || Time.unscaledTime >= _nextRefresh)
                Paint();
        }

        /// <summary>
        /// Play-plane aim while the pointer is off the HUD. "You" / planet / asteroid
        /// resolve from this so a click on the tile does not unproject through the card.
        /// </summary>
        void TrySamplePlayAim()
        {
            if (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject())
                return;

            if (_playAimCamera == null)
                _playAimCamera = UnityEngine.Camera.main;
            if (_input != null && _input.TryGetMouseWorldPosition(_playAimCamera, out Vector3 world))
                ShipCommsClientState.SetLastPlayAim(world);
        }

        /// <summary>
        /// True when this machine may open the matrix: in a match, flying, no
        /// blocking overlay. Touch play uses the on-screen COMMS button instead of hold-C.
        /// </summary>
        bool CanUseComms()
        {
            // --- Match / overlay gates ---
            // Touch play is allowed: the COMMS keycap opens the same card hold-C uses on desktop.
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return false;
            if (!EcsGameBridge.IsNetworkInGame() || !EcsGameBridge.HasLocalPlayerShip())
                return false;
            if (HUDController.LocalPlayerDeathHidesHud)
                return false;
            if (MoonOrbitClientState.IsOrbitMenuVisible)
                return false;
            if (InGameEscapeMenuController.IsOpen)
                return false;
            if (DeathScreenController.IsShowing)
                return false;
            return true;
        }

        /// <summary>
        /// C held this frame. Prefers <see cref="PlayerInputHandler.CommsHeld"/>, then polls
        /// the keyboard directly so an unfocused Game view or a missing handler still works.
        /// </summary>
        bool IsCommsKeyHeld()
        {
            if (_input != null && _input.CommsHeld)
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
            return keyboard != null && keyboard.cKey.isPressed;
        }

        /// <summary>Number keys 1 to 5 send that sentence again.</summary>
        static bool TryReadNumberKey(out int slot)
        {
            slot = -1;
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null)
                return false;
            for (int i = 0; i < ShipCommsHistory.Slots; i++)
            {
                // [UNITY] Digit1 to Digit9 follow each other in the Key list, and so do the numpad keys.
                if (!keyboard[Key.Digit1 + i].wasPressedThisFrame && !keyboard[Key.Numpad1 + i].wasPressedThisFrame)
                    continue;
                slot = i;
                return true;
            }

            return false;
        }

        // --- Open and close ---

        /// <summary>The COMMS button beside the HUD: opens a card that stays, or closes it.</summary>
        public static void ToggleFromLauncher()
        {
            if (s_instance != null)
                s_instance.TogglePinned();
        }

        void TogglePinned()
        {
            if (!_built || !CanUseComms())
                return;
            if (_pinned)
            {
                SetOpen(false);
                return;
            }

            // Hold-C already owns the card.
            if (IsCommsKeyHeld())
                return;
            _pinned = true;
            _wasHeld = false;
            SetOpen(true);
        }

        /// <summary>Shows or hides the card. It always starts empty.</summary>
        void SetOpen(bool open)
        {
            bool wasOpen = ShipCommsClientState.IsOpen;
            if (!open)
            {
                if (_pinned && IsCommsKeyHeld())
                    _suppressHoldUntilRelease = true;
                _pinned = false;
            }

            _words.Clear();
            _noteUntil = 0f;
            _dirty = true;

            // [UNITY] The live HUD map is a child of the dock while the card is open. Give it back
            // before hiding the dock, or it would be switched off together with it.
            if (!open && wasOpen)
            {
                UndockMinimap();
                HUDController.SetCommsMatrixObscuresHud(false);
            }

            ShipCommsClientState.ClearPendingWaypoint();
            ShipCommsClientState.ClearPendingYou();
            ShipCommsClientState.ClearSuggestedTarget();

            _group.alpha = open ? 1f : 0f;
            _group.blocksRaycasts = open;
            _group.interactable = open;
            _panel.gameObject.SetActive(open);
            _minimapDock.gameObject.SetActive(open);
            ShipCommsClientState.SetOpen(open);
            if (!open || wasOpen)
                return;

            HUDController.SetCommsMatrixObscuresHud(true);
            LayoutCardAndMap();
            DockMinimap();
            _sendButton.SetActive(_pinned);
            _closeButton.SetActive(_pinned);
            _hint.text = _pinned ? "PICK UP TO 3 WORDS, THEN SEND" : "PICK UP TO 3 WORDS, LET GO OF C TO SEND";
            LayoutTeamTiles();
            Paint();
        }

        // --- Clicks ---

        /// <summary>
        /// Adds a word, or takes it out when it is already in the sentence. A fourth word replaces the
        /// third, so a wrong last word is fixed with one click.
        /// </summary>
        void OnWordClicked(WordTile tile)
        {
            if (!CanEdit())
                return;
            int at = _words.IndexOf(tile.Index);
            if (at >= 0)
            {
                RemoveWords(at, 1);
                return;
            }

            if (tile.IsOrder && IsLockedNow(tile))
            {
                ShowNote("Only commanders give orders. Pick WHO first, like ME " + tile.Word.ToUpperInvariant());
                return;
            }

            if (_words.Count >= ShipCommsKeywordCatalog.MaxSequenceLength)
                RemoveWords(_words.Count - 1, 1);
            if (tile.Word == "You")
                LockYou();
            _words.Add(tile.Index);
            _dirty = true;
        }

        /// <summary>
        /// True when adding this word now would make an order, and the player is not a commander. Asks
        /// about the sentence as it would be after the click, so the lock follows the same rule as sending.
        /// </summary>
        bool IsLockedNow(WordTile tile)
        {
            ShipCommsHistory.Sentence next = Current();
            int at = Mathf.Min(next.Count, ShipCommsKeywordCatalog.MaxSequenceLength - 1);
            if (at == 0) next.K0 = tile.Index;
            else if (at == 1) next.K1 = tile.Index;
            else next.K2 = tile.Index;
            next.Count = (byte)(at + 1);
            return ShipCommsComposer.IsLocked(in next);
        }

        /// <summary>Shows a short note in place of the preview line for a moment.</summary>
        void ShowNote(string text)
        {
            _note = text;
            _noteUntil = Time.unscaledTime + 2.5f;
            _dirty = true;
        }

        /// <summary>Clicking a place in the sentence takes out that word and the ones after it.</summary>
        void OnSlotClicked(int slot)
        {
            if (CanEdit() && slot < _words.Count)
                RemoveWords(slot, _words.Count - slot);
        }

        /// <summary>A click on the map means "Here".</summary>
        void AddMapWord()
        {
            if (!ShipCommsKeywordCatalog.LoadDefault().TryGetIndex("Here", out byte here))
                return;
            _dirty = true;
            if (_words.Contains(here))
                return;
            if (_words.Count >= ShipCommsKeywordCatalog.MaxSequenceLength)
                _words[_words.Count - 1] = here;
            else
                _words.Add(here);
        }

        /// <summary>
        /// Picks ALL, TEAM or COMMAND. The choice is remembered, also for the next match. Without a
        /// command seat, COMMAND only says how to earn one.
        /// </summary>
        void OnChannelClicked(ShipCommsChannel channel)
        {
            if (!CanEdit())
                return;
            if (channel == ShipCommsChannel.Commander && !TeamObjectiveRpcClient.IsCommander())
            {
                ShowNote("COMMAND is for commanders. Lead your team in kills, gems, troops or gifts");
                return;
            }

            ShipCommsClientState.SetChannel(channel);
            _dirty = true;
        }

        void OnSendClicked()
        {
            if (CanEdit() && SendWords())
                SetOpen(false);
        }

        bool CanEdit() => ShipCommsClientState.IsOpen && !ShipCommsRpcClient.IsLocalShipJammed();

        /// <summary>Takes words out, and forgets the ship or the spot that belonged to them.</summary>
        void RemoveWords(int from, int count)
        {
            _words.RemoveRange(from, count);
            if (!HasWord("You"))
                ShipCommsClientState.ClearPendingYou();
            if (!HasWord("Here"))
                ShipCommsClientState.ClearPendingWaypoint();
            _dirty = true;
        }

        bool HasWord(string word) =>
            ShipCommsKeywordCatalog.LoadDefault().TryGetIndex(word, out byte index) && _words.Contains(index);

        /// <summary>
        /// Remembers the ship closest to where the mouse was before it moved onto the card. That is who
        /// "You" means.
        /// </summary>
        /// <returns>False when no ship is close enough.</returns>
        static bool LockYou()
        {
            ShipCommsClientState.ClearPendingYou();
            if (!ShipCommsClientState.HasLastPlayAim
                || !ShipCommsCalloutGraphics.TryResolveYou(
                    ShipCommsClientState.LastPlayAim, EcsGameBridge.GetLocalNetworkId(), out int ship))
                return false;
            ShipCommsClientState.SetPendingYou(ship);
            return true;
        }

        // --- Send ---

        /// <summary>The words on the card, with the spot the player clicked.</summary>
        ShipCommsHistory.Sentence Current()
        {
            var said = new ShipCommsHistory.Sentence { Count = (byte)_words.Count };
            if (_words.Count > 0) said.K0 = _words[0];
            if (_words.Count > 1) said.K1 = _words[1];
            if (_words.Count > 2) said.K2 = _words[2];
            if (ShipCommsClientState.HasPendingWaypoint)
            {
                said.HasPlace = true;
                said.Place = ShipCommsClientState.PendingWaypoint;
                said.PlanetId = ShipCommsClientState.PendingPlanetId;
            }

            return said;
        }

        bool SendWords() => _words.Count > 0 && ShipCommsComposer.Send(Current());

        /// <summary>
        /// Sends one of the five remembered sentences at once and closes the card. "You" is the ship the
        /// mouse points at now, and an order without a place picks the best planet again.
        /// </summary>
        /// <param name="slot">0 to 4.</param>
        /// <returns>False when there was nothing to send, and the card stays open.</returns>
        bool SendAgain(int slot)
        {
            if (!CanEdit() || !ShipCommsHistory.TryGet(slot, out ShipCommsHistory.Sentence said))
                return false;
            if (ShipCommsComposer.IsLocked(in said))
            {
                ShowNote("That is an order. Only commanders can send it");
                return false;
            }

            var words = new ShipCommsInbox.Callout { Count = said.Count, K0 = said.K0, K1 = said.K1, K2 = said.K2 };
            if (ShipCommsTargets.Says(in words, "You") && !LockYou())
            {
                ShowNote("Point at a ship first. This sentence says YOU");
                return false;
            }

            if (!ShipCommsComposer.Send(said))
                return false;
            // C may still be down. Without this the card would open again right away.
            _suppressHoldUntilRelease = IsCommsKeyHeld();
            _wasHeld = false;
            SetOpen(false);
            return true;
        }

        /// <summary>
        /// Five useful sentences for a player who has never sent one, so the list teaches what the card
        /// can do. Everyone can send all five, commander or not.
        /// </summary>
        static void SeedStarters()
        {
            var starters = new List<ShipCommsHistory.Sentence>(ShipCommsHistory.Slots);
            AddStarter(starters, "Help", "Here");
            AddStarter(starters, "Enemy", "Attack", "Planet");
            AddStarter(starters, "Me", "Defend", "Planet");
            AddStarter(starters, "You", "Ally");
            AddStarter(starters, "Thanks");
            ShipCommsHistory.SeedIfEmpty(starters);
        }

        /// <summary>Adds one sentence of one to three words. Skipped when a word is not in the list.</summary>
        static void AddStarter(List<ShipCommsHistory.Sentence> list, params string[] sentence)
        {
            ShipCommsKeywordCatalog words = ShipCommsKeywordCatalog.LoadDefault();
            var said = new ShipCommsHistory.Sentence { Count = (byte)sentence.Length };
            for (int i = 0; i < sentence.Length; i++)
            {
                if (!words.TryGetIndex(sentence[i], out byte index))
                    return;
                if (i == 0) said.K0 = index;
                else if (i == 1) said.K1 = index;
                else said.K2 = index;
            }

            list.Add(said);
        }

        // --- Paint ---

        /// <summary>Draws the switch, the sentence, its line, the tiles and the SEND AGAIN list.</summary>
        void Paint()
        {
            _dirty = false;
            _nextRefresh = Time.unscaledTime + RefreshSeconds;
            ShipCommsKeywordCatalog words = ShipCommsKeywordCatalog.LoadDefault();
            ShipCommsComposer.Draft draft = ShipCommsComposer.Build(Current());
            bool commanding = PaintChannel(draft.IsCommander) == ShipCommsChannel.Commander;

            // --- Sentence ---
            for (int i = 0; i < _slots.Length; i++)
            {
                byte index = i == 0 ? draft.Message.K0 : i == 1 ? draft.Message.K1 : draft.Message.K2;
                SentenceSlot slot = _slots[i];
                if (i >= draft.Message.Count || !words.TryGetLabel(index, out string word))
                {
                    slot.Fill.color = SlotEmpty;
                    slot.Label.text = string.Empty;
                    continue;
                }

                ShipCommsCalloutGraphics.ResolveChipPaint(word, true, out Color fill, out Color text, out _);
                ShipCommsCalloutGraphics.TryResolvePlaceLabel(in draft.Message, word, out string shown);
                // The game added this word itself. It is dimmer than the ones the player picked.
                bool suggested = i >= _words.Count;
                slot.Fill.color = suggested ? Color.Lerp(SlotEmpty, fill, 0.35f) : fill;
                text.a = suggested ? 0.65f : 1f;
                slot.Label.color = text;
                slot.Label.text = shown.ToUpperInvariant();
            }

            // --- What it will do ---
            if (Time.unscaledTime < _noteUntil)
            {
                _preview.text = _note;
                _preview.color = ProblemColor;
            }
            else if (_words.Count == 0)
            {
                _preview.text = commanding
                    ? "Start with an ORDER to command your team, or press 1 to 5 to send again"
                    : draft.IsCommander
                        ? "Pick a word, or press 1 to 5 to send again. Pick COMMAND to give orders"
                        : "Pick a word, or press 1 to 5 to send again. Commanders also give orders";
                _preview.color = CaptionTextColor;
            }
            else
            {
                _preview.text = ShipCommsComposer.Describe(in draft, out CommsTone tone);
                _preview.color = tone == CommsTone.Action ? TeamCommanderRules.Gold
                    : tone == CommsTone.Problem ? ProblemColor : BodyTextColor;
            }

            // --- Target on the map ---
            if (_words.Count > 0 && draft.Message.HasWaypoint != 0 && !ShipCommsClientState.HasPendingWaypoint)
                ShipCommsClientState.SetSuggestedTarget(new Vector3(draft.Message.WaypointX, 0f, draft.Message.WaypointZ));
            else
                ShipCommsClientState.ClearSuggestedTarget();

            // --- Word tiles ---
            for (int i = 0; i < _tiles.Count; i++)
            {
                WordTile tile = _tiles[i];
                bool on = _words.Contains(tile.Index);
                ShipCommsCalloutGraphics.ResolveChipPaint(tile.Word, on, out Color fill, out Color text, out _);
                // Locked words stay readable, so a new player sees what commanders can do.
                if (tile.IsOrder && !on && !draft.IsCommander && IsLockedNow(tile))
                {
                    fill = Color.Lerp(SlotEmpty, fill, 0.3f);
                    text.a = 0.35f;
                }

                tile.Fill.color = fill;
                tile.Label.color = text;
                tile.Outline.enabled = on;
            }

            // Gold means these words are real orders right now.
            _orderCaption.color = commanding ? TeamCommanderRules.Gold : CaptionTextColor;
            PaintAgain(words, draft.IsCommander);
        }

        /// <summary>
        /// Fills the SEND AGAIN rows. Only when the list changed, or when the player won or lost a
        /// command seat. Orders are faded for players who may not send them.
        /// </summary>
        void PaintAgain(ShipCommsKeywordCatalog words, bool commander)
        {
            if (_shownHistory == ShipCommsHistory.Version && _shownForCommander == commander)
                return;
            _shownHistory = ShipCommsHistory.Version;
            _shownForCommander = commander;
            for (int i = 0; i < _again.Length; i++)
            {
                AgainRow row = _again[i];
                bool used = ShipCommsHistory.TryGet(i, out ShipCommsHistory.Sentence said);
                row.Root.SetActive(used);
                if (!used)
                    continue;

                var message = new ShipCommsInbox.Callout { PlanetId = said.HasPlace ? said.PlanetId : 0 };
                string text = string.Empty;
                Color stripe = CaptionTextColor;
                for (int w = 0; w < said.Count; w++)
                {
                    if (!words.TryGetLabel(w == 0 ? said.K0 : w == 1 ? said.K1 : said.K2, out string word))
                        continue;
                    if (w == 0)
                        ShipCommsCalloutGraphics.ResolveChipPaint(word, true, out _, out _, out stripe);
                    ShipCommsCalloutGraphics.TryResolvePlaceLabel(in message, word, out string shown);
                    text += w == 0 ? shown : " " + shown;
                }

                row.Stripe.color = stripe;
                row.Label.text = text.ToUpperInvariant();
                row.Fade.alpha = ShipCommsComposer.IsLocked(in said) ? 0.4f : 1f;
            }
        }

        /// <summary>
        /// Highlights ALL, TEAM or COMMAND, in the same colors the message will have: white, the team's
        /// color, or gold. COMMAND is faded for players without a command seat, and lights up as soon as
        /// they earn one.
        /// </summary>
        /// <param name="commander">True when the player holds a command seat.</param>
        /// <returns>The one that is used when sending.</returns>
        ShipCommsChannel PaintChannel(bool commander)
        {
            ShipCommsChannel channel = TeamCommanderRules.ResolveChannel(ShipCommsClientState.Channel, commander);
            TeamId team = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            Color mine = team != TeamId.None ? team.ToColor() : BodyTextColor;
            Color gold = TeamCommanderRules.Gold;

            bool all = channel == ShipCommsChannel.All;
            _allFill.color = all ? Color.Lerp(TileSelected, Color.white, 0.2f) : TileIdle;
            _allLabel.color = all ? Color.white : CaptionTextColor;
            bool toTeam = channel == ShipCommsChannel.Team;
            _teamFill.color = toTeam ? Color.Lerp(TileSelected, mine, 0.4f) : TileIdle;
            _teamLabel.color = toTeam ? Color.white : CaptionTextColor;
            bool command = channel == ShipCommsChannel.Commander;
            _commandFill.color = command ? Color.Lerp(TileSelected, gold, 0.45f) : commander ? TileIdle : SlotEmpty;
            _commandLabel.color = command ? Color.white
                : commander ? gold : new Color(CaptionTextColor.r, CaptionTextColor.g, CaptionTextColor.b, 0.35f);
            return channel;
        }

        /// <summary>
        /// Shows a color button for every other team that still owns a planet. Your own color would mean
        /// nothing, and a team that is out cannot be attacked or befriended.
        /// </summary>
        void LayoutTeamTiles()
        {
            TeamId mine = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            int column = 0;
            for (int i = 0; i < _tiles.Count; i++)
            {
                if (_tiles[i].Team == TeamId.None && RowOf(_tiles[i].Index) == 1)
                    column++;
            }

            for (int i = 0; i < _tiles.Count; i++)
            {
                WordTile tile = _tiles[i];
                if (tile.Team == TeamId.None)
                    continue;
                bool show = tile.Team != mine && column < MostTiles && EcsGameBridge.TeamOwnsAnyPlanet(tile.Team);
                tile.Fill.gameObject.SetActive(show);
                if (!show)
                    continue;
                RectTransform rt = tile.Fill.rectTransform;
                rt.anchoredPosition = new Vector2(TileX(column++), rt.anchoredPosition.y);
            }
        }

        static float TileX(int column) => CaptionWidth + column * (TileWidth + TileGap);

        /// <summary>Row of a word: 0 order, 1 who, 2 where, 3 talk.</summary>
        static int RowOf(byte index)
        {
            switch (ShipCommsKeywordCatalog.LoadDefault().GetEffectiveKeywords()[index].category)
            {
                case ShipCommsKeywordCategory.Order: return 0;
                case ShipCommsKeywordCategory.Who:
                case ShipCommsKeywordCategory.TeamColor: return 1;
                case ShipCommsKeywordCategory.Where: return 2;
                default: return 3;
            }
        }

        // --- Build ---

        /// <summary>Creates every widget once. Later calls only change colors and text.</summary>
        void BuildUi()
        {
            _canvas = gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 150;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();
            _group = gameObject.AddComponent<CanvasGroup>();

            // --- Card ---
            var card = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            card.transform.SetParent(transform, false);
            _panel = card.GetComponent<RectTransform>();
            _panel.anchorMin = _panel.anchorMax = _panel.pivot = new Vector2(0.5f, 0.5f);
            _panel.sizeDelta = new Vector2(CardWidth, CardHeight);
            card.GetComponent<Image>().color = FillColor;
            BuildSciFiChrome(_panel);

            RectTransform main = CreateTopLeft(_panel, "Main", Pad, Pad, MainWidth, CardHeight - Pad * 2f);
            BuildHeader(main);
            float y = HeaderHeight + 8f;
            BuildSentence(main, y);
            y += SlotHeight + 4f;
            _preview = CreateLabel(main, "Preview", string.Empty, 18f, BodyTextColor, TextAlignmentOptions.MidlineLeft);
            Place(_preview.rectTransform, 2f, y, MainWidth - 2f, PreviewHeight);
            y += PreviewHeight + 8f;
            BuildWords(main, y);
            y += WordsHeight + SectionGap;
            BuildAgain(main, y);

            // --- Map and jam lock ---
            BuildMinimapDock();
            try
            {
                BuildJamOverlay();
            }
            catch (Exception e)
            {
                // The lock is only a picture. The server refuses jammed messages by itself, so a
                // missing picture must not take the whole card down.
                Debug.LogException(e);
            }

            _built = true;
        }

        /// <summary>Title, a short how-to, and the ALL / TEAM / COMMAND switch.</summary>
        void BuildHeader(RectTransform main)
        {
            TextMeshProUGUI title = CreateLabel(main, "Title", "COMMS", 22f, BodyTextColor, TextAlignmentOptions.MidlineLeft);
            Place(title.rectTransform, 2f, 0f, 90f, HeaderHeight);
            _hint = CreateLabel(main, "Hint", string.Empty, 14f, CaptionTextColor, TextAlignmentOptions.MidlineLeft);
            Place(_hint.rectTransform, 92f, 1f, 420f, HeaderHeight);

            float x = MainWidth - CommandWidth;
            _commandFill = BuildChannel(main, "COMMAND", x, CommandWidth, ShipCommsChannel.Commander, out _commandLabel);
            x -= ChannelWidth + TileGap;
            _teamFill = BuildChannel(main, "TEAM", x, ChannelWidth, ShipCommsChannel.Team, out _teamLabel);
            x -= ChannelWidth + TileGap;
            _allFill = BuildChannel(main, "ALL", x, ChannelWidth, ShipCommsChannel.All, out _allLabel);
        }

        /// <summary>One button of the ALL / TEAM / COMMAND switch.</summary>
        Image BuildChannel(
            RectTransform main, string text, float x, float width, ShipCommsChannel channel, out TextMeshProUGUI label)
        {
            Image fill = CreateTile(main, text, x, 0f, width, HeaderHeight, TileIdle);
            label = CreateLabel(fill.transform, "Label", text, 16f, BodyTextColor, TextAlignmentOptions.Center);
            Stretch(label.rectTransform, 2f);
            fill.GetComponent<Button>().onClick.AddListener(() => OnChannelClicked(channel));
            return fill;
        }

        /// <summary>The three places of the sentence, plus SEND and CLOSE for the button session.</summary>
        void BuildSentence(RectTransform main, float y)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                int slot = i; // Each button needs its own copy of the number.
                Image fill = CreateTile(
                    main, "Slot" + (i + 1), i * (SlotWidth + TileGap), y, SlotWidth, SlotHeight, SlotEmpty);
                TextMeshProUGUI label = CreateLabel(
                    fill.transform, "Label", string.Empty, 21f, BodyTextColor, TextAlignmentOptions.Center);
                Stretch(label.rectTransform, 5f);
                Shrink(label, 12f);
                fill.GetComponent<Button>().onClick.AddListener(() => OnSlotClicked(slot));
                _slots[i] = new SentenceSlot { Fill = fill, Label = label };
            }

            const float width = 104f;
            _sendButton = BuildAction(main, "SEND", MainWidth - width * 2f - TileGap, y, width, AccentColor, OnSendClicked);
            _closeButton = BuildAction(main, "CLOSE", MainWidth - width, y, width, CaptionTextColor, () => SetOpen(false));
        }

        static GameObject BuildAction(
            RectTransform parent, string text, float x, float y, float width, Color color, UnityEngine.Events.UnityAction onClick)
        {
            Image fill = CreateTile(parent, text, x, y, width, SlotHeight, TileSelected);
            TextMeshProUGUI label = CreateLabel(fill.transform, "Label", text, 20f, color, TextAlignmentOptions.Center);
            Stretch(label.rectTransform, 2f);
            fill.GetComponent<Button>().onClick.AddListener(onClick);
            return fill.gameObject;
        }

        /// <summary>The four rows of words. The word list decides what is in each row.</summary>
        void BuildWords(RectTransform main, float top)
        {
            string[] captions = { "ORDER", "WHO", "WHERE", "TALK" };
            for (int r = 0; r < RowCount; r++)
            {
                TextMeshProUGUI caption = CreateLabel(
                    main, captions[r], captions[r], 15f, CaptionTextColor, TextAlignmentOptions.MidlineLeft);
                Place(caption.rectTransform, 2f, top + r * (TileHeight + RowGap), CaptionWidth - 4f, TileHeight);
                if (r == 0)
                    _orderCaption = caption;
            }

            var filled = new int[RowCount];
            IReadOnlyList<ShipCommsKeyword> words = ShipCommsKeywordCatalog.LoadDefault().GetEffectiveKeywords();
            for (int i = 0; i < words.Count; i++)
            {
                string word = words[i].label;
                int row = RowOf((byte)i);
                ShipCommsCalloutGraphics.ResolveChipPaint(word, false, out Color fill, out Color text, out Color accent);
                var tile = new WordTile { Index = (byte)i, Word = word, IsOrder = row == 0 };
                if (TeamIdExtensions.TryParseColorName(word, out TeamId team))
                    tile.Team = team;
                tile.Fill = CreateTile(
                    main, "Word" + word, TileX(filled[row]++), top + row * (TileHeight + RowGap),
                    TileWidth, TileHeight, fill);
                tile.Label = CreateLabel(
                    tile.Fill.transform, "Label", word.ToUpperInvariant(), 18f, text, TextAlignmentOptions.Center);
                Stretch(tile.Label.rectTransform, 3f);
                Shrink(tile.Label, 13f);
                tile.Outline = tile.Fill.gameObject.AddComponent<Outline>();
                tile.Outline.effectColor = accent;
                tile.Outline.effectDistance = new Vector2(1.5f, -1.5f);
                tile.Outline.useGraphicAlpha = false;
                tile.Outline.enabled = false;
                tile.Fill.GetComponent<Button>().onClick.AddListener(() => OnWordClicked(tile));
                _tiles.Add(tile);
            }
        }

        /// <summary>
        /// The five sentences that can be sent again, each with its number key. They sit under the words
        /// in rows of three, so the card stays narrow and the map gets the rest of the screen.
        /// </summary>
        void BuildAgain(RectTransform main, float top)
        {
            TextMeshProUGUI title = CreateLabel(
                main, "SendAgain", "SEND\nAGAIN", 15f, CaptionTextColor, TextAlignmentOptions.MidlineLeft);
            Place(title.rectTransform, 2f, top, CaptionWidth - 4f, AgainHeight);
            Image line = CreateIgnoredImage(main, "Divider", BracketColor);
            Place(line.rectTransform, 0f, top - SectionGap * 0.5f, MainWidth, 1f);

            const float height = AgainHeight;
            const float width = (MainWidth - CaptionWidth - (AgainColumns - 1) * TileGap) / AgainColumns;
            for (int i = 0; i < _again.Length; i++)
            {
                int slot = i; // Each button needs its own copy of the number.
                Image fill = CreateTile(
                    main, "Again" + (i + 1), CaptionWidth + i % AgainColumns * (width + TileGap),
                    top + i / AgainColumns * (height + TileGap), width, height, TileIdle);
                fill.GetComponent<Button>().onClick.AddListener(() => SendAgain(slot));

                Image stripe = CreateIgnoredImage(fill.transform, "Stripe", AccentColor);
                stripe.rectTransform.anchorMin = new Vector2(0f, 0f);
                stripe.rectTransform.anchorMax = new Vector2(0f, 1f);
                stripe.rectTransform.pivot = new Vector2(0f, 0.5f);
                stripe.rectTransform.sizeDelta = new Vector2(4f, 0f);

                TextMeshProUGUI key = CreateLabel(
                    fill.transform, "Key", (i + 1).ToString(), 18f, CaptionTextColor, TextAlignmentOptions.Center);
                Place(key.rectTransform, 8f, 0f, 24f, height);
                TextMeshProUGUI label = CreateLabel(
                    fill.transform, "Label", string.Empty, 18f, BodyTextColor, TextAlignmentOptions.MidlineLeft);
                Place(label.rectTransform, 38f, 0f, width - 44f, height);
                Shrink(label, 11f);
                _again[i] = new AgainRow
                {
                    Root = fill.gameObject,
                    Stripe = stripe,
                    Label = label,
                    Fade = fill.gameObject.AddComponent<CanvasGroup>(),
                };
            }
        }

        /// <summary>Lets a long word or planet name shrink instead of being cut off.</summary>
        static void Shrink(TextMeshProUGUI label, float smallest)
        {
            label.enableAutoSizing = true;
            label.fontSizeMax = label.fontSize;
            label.fontSizeMin = smallest;
        }

        /// <summary>Puts a rect at a spot measured from its parent's top left corner.</summary>
        static void Place(RectTransform rt, float x, float down, float width, float height)
        {
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -down);
            rt.sizeDelta = new Vector2(width, height);
        }

        /// <summary>Dark glass frame, cyan top line and corner brackets, like the rest of the cockpit.</summary>
        static void BuildSciFiChrome(Transform parent)
        {
            var frame = CreateIgnoredImage(parent, "Frame", FrameTint);
            var frameRt = frame.rectTransform;
            frameRt.anchorMin = Vector2.zero;
            frameRt.anchorMax = Vector2.one;
            frameRt.offsetMin = Vector2.zero;
            frameRt.offsetMax = Vector2.zero;

            var accent = CreateIgnoredImage(parent, "Accent", AccentColor);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.sizeDelta = new Vector2(-16f, 2f);
            accentRt.anchoredPosition = Vector2.zero;

            AddCornerBracket(parent, "TL", new Vector2(0f, 1f), new Vector2(6f, -6f), true, true);
            AddCornerBracket(parent, "TR", new Vector2(1f, 1f), new Vector2(-6f, -6f), false, true);
            AddCornerBracket(parent, "BL", new Vector2(0f, 0f), new Vector2(6f, 6f), true, false);
            AddCornerBracket(parent, "BR", new Vector2(1f, 0f), new Vector2(-6f, 6f), false, false);
        }

        /// <summary>Empty box placed from the parent's top left corner.</summary>
        static RectTransform CreateTopLeft(Transform parent, string name, float x, float yFromTop, float width, float height)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -yFromTop);
            rt.sizeDelta = new Vector2(width, height);
            return rt;
        }

        /// <summary>Non-layout Image used for frame / rails.</summary>
        static Image CreateIgnoredImage(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return img;
        }

        /// <summary>L-bracket targeting mark in one corner (HUD / cockpit motif).</summary>
        static void AddCornerBracket(Transform parent, string name, Vector2 anchor, Vector2 inset, bool openRight, bool openDown)
        {
            const float arm = 10f;
            const float thick = 1.2f;
            var holder = new GameObject("Bracket" + name, typeof(RectTransform));
            holder.transform.SetParent(parent, false);
            var rt = holder.GetComponent<RectTransform>();
            rt.anchorMin = anchor;
            rt.anchorMax = anchor;
            rt.pivot = anchor;
            rt.anchoredPosition = inset;
            rt.sizeDelta = new Vector2(arm, arm);

            var h = CreateIgnoredImage(holder.transform, "H", BracketColor);
            var hRt = h.rectTransform;
            hRt.pivot = new Vector2(openRight ? 0f : 1f, openDown ? 1f : 0f);
            hRt.anchorMin = hRt.pivot;
            hRt.anchorMax = hRt.pivot;
            hRt.anchoredPosition = Vector2.zero;
            hRt.sizeDelta = new Vector2(arm, thick);

            var v = CreateIgnoredImage(holder.transform, "V", BracketColor);
            var vRt = v.rectTransform;
            vRt.pivot = new Vector2(openRight ? 0f : 1f, openDown ? 1f : 0f);
            vRt.anchorMin = vRt.pivot;
            vRt.anchorMax = vRt.pivot;
            vRt.anchoredPosition = Vector2.zero;
            vRt.sizeDelta = new Vector2(thick, arm);
        }

        /// <summary>Image + Button tile placed from the parent's top-left.</summary>
        static Image CreateTile(Transform parent, string name, float x, float yFromTop, float width, float height, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -yFromTop);
            rt.sizeDelta = new Vector2(width, height);
            var img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = true;
            var btn = go.GetComponent<Button>();
            btn.transition = Selectable.Transition.None;
            return img;
        }

        /// <summary>TMP label using the shared Rajdhani HUD font when present.</summary>
        static TextMeshProUGUI CreateLabel(
            Transform parent,
            string name,
            string text,
            float size,
            Color color,
            TextAlignmentOptions align)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.color = color;
            tmp.alignment = align;
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.outlineWidth = 0.16f;
            tmp.outlineColor = LabelOutline;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            return tmp;
        }

        // --- Map ---

        /// <summary>
        /// Square space-glass card for the map, with the same chrome as the word card. The live minimap
        /// reparents into the inner host while the matrix is open so the player can ping a world point.
        /// <see cref="LayoutCardAndMap"/> gives it its size and place each time the matrix opens.
        /// </summary>
        void BuildMinimapDock()
        {
            var go = new GameObject("CommsMinimapDock", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(transform, false);
            _minimapDock = go.GetComponent<RectTransform>();
            _minimapDock.anchorMin = new Vector2(0.5f, 0.5f);
            _minimapDock.anchorMax = new Vector2(0.5f, 0.5f);
            _minimapDock.pivot = new Vector2(0.5f, 0.5f);
            var bg = go.GetComponent<Image>();
            bg.color = FillColor;
            bg.raycastTarget = false;
            BuildSciFiChrome(_minimapDock);

            var hostGo = new GameObject("MapHost", typeof(RectTransform));
            hostGo.transform.SetParent(_minimapDock, false);
            _minimapHost = hostGo.GetComponent<RectTransform>();
            _minimapHost.anchorMin = new Vector2(0.5f, 0.5f);
            _minimapHost.anchorMax = new Vector2(0.5f, 0.5f);
            _minimapHost.pivot = new Vector2(0.5f, 0.5f);
            _minimapHost.anchoredPosition = Vector2.zero;

            // --- Caption ---
            // Sits in the corner that the round map leaves free.
            TextMeshProUGUI title = CreateLabel(
                _minimapDock, "Title", "MAP", 20f, BodyTextColor, TextAlignmentOptions.MidlineLeft);
            Place(title.rectTransform, Pad + 2f, 12f, 100f, 24f);
            TextMeshProUGUI hint = CreateLabel(
                _minimapDock, "Hint", "PICK A PLANET\nOR ANY SPOT", 14f, CaptionTextColor, TextAlignmentOptions.TopLeft);
            Place(hint.rectTransform, Pad + 2f, 37f, 120f, 36f);

            // Stay active until BuildJamOverlay parents the lock veil. Building TMP /
            // UGUI on an inactive dock threw in Awake and disabled this behaviour,
            // so hold-C never opened the matrix.
        }

        /// <summary>
        /// Makes the map as big as this screen allows and centers the card and the map together.
        /// <para>
        /// Normally the map is left of the card, where it can use nearly the full height. In a tall or
        /// narrow window it goes under the card, whenever that makes it bigger.
        /// </para>
        /// </summary>
        void LayoutCardAndMap()
        {
            // [UNITY] The canvas scales itself, so this is the screen in the same units as the sizes above.
            Vector2 screen = ((RectTransform)transform).rect.size;
            float beside = Mathf.Min(screen.y, screen.x - CardWidth - RootGap) - ScreenMargin * 2f;
            float under = Mathf.Min(screen.x, screen.y - CardHeight - RootGap) - ScreenMargin * 2f;
            float side = Mathf.Clamp(Mathf.Max(beside, under), MapSideLeast, MapSideMost);

            // Each one moves by half of the other's size, so the pair stays in the middle.
            if (beside >= Mathf.Min(under, MapSideMost))
            {
                _panel.anchoredPosition = new Vector2((side + RootGap) * 0.5f, 0f);
                _minimapDock.anchoredPosition = new Vector2(-(CardWidth + RootGap) * 0.5f, 0f);
            }
            else
            {
                _panel.anchoredPosition = new Vector2(0f, (side + RootGap) * 0.5f);
                _minimapDock.anchoredPosition = new Vector2(0f, -(CardHeight + RootGap) * 0.5f);
            }

            _minimapDock.sizeDelta = new Vector2(side, side);
            float mapSide = side - MinimapCircleInset * 2f;
            _minimapHost.sizeDelta = new Vector2(mapSide, mapSide);
        }

        /// <summary>Reparents the HUD minimap into the dock as a full map view.</summary>
        void DockMinimap()
        {
            if (_minimapDocked || _minimapHost == null)
                return;

            var minimap = FindMinimapController();
            if (minimap == null)
                return;

            _minimapDock.gameObject.SetActive(true);
            minimap.AttachToCommsDock(_minimapHost, _minimapHost.sizeDelta.x);
            _minimapDocked = true;
        }

        /// <summary>Returns the HUD minimap to its corner circle.</summary>
        void UndockMinimap()
        {
            var minimap = FindMinimapController();
            if (minimap != null && minimap.IsCommsDocked)
                minimap.DetachFromCommsDock();

            _minimapDocked = false;
            if (_minimapDock != null)
                _minimapDock.gameObject.SetActive(false);
        }

        /// <summary>
        /// Live HUD map, including when it is still a child of a disabled comms dock
        /// (that path clears <see cref="MinimapController.Instance"/> in OnDisable).
        /// </summary>
        static MinimapController FindMinimapController()
        {
            if (MinimapController.Instance != null)
                return MinimapController.Instance;

            return FindFirstObjectByType<MinimapController>(FindObjectsInactive.Include);
        }

        // --- Jam lock ---

        /// <summary>
        /// Builds the enemy-territory lock on the keyword card and the docked minimap.
        /// The map uses its own mouse hit-test (not UGUI), so the veil is the visual
        /// lock; <see cref="MinimapController"/> also refuses Here pings while jammed.
        /// </summary>
        void BuildJamOverlay()
        {
            _jamOverlay = CreateJamOverlay(_panel, "JamLock");
            _jamMinimapOverlay = CreateJamOverlay(_minimapDock, "JamLock");
            _jamOverlayVisible = false;
        }

        /// <summary>
        /// One raycast-blocking veil plus the LOCK / COMMS JAMMED plate. Last sibling
        /// so it sits above keywords or the reparented HUD map.
        /// </summary>
        /// <param name="parent">Compose card or minimap dock.</param>
        /// <param name="name">GameObject name in the hierarchy.</param>
        /// <returns>Hidden overlay root, or null when <paramref name="parent"/> is missing.</returns>
        GameObject CreateJamOverlay(Transform parent, string name)
        {
            if (parent == null)
                return null;

            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            Stretch(rt, 0f);
            var veil = go.GetComponent<Image>();
            veil.color = JamVeil;
            veil.raycastTarget = true;

            // --- Center lock plate ---
            // Same CTA language as the ad-gate plate: dark glass, thin rail, two-line
            // caption. Hostile red instead of amber so it cannot be mistaken for WATCH AD.
            var plate = CreateIgnoredImage(go.transform, "Plate", JamPlate);
            var plateRt = plate.rectTransform;
            plateRt.anchorMin = new Vector2(0.5f, 0.5f);
            plateRt.anchorMax = new Vector2(0.5f, 0.5f);
            plateRt.pivot = new Vector2(0.5f, 0.5f);
            plateRt.anchoredPosition = Vector2.zero;
            plateRt.sizeDelta = new Vector2(260f, 72f);
            var plateOutline = plate.gameObject.AddComponent<Outline>();
            plateOutline.effectColor = JamStamp;
            plateOutline.effectDistance = new Vector2(1.1f, -1.1f);
            plateOutline.useGraphicAlpha = false;

            var accent = CreateIgnoredImage(plate.transform, "Accent", JamStamp);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.sizeDelta = new Vector2(-10f, 2f);
            accentRt.anchoredPosition = Vector2.zero;

            var lockLabel = CreateLabel(
                plate.transform, "Lock", "LOCK", 9f, JamStamp, TextAlignmentOptions.Center);
            lockLabel.fontStyle = FontStyles.Bold;
            lockLabel.characterSpacing = 2.2f;
            var lockRt = lockLabel.rectTransform;
            lockRt.anchorMin = new Vector2(0f, 0.68f);
            lockRt.anchorMax = new Vector2(1f, 1f);
            lockRt.offsetMin = new Vector2(8f, 0f);
            lockRt.offsetMax = new Vector2(-8f, -6f);

            var title = CreateLabel(
                plate.transform,
                "Title",
                "COMMS JAMMED",
                13f,
                JamStamp,
                TextAlignmentOptions.Center);
            title.fontStyle = FontStyles.Bold;
            title.characterSpacing = 1.2f;
            var titleRt = title.rectTransform;
            titleRt.anchorMin = new Vector2(0f, 0.32f);
            titleRt.anchorMax = new Vector2(1f, 0.72f);
            titleRt.offsetMin = new Vector2(8f, 0f);
            titleRt.offsetMax = new Vector2(-8f, 0f);

            var sub = CreateLabel(
                plate.transform,
                "Sub",
                "FROM ENEMY TERRITORY",
                8f,
                CaptionTextColor,
                TextAlignmentOptions.Center);
            sub.characterSpacing = 0.8f;
            var subRt = sub.rectTransform;
            subRt.anchorMin = new Vector2(0f, 0f);
            subRt.anchorMax = new Vector2(1f, 0.36f);
            subRt.offsetMin = new Vector2(8f, 6f);
            subRt.offsetMax = new Vector2(-8f, 0f);

            go.transform.SetAsLastSibling();
            go.SetActive(false);
            return go;
        }

        /// <summary>
        /// Shows or hides the enemy-territory lock on both the keyword card and the
        /// docked minimap. Called while the matrix is open so crossing a triangle edge
        /// mid-compose updates the veil without reopening the card.
        /// </summary>
        /// <param name="jammed">True when the local hull is in a non-friendly triangle.</param>
        void PaintJamLock(bool jammed)
        {
            if (jammed == _jamOverlayVisible)
                return;

            _jamOverlayVisible = jammed;
            SetJamOverlayActive(_jamOverlay, jammed);
            SetJamOverlayActive(_jamMinimapOverlay, jammed);
        }

        /// <summary>Toggles one jam veil and keeps it above later-reparented children.</summary>
        static void SetJamOverlayActive(GameObject overlay, bool jammed)
        {
            if (overlay == null)
                return;

            overlay.SetActive(jammed);
            if (jammed)
                overlay.transform.SetAsLastSibling();
        }

        /// <summary>Stretches a rect to its parent with the same margin on every side.</summary>
        static void Stretch(RectTransform rt, float inset)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(inset, inset);
            rt.offsetMax = new Vector2(-inset, -inset);
        }
    }
}

using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Order by pointing: a commander clicks a planet on the minimap and picks one of two orders.
    /// Enemy and neutral planets offer ATTACK and BRING TROOPS. Our own offer DEFEND and LEVEL UP.
    /// An order the player already gave for that planet turns into a cancel button.
    /// A planet that belongs to another team also has a truce button for that team. END TRUCE must be
    /// held down like END on the <see cref="TruceCard"/>, so a stray click never breaks a truce.
    /// <para>
    /// [TITAN-ORBIT] The Comms Matrix stays the expert tool. This covers the four orders a team
    /// needs most, in two clicks, without leaving the fight. It sends the same sentence the matrix
    /// would (<see cref="TeamObjectiveRpcClient.TryOrder"/>), so nothing downstream is special.
    /// </para>
    /// One shared menu, opened by <see cref="MinimapPlanetHoverTip"/>. Client presentation only.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MinimapOrderMenu : MonoBehaviour
    {
        const float Width = 210f;
        const float RowHeight = 40f;
        const float Padding = 6f;

        /// <summary>Closes by itself, so a forgotten menu never sits over the map.</summary>
        const float OpenSeconds = 8f;

        static readonly Color PanelFill = new Color(0.012f, 0.016f, 0.028f, 0.96f);
        static readonly Color RowFill = new Color(0.10f, 0.16f, 0.24f, 0.98f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color LabelColor = new Color(0.88f, 0.92f, 0.98f, 1f);

        static MinimapOrderMenu s_Instance;

        RectTransform _canvas;
        RectTransform _panel;
        TextMeshProUGUI _title;
        /// <summary>Row with the truce button. The rows before it are orders.</summary>
        const int TruceRow = 2;

        readonly TextMeshProUGUI[] _labels = new TextMeshProUGUI[3];
        readonly string[] _verbs = new string[3];

        /// <summary>The player's own live order each row would cancel, or 0 when the row gives an order.</summary>
        readonly int[] _cancels = new int[3];

        /// <summary>Owner of the clicked planet, for the truce button.</summary>
        TeamId _owner;

        /// <summary>Local player's team when the menu opened.</summary>
        TeamId _team;

        /// <summary>True when the truce button would end or cancel instead of offer or accept.</summary>
        bool _truceEnds;

        /// <summary>True while the truce button says END TRUCE, so it needs a hold instead of a click.</summary>
        bool _truceNeedsHold;

        Image _truceFace;

        /// <summary>Progress bar inside the truce button. It grows to the right during the hold.</summary>
        RectTransform _holdBar;

        bool _holding;

        /// <summary>Seconds END TRUCE has been held so far.</summary>
        float _heldFor;

        /// <summary>The button says HOLD until this time (unscaled). 0 = no hint is showing.</summary>
        float _hintUntil;

        /// <summary>Keeps the minimap's planet lists. Found on the first click, then reused.</summary>
        MinimapEcsEntitySync _map;
        int _planetId;
        Vector3 _planetPosition;
        float _closeAt;
        int _openedFrame;

        /// <summary>Clears the static when entering Play without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => s_Instance = null;

        /// <summary>
        /// True when a click on a planet should open the menu: the player is a commander, and the Comms
        /// Matrix is closed (there a planet click means "Here").
        /// </summary>
        public static bool CanOpen => !ShipCommsClientState.IsOpen && TeamObjectiveRpcClient.IsCommander();

        /// <summary>Opens the menu for one planet, next to the click.</summary>
        /// <param name="planet">Minimap anchor of the planet that was clicked.</param>
        /// <param name="planetName">Name to show as the title.</param>
        /// <param name="screenPoint">Click position in screen pixels.</param>
        public static void Open(MinimapBlipAnchor planet, string planetName, Vector2 screenPoint)
        {
            if (planet == null || planet.PlanetId <= 0 || !CanOpen)
                return;
            if (s_Instance == null)
            {
                var go = new GameObject("MinimapOrderMenu");
                DontDestroyOnLoad(go);
                s_Instance = go.AddComponent<MinimapOrderMenu>();
                s_Instance.Build();
            }

            s_Instance.Show(planet, planetName, screenPoint);
        }

        /// <summary>Fills in the two orders that make sense for this owner and places the panel.</summary>
        void Show(MinimapBlipAnchor planet, string planetName, Vector2 screenPoint)
        {
            StopHold();
            bool ours = EcsGameBridge.TryGetLocalShipState(out ShipState ship) && planet.Team == ship.Team;
            _planetId = planet.PlanetId;
            _planetPosition = planet.transform.position;
            _title.text = ShipCommsRpcClient.IsLocalShipJammed()
                ? "JAMMED: LEAVE ENEMY SPACE"
                : string.IsNullOrEmpty(planetName) ? "ORDER YOUR TEAM" : planetName.ToUpperInvariant();
            SetOrderRow(0, ours ? BotTaskKind.Defend : BotTaskKind.Attack, ours ? "Defend" : "Attack",
                ours ? "DEFEND" : "ATTACK", ours ? "CANCEL DEFEND" : "CANCEL ATTACK");
            SetOrderRow(1, ours ? BotTaskKind.Upgrade : BotTaskKind.Transport, ours ? "Upgrade" : "Capture",
                ours ? "LEVEL UP" : "BRING TROOPS", ours ? "CANCEL LEVEL UP" : "CANCEL TROOPS");
            // Allied planets cannot be captured. The row stays in place, but it is switched off and says so.
            bool ally = TeamTruces.AtPeace(ship.Team, planet.Team, PlanetConnectionGraphSide.Client);
            if (ally)
                SetRow(1, string.Empty, "ALLY: NO CAPTURE");
            _labels[1].transform.parent.GetComponent<Button>().interactable = !ally;

            // --- Truce with the owner ---
            _team = ship.Team;
            _owner = planet.Team;
            TruceFeed.Entry truce = TruceFeed.Get(_team, _owner);
            // The server refuses new truces once two teams are left, so do not offer a dead button then. A
            // truce that is still running can always be ended. When either team already has another truce
            // the button stays, and the server's answer pops up as a banner that says why not.
            bool foreign = !ours && _owner != TeamId.None &&
                           (truce.Phase != TrucePhase.None || ThreeTeamsLeft());
            SetTruceRow(truce);
            _labels[TruceRow].transform.parent.gameObject.SetActive(foreign);
            int rows = foreign ? 3 : 2;
            _panel.sizeDelta = new Vector2(Width, Padding * 2f + 30f + (RowHeight + 4f) * rows);

            // --- Place beside the click, fully on screen ---
            float scale = _canvas.localScale.x > 0f ? _canvas.localScale.x : 1f;
            Vector2 size = _panel.sizeDelta * scale;
            float x = Mathf.Clamp(screenPoint.x - size.x - 14f, 8f, Mathf.Max(8f, Screen.width - size.x - 8f));
            float y = Mathf.Clamp(screenPoint.y + size.y * 0.5f, size.y + 8f, Mathf.Max(size.y + 8f, Screen.height - 8f));
            _panel.position = new Vector3(x, y, 0f);

            _closeAt = Time.unscaledTime + OpenSeconds;
            _openedFrame = Time.frameCount;
            _panel.gameObject.SetActive(true);
        }

        /// <summary>
        /// True while at least three teams own a planet. Reads the minimap's own planet lists, so it
        /// costs a short loop per click. True when the lists are missing, and the server decides.
        /// </summary>
        bool ThreeTeamsLeft()
        {
            if (_map == null)
                _map = FindAnyObjectByType<MinimapEcsEntitySync>();
            if (_map == null)
                return true;
            int owners = OwnerBits(_map.Planets) | OwnerBits(_map.HomePlanets);
            return Unity.Mathematics.math.countbits(owners) >= 3;
        }

        /// <summary>One bit per team that owns a planet in the list.</summary>
        static int OwnerBits(IReadOnlyList<MinimapBlipAnchor> planets)
        {
            int bits = 0;
            for (int i = 0; planets != null && i < planets.Count; i++)
            {
                if (planets[i] != null && planets[i].Team != TeamId.None)
                    bits |= 1 << (int)planets[i].Team;
            }

            return bits;
        }

        /// <summary>Sets what a row sends and what it says.</summary>
        void SetRow(int row, string verb, string label)
        {
            _cancels[row] = 0;
            _verbs[row] = verb;
            _labels[row].text = label;
        }

        /// <summary>
        /// Sets an order row. When the player already has this order running here, the row cancels it.
        /// </summary>
        void SetOrderRow(int row, BotTaskKind task, string verb, string label, string cancelLabel)
        {
            int mine = TeamObjectiveFeed.FindOrder(_planetId, task, EcsGameBridge.GetLocalNetworkId());
            SetRow(row, verb, mine != 0 ? cancelLabel : label);
            _cancels[row] = mine;
        }

        /// <summary>Sets the truce row: accept, offer and cancel on a click, END TRUCE (red) on a hold.</summary>
        void SetTruceRow(TruceFeed.Entry truce)
        {
            bool offered = truce.Phase == TrucePhase.Offered;
            bool theyAsked = offered && truce.By == _owner;
            _truceEnds = truce.Phase != TrucePhase.None && !theyAsked;
            _truceNeedsHold = _truceEnds && !offered;
            _hintUntil = 0f;
            SetRow(TruceRow, string.Empty,
                theyAsked ? "ACCEPT TRUCE" : offered ? "CANCEL OFFER" : _truceEnds ? "END TRUCE" : "OFFER TRUCE");
            _truceFace.color = _truceNeedsHold ? TruceCard.HoldFace : RowFill;
            _labels[TruceRow].color = _truceNeedsHold ? TruceCard.HoldCaption : LabelColor;
        }

        /// <summary>Closes on a click elsewhere, after a while, or when the player may no longer order.</summary>
        void Update()
        {
            if (_panel == null || !_panel.gameObject.activeSelf || Time.frameCount == _openedFrame)
                return;
            Pointer pointer = Pointer.current;
            bool clickedAway = pointer != null && pointer.press.wasPressedThisFrame &&
                               !RectTransformUtility.RectangleContainsScreenPoint(_panel, pointer.position.ReadValue(), null);
            if (clickedAway || Time.unscaledTime > _closeAt || !CanOpen)
            {
                Close();
                return;
            }

            if (_holding)
            {
                TickHold();
            }
            else if (_hintUntil > 0f && Time.unscaledTime > _hintUntil)
            {
                _hintUntil = 0f;
                _labels[TruceRow].text = "END TRUCE";
            }
        }

        /// <summary>Hides the menu. A hold that was still running does not count.</summary>
        void Close()
        {
            StopHold();
            _panel.gameObject.SetActive(false);
        }

        /// <summary>The release can get lost when the window loses focus, so stop the hold here.</summary>
        void OnApplicationFocus(bool focused)
        {
            if (!focused)
                StopHold();
        }

        /// <summary>The truce button was pressed. Only END TRUCE starts a hold; the rest waits for the click.</summary>
        void PressTruce()
        {
            if (!_truceNeedsHold)
                return;
            _holding = true;
            _heldFor = 0f;
            _labels[TruceRow].text = "HOLD";
            _closeAt = Time.unscaledTime + OpenSeconds; // The menu must not time out during the hold.
        }

        /// <summary>Fills the progress bar and ends the truce once the button was held long enough.</summary>
        void TickHold()
        {
            // Capped per frame: a hitch during a short tap must not count as a long hold.
            _heldFor += Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            if (_heldFor < TruceCard.EndHoldSeconds)
            {
                _holdBar.anchorMax = new Vector2(_heldFor / TruceCard.EndHoldSeconds, 1f);
                return;
            }

            TeamObjectiveRpcClient.TryTruce(_owner, true);
            Close();
        }

        /// <summary>Stops a hold and empties its bar. HOLD stays readable for a moment as a hint.</summary>
        void StopHold()
        {
            if (!_holding)
                return;
            _holding = false;
            _holdBar.anchorMax = new Vector2(0f, 1f);
            _hintUntil = Time.unscaledTime + TruceCard.HintSeconds;
        }

        /// <summary>Sends the chosen order. While jammed the menu stays open and its title says why.</summary>
        void Choose(int row)
        {
            if (row == TruceRow)
            {
                if (_truceNeedsHold)
                    return;

                // The other team may have accepted while CANCEL OFFER was showing. That click must not end
                // the new truce, so the button turns into END TRUCE instead.
                TruceFeed.Entry truce = TruceFeed.Get(_team, _owner);
                if (_truceEnds && truce.Phase == TrucePhase.Active)
                {
                    SetTruceRow(truce);
                    return;
                }

                TeamObjectiveRpcClient.TryTruce(_owner, _truceEnds);
                Close();
                return;
            }

            if (_cancels[row] != 0)
            {
                TeamObjectiveRpcClient.TryCancel(_cancels[row]);
                Close();
                return;
            }

            if (TeamObjectiveRpcClient.TryOrder(_verbs[row], _planetId, _planetPosition))
                Close();
            else if (ShipCommsRpcClient.IsLocalShipJammed())
                _title.text = "JAMMED: LEAVE ENEMY SPACE";
        }

        /// <summary>Builds the panel once: a title, two orders and the truce button.</summary>
        void Build()
        {
            var canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 245;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();
            _canvas = (RectTransform)transform;

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            Image panel = Box(_canvas, "Panel", PanelFill);
            _panel = panel.rectTransform;
            _panel.pivot = new Vector2(0f, 1f);
            _panel.sizeDelta = new Vector2(Width, Padding * 2f + 30f + (RowHeight + 4f) * _labels.Length);

            Image rail = Box(_panel, "Rail", TeamOrderList.GoalColor);
            rail.raycastTarget = false;
            Place(rail.rectTransform, 0f, 0f, Width, 2f);
            _title = Label(_panel, font, 17f, CaptionColor);
            Place(_title.rectTransform, Padding, Padding, Width - Padding * 2f, 28f);

            for (int i = 0; i < _labels.Length; i++)
            {
                int row = i; // Each button needs its own copy of the number.
                Image face = Box(_panel, "Order" + i, RowFill);
                Place(face.rectTransform, Padding, Padding + 30f + i * (RowHeight + 4f), Width - Padding * 2f, RowHeight);
                var button = face.gameObject.AddComponent<Button>();
                button.targetGraphic = face;
                button.navigation = new Navigation { mode = Navigation.Mode.None };
                button.onClick.AddListener(() => Choose(row));
                _labels[i] = Label(face.rectTransform, font, 21f, LabelColor);
                Place(_labels[i].rectTransform, 0f, 0f, Width - Padding * 2f, RowHeight);
                if (i == TruceRow)
                    _truceFace = face;
            }

            // --- Hold for END TRUCE ---
            _truceFace.gameObject.AddComponent<TruceCard.HoldRelay>().Bind(PressTruce, StopHold);
            Image bar = Box(_truceFace.rectTransform, "HoldBar", TruceCard.HoldProgress);
            bar.raycastTarget = false;
            _holdBar = bar.rectTransform;
            _holdBar.SetAsFirstSibling(); // Behind the label.
            Place(_holdBar, 0f, 0f, 0f, 0f);
            _holdBar.anchorMin = Vector2.zero;
            _holdBar.anchorMax = new Vector2(0f, 1f); // X is the progress, 0 to 1.

            _panel.gameObject.SetActive(false);
        }

        static Image Box(RectTransform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var image = go.AddComponent<Image>();
            image.color = color;
            return image;
        }

        static TextMeshProUGUI Label(RectTransform parent, TMP_FontAsset font, float size, Color color)
        {
            var go = new GameObject("Label", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var text = go.AddComponent<TextMeshProUGUI>();
            if (font != null)
                text.font = font;
            text.alignment = TextAlignmentOptions.Center;
            text.enableAutoSizing = true;
            text.fontSizeMin = 11f;
            text.fontSizeMax = size;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.color = color;
            text.raycastTarget = false;
            return text;
        }

        /// <summary>Places a child by its top left corner, measured down from the panel's top.</summary>
        static void Place(RectTransform rt, float x, float down, float width, float height)
        {
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -down);
            rt.sizeDelta = new Vector2(width, height);
        }
    }
}
